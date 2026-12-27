namespace PCasa.App.Models;

public sealed record CatalogImageState(
    long FileSize,
    long ModifiedUtcTicks,
    string ThumbnailPath,
    long? PhotoFolderId,
    string LocalPath,
    bool HasCurrentExif = false,
    long? CreatedUtcTicks = null,
    string? ImportError = null)
{
    public bool NeedsHashVerification {get;init;}
    // Only populated for a pending verification. A legacy null is not
    // evidence of equality and must never become a guessed baseline.
    public byte[]? VerificationReferenceHash {get;init;}
    public byte[]? ContentSha256 {get;init;}
}

public sealed record CatalogImageData(
    long FolderId,
    long PhotoFolderId,
    string LocalPath,
    string CanonicalPath,
    string FileName,
    string Extension,
    long FileSize,
    long ModifiedUtcTicks,
    int Width,
    int Height,
    string ThumbnailPath,
    long? CreatedUtcTicks = null,
    string? ImportError = null);

public sealed record PhotoFolderSummary(
    long Id,
    long MonitoredFolderId,
    string LocalPath,
    string CanonicalPath,
    string DisplayName,
    int ImageCount, bool IsRawFolder = false);

public sealed record GalleryImage(
    long Id,
    long PhotoFolderId,
    string LocalPath,
    string CanonicalPath,
    string FileName,
    int Width,
    int Height,
    string ThumbnailPath);
