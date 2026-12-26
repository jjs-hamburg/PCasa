using PCasa.App.Models;

namespace PCasa.App.Services;

// One global setting, applied INSIDE each photo folder. The tree alone
// decides folder order. Sorting never moves images across folder sections,
// probes source files or changes SQLite ownership/thumbnail identities.
public enum GallerySortField
{
    Name,
    Captured,
    Created,
    Modified,
    Size,
    Dimensions
}

public readonly record struct GallerySortOptions(
    GallerySortField Field, bool Descending)
{
    public static GallerySortOptions Default => new(GallerySortField.Name, false);
}

// A missing month/day denotes the entire containing calendar period.
// Bounds are expanded only when applying the filter, never in the editor.
public readonly record struct GalleryDateParts(int Year, int? Month = null, int? Day = null)
{
    public GalleryDateParts WithYear(int year) => new GalleryDateParts(year, Month,
        Day is int day && Month is int month ? Math.Min(day, DateTime.DaysInMonth(year, month)) : null);
    public GalleryDateParts WithMonth(int? month) => new GalleryDateParts(Year, month,
        month is int value && Day is int day ? Math.Min(day, DateTime.DaysInMonth(Year, value)) : null);
    public GalleryDateParts WithDay(int? day) => new GalleryDateParts(Year, Month, Month.HasValue ? day : null);
    public DateTime FirstDay => new(Year, Month ?? 1, Day ?? 1);
    public DateTime LastDay => new(Year, Month ?? 12,
        Day ?? DateTime.DaysInMonth(Year, Month ?? 12));
    public (DateTime From, DateTime Until) Bounds(GalleryDateParts? end = null)
        => (FirstDay, (end ?? this).LastDay);
}

public static class GalleryFolderOrdering
{
    public static IReadOnlyList<BrowseThumbnailIndexEntry> Order(
        IReadOnlyList<BrowseThumbnailIndexEntry> index,
        IReadOnlyDictionary<long, int> treePositions)
        => Order(index, treePositions, GallerySortOptions.Default);

    public static IReadOnlyList<BrowseThumbnailIndexEntry> Order(
        IReadOnlyList<BrowseThumbnailIndexEntry> index,
        IReadOnlyDictionary<long, int> treePositions,
        GallerySortOptions options)
    {
        if (index.Count < 2) return index;

        var comparer = CreateComparer(treePositions, options);
        var alreadyOrdered = true;
        for (var i = 1; i < index.Count; i++)
            if (comparer.Compare(index[i - 1], index[i]) > 0)
            {
                alreadyOrdered = false;
                break;
            }
        if (alreadyOrdered) return index; // No invalidation of decoded pages.

        // One complete ordering at an index change, never per rendered row.
        // Stable image ID breaks ties so every refresh and incremental
        // relocation agrees on the same order.
        var copy = index.ToArray();
        Array.Sort(copy, comparer);
        return copy;
    }

    public static IReadOnlyList<BrowseThumbnailIndexEntry> MergeCommitted(
        IReadOnlyList<BrowseThumbnailIndexEntry> baseline,IReadOnlySet<long> changed,
        IReadOnlyList<BrowseThumbnailIndexEntry> incoming,IReadOnlyDictionary<long,int> treePositions,GallerySortOptions options)
    {
        var retained=Order(baseline.Where(row=>!changed.Contains(row.ImageId)).ToArray(),treePositions,options);
        var added=Order(incoming,treePositions,options);
        var comparer=CreateComparer(treePositions,options);
        var result=new BrowseThumbnailIndexEntry[retained.Count+added.Count];
        int i=0,j=0,k=0;
        while(i<retained.Count&&j<added.Count)
            result[k++]=comparer.Compare(retained[i],added[j])<=0?retained[i++]:added[j++];
        while(i<retained.Count)result[k++]=retained[i++];
        while(j<added.Count)result[k++]=added[j++];
        return result;
    }

    // Only the presentation can temporarily group newly saved copies.
    // The catalog's canonical sort remains valid for subsequent mutations.
    // Never reveal a filtered-out photo or cross a folder boundary.
    public static IReadOnlyList<BrowseThumbnailIndexEntry> PlaceCopiesBesideSources(
        IReadOnlyList<BrowseThumbnailIndexEntry> rows,IReadOnlyDictionary<long,long> copySources)
    {
        if(copySources.Count==0||rows.Count<2)return rows;
        var relevant=copySources.Keys.Concat(copySources.Values).ToHashSet();
        var found=rows.Where(row=>relevant.Contains(row.ImageId)).ToDictionary(row=>row.ImageId);
        var children=new Dictionary<long,List<BrowseThumbnailIndexEntry>>();
        var placed=new HashSet<long>();
        foreach(var (copy,source) in copySources)
        {
            if(copy==source||!found.TryGetValue(copy,out var child)||!found.TryGetValue(source,out var parent)||
                child.PhotoFolderId!=parent.PhotoFolderId)continue;
            if(!children.TryGetValue(source,out var list))children[source]=list=new();
            list.Add(child);placed.Add(copy);
        }
        if(placed.Count==0)return rows;
        var result=new List<BrowseThumbnailIndexEntry>(rows.Count);
        var emitted=new HashSet<long>();
        void Append(BrowseThumbnailIndexEntry entry)
        {
            if(relevant.Contains(entry.ImageId)&&!emitted.Add(entry.ImageId))return;
            result.Add(entry);
            if(children.TryGetValue(entry.ImageId,out var copies))
                foreach(var child in copies)Append(child);
        }
        foreach(var row in rows)if(!placed.Contains(row.ImageId))Append(row);
        // Defensive handling for a corrupt/cyclic presentation relationship.
        foreach(var row in rows)if(relevant.Contains(row.ImageId)&&!emitted.Contains(row.ImageId))Append(row);
        return result;
    }

    public static IComparer<BrowseThumbnailIndexEntry> CreateComparer(
        IReadOnlyDictionary<long, int> treePositions,
        GallerySortOptions options)
        => Comparer<BrowseThumbnailIndexEntry>.Create((left, right) =>
            Compare(left, right, treePositions, options));

    public static int Compare(
        BrowseThumbnailIndexEntry left,
        BrowseThumbnailIndexEntry right,
        IReadOnlyDictionary<long, int> treePositions,
        GallerySortOptions options)
    {
        // Direction reverses images within folders, NEVER folder order.
        var folder = Position(left.PhotoFolderId, treePositions)
            .CompareTo(Position(right.PhotoFolderId, treePositions));
        if (folder != 0) return folder;
        // A newly discovered folder may not have received a tree position
        // yet. Never merge two such folders into one mixed image section.
        if (left.PhotoFolderId != right.PhotoFolderId)
            return left.PhotoFolderId.CompareTo(right.PhotoFolderId);

        var leftMissing = MissingSortValue(left, options.Field);
        var rightMissing = MissingSortValue(right, options.Field);
        if (leftMissing != rightMissing) return leftMissing ? 1 : -1;
        int order = leftMissing ? 0 : options.Field switch
        {
            GallerySortField.Captured => CaptureTime(left).CompareTo(CaptureTime(right)),
            GallerySortField.Created => CreatedTime(left).CompareTo(CreatedTime(right)),
            GallerySortField.Modified => left.ModifiedUtcTicks.CompareTo(right.ModifiedUtcTicks),
            GallerySortField.Size => left.FileSize.CompareTo(right.FileSize),
            GallerySortField.Dimensions => PixelCount(left).CompareTo(PixelCount(right)),
            _ => 0
        };
        if (order == 0)
            order = StringComparer.OrdinalIgnoreCase.Compare(left.FileName, right.FileName);
        if (order == 0)
            order = StringComparer.Ordinal.Compare(left.FileName, right.FileName);
        if (order == 0)
            order = left.ImageId.CompareTo(right.ImageId);
        return options.Descending ? -Math.Sign(order) : Math.Sign(order);
    }

    public static bool MatchesCaptureDate(BrowseThumbnailIndexEntry item,
        DateTime? from, DateTime? until)
        => MatchesDate(item, GallerySortField.Captured, from, until);

    public static bool MatchesDate(BrowseThumbnailIndexEntry item,
        GallerySortField field, DateTime? from, DateTime? until)
    {
        if (from is null && until is null) return true;
        if (field == GallerySortField.Captured && item.HasInvalidCaptureDate)
            return false;
        // Camera dates are wall-clock values. File dates are UTC instants
        // and must match the user's local calendar day, not the UTC day.
        var nativeCapture = field == GallerySortField.Captured && item.TakenUtcTicks.HasValue;
        long? ticks = field switch
        {
            GallerySortField.Captured => item.TakenUtcTicks,
            GallerySortField.Created => item.CreatedUtcTicks,
            GallerySortField.Modified => item.ModifiedUtcTicks,
            _ => null
        };
        if (ticks is not long stamp || stamp <= 0 || stamp > DateTime.MaxValue.Ticks)
            return false;
        var day = nativeCapture ? new DateTime(stamp).Date
            : new DateTime(stamp, DateTimeKind.Utc).ToLocalTime().Date;
        // A year-only image belongs to that year, not January 1st.
        // Match only ranges covering the entire known calendar period.
        var lastDay = nativeCapture && item.CaptureDatePrecision is 1 or 2
            ? new PartialPhotoDate(day.Year, item.CaptureDatePrecision == 2 ? day.Month : null, null).LastDay
            : day;
        return (!from.HasValue || day >= from.Value.Date) &&
            (!until.HasValue || lastDay <= until.Value.Date);
    }

    public static IReadOnlyList<BrowseThumbnailIndexEntry> FilterDateRange(
        IReadOnlyList<BrowseThumbnailIndexEntry> index, GallerySortField field,
        DateTime from, DateTime? until, bool inverted)
        => index.Where(image => MatchesDate(image, field, from, until) != inverted).ToArray();

    private static readonly string[] CaptureFormats =
    [
        "yyyy:MM:dd HH:mm:ss", "yyyy:MM:dd HH:mm:ss.FFFFFFF",
        "yyyy/MM/dd HH:mm:ss", "yyyy/MM/dd HH:mm:ss.FFFFFFF",
        "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFFF",
        "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"
    ];
    private static readonly string[] CaptureOffsetFormats = CaptureFormats
        .SelectMany(format => new[] { format + "zzz", format + " zzz", format + "'Z'" }).ToArray();

    public static long? ParseCaptureDateTicks(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return null;
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var value = source.Trim();
        if (DateTime.TryParseExact(value, CaptureFormats, culture,
                System.Globalization.DateTimeStyles.AllowWhiteSpaces, out var local))
            return local.Ticks;
        return DateTimeOffset.TryParseExact(value, CaptureOffsetFormats, culture,
            System.Globalization.DateTimeStyles.AllowWhiteSpaces, out var offset)
            ? offset.DateTime.Ticks : null;
    }

    private static bool MissingSortValue(BrowseThumbnailIndexEntry item, GallerySortField field)
        => field switch
        {
            GallerySortField.Captured => CaptureTime(item) <= 0,
            GallerySortField.Created => CreatedTime(item) <= 0,
            GallerySortField.Modified => item.ModifiedUtcTicks <= 0,
            GallerySortField.Size => item.FileSize <= 0,
            GallerySortField.Dimensions => item.OriginalWidth <= 0 || item.OriginalHeight <= 0,
            _ => false
        };

    private static long CaptureTime(BrowseThumbnailIndexEntry item)
        => item.HasInvalidCaptureDate ? 0 : item.TakenUtcTicks ?? 0;

    private static long CreatedTime(BrowseThumbnailIndexEntry item)
        => item.CreatedUtcTicks is > 0 ? item.CreatedUtcTicks.Value : 0;

    private static long PixelCount(BrowseThumbnailIndexEntry item)
        => (long)item.OriginalWidth * item.OriginalHeight;

    private static int Position(long id, IReadOnlyDictionary<long, int> positions)
        => positions.TryGetValue(id, out var value) ? value : int.MaxValue;
}
