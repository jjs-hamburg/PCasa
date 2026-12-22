using NetVips;

namespace PCasa.App.Services;

// A production composition for non-WPF hosts. A host may provide a video
// frame resolver; lack of one never causes an original video to be modified.
public sealed class PortableImportMedia : VipsThumbnailCache, IFolderImportMedia
{
    private readonly string? _packRoot;
    private readonly string? _psdRoot;
    private readonly Func<string, CancellationToken, string>? _videoSource;

    public PortableImportMedia(string? thumbnailRoot = null, string? packRoot = null,
        string? psdRoot = null, Func<string, CancellationToken, string>? videoSource = null)
        : base(thumbnailRoot)
    {
        _packRoot = packRoot;
        _psdRoot = psdRoot;
        _videoSource = videoSource;
    }

    public bool IsRawPath(string path) => CatalogMediaFormats.IsRawPath(path);

    public ResolvedMediaSource ResolveSource(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (VideoFormats.IsVideo(path))
            return new ResolvedMediaSource(_videoSource?.Invoke(path, token) ??
                throw new NotSupportedException("Video frame decoder is not configured."));
        return VipsImageSource.IsPsdPath(path)
            ? new ResolvedMediaSource(PsdCompositeCache.Resolve(path, token, _psdRoot))
            : VipsImageSource.Resolve(path, token);
    }

    public IImportThumbnailStore CreatePackStore() => new PackedThumbnailStore(_packRoot);

    public string? ReadKeywords(string path,ExifToolKeywordWriter.Session reader,CancellationToken token)
        => PCasa.App.Data.TagCatalogOperations.ReadNativeKeywords(path,reader,token);

    public bool IsDecodeFailure(Exception exception) => exception is VipsException or NotSupportedException;
}
