using System.Windows;
using System.IO;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

// High-resolution face crops are generated on first use and cached locally.
// No gallery-thumbnail fallback; offline originals use verified cached crops.
internal sealed class FacePreviewReader : IDisposable
{
    private readonly LocalDatabase _database;
    private static readonly SemaphoreSlim MissingPreviewGate=new(2,2);
    private static readonly object CachePublicationGate=new();
    private static long CacheGeneration;
    internal static void ClearAllCaches()
    {
        lock(CachePublicationGate)
        {
            Interlocked.Increment(ref CacheGeneration);
            foreach(var path in new[]{CropDirectory,LegacyDirectory})if(Directory.Exists(path))Directory.Delete(path,true);
        }
    }
    private static string CropDirectory=>Path.Combine(PcasaDataPaths.SharedDataRoot,"FacePreviews-v3");
    private static string LegacyDirectory=>Path.Combine(PcasaDataPaths.SharedDataRoot,"FacePreviews-v2");
    internal sealed record Source(PhotoViewerImageInfo Info,byte[]? Pixels,bool Stale,string? ResetGeneration=null);
    public FacePreviewReader(LocalDatabase database)=>_database=database;

    // A single SQLite read for the entire viewport. The face analysis pixel
    // fingerprint remains stable after a metadata-only write. The original
    // file hash is only a validation shortcut and a legacy cache locator.
    internal Dictionary<long,Source> ReadSources(IEnumerable<long> ids,CancellationToken token)
    {
        using var db=_database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT i.id,i.local_path,i.file_name,i.width,i.height,i.content_sha256,
                a.pixel_fingerprint,EXISTS(SELECT 1 FROM face_reanalysis r WHERE r.image_id=i.id),g.generation
            FROM json_each($ids) j JOIN images i ON i.id=j.value
            LEFT JOIN face_analysis a ON a.image_id=i.id
            LEFT JOIN face_explicit_reset_generation g ON g.image_id=i.id
            """;
        cmd.Parameters.AddWithValue("$ids",System.Text.Json.JsonSerializer.Serialize(ids.Distinct()));
        using var rows=cmd.ExecuteReader();var result=new Dictionary<long,Source>();
        while(rows.Read())
        {
            token.ThrowIfCancellationRequested();
            var info=new PhotoViewerImageInfo(rows.GetInt64(0),rows.GetString(1),rows.GetString(2),rows.GetInt32(3),rows.GetInt32(4),
                rows.IsDBNull(5)?null:(byte[])rows.GetValue(5));
            result[info.Id]=new(info,rows.IsDBNull(6)?null:(byte[])rows.GetValue(6),rows.GetInt64(7)!=0,rows.IsDBNull(8)?null:rows.GetString(8));
        }
        return result;
    }

    private static string KeyPath(string directory,long imageId,byte[] fingerprint,double x,double y,double width,double height,string? resetGeneration=null)
    {
        var key=FormattableString.Invariant($"{imageId}:{Convert.ToHexString(fingerprint)}:{x:R}:{y:R}:{width:R}:{height:R}");
        if(resetGeneration is not null)key+=":"+resetGeneration;
        return Path.Combine(directory,Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))+".jpg");
    }

    private static string? CachePath(Source source,double x,double y,double w,double h)
        => !source.Stale&&source.Pixels is {Length:32} fingerprint
            ?KeyPath(CropDirectory,source.Info.Id,fingerprint,x,y,w,h,source.ResetGeneration):null;

    private static string? LegacyPath(Source source,double x,double y,double w,double h)
        => source.ResetGeneration is null&&source.Info.ContentFingerprint is {Length:32} hash
            ?KeyPath(LegacyDirectory,source.Info.Id,hash,x,y,w,h):null;

    // Resolve currently known cache keys BEFORE deleting their catalog
    // identities. Publication fencing also covers in-flight viewport reads.
    internal void RemoveRecognitionAndPreviews(long[] ids,FaceCatalogRepository catalog,CancellationToken token)
    {
        var sources=ReadSources(ids,token);
        var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using(var db=_database.OpenConnection())
        using(var cmd=db.CreateCommand())
        {
            cmd.CommandText="SELECT image_id,x,y,width,height FROM face_observations WHERE image_id IN(SELECT value FROM json_each($ids))";
            cmd.Parameters.AddWithValue("$ids",System.Text.Json.JsonSerializer.Serialize(ids.Distinct()));
            using var rows=cmd.ExecuteReader();
            while(rows.Read())
            {
                token.ThrowIfCancellationRequested();
                long id=rows.GetInt64(0);
                if(!sources.TryGetValue(id,out var source))continue;
                double x=rows.GetDouble(1),y=rows.GetDouble(2),w=rows.GetDouble(3),h=rows.GetDouble(4);
                if(source.Pixels is {Length:32} fingerprint)
                    paths.Add(KeyPath(CropDirectory,id,fingerprint,x,y,w,h,source.ResetGeneration));
                if(source.Info.ContentFingerprint is {Length:32} hash)
                    paths.Add(KeyPath(LegacyDirectory,id,hash,x,y,w,h));
            }
        }
        lock(CachePublicationGate)
        {
            catalog.ClearRecognitionData(ids,token);
            Interlocked.Increment(ref CacheGeneration);
            foreach(string path in paths)
            {
                try{File.Delete(path);}
                catch(Exception ex){PCasaDiagnostics.Write("Face.RemovePreview",ex);}
            }
        }
    }

    internal bool DiscardRequestAndPreviews(string key,bool whole,CancellationToken token)
    {
        var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock(CachePublicationGate)
        {
            using(var db=_database.OpenConnection())
            using(var cmd=db.CreateCommand())
            {
                cmd.CommandText="""
                    SELECT f.image_id,a.pixel_fingerprint,f.x,f.y,f.width,f.height,g.generation
                    FROM face_observations f
                    JOIN face_analysis_request o ON o.image_id=f.image_id
                    JOIN face_analysis a ON a.image_id=f.image_id
                    JOIN face_explicit_reset_generation g ON g.image_id=f.image_id
                    WHERE o.package_key=$key AND ($whole=1 OR (
                        f.assignment_state!=3
                        AND (f.assignment_state=0 OR EXISTS(SELECT 1 FROM face_people p WHERE p.id=f.person_id AND p.tag_key IS NULL))
                        AND NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=f.person_id)))
                    """;
                cmd.Parameters.AddWithValue("$key",key);
                cmd.Parameters.AddWithValue("$whole",whole?1:0);
                using var rows=cmd.ExecuteReader();
                while(rows.Read())
                {
                    token.ThrowIfCancellationRequested();
                    paths.Add(KeyPath(CropDirectory,rows.GetInt64(0),(byte[])rows.GetValue(1),
                        rows.GetDouble(2),rows.GetDouble(3),rows.GetDouble(4),rows.GetDouble(5),rows.GetString(6)));
                }
            }
            if(!DurablePackageJournal.OpenExisting(_database).DiscardFaceReviewRequest(key,whole,token))return false;
            Interlocked.Increment(ref CacheGeneration);
            foreach(var path in paths)
            {
                try{File.Delete(path);}
                catch(Exception ex){PCasaDiagnostics.Write("Face.RemovePreview",ex);}
            }
            return true;
        }
    }

    private static BitmapSource? ReadCache(string? path)
    {
        if(path is null||!File.Exists(path))return null;
        try
        {
            using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
            var cached=BitmapDecoder.Create(input,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad).Frames[0];
            cached.Freeze();return cached;
        }
        catch(Exception ex){PCasaDiagnostics.Write("Face.ReadPreview",ex);return null;}
    }

    internal BitmapSource? LoadCached(Source source,double x,double y,double w,double h,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(source.Stale||source.Pixels is null)return null;
        return ReadCache(CachePath(source,x,y,w,h))??ReadCache(LegacyPath(source,x,y,w,h));
    }

    public BitmapSource? LoadCached(long imageId,double x,double y,double w,double h,CancellationToken token)
        =>ReadSources(new[]{imageId},token).TryGetValue(imageId,out var source)?LoadCached(source,x,y,w,h,token):null;

    // Read only cache filenames during migration admission, not JPEGs or originals.
    public long[] MissingImages(CancellationToken token)
    {
        using var db=_database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT f.image_id,i.content_sha256,a.pixel_fingerprint,f.x,f.y,f.width,f.height,g.generation
            FROM face_observations f JOIN images i ON i.id=f.image_id
            JOIN face_analysis a ON a.image_id=f.image_id
            LEFT JOIN face_explicit_reset_generation g ON g.image_id=f.image_id
            WHERE f.assignment_state!=3 AND NOT EXISTS(SELECT 1 FROM face_reanalysis r WHERE r.image_id=f.image_id)
            ORDER BY f.image_id
            """;
        var cached=Directory.Exists(CropDirectory)
            ?Directory.EnumerateFiles(CropDirectory,"*.jpg").Select(path=>Path.GetFileName(path)!).ToHashSet(StringComparer.OrdinalIgnoreCase)
            :new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var rows=cmd.ExecuteReader();var missing=new HashSet<long>();
        while(rows.Read())
        {
            token.ThrowIfCancellationRequested();long id=rows.GetInt64(0);
            if(missing.Contains(id))continue;
            var pixels=(byte[])rows.GetValue(2);var x=rows.GetDouble(3);var y=rows.GetDouble(4);var w=rows.GetDouble(5);var h=rows.GetDouble(6);
            // Existing v2 files also need a one-time local migration; no
            // original read is necessary when their verified hash matches.
            if(!cached.Contains(Path.GetFileName(KeyPath(CropDirectory,id,pixels,x,y,w,h,rows.IsDBNull(7)?null:rows.GetString(7)))))missing.Add(id);
        }
        return missing.ToArray();
    }

    private static BitmapSource MakeCrop(BitmapSource bitmap,double x,double y,double width,double height)
    {
        var crop=CropBitmap(bitmap,x,y,width,height);
        double scale=Math.Min(1,512d/Math.Max(crop.PixelWidth,crop.PixelHeight));
        BitmapSource preview=scale<1?new TransformedBitmap(crop,new ScaleTransform(scale,scale)):crop;
        var pixels=new FormatConvertedBitmap(preview,PixelFormats.Bgra32,null,0);
        int stride=pixels.PixelWidth*4;
        var buffer=new byte[stride*pixels.PixelHeight];pixels.CopyPixels(buffer,stride,0);
        var detached=BitmapSource.Create(pixels.PixelWidth,pixels.PixelHeight,96,96,PixelFormats.Bgra32,null,buffer,stride);
        detached.Freeze();return detached;
    }

    private static void SaveCache(string path,BitmapSource preview,CancellationToken token,long generation)
    {
        lock(CachePublicationGate)
        {
        token.ThrowIfCancellationRequested();
        if(generation!=CacheGeneration)return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            var encoder=new JpegBitmapEncoder{QualityLevel=92};
            encoder.Frames.Add(BitmapFrame.Create(preview));
            using(var output=File.Create(temp))encoder.Save(output);
            File.Move(temp,path,true);
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
        }
    }

    private static BitmapSource? ReadVerifiedOriginal(Source source,CancellationToken token)
    {
        var info=source.Info;
        // Hold one read-only original handle. The usual still-image path
        // hashes and stages once; all subsequent verification/decoding is local.
        using var original=new FileStream(info.LocalPath,FileMode.Open,FileAccess.Read,FileShare.Read,128*1024,FileOptions.SequentialScan);
        bool direct=RawImageSource.IsRawPath(info.LocalPath)||Path.GetExtension(info.LocalPath).Equals(".psd",StringComparison.OrdinalIgnoreCase);
        using var snapshot=direct?null:ScanSourceSnapshot.Create(original,info.LocalPath,original.Length,token);
        var hash=snapshot?.Fingerprint??SHA256.HashDataAsync(original,token).GetAwaiter().GetResult();
        var path=snapshot?.Path??info.LocalPath;
        bool verified=info.ContentFingerprint is {Length:32} known&&known.AsSpan().SequenceEqual(hash);
        if(!verified&&!source.Stale&&source.Pixels is {Length:32} expected)
        {
            var rendered=RawImageSource.Resolve(path,token);
            verified=VipsFaceInference.MatchesPixelFingerprint(rendered,path,expected,token);
        }
        if(!verified)
        {
            PCasaDiagnostics.WriteMessage("Face.PreviewIdentity",$"ImageId={info.Id}; no matching file or analyzed pixel fingerprint.");
            return null;
        }
        return snapshot is null?PhotoViewerImageLoader.Load(info,32768,token)
            :PhotoViewerImageLoader.LoadSnapshot(info,snapshot.Path,32768,token);
    }

    // One source lease and one high-resolution decode for ALL missing
    // faces on an image; a v2 cache hit needs no original access.
    public bool PrepareImage(long imageId,CancellationToken token,bool includeIgnored=false)
    {
        var generation=Interlocked.Read(ref CacheGeneration);
        var clock=System.Diagnostics.Stopwatch.StartNew();
        token.ThrowIfCancellationRequested();
        if(!ReadSources(new[]{imageId},token).TryGetValue(imageId,out var source)||source.Stale||source.Pixels is not {Length:32})return false;
        var currentFaces=new FacePersonOperations(_database).ImageFaces(imageId).Where(f=>includeIgnored||f.State!=FaceAssignmentState.Ignored).ToArray();
        if(currentFaces.Length==0)return false;
        if(currentFaces.All(f=>ReadCache(CachePath(source,f.X,f.Y,f.Width,f.Height)) is not null))return true;
        using var lease=SourceFileLocks.Enter(source.Info.LocalPath,token);
        // Re-read after acquiring the lease so a completed analysis or
        // metadata write cannot leave the preview keyed to an old revision.
        if(!ReadSources(new[]{imageId},token).TryGetValue(imageId,out source)||source.Stale||source.Pixels is not {Length:32})return false;
        var faces=new FacePersonOperations(_database).ImageFaces(imageId).Where(f=>includeIgnored||f.State!=FaceAssignmentState.Ignored).ToArray();
        var missing=new List<(FacePersonOperations.Face Face,string Path)>();
        int migrated=0;
        foreach(var face in faces)
        {
            token.ThrowIfCancellationRequested();
            var path=CachePath(source,face.X,face.Y,face.Width,face.Height)!;
            if(ReadCache(path) is not null)continue;
            var legacy=LegacyPath(source,face.X,face.Y,face.Width,face.Height);
            if(ReadCache(legacy) is not null)
            {
                // Copy the verified JPEG without a second lossy encode.
                lock(CachePublicationGate)
                {
                if(generation!=CacheGeneration)return false;
                Directory.CreateDirectory(CropDirectory);
                var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
                try{File.Copy(legacy!,temp);File.Move(temp,path,true);}
                finally{if(File.Exists(temp))File.Delete(temp);}
                migrated++;
                }
                continue;
            }
            missing.Add((face,path));
        }
        if(missing.Count==0)return faces.Length>0;
        long localMs=clock.ElapsedMilliseconds;
        var bitmap=ReadVerifiedOriginal(source,token);
        if(bitmap is null)return false;
        long originalMs=clock.ElapsedMilliseconds-localMs;
        foreach(var (f,path) in missing)
        {
            token.ThrowIfCancellationRequested();
            SaveCache(path,MakeCrop(bitmap,f.X,f.Y,f.Width,f.Height),token,generation);
        }
        PCasaDiagnostics.WriteMessage("Face.PreviewTiming",$"ImageId={imageId}; migrated={migrated}; generated={missing.Count}; catalogCacheMs={localMs}; originalDecodeMs={originalMs}; cropEncodeMs={clock.ElapsedMilliseconds-localMs-originalMs}.");
        return true;
    }

    public Dictionary<long,BitmapSource> ReadLocalPhotoPreviews(IReadOnlyCollection<long> ids,CancellationToken token)
    {
        var result=new Dictionary<long,BitmapSource>();
        if(ids.Count==0)return result;
        var repo=new BrowseCacheRepository(_database);
        var profile=new BrowseThumbnailProfileRepository(_database).Get();
        var pending=ids.ToHashSet();
        using var packed=new PackedThumbnailReader(repo);
        foreach(var tier in new[]{profile.ChooseForDisplayWidth(192)}.Concat(profile.Tiers.OrderByDescending(x=>x)).Distinct())
        {
            foreach(var entry in repo.GetPresentationEntries(tier,pending.ToArray(),token))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if(packed.Load(entry,token) is BitmapSource bitmap)
                    {result[entry.ImageId]=bitmap;pending.Remove(entry.ImageId);}
                }
                catch(OperationCanceledException){throw;}
                catch(Exception ex){PCasaDiagnostics.Write("Person.PhotoPreview",ex);}
            }
            if(pending.Count==0)break;
        }
        return result;
    }

    public BitmapSource? LoadLocalPortrait(PersonRegister.Portrait portrait,CancellationToken token)
        =>portrait.FaceId.HasValue?LoadCached(portrait.ImageId,portrait.X,portrait.Y,portrait.Width,portrait.Height,token)
            :ReadLocalPhotoPreviews(new[]{portrait.ImageId},token).GetValueOrDefault(portrait.ImageId);

    public BitmapSource? LoadPortrait(PersonRegister.Portrait portrait,CancellationToken token)
    {
        if(portrait.FaceId.HasValue)return Load(portrait.ImageId,portrait.X,portrait.Y,portrait.Width,portrait.Height,token);
        var local=LoadLocalPortrait(portrait,token);
        if(local is not null)return local;
        try
        {
            var info=new PhotoViewerImageRepository(_database).Get(portrait.ImageId);
            return info is null?null:PhotoViewerImageLoader.Load(info,384,token);
        }
        catch(OperationCanceledException){throw;}
        catch(Exception ex){PCasaDiagnostics.Write("Person.PhotoPreviewOriginal",ex);return null;}
    }

    internal static async Task<BitmapSource?> LoadMissingAsync(Func<BitmapSource?> read,CancellationToken token)
    {
        await MissingPreviewGate.WaitAsync(token);
        try{return await Task.Run(read,token);}
        finally{MissingPreviewGate.Release();}
    }

    // Explicit modal tools may request ignored or stale observations.
    public BitmapSource? Load(long imageId,double x,double y,double width,double height,CancellationToken token)
    {
        var generation=Interlocked.Read(ref CacheGeneration);
        try
        {
            if(!ReadSources(new[]{imageId},token).TryGetValue(imageId,out var source)||source.Pixels is null)return null;
            var cached=LoadCached(source,x,y,width,height,token);
            if(cached is not null)return cached;
            var matching=!source.Stale&&source.Pixels is {Length:32}
                ?new FacePersonOperations(_database).ImageFaces(imageId).FirstOrDefault(f=>f.X==x&&f.Y==y&&f.Width==width&&f.Height==height):null;
            if(matching is not null)
            {
                if(!PrepareImage(imageId,token,includeIgnored:matching.State==FaceAssignmentState.Ignored))return null;
                return LoadCached(imageId,x,y,width,height,token);
            }
            using var lease=SourceFileLocks.Enter(source.Info.LocalPath,token);
            var bitmap=ReadVerifiedOriginal(source,token);
            if(bitmap is null)return null;
            var preview=MakeCrop(bitmap,x,y,width,height);
            var path=source.Stale?null:CachePath(source,x,y,width,height)??LegacyPath(source,x,y,width,height);
            if(path is not null)SaveCache(path,preview,token,generation);
            return preview;
        }
        catch(OperationCanceledException){throw;}
        catch(Exception ex){PCasaDiagnostics.Write("Face.OriginalPreview",ex);return null;}
    }

    private static CroppedBitmap CropBitmap(BitmapSource bitmap,double x,double y,double width,double height)
    {
        int left=Math.Clamp((int)(x*bitmap.PixelWidth),0,bitmap.PixelWidth-1);
        int top=Math.Clamp((int)(y*bitmap.PixelHeight),0,bitmap.PixelHeight-1);
        int w=Math.Clamp((int)Math.Ceiling(width*bitmap.PixelWidth),1,bitmap.PixelWidth-left);
        int h=Math.Clamp((int)Math.Ceiling(height*bitmap.PixelHeight),1,bitmap.PixelHeight-top);
        var cropped=new CroppedBitmap(bitmap,new Int32Rect(left,top,w,h));
        cropped.Freeze();return cropped;
    }
    public void Dispose(){}
}
