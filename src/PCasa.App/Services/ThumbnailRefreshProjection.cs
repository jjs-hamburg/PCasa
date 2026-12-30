using PCasa.App.Models;

namespace PCasa.App.Services;

/// <summary>
/// A thumbnail's packed bytes can change without changing its catalog
/// identity, sorted position, caption, GPS/Undo badges or gallery selection.
/// One replacement operation is shared by the main index, filtered view,
/// cached pages and gallery surface. No catalog re-query or reflow is needed
/// unless the replacement's actual aspect ratio changed.
/// </summary>
public static class ThumbnailRefreshProjection
{
    public static BrowseThumbnailIndexEntry ReplaceLocation(
        BrowseThumbnailIndexEntry existing, BrowseThumbnailIndexEntry rebuilt)
    {
        if (existing.ImageId != rebuilt.ImageId || existing.Tier != rebuilt.Tier)
            throw new ArgumentException("Thumbnail replacement must keep image ID and tier.");
        // A successful retry replaces a former error placeholder with
        // the actual catalog metadata, not just its packed pixel location.
        // Keep its ID and current list position; normal sort publication
        // may later place it at a different ordinal.
        if(existing.HasImportError&&!rebuilt.HasImportError&&existing.PhotoFolderId==rebuilt.PhotoFolderId)
            return rebuilt with {VirtualSectionId=existing.VirtualSectionId,VirtualSectionTitle=existing.VirtualSectionTitle,VirtualFavorite=existing.VirtualFavorite};
        return existing with
        {
            PackFile = rebuilt.PackFile,
            ByteOffset = rebuilt.ByteOffset,
            ByteLength = rebuilt.ByteLength,
            PixelWidth = rebuilt.PixelWidth,
            PixelHeight = rebuilt.PixelHeight,
            LegacyThumbnailPath = rebuilt.LegacyThumbnailPath,
            DeferredLocationSnapshot = rebuilt.DeferredLocationSnapshot
        };
    }

    // Metadata-only publication: retain the complete existing row, even
    // when the committed status came from a placeholder or a different tier.
    public static BrowseThumbnailIndexEntry ReplaceDerivationStatus(
        BrowseThumbnailIndexEntry existing,BrowseThumbnailIndexEntry committed)
    {
        if(existing.ImageId!=committed.ImageId)
            throw new ArgumentException("Derivation replacement must keep image ID.");
        if(existing.IsRawDeveloped==committed.IsRawDeveloped&&
           existing.IsPanoramaSource==committed.IsPanoramaSource&&
           existing.IsPanoramaResult==committed.IsPanoramaResult)return existing;
        return existing with {IsRawDeveloped=committed.IsRawDeveloped,
            IsPanoramaSource=committed.IsPanoramaSource,IsPanoramaResult=committed.IsPanoramaResult};
    }

    public static IReadOnlyList<BrowseThumbnailIndexEntry> Replace(
        IReadOnlyList<BrowseThumbnailIndexEntry> index,
        IReadOnlyDictionary<long, BrowseThumbnailIndexEntry> replacements)
        => ReplaceCore(index,replacements,false);

    public static IReadOnlyList<BrowseThumbnailIndexEntry> ReplaceDerivations(
        IReadOnlyList<BrowseThumbnailIndexEntry> index,
        IReadOnlyDictionary<long,BrowseThumbnailIndexEntry> replacements)
        => ReplaceCore(index,replacements,true);

    // All consumers normally share the displayed index. If a distinct
    // viewport projection is present, preserve its own ordering and rows.
    public static IReadOnlyList<BrowseThumbnailIndexEntry> RebaseDerivations(
        IReadOnlyList<BrowseThumbnailIndexEntry> current,
        IReadOnlyList<BrowseThumbnailIndexEntry> before,
        IReadOnlyList<BrowseThumbnailIndexEntry> after,
        IReadOnlyDictionary<long,BrowseThumbnailIndexEntry> replacements)
        => ReferenceEquals(current,before)?after:ReplaceDerivations(current,replacements);

    private static IReadOnlyList<BrowseThumbnailIndexEntry> ReplaceCore(
        IReadOnlyList<BrowseThumbnailIndexEntry> index,
        IReadOnlyDictionary<long,BrowseThumbnailIndexEntry> replacements,bool derivationOnly)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(replacements);
        BrowseThumbnailIndexEntry[]? changed = null;
        for (var i = 0; i < index.Count; i++)
        {
            var previous = index[i];
            if (!replacements.TryGetValue(previous.ImageId, out var rebuilt)) continue;
            var next=derivationOnly?ReplaceDerivationStatus(previous,rebuilt):ReplaceLocation(previous,rebuilt);
            if(ReferenceEquals(previous,next))continue;
            changed ??= index.ToArray();
            changed[i]=next;
        }
        return changed ?? index;
    }

    public static bool ChangesLayout(
        IReadOnlyList<BrowseThumbnailIndexEntry> index,
        IReadOnlyDictionary<long, BrowseThumbnailIndexEntry> replacements)
    {
        foreach (var entry in index)
        {
            if (!replacements.TryGetValue(entry.ImageId, out var next)) continue;
            if (entry.PixelWidth <= 0 || entry.PixelHeight <= 0 ||
                next.PixelWidth <= 0 || next.PixelHeight <= 0)
            {
                if (entry.PixelWidth != next.PixelWidth ||
                    entry.PixelHeight != next.PixelHeight) return true;
            }
            else if ((long)entry.PixelWidth * next.PixelHeight !=
                     (long)next.PixelWidth * entry.PixelHeight)
                return true;
        }
        return false;
    }
}
