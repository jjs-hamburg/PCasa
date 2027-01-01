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
    internal sealed record Source(long Id,string Path,long Size,long Modified,string? Hash,string? PixelHash=null);
    internal sealed record Result(IReadOnlyList<BrowseThumbnailIndexEntry> Entries,int Groups,long ReclaimableBytes,int Unverified, int? FileUnverified=null);

    // One scoped SQL grouping over indexed source revisions. No original
    // file access, SHA calculation, or per-image SQL query in this path.
    internal static Result ReadExact(Microsoft.Data.Sqlite.SqliteConnection connection,
        IReadOnlyList<BrowseThumbnailIndexEntry> entries,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var buffer=new MemoryStream();
        using(var json=new System.Text.Json.Utf8JsonWriter(buffer))
        {
            json.WriteStartArray();
            foreach(var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                json.WriteStartArray();json.WriteNumberValue(entry.ImageId);
                json.WriteNumberValue(entry.FileSize);json.WriteNumberValue(entry.ModifiedUtcTicks);
                json.WriteEndArray();
            }
            json.WriteEndArray();
        }
        using var command=connection.CreateCommand();
        command.CommandText="""
            WITH valid AS MATERIALIZED(
                SELECT i.id,i.content_sha256 AS digest
                FROM json_each($scope) j CROSS JOIN images i ON i.id=json_extract(j.value,'$[0]')
                WHERE i.photo_folder_id IS NOT NULL AND i.import_error IS NULL
                AND i.file_size=json_extract(j.value,'$[1]')
                AND i.modified_utc_ticks=json_extract(j.value,'$[2]')
                AND length(i.content_sha256)=32
                AND NOT EXISTS(SELECT 1 FROM metadata_hash_verification v WHERE v.image_id=i.id)
            ), duplicates AS (
                SELECT digest FROM valid GROUP BY digest HAVING COUNT(*)>1
            )
            SELECT v.id,i.local_path,hex(v.digest),0 FROM valid v
            JOIN duplicates d ON d.digest=v.digest JOIN images i ON i.id=v.id
            UNION ALL SELECT 0,NULL,NULL,COUNT(*) FROM valid;
            """;
        command.Parameters.AddWithValue("$scope",Encoding.UTF8.GetString(buffer.GetBuffer(),0,checked((int)buffer.Length)));
        using var cancellation=token.Register(()=>command.Cancel());
        using var reader=command.ExecuteReader();
        var byId=entries.ToDictionary(e=>e.ImageId);
        var groups=new Dictionary<string,List<BrowseThumbnailIndexEntry>>(StringComparer.Ordinal);
        int verified=0;
        while(reader.Read())
        {
            token.ThrowIfCancellationRequested();
            long id=reader.GetInt64(0);
            if(id==0){verified=reader.GetInt32(3);continue;}
            string hash=reader.GetString(2);
            if(!groups.TryGetValue(hash,out var list))groups.Add(hash,list=new());
            list.Add(byId[id] with {DuplicateDetail=reader.GetString(1)});
        }
        return Group(groups.Values,Math.Max(0,entries.Count-verified));
    }

    internal static Result ReadNames(Microsoft.Data.Sqlite.SqliteConnection connection,
        IReadOnlyList<BrowseThumbnailIndexEntry> entries,CancellationToken token)
    {
        var candidates=entries.GroupBy(e=>e.FileName,StringComparer.OrdinalIgnoreCase)
            .Where(g=>g.Select(e=>e.PhotoFolderId).Distinct().Take(2).Count()==2)
            .SelectMany(g=>g).ToDictionary(e=>e.ImageId);
        if(candidates.Count==0)return new(Array.Empty<BrowseThumbnailIndexEntry>(),0,0,0);
        using var command=connection.CreateCommand();
        command.CommandText="SELECT i.id,i.local_path,i.file_size,i.modified_utc_ticks,i.photo_folder_id FROM json_each($ids) j CROSS JOIN images i ON i.id=j.value;";
        command.Parameters.AddWithValue("$ids",System.Text.Json.JsonSerializer.Serialize(candidates.Keys));
        var verified=new List<BrowseThumbnailIndexEntry>();
        using var cancellation=token.Register(()=>command.Cancel());
        using var reader=command.ExecuteReader();
        while(reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var entry=candidates[reader.GetInt64(0)];
            if(reader.IsDBNull(4)||entry.PhotoFolderId!=reader.GetInt64(4)||entry.FileSize!=reader.GetInt64(2)||
                entry.ModifiedUtcTicks!=reader.GetInt64(3)||!string.Equals(entry.FileName,Path.GetFileName(reader.GetString(1)),StringComparison.OrdinalIgnoreCase))continue;
            verified.Add(entry with {DuplicateDetail=reader.GetString(1),DuplicateShowVersions=true});
        }
        var groups=verified.GroupBy(e=>e.FileName,StringComparer.OrdinalIgnoreCase)
            .Where(g=>g.Select(e=>e.PhotoFolderId).Distinct().Take(2).Count()==2).Select(g=>g.ToList());
        return Group(groups,0);
    }

    private static IReadOnlyDictionary<long,Source> ReadPixels(LocalDatabase database,IReadOnlyList<BrowseThumbnailIndexEntry> entries,CancellationToken token)
    {
        using var connection=database.OpenConnection();
        using var command=connection.CreateCommand();
        command.CommandText="""
            SELECT i.id,i.local_path,i.file_size,i.modified_utc_ticks,
                   CASE WHEN length(i.content_sha256)=32 THEN hex(i.content_sha256) END,
                   CASE WHEN p.pixel_sha256 IS NOT NULL THEN hex(p.pixel_sha256) END
            FROM json_each($ids) j CROSS JOIN images i ON i.id=j.value
            LEFT JOIN pixel_hashes p ON p.source_sha256=i.content_sha256
            WHERE photo_folder_id IS NOT NULL AND import_error IS NULL
            AND NOT EXISTS(SELECT 1 FROM metadata_hash_verification v WHERE v.image_id=i.id);
            """;
        command.Parameters.AddWithValue("$ids",System.Text.Json.JsonSerializer.Serialize(entries.Select(e=>e.ImageId)));
        using var cancellation=token.Register(()=>command.Cancel());
        using var reader=command.ExecuteReader();
        var result=new Dictionary<long,Source>();
        while(reader.Read())
        {
            token.ThrowIfCancellationRequested();
            long id=reader.GetInt64(0);
            result.Add(id,new(id,reader.GetString(1),reader.GetInt64(2),reader.GetInt64(3),
                reader.IsDBNull(4)?null:reader.GetString(4),reader.IsDBNull(5)?null:reader.GetString(5)));
        }
        return result;
    }

    // One union of exact/pixel equivalence groups; overlapping copies appear
    // only once even if they match via both criteria.
    private sealed class Matches
    {
        private readonly Dictionary<long,long> _parent=new();
        private readonly Dictionary<long,BrowseThumbnailIndexEntry> _entries=new();
        private readonly Dictionary<long,int> _sizes=new();
        private readonly HashSet<long> _separate=new();
        internal int Groups {get;private set;}
        internal int Copies=>_entries.Count-Groups;
        private long Root(long id)
        {
            while(_parent[id]!=id){_parent[id]=_parent[_parent[id]];id=_parent[id];}
            return id;
        }
        private void Add(BrowseThumbnailIndexEntry e)
        {
            if(_parent.ContainsKey(e.ImageId))return;
            _entries.Add(e.ImageId,e);_parent.Add(e.ImageId,e.ImageId);
            _sizes.Add(e.ImageId,1);
        }
        internal void Link(BrowseThumbnailIndexEntry a,BrowseThumbnailIndexEntry b,bool separate=false)
        {
            if(a.ImageId==b.ImageId)return;
            Add(a);Add(b);
            if(separate||a.DuplicateShowVersions||b.DuplicateShowVersions){_separate.Add(a.ImageId);_separate.Add(b.ImageId);}
            long ra=Root(a.ImageId),rb=Root(b.ImageId);
            if(ra==rb)return;
            int sa=_sizes[ra],sb=_sizes[rb];
            Groups+=(sa==1?1:0)+(sb==1?1:0)-1;
            if(sa<sb){(ra,rb)=(rb,ra);(sa,sb)=(sb,sa);}
            _parent[rb]=ra;_sizes[ra]=sa+sb;_sizes.Remove(rb);
        }
        internal void AddGroups(IEnumerable<IEnumerable<BrowseThumbnailIndexEntry>> groups)
        {
            foreach(var group in groups)
            {
                BrowseThumbnailIndexEntry? first=null;
                foreach(var e in group)
                {
                    if(first is null)first=e;
                    else Link(first,e);
                }
            }
        }
        internal Result Finish(int unverified)
        {
            var result=new List<BrowseThumbnailIndexEntry>();
            long bytes=0;
            foreach(var group in _entries.Values.GroupBy(e=>Root(e.ImageId)))
            {
                var members=group.ToArray();
                var key=members.Min(e=>e.ImageId);
                bytes+=members.Sum(e=>e.FileSize)-members.Max(e=>e.FileSize);
                var separate=members.Any(e=>_separate.Contains(e.ImageId));
                foreach(var e in members)result.Add(e with{DuplicateGroupId=key,DuplicateShowVersions=separate});
            }
            return new(result,Groups,bytes,unverified);
        }
    }

    internal Result Project(LocalDatabase database,IReadOnlyList<BrowseThumbnailIndexEntry> entries,
        bool files,bool pixels,bool names,SourceAvailabilityGate availability,CancellationToken token,
        Action<bool,int,int,int,int,int>? progress=null)
    {
        // Do not wait behind a cancelled, slow original decode just to run SQL.
        Result? exact=null;
        if(files)
        {
            using var connection=database.OpenConnection();
            exact=ReadExact(connection,entries,token);
            progress?.Invoke(false,entries.Count,entries.Count,exact.Groups,exact.Entries.Count-exact.Groups,exact.Unverified);
            if(!pixels&&!names)return exact;
        }
        var matches=new Matches();
        if(exact is not null)matches.AddGroups(exact.Entries.GroupBy(e=>e.DuplicateGroupId));
        if(names)
        {
            using var connection=database.OpenConnection();
            var named=ReadNames(connection,entries,token);
            matches.AddGroups(named.Entries.GroupBy(e=>e.DuplicateGroupId));
        }
        if(!pixels)return matches.Finish(exact?.Unverified??0);
        {
            var sources=ReadPixels(database,entries,token);
            
            var first=new Dictionary<string,BrowseThumbnailIndexEntry>(StringComparer.Ordinal);
            var watch=System.Diagnostics.Stopwatch.StartNew();
            int unverified=0,done=0;
            foreach(var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if(entry.IsRaw||VideoFormats.IsVideo(entry.FileName)||
                        entry.FileName.EndsWith(".psd",StringComparison.OrdinalIgnoreCase))
                    {unverified++;continue;}
                    if(!sources.TryGetValue(entry.ImageId,out var source)||
                        source.Size!=entry.FileSize||source.Modified!=entry.ModifiedUtcTicks)
                    {unverified++;continue;}
                    var digest=Fingerprint(database,source,availability,token);
                    if(digest is null){unverified++;continue;}
                    if(first.TryGetValue(digest,out var prior))
                        matches.Link(prior with {DuplicateDetail=sources[prior.ImageId].Path},
                            entry with {DuplicateDetail=source.Path},separate:true);
                    else first.Add(digest,entry);
                }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or NotSupportedException
                    or FormatException or ArgumentException or System.Runtime.InteropServices.COMException or InvalidOperationException
                    or OverflowException or OutOfMemoryException)
                {unverified++;}
                finally
                {
                    done++;
                    if(watch.ElapsedMilliseconds>=500){progress?.Invoke(true,done,entries.Count,matches.Groups,matches.Copies,unverified);watch.Restart();}
                }
            }
            return matches.Finish(unverified) with {FileUnverified=exact?.Unverified};
        }
    }

    internal static Result CrossDirectories(Result result,IReadOnlySet<long> source,IReadOnlySet<long> target)
    {
        return Group(result.Entries.GroupBy(e=>e.DuplicateGroupId)
            .Where(g=>g.Any(e=>source.Contains(e.PhotoFolderId))&&g.Any(e=>target.Contains(e.PhotoFolderId)))
            .Select(g=>g.Where(e=>source.Contains(e.PhotoFolderId)||target.Contains(e.PhotoFolderId)).ToList()),result.Unverified) with {FileUnverified=result.FileUnverified};
    }

    internal static Result RetainVerifiedResults(IReadOnlyList<BrowseThumbnailIndexEntry> previous,
        IReadOnlyList<BrowseThumbnailIndexEntry> current,int unverified,int? fileUnverified,CancellationToken token)
    {
        var old=previous.Where(e=>e.DuplicateGroupId!=0).ToDictionary(e=>e.ImageId);
        var groups=new Dictionary<long,List<BrowseThumbnailIndexEntry>>();
        foreach(var entry in current)
        {
            token.ThrowIfCancellationRequested();
            if(!old.TryGetValue(entry.ImageId,out var match)||
                entry.PhotoFolderId!=match.PhotoFolderId||entry.FileSize!=match.FileSize||
                entry.ModifiedUtcTicks!=match.ModifiedUtcTicks||entry.FileName!=match.FileName)continue;
            if(!groups.TryGetValue(match.DuplicateGroupId,out var group))
                groups.Add(match.DuplicateGroupId,group=new());
            group.Add(entry with {DuplicateGroupId=match.DuplicateGroupId,
                DuplicateDetail=match.DuplicateDetail,DuplicateShowVersions=match.DuplicateShowVersions});
        }
        return Group(groups.Values.Where(group=>group.Count>1),unverified) with {FileUnverified=fileUnverified};
    }

    internal static Result Group(IEnumerable<List<BrowseThumbnailIndexEntry>> groups,int unverified)
    {
        var matches=new Matches();matches.AddGroups(groups);return matches.Finish(unverified);
    }

    private static string? Fingerprint(LocalDatabase database,Source source,SourceAvailabilityGate availability,CancellationToken token)
    {
        var hash=source.Hash;
        if(source.PixelHash is not null)return source.PixelHash;
        if(!availability.CanAccess(source.Path,token))return null;
        using var lease=SourceFileLocks.Enter(source.Path,token);
        var before=new FileInfo(source.Path);
        if(!before.Exists||before.Length!=source.Size||before.LastWriteTimeUtc.Ticks!=source.Modified)return null;
        using var input=new FileStream(source.Path,FileMode.Open,FileAccess.Read,FileShare.Read);
        var actual=ContentHashService.Hash(input,token);
        if(hash is not null&&!string.Equals(hash,Convert.ToHexString(actual),StringComparison.Ordinal))return null;
        byte[]? digest;
        using(var db=database.OpenConnection())digest=PixelHashCatalog.Read(db,actual);
        if(digest is null){input.Position=0;digest=TryPixelFingerprint(input,token);}
        if(digest is null)return null;
        before.Refresh();
        if(!before.Exists||before.Length!=source.Size||before.LastWriteTimeUtc.Ticks!=source.Modified)return null;
        using(var db=database.OpenConnection())
        using(LocalDatabase.EnterCatalogWriteForConnection(db,token:token))
            PixelHashCatalog.Record(db,null,actual,digest);
        return Convert.ToHexString(digest);
    }

    // Unsupported formats are not failed photo imports. Never use a preview
    // or a partial frame as evidence of original pixel identity.
    internal static byte[]? TryPixelFingerprint(Stream input,CancellationToken token)
    {
        try{return Convert.FromHexString(PixelFingerprint(input,token));}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or NotSupportedException
            or FormatException or ArgumentException or System.Runtime.InteropServices.COMException or InvalidOperationException
            or OverflowException or OutOfMemoryException){return null;}
    }

    internal void Backfill(LocalDatabase database,SourceAvailabilityGate availability,CancellationToken token,
        Action<int> progress,ref long after,ref int done,Action checkpoint)
    {
        while(true)
        {
            token.ThrowIfCancellationRequested();
            var batch=new List<Source>();
            using(var db=database.OpenConnection())
            using(var cmd=db.CreateCommand())
            {
                cmd.CommandText="""
                    SELECT i.id,i.local_path,i.file_size,i.modified_utc_ticks,hex(i.content_sha256)
                    FROM images i LEFT JOIN pixel_hashes p ON p.source_sha256=i.content_sha256
                    WHERE i.id>$after AND i.photo_folder_id IS NOT NULL AND i.import_error IS NULL
                      AND length(i.content_sha256)=32 AND p.source_sha256 IS NULL
                      AND NOT EXISTS(SELECT 1 FROM metadata_hash_verification v WHERE v.image_id=i.id)
                    ORDER BY i.id LIMIT 64;
                    """;
                cmd.Parameters.AddWithValue("$after",after);
                using var reader=cmd.ExecuteReader();
                while(reader.Read())batch.Add(new(reader.GetInt64(0),reader.GetString(1),reader.GetInt64(2),reader.GetInt64(3),reader.GetString(4)));
            }
            if(batch.Count==0)return;
            foreach(var source in batch)
            {
                token.ThrowIfCancellationRequested();
                if(!RawImageSource.IsRawPath(source.Path)&&!VideoFormats.IsVideo(source.Path)&&
                    !source.Path.EndsWith(".psd",StringComparison.OrdinalIgnoreCase))
                {
                    try{Fingerprint(database,source,availability,token);}
                    catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or NotSupportedException)
                    {}
                }
                after=source.Id;progress(++done);
                checkpoint();
            }
        }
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


