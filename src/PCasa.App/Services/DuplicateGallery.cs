using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCasa.App.Data;
using PCasa.App.Models;

namespace PCasa.App.Services;

// Read-only projection. Never use a thumbnail or RAW preview as proof of
// pixel identity. Keep verified pixel digests by whole-source SHA-256.
internal sealed class DuplicateGallery
{
    internal sealed record Source(long Id,string Path,long Size,long Modified,string? Hash);
    internal sealed record Result(IReadOnlyList<BrowseThumbnailIndexEntry> Entries,int Groups,long ReclaimableBytes,int Unverified);
    private readonly ConcurrentDictionary<string,string> _pixels=new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(long,string,long,long),string> _missingHashes=new();
    private readonly SemaphoreSlim _worker=new(1,1);

    internal static IReadOnlyDictionary<long,Source> Read(LocalDatabase database,CancellationToken token)
    {
        using var connection=database.OpenConnection();
        using var command=connection.CreateCommand();
        command.CommandText="""
            SELECT id,local_path,file_size,modified_utc_ticks,
                   CASE WHEN length(content_sha256)=32 THEN hex(content_sha256) END
            FROM images i WHERE photo_folder_id IS NOT NULL AND import_error IS NULL
            AND NOT EXISTS(SELECT 1 FROM metadata_hash_verification v WHERE v.image_id=i.id);
            """;
        using var reader=command.ExecuteReader();
        var result=new Dictionary<long,Source>();
        while(reader.Read())
        {
            token.ThrowIfCancellationRequested();
            long id=reader.GetInt64(0);
            result.Add(id,new(id,reader.GetString(1),reader.GetInt64(2),reader.GetInt64(3),
                reader.IsDBNull(4)?null:reader.GetString(4)));
        }
        return result;
    }

    internal Result Project(IReadOnlyList<BrowseThumbnailIndexEntry> entries,
        IReadOnlyDictionary<long,Source> sources,bool pixels,SourceAvailabilityGate availability,CancellationToken token,
        Action<int,int>? progress=null)
    {
        _worker.Wait(token);
        try
        {
            var first=new Dictionary<string,BrowseThumbnailIndexEntry>(StringComparer.Ordinal);
            var groups=new Dictionary<string,List<BrowseThumbnailIndexEntry>>(StringComparer.Ordinal);
            var watch=System.Diagnostics.Stopwatch.StartNew();
            int unverified=0,done=0;
            foreach(var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if(pixels&&(entry.IsRaw||VideoFormats.IsVideo(entry.FileName)||
                        entry.FileName.EndsWith(".psd",StringComparison.OrdinalIgnoreCase)))
                    {unverified++;continue;}
                    if(!sources.TryGetValue(entry.ImageId,out var source)||
                        source.Size!=entry.FileSize||source.Modified!=entry.ModifiedUtcTicks)
                    {unverified++;continue;}
                    var digest=Fingerprint(source,pixels,availability,token);
                    if(digest is null){unverified++;continue;}
                    if(groups.TryGetValue(digest,out var members))
                        members.Add(entry with {DuplicateDetail=source.Path});
                    else if(first.Remove(digest,out var prior))
                        groups.Add(digest,new(){prior with {DuplicateDetail=sources[prior.ImageId].Path},
                            entry with {DuplicateDetail=source.Path}});
                    else first.Add(digest,entry);
                }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or NotSupportedException
                    or FormatException or ArgumentException or System.Runtime.InteropServices.COMException or InvalidOperationException
                    or OverflowException or OutOfMemoryException)
                {unverified++;}
                finally
                {
                    done++;
                    if(watch.ElapsedMilliseconds>=500){progress?.Invoke(done,entries.Count);watch.Restart();}
                }
            }
            return Group(groups.Values,unverified);
        }
        finally{_worker.Release();}
    }

    internal static Result Group(IEnumerable<List<BrowseThumbnailIndexEntry>> groups,int unverified)
    {
        var result=new List<BrowseThumbnailIndexEntry>();
        int count=0;long bytes=0;
        foreach(var members in groups)
        {
            if(members.Count<2)continue;
            count++;
            var key=members.Min(x=>x.ImageId);
            bytes+=members.Sum(x=>x.FileSize)-members.Max(x=>x.FileSize);
            foreach(var member in members)result.Add(member with {DuplicateGroupId=key});
        }
        return new(result,count,bytes,unverified);
    }

    private string? Fingerprint(Source source,bool pixels,SourceAvailabilityGate availability,CancellationToken token)
    {
        var hash=source.Hash;
        var revision=(source.Id,source.Path,source.Size,source.Modified);
        if(hash is null)_missingHashes.TryGetValue(revision,out hash);
        if(hash is not null)
        {
            if(!pixels)return hash;
            if(_pixels.TryGetValue(hash,out var cached))return cached;
        }
        if(!availability.CanAccess(source.Path,token))return null;
        using var lease=SourceFileLocks.Enter(source.Path,token);
        var before=new FileInfo(source.Path);
        if(!before.Exists||before.Length!=source.Size||before.LastWriteTimeUtc.Ticks!=source.Modified)return null;
        using var input=new FileStream(source.Path,FileMode.Open,FileAccess.Read,FileShare.Read);
        var actual=Convert.ToHexString(ContentHashService.Hash(input,token));
        if(hash is not null&&!string.Equals(hash,actual,StringComparison.Ordinal))return null;
        string digest=actual;
        if(pixels)
        {
            if(_pixels.TryGetValue(actual,out var cached))digest=cached;
            else {input.Position=0;digest=PixelFingerprint(input,token);}
        }
        before.Refresh();
        if(!before.Exists||before.Length!=source.Size||before.LastWriteTimeUtc.Ticks!=source.Modified)return null;
        if(source.Hash is null)_missingHashes.TryAdd(revision,actual);
        if(pixels)_pixels.TryAdd(actual,digest);
        return digest;
    }

    internal static string PixelFingerprint(Stream input,CancellationToken token)
    {
        // Full decoded samples, without resizing or color-profile conversion.
        // Keep high precision formats; normalize ordinary 8-bit channel layout.
        var decoder=BitmapDecoder.Create(input,BitmapCreateOptions.PreservePixelFormat |
            BitmapCreateOptions.IgnoreColorProfile,BitmapCacheOption.OnLoad);
        if(decoder.Frames.Count!=1)
            throw new NotSupportedException("Multi-frame media require frame composition, not a single image digest.");
        using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Header(string value)=>digest.AppendData(Encoding.UTF8.GetBytes(value+"\n"));
        Header("PCasa decoded pixels v1");
        Header(decoder.Frames.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach(var frame in decoder.Frames)
        {
            token.ThrowIfCancellationRequested();
            BitmapSource bitmap=frame;
            var format=frame.Format;
            if(format==PixelFormats.Bgr24||format==PixelFormats.Rgb24||
                format==PixelFormats.Bgr32||format==PixelFormats.Bgra32||
                format==PixelFormats.Gray8||format==PixelFormats.BlackWhite||
                format==PixelFormats.Gray2||format==PixelFormats.Gray4||
                format==PixelFormats.Indexed1||format==PixelFormats.Indexed2||
                format==PixelFormats.Indexed4||format==PixelFormats.Indexed8||
                format==PixelFormats.Bgr555||format==PixelFormats.Bgr565)
                bitmap=new FormatConvertedBitmap(frame,PixelFormats.Bgra32,null,0);
            else if(frame.Palette is not null)throw new NotSupportedException("Unsupported indexed pixel format");
            Header(FormattableString.Invariant($"{bitmap.PixelWidth}:{bitmap.PixelHeight}:{bitmap.Format}"));
            int stride=checked((bitmap.PixelWidth*bitmap.Format.BitsPerPixel+7)/8);
            int strip=Math.Max(1,Math.Min(32,1024*1024/Math.Max(1,stride)));
            var buffer=new byte[checked(stride*strip)];
            for(int y=0;y<bitmap.PixelHeight;y+=strip)
            {
                token.ThrowIfCancellationRequested();
                int rows=Math.Min(strip,bitmap.PixelHeight-y);
                Array.Clear(buffer);
                bitmap.CopyPixels(new Int32Rect(0,y,bitmap.PixelWidth,rows),buffer,stride,0);
                digest.AppendData(buffer,0,stride*rows);
            }
        }
        return Convert.ToHexString(digest.GetHashAndReset());
    }
}
