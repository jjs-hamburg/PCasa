using System.IO;

namespace PCasa.App.Services;

// Shared by inventory, watcher and actual image ingestion.
public static class CatalogMediaFormats
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".tif", ".tiff", ".bmp", ".gif",
        ".webp", ".heic", ".heif", ".avif", ".jxl", ".psd",
        ".arw", ".nef", ".nrw", ".cr2", ".cr3", ".dng",
        ".raf", ".rw2", ".orf", ".pef", ".srw", ".crw"
    };

    private static readonly HashSet<string> RawExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".arw", ".nef", ".nrw", ".cr2", ".cr3", ".dng",
        ".raf", ".rw2", ".orf", ".pef", ".srw", ".crw"
    };

    public static bool IsRawPath(string path) => RawExtensions.Contains(Path.GetExtension(path));

    static CatalogMediaFormats() => SupportedExtensions.UnionWith(VideoFormats.SupportedExtensions);

    public static IReadOnlyCollection<string> KnownExtensions => SupportedExtensions.OrderBy(ext => ext, StringComparer.OrdinalIgnoreCase).ToArray();

    // Exact reserved GUID-bearing metadata and image-edit stages.
    // Shared exclusion for watcher, inventory and ingestion.
    public static bool IsInternalMetadataStagingPath(string path)
    {
        var stem=Path.GetFileNameWithoutExtension(path);
        return Matches(".pcasa-metadata-")||Matches(".pcasa-edit-")||Matches(".pcasa-jpeg-")||Matches(".pcasa-mpf-");
        bool Matches(string prefix)=>stem.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)&&
            Guid.TryParseExact(stem[prefix.Length..],"N",out _);
    }

    public static bool IsSupported(string path)
        => !IsInternalMetadataStagingPath(path)&&SupportedExtensions.Contains(Path.GetExtension(path));
}
