using PCasa.App.Models;

namespace PCasa.App.Services;

// Platform boundary for image ingestion. The scanner owns enumeration,
// checkpointing, source locks and catalog transactions; the host owns
// decoding and encoding. No UI or native decoder types cross this boundary.
public sealed record ThumbnailResult(string Path, int Width, int Height);

public sealed record ImportThumbnailTier(int Tier, byte[] Bytes, int Width, int Height);

// The resolver may own a temporary RAW JPEG. Consumers hold this lease
// through the final pixel evaluation; ordinary originals are never deleted.
public sealed class ResolvedMediaSource(string path,Action? release=null) : IDisposable
{
    private Action? _release=release;
    public string Path { get; }=path;
    public void Dispose()=>Interlocked.Exchange(ref _release,null)?.Invoke();
}

public interface IFolderImportMedia
{
    bool IsRawPath(string path);
    ResolvedMediaSource ResolveSource(string path, CancellationToken token);
    ThumbnailResult CreateOrUpdate(string sourcePath, string canonicalPath,
        long fileSize, long modifiedUtcTicks, string? originalSourcePath = null,
        CancellationToken cancellationToken = default);
    ThumbnailResult CreateImportErrorPlaceholder(string canonicalPath,
        long fileSize, long modifiedUtcTicks, CancellationToken token);
    IImportThumbnailStore CreatePackStore();
    string? ReadKeywords(string path,ExifToolKeywordWriter.Session reader,CancellationToken token);
    bool IsDecodeFailure(Exception exception);
}

// Optional shared-pixel path. Existing hosts/test doubles need not change.
// The callback runs synchronously during thumbnail creation and retains no
// native image object. RGB24 is upright and has a bounded longest edge.
public interface IFaceImportMedia
{
    ThumbnailResult CreateOrUpdateWithFacePixels(string sourcePath,string canonicalPath,
        long fileSize,long modifiedUtcTicks,string originalSourcePath,
        Action<byte[],int,int> consume,CancellationToken token);
    byte[]? ReadFacePixelFingerprint(string renderedPath,string originalPath,CancellationToken token)
        =>null;
}

public interface IImportThumbnailStore : IDisposable
{
    IReadOnlyList<ImportThumbnailTier> PrepareTiers(string sourcePath,
        BrowseThumbnailProfile profile, CancellationToken cancellationToken = default,
        string? originalSourcePath = null);
    IReadOnlyList<PackedThumbnailLocation> AppendPrepared(
        IReadOnlyList<ImportThumbnailTier> prepared,
        CancellationToken cancellationToken = default);
}

public interface IImportExifReader : IDisposable
{
    ImageExifData Read(string path, CancellationToken cancellationToken = default);
}
