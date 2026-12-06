namespace PCasa.App.Services;

// Platform-neutral export. Only temporary files owned by this service are
// removed. Originals are never modified. The host chooses how to share.
public sealed record PhotoShareOptions(int MaxEdge,bool AsJpeg,bool StripMetadata)
{
    public int JpegQuality{get;init;}=90;
    public bool RemoveGps{get;init;}
    public bool RemoveTags{get;init;}
}
public interface IPhotoShareTarget
{
    void Share(string directory,IReadOnlyList<string> files);
}
public static class PhotoSharePreparation
{
    public static (string Directory,string[] Files) Prepare(IReadOnlyList<string> sources,
        PhotoShareOptions options,CancellationToken token=default)
    {
        if(sources.Count==0)throw new ArgumentException("No photos selected.");
        if(options.MaxEdge<0||options.JpegQuality is <1 or >100)throw new ArgumentOutOfRangeException(nameof(options));
        if(!options.AsJpeg&&(options.MaxEdge>0||options.StripMetadata))
            throw new ArgumentException("Resizing or stripping all metadata requires JPEG export.");
        var root=Path.Combine(Path.GetTempPath(),"PCasa-Share");
        Directory.CreateDirectory(root);
        // Share recipients can open attachments asynchronously. Keep exports
        // for two days; do not delete them when the dialog closes.
        foreach(var old in Directory.EnumerateDirectories(root))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if(Guid.TryParseExact(Path.GetFileName(old),"N",out _)&&
                    Directory.GetLastWriteTimeUtc(old)<DateTime.UtcNow.AddDays(-2))
                    Directory.Delete(old,true);
            }
            catch(IOException){}catch(UnauthorizedAccessException){}
        }
        var dir=Path.Combine(root,Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var results=new List<string>();
            var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var source in sources)
            {
                token.ThrowIfCancellationRequested();
                var stem=Path.GetFileNameWithoutExtension(source);
                var extension=options.AsJpeg?".jpg":Path.GetExtension(source);
                string name=stem+extension;
                for(int n=2;!names.Add(name);n++)name=stem+" ("+n+")"+extension;
                var dest=Path.Combine(dir,name);
                if(options.AsJpeg)
                    File.WriteAllBytes(dest,PhotoExport.ReadJpeg(source,options.MaxEdge,options.StripMetadata,token,options.JpegQuality));
                else
                {
                    using var lease=SourceFileLocks.Enter(source,token);
                    using var input=File.OpenRead(source);
                    using var output=File.Open(dest,FileMode.CreateNew);
                    var buffer=new byte[128*1024];
                    int read;
                    while((read=input.Read(buffer,0,buffer.Length))>0)
                    {token.ThrowIfCancellationRequested();output.Write(buffer,0,read);}
                }
                if(!options.StripMetadata&&(options.RemoveGps||options.RemoveTags))
                    PhotoShareMetadata.Remove(dest,options.RemoveGps,options.RemoveTags,token);
                results.Add(dest);
            }
            token.ThrowIfCancellationRequested();
            return (dir,results.ToArray());
        }
        catch
        {
            try{Directory.Delete(dir,true);}catch(IOException){}catch(UnauthorizedAccessException){}
            throw;
        }
    }
}
