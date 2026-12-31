using System.Diagnostics;
using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.AvaloniaPrototype;

// A read-only adapter to the same portable production repositories. No
// initialization, schema upgrades, scheduler, file watchers, or native writes.
internal sealed class LiveCatalog
{
    public string DatabasePath { get; }
    public string DataRoot { get; }
    internal LocalDatabase Database { get; }
    private readonly BrowseCacheRepository _cache;
    public IReadOnlyList<MonitoredFolder> Roots { get; }
    public IReadOnlyList<PhotoFolderSummary> Folders { get; }
    public IReadOnlyList<BrowseThumbnailIndexEntry> Images { get; }
    public HashSet<long> Favorites { get; }
    public HashSet<long> AnalyzedImages { get; }
    public IReadOnlyDictionary<long,BrowseThumbnailIndexEntry> FolderRepresentatives { get; }
    internal readonly SemaphoreSlim FolderPreviewGate = new(4,4);
    public int Tier { get; }
    internal const int LoadPhaseCount=6;
    public LiveCatalog(string databasePath,CancellationToken token,bool? offlineReadOnly=null,
        Action<int,string,TimeSpan>? progress=null)
    {
        var clock=Stopwatch.StartNew();
        void Phase(int number,string label)
        {token.ThrowIfCancellationRequested();progress?.Invoke(number,label,clock.Elapsed);}
        Phase(1,"Datenbank und Cacheprofil öffnen");
        DatabasePath=Path.GetFullPath(databasePath);
        if(!File.Exists(DatabasePath))throw new FileNotFoundException("PCasa-Datenbank nicht gefunden.",DatabasePath);
        DataRoot=Path.GetDirectoryName(DatabasePath)!;
        Database=new LocalDatabase(DatabasePath,readOnly:true,offlineReadOnly:offlineReadOnly??OperatingSystem.IsMacOS());
        _cache=new BrowseCacheRepository(Database);
        Tier=new BrowseThumbnailProfileRepository(Database).Get().LargestTier;
        Phase(2,"Ordnerstruktur laden");
        Roots=new FolderRepository(Database).GetAll();
        token.ThrowIfCancellationRequested();
        Folders=new ImageCatalogRepository(Database).GetPhotoFolders();
        Phase(3,"Favoriten laden");
        Favorites=new FavoriteRepository(Database).ReadIds();
        Phase(4,"Gesichtsinformationen laden");
        AnalyzedImages=new FacePersonFilter(Database).AnalyzedImages(token);
        Phase(5,"Galerieindex lesen");
        var projection=_cache.GetGalleryProjection(Tier,token);
        Phase(6,"Galerie sortieren und Ordnervorschauen zuordnen");
        var positions=Folders.Select((f,i)=>(f.Id,i)).ToDictionary(x=>x.Id,x=>x.i);
        Images=GalleryFolderOrdering.Order(projection,positions);
        // Same first-filename rule as the Windows folder-thumbnail service,
        // using the already-loaded projection and the existing packed reader.
        var representatives=new Dictionary<long,BrowseThumbnailIndexEntry>();
        foreach(var entry in Images)
        {
            token.ThrowIfCancellationRequested();
            if(!representatives.TryGetValue(entry.PhotoFolderId,out var previous)||StringComparer.OrdinalIgnoreCase.Compare(entry.FileName,previous.FileName)<0)
                representatives[entry.PhotoFolderId]=entry;
        }
        FolderRepresentatives=representatives;
        token.ThrowIfCancellationRequested();
    }
    public static string[] DefaultDatabases() => new[]{Environment.SpecialFolder.LocalApplicationData,Environment.SpecialFolder.CommonApplicationData}
        .Select(p=>Environment.GetFolderPath(p)).Where(p=>!string.IsNullOrEmpty(p))
        .Select(p=>Path.Combine(p,"PCasa","pcasa.db")).Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists).ToArray();

    public Dictionary<long,byte[]?> ReadPreviews(IReadOnlyList<BrowseThumbnailIndexEntry> entries,CancellationToken token)
    {
        var locations=_cache.ResolveThumbnailLocations(entries,token);
        using var pack=new PackedThumbnailBytes(Path.Combine(DataRoot,"browse-cache"));
        var result=new Dictionary<long,byte[]?>();
        byte[]? Packed(BrowseThumbnailIndexEntry row)
        {
            if(!ValidPack(row))return null;
            try{return pack.Load(row,token);}
            catch(IOException){return null;}catch(UnauthorizedAccessException){return null;}
        }
        foreach(var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            byte[]? bytes=null;
            if(locations.TryGetValue(entry.ImageId,out var row))
            {
                bytes=Packed(row)??ReadLegacy(row.LegacyThumbnailPath,token);
                if(bytes is null)
                    foreach(var fallback in _cache.GetInactiveFallbacks(row,token))
                        if((bytes=Packed(fallback)) is not null)break;
            }
            result[entry.ImageId]=bytes;
        }
        return result;
    }
    internal static bool ValidPack(BrowseThumbnailIndexEntry row)=>row.ByteLength is >0 and <=32*1024*1024&&row.ByteOffset>=0&&
        !string.IsNullOrWhiteSpace(row.PackFile)&&row.PackFile.IndexOfAny(['/', '\\', ':'])<0&&row.PackFile is not ("." or "..");
    private byte[]? ReadLegacy(string? archivedPath,CancellationToken token)
    {
        if(string.IsNullOrWhiteSpace(archivedPath))return null;
        var normalized=archivedPath.Replace('\\','/');
        int prefix=normalized.LastIndexOf("/thumbnails/",StringComparison.OrdinalIgnoreCase);
        var name=prefix>=0?normalized[(prefix+1)..]:normalized;
        if(!name.StartsWith("thumbnails/",StringComparison.OrdinalIgnoreCase)||name.Split('/').Any(s=>s is "." or ".." or ""||s.Contains(':')))return null;
        var target=Path.Combine(DataRoot,name.Replace('/',Path.DirectorySeparatorChar));
        try
        {
            using var input=new FileStream(target,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            if(input.Length is <=0 or >32*1024*1024)return null;
            token.ThrowIfCancellationRequested();var bytes=new byte[(int)input.Length];input.ReadExactly(bytes);return bytes;
        }
        catch(IOException){return null;}catch(UnauthorizedAccessException){return null;}
    }
}
