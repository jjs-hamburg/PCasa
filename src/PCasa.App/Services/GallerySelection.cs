using PCasa.App.Models;

namespace PCasa.App.Services;

/// <summary>
/// Explorer-like selection on the CURRENT visible gallery order. The anchor
/// remains stable during range extension and CTRL clicks. File indices do not
/// survive catalog updates, so the anchor is an image ID instead.
/// </summary>
public sealed class GallerySelection
{
    public long? AnchorId { get; private set; }
    public bool FollowsScope { get; private set; }

    public static bool PreserveGroupUntilDragDecision(long clickedImageId,
        System.Windows.Input.ModifierKeys modifiers, IReadOnlySet<long> selected)
        => (modifiers & System.Windows.Input.ModifierKeys.Shift) == 0 &&
           selected.Contains(clickedImageId);
    public long? FocusedId { get; private set; }

    public void SetFocus(long imageId) => FocusedId = imageId;

    public void Reset()
    {
        AnchorId = null;
        FocusedId = null;
        FollowsScope = false;
    }

    // The canvas already hit-tested the actual displayed entry. A normal
    // click or CTRL click must not scan the complete gallery to rediscover it.
    public void ClickKnown(BrowseThumbnailIndexEntry entry,System.Windows.Input.ModifierKeys modifiers,
        IReadOnlyList<BrowseThumbnailIndexEntry> visible,HashSet<long> selected,
        IReadOnlySet<long>? hiddenFolderIds=null)
    {
        if(hiddenFolderIds?.Contains(entry.GallerySectionId)==true)return;
        if(modifiers.HasFlag(System.Windows.Input.ModifierKeys.Shift))
        {Click(entry.ImageId,modifiers,visible,selected,hiddenFolderIds);return;}
        SelectSingle(entry.ImageId,modifiers.HasFlag(System.Windows.Input.ModifierKeys.Control),selected);
    }

    private void SelectSingle(long imageId,bool ctrl,HashSet<long> selected)
    {
        FollowsScope=false;
        if(ctrl)
        {
            if(!selected.Add(imageId))selected.Remove(imageId);
            AnchorId??=imageId;
        }
        else
        {
            selected.Clear();selected.Add(imageId);AnchorId=imageId;
        }
        FocusedId=imageId;
    }

    private IReadOnlyList<BrowseThumbnailIndexEntry>? _positionIndex;
    private Dictionary<long,int>? _positions;
    private int Position(IReadOnlyList<BrowseThumbnailIndexEntry> index,long id)
    {
        // Immutable gallery projections are replaced, not edited in place.
        // Build once only for range selection/keyboard navigation; normal
        // clicks take the already hit-tested ID path above.
        if(!ReferenceEquals(_positionIndex,index))
        {
            var positions=new Dictionary<long,int>(index.Count);
            for(int i=0;i<index.Count;i++)positions[index[i].ImageId]=i;
            _positions=positions;_positionIndex=index;
        }
        return _positions!.GetValueOrDefault(id,-1);
    }

    public void Click(long imageId, System.Windows.Input.ModifierKeys modifiers,
        IReadOnlyList<BrowseThumbnailIndexEntry> visible, HashSet<long> selected,
        IReadOnlySet<long>? hiddenFolderIds = null)
    {
        var position = Position(visible, imageId);
        if (position < 0 ||
            hiddenFolderIds?.Contains(visible[position].GallerySectionId) == true)
            return;
        var ctrl = modifiers.HasFlag(System.Windows.Input.ModifierKeys.Control);
        var shift = modifiers.HasFlag(System.Windows.Input.ModifierKeys.Shift);

        if (shift)
        {
            FollowsScope=false;
            var anchor = AnchorId is long saved ? Position(visible, saved) : -1;
            if (anchor < 0 ||
                hiddenFolderIds?.Contains(visible[anchor].GallerySectionId) == true)
                anchor = position;
            // SHIFT selects a continuous range through the visible gallery,
            // including adjacent photo folders. CTRL+SHIFT adds this range
            // without discarding other selected images.
            if (!ctrl) selected.Clear();
            for (var i = Math.Min(anchor, position); i <= Math.Max(anchor, position); i++)
                if (hiddenFolderIds?.Contains(visible[i].GallerySectionId) != true)
                    selected.Add(visible[i].ImageId);
            AnchorId = visible[anchor].ImageId;
        }
        else SelectSingle(imageId,ctrl,selected);
        FocusedId = imageId;
    }

    public void SelectAll(IReadOnlyList<BrowseThumbnailIndexEntry> scope,HashSet<long> selected,bool followScope=false)
    {
        FollowsScope=followScope;
        selected.Clear();
        foreach(var image in scope)selected.Add(image.ImageId);
        AnchorId=FocusedId=scope.Count==0?null:scope[0].ImageId;
    }

    // A live select-all is a mode, not a snapshot of the IDs that happened
    // to have arrived before Ctrl+A. Ordinary file selections remain fixed.
    public void ReconcileScope(IEnumerable<long> currentIds,HashSet<long> selected)
    {
        if(FollowsScope)
        {
            selected.Clear();
            selected.UnionWith(currentIds);
        }
        else selected.IntersectWith(currentIds);
        if(AnchorId is long anchor&&!selected.Contains(anchor))AnchorId=null;
        if(FocusedId is long focus&&!selected.Contains(focus))FocusedId=null;
        if(FollowsScope&&selected.Count>0)
        {
            AnchorId??=selected.First();
            FocusedId??=AnchorId;
        }
    }

    public void RestoreScopeMode(bool followScope) => FollowsScope=followScope;

    public void SelectFolder(long folderId,
        IReadOnlyList<BrowseThumbnailIndexEntry> visible, HashSet<long> selected)
    {
        FollowsScope=false;
        selected.Clear();
        foreach (var image in visible)
            if (image.PhotoFolderId == folderId) selected.Add(image.ImageId);
        var first = visible.FirstOrDefault(image => image.PhotoFolderId == folderId);
        AnchorId = first?.ImageId;
        FocusedId = first?.ImageId;
    }

    public long? MoveFocus(int delta, bool extend,
        IReadOnlyList<BrowseThumbnailIndexEntry> visible, HashSet<long> selected,
        IReadOnlySet<long>? hiddenFolderIds = null)
    {
        if (visible.Count == 0) return null;
        var position = FocusedId is long id ? Position(visible, id) : -1;
        var next = Math.Clamp(position < 0 ? (delta < 0 ? visible.Count - 1 : 0) :
            position + delta, 0, visible.Count - 1);
        var direction = Math.Sign(delta);
        while (hiddenFolderIds?.Contains(visible[next].GallerySectionId) == true)
        {
            next += direction;
            if (direction == 0 || next < 0 || next >= visible.Count)
                return null;
        }
        Click(visible[next].ImageId,
            extend ? System.Windows.Input.ModifierKeys.Shift : System.Windows.Input.ModifierKeys.None,
            visible, selected, hiddenFolderIds);
        return visible[next].ImageId;
    }

    public static int Find(IReadOnlyList<BrowseThumbnailIndexEntry> images, long id,
        long? sectionId = null)
    {
        int relocatedPhysical = -1;
        for (var i = 0; i < images.Count; i++)
        {
            var entry = images[i];
            if (entry.ImageId != id) continue;
            if (sectionId is null || entry.GallerySectionId == sectionId) return i;
            // A physical photo can be moved; never substitute a virtual
            // reference for it or one virtual collection for another.
            if (sectionId >= 0 && entry.VirtualSectionId is null && relocatedPhysical < 0)
                relocatedPhysical = i;
        }
        return relocatedPhysical;
    }
}
