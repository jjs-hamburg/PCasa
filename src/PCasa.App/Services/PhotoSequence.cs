using PCasa.App.Models;

namespace PCasa.App.Services;

// A single immutable projection of what the gallery is currently showing.
// Both the interactive viewer and the future slideshow can navigate this
// sequence. No filesystem enumeration or separate tree traversal is needed.
public sealed class PhotoSequence
{
    private readonly IReadOnlyList<BrowseThumbnailIndexEntry> _gallery;
    private readonly int[] _galleryPositions;

    private PhotoSequence(IReadOnlyList<BrowseThumbnailIndexEntry> gallery,
        int[] galleryPositions)
    {
        _gallery = gallery;
        _galleryPositions = galleryPositions;
    }

    public int Count => _galleryPositions.Length;

    public bool UsesGallery(IReadOnlyList<BrowseThumbnailIndexEntry> gallery)
        => ReferenceEquals(_gallery, gallery);

    public int GalleryPositionAt(int position)
        => _galleryPositions[position];

    public BrowseThumbnailIndexEntry At(int position)
        => _gallery[_galleryPositions[position]];

    public int IndexOfImage(long imageId)
    {
        for (var position = 0; position < Count; position++)
            if (At(position).ImageId == imageId) return position;
        return -1;
    }

    public PhotoSequence Without(IReadOnlySet<long> removed)
        =>new(_gallery,_galleryPositions.Where(position=>!removed.Contains(_gallery[position].ImageId)).ToArray());

    public int Move(int position, int direction)
    {
        if (Count == 0) return -1;
        return (int)(((long)position + direction % Count + Count) % Count);
    }

    // Resolve the *occurrence* of a photo, not just its catalog ID. A
    // virtual album and the physical gallery may reference the same image.
    public static (PhotoSequence Sequence,int StartIndex) CreateSlideshow(
        IReadOnlyList<BrowseThumbnailIndexEntry> gallery,IReadOnlySet<long> hidden,
        long? focusedId,long? section,bool virtualRoot,PhotoSequenceScope scope,
        IEnumerable<(int First,int Last)> visibleRanges)
    {
        bool Available(BrowseThumbnailIndexEntry entry)=>
            !hidden.Contains(entry.GallerySectionId)&&!VideoFormats.IsVideo(entry.FileName)&&
            (section is long id?entry.GallerySectionId==id:
                virtualRoot?entry.VirtualSectionId.HasValue&&!entry.VirtualFavorite:entry.VirtualSectionId is null);
        var seed=gallery.FirstOrDefault(e=>e.ImageId==focusedId&&Available(e));
        if(seed is null)
        {
            foreach(var (first,last) in visibleRanges)
            {
                for(int i=Math.Max(0,first);i<=last&&i<gallery.Count;i++)
                    if(Available(gallery[i])){seed=gallery[i];break;}
                if(seed is not null)break;
            }
        }
        seed??=gallery.FirstOrDefault(Available);
        if(seed is null)return (new PhotoSequence(gallery,[]),-1);
        var sequence=Create(gallery,hidden,seed.ImageId,scope,seed.GallerySectionId);
        return (sequence,sequence.IndexOfImage(seed.ImageId));
    }

    public static PhotoSequence Create(
        IReadOnlyList<BrowseThumbnailIndexEntry> displayedGallery,
        IReadOnlySet<long> hiddenFolderIds,
        long openedImageId, PhotoSequenceScope scope,long? openedSectionId=null)
    {
        ArgumentNullException.ThrowIfNull(displayedGallery);
        ArgumentNullException.ThrowIfNull(hiddenFolderIds);

        bool duplicates=displayedGallery.Count>0&&displayedGallery[0].DuplicateGroupId!=0;
        var opened = displayedGallery.FirstOrDefault(entry =>
            entry.ImageId == openedImageId && (openedSectionId is null?entry.VirtualSectionId is null:entry.GallerySectionId==openedSectionId) &&
            (duplicates||!hiddenFolderIds.Contains(entry.GallerySectionId)));
        if (opened is null)
            return new PhotoSequence(displayedGallery, []);

        var positions = new List<int>();
        for (var i = 0; i < displayedGallery.Count; i++)
        {
            var image = displayedGallery[i];
            if (!duplicates&&hiddenFolderIds.Contains(image.GallerySectionId)) continue;
            if (opened.VirtualSectionId is not null && image.VirtualSectionId!=opened.VirtualSectionId)continue;
            if(opened.VirtualSectionId is null && image.VirtualSectionId is not null)continue;
            if (scope == PhotoSequenceScope.CurrentFolder &&
                (duplicates?image.DuplicateGroupId!=opened.DuplicateGroupId:
                image.GallerySectionId != opened.GallerySectionId)) continue;
            positions.Add(i);
        }
        return new PhotoSequence(displayedGallery, positions.ToArray());
    }
}
