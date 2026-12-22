using System.IO;

namespace PCasa.App.Services;

// Same-directory lease protects the candidate from inventory cleanup even
// when another PCasa process on the NAS is editing it. The original is
// never a cleanup target.
internal sealed class JpegStagingLease : IDisposable
{
    private readonly string _leasePath;
    private readonly FileStream _stream;
    private JpegStagingLease(string path)
    {
        _leasePath=Path.ChangeExtension(path,".lease");
        _stream=new FileStream(_leasePath,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
    }
    internal static JpegStagingLease Create(string path)=>new(path);
    public void Dispose()
    {
        _stream.Dispose();
        try{File.Delete(_leasePath);}catch(IOException){}catch(UnauthorizedAccessException){}
    }
    internal static void TryCleanup(FileInfo file)
    {
        // Only these two reserved GUID JPG candidates; no ordinary images,
        // unrelated metadata stages or linked paths. A grace period avoids
        // competing with older clients that did not publish a lease.
        bool marker=file.Extension.Equals(".lease",StringComparison.OrdinalIgnoreCase);
        if((!marker&&!file.Extension.Equals(".jpg",StringComparison.OrdinalIgnoreCase))||
           !CatalogMediaFormats.IsInternalMetadataStagingPath(file.FullName)||
           !(file.Name.StartsWith(".pcasa-jpeg-",StringComparison.OrdinalIgnoreCase)||
             file.Name.StartsWith(".pcasa-mpf-",StringComparison.OrdinalIgnoreCase)))return;
        try
        {
            var cutoff=DateTime.UtcNow.AddDays(-1);
            if(file.CreationTimeUtc>cutoff||file.LastWriteTimeUtc>cutoff||
               (file.Attributes&FileAttributes.ReparsePoint)!=0)return;
            if(marker)
            {
                if(File.Exists(Path.ChangeExtension(file.FullName,".jpg")))return;
                using var retiredMarker=new FileStream(file.FullName,FileMode.Open,FileAccess.ReadWrite,
                    FileShare.None,1,FileOptions.DeleteOnClose);
                return;
            }
            var leasePath=Path.ChangeExtension(file.FullName,".lease");
            // FileShare.None rejects a live writer, including on SMB. An
            // exclusive delete-on-close handle makes the deletion indivisible.
            using(var guard=new FileStream(leasePath,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None))
            {
                file.Refresh();
                if(!file.Exists||file.LastWriteTimeUtc>cutoff||file.CreationTimeUtc>cutoff||
                   (file.Attributes&FileAttributes.ReparsePoint)!=0)return;
                using var deletion=new FileStream(file.FullName,FileMode.Open,FileAccess.ReadWrite,
                    FileShare.None,1,FileOptions.DeleteOnClose);
            }
            try{File.Delete(leasePath);}catch(IOException){}catch(UnauthorizedAccessException){}
        }
        catch(IOException){}catch(UnauthorizedAccessException){}
    }
}
