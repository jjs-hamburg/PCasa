namespace PCasa.App.Models;

public sealed record BrowseThumbnailProfile(IReadOnlyList<int> Tiers)
{
    public static BrowseThumbnailProfile Default { get; } =
        new(new[] { 384 });

    public int LargestTier => Tiers.Count != 0 ? Tiers[^1]
        : throw new InvalidOperationException("Der Browse-Thumbnail-Cache enthält keine Größenstufen.");

    // Keep normalization for legacy profiles and explicit low-level test
    // fixtures, but the catalog always uses one active presentation tier.
    public static BrowseThumbnailProfile LargestOnly(IEnumerable<int> tiers)
        => new(new[] { Normalize(tiers).LargestTier });

    public static BrowseThumbnailProfile Normalize(IEnumerable<int> tiers)
    {
        var normalized = tiers
            .Where(tier => tier >= 48 && tier <= 2048)
            .Distinct()
            .OrderBy(tier => tier)
            .ToArray();

        if (normalized.Length == 0)
        {
            return Default;
        }

        return new BrowseThumbnailProfile(normalized);
    }
}

public sealed record PackedThumbnailLocation(
    int Tier,
    string PackFile,
    long ByteOffset,
    int ByteLength,
    int PixelWidth,
    int PixelHeight);

public sealed record BrowseThumbnailIndexEntry(
    long ImageId,
    long PhotoFolderId,
    int Tier,
    string PackFile,
    long ByteOffset,
    int ByteLength,
    int PixelWidth,
    int PixelHeight,
    string FileName = "",
    bool HasGps = false,
    bool HasTags = false,
    bool IsRaw = false,
    long FileSize = 0,
    long ModifiedUtcTicks = 0,
    long? CreatedUtcTicks = null,
    long? TakenUtcTicks = null,
    int OriginalWidth = 0,
    int OriginalHeight = 0,
    string? LegacyThumbnailPath = null,
    bool HasRestore = false,
    bool HasImportError = false,
    bool HasInvalidCaptureDate = false,
    long DeferredLocationSnapshot = 0,
    bool IsRawDeveloped = false,
    bool IsPanoramaSource = false,
    bool IsPanoramaResult = false,
    long DuplicateGroupId = 0,
    string? DuplicateDetail = null,
    int CaptureDatePrecision = 0, bool IsOriginalFolder = false, bool DuplicateShowVersions = false)
{
    public bool ShowOriginalJpegBadge => IsOriginalFolder &&
        (FileName.EndsWith(".jpg",StringComparison.OrdinalIgnoreCase) ||
         FileName.EndsWith(".jpeg",StringComparison.OrdinalIgnoreCase));
}

public sealed record BrowseCacheCandidate(
    long ImageId,
    long PhotoFolderId,
    string LocalPath,
    string ThumbnailPath,
    long ModifiedUtcTicks,
    int Width,
    int Height,
    IReadOnlySet<int> ExistingTiers);



