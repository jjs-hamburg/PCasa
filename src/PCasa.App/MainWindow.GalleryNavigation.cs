using System.Windows.Threading;
using System.Windows.Controls;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    // Image identity, not folder-relative pixels, owns the scroll position.
    private (long ImageId, double RelativeY)? _pendingGalleryAnchor;
    private GallerySearchNavigationSession _tagSearchNavigation = new();
    private bool _restoringGalleryLayoutAnchor;
    // Overlapping dispatcher awaits may finish out of order. Use a scope
    // counter rather than restoring an obsolete previous boolean.
    private int _filterNavigationPublications;
    private bool PublishingFilterNavigation => _filterNavigationPublications>0;
    private TreeView SelectedGalleryNavigationTree => _appearance.FlatFolderView?FlatFoldersTree:FoldersTree;

    private GallerySearchNavigationSession.Snapshot CaptureFilterNavigation()
        => new(CaptureGalleryAnchor(),_activePhotoFolderId,
            (SelectedGalleryNavigationTree.SelectedItem as TreeViewItem)?.Tag is FolderTreeTag selected
                ?selected.FullPath:null);

    // Selected tree identity is authoritative, not the current viewport,
    // which WPF may temporarily clamp to zero on a projection replacement.
    // Parent nodes can own any descendant, exact photo folders only their
    // own section. Never expand a tree branch just to restore an anchor.
    private bool RestoreSelectedFilterFolder(GallerySearchNavigationSession.Snapshot snapshot)
    {
        if(snapshot.SelectedTreePath is not string path||
           (SelectedGalleryNavigationTree.SelectedItem as TreeViewItem)?.Tag is not FolderTreeTag tag||
           !string.Equals(tag.FullPath,path,StringComparison.OrdinalIgnoreCase))return false;
        long? anchorFolder=snapshot.ImageAnchor is { } anchor
            ?_displayedBrowseIndex.FirstOrDefault(image=>image.ImageId==anchor.ImageId)?.PhotoFolderId:null;
        bool Belongs(long id)=>tag.PhotoFolderId is long exact?exact==id:
            _photoFolders.Any(folder=>folder.Id==id&&FolderExclusionRules.IsAtOrBelow(folder.LocalPath,path));
        if(snapshot.ImageAnchor is { } previous&&anchorFolder is long owner&&Belongs(owner)&&
           BrowseSurface.GetImageAnchorOffset(previous.ImageId,previous.RelativeY) is double offset)
        {
            _pendingGalleryAnchor=null;_galleryLayoutRestoreRevision++;_restoringGalleryLayoutAnchor=false;
            ScrollToExplicitGalleryFolder(owner,offset);
            return true;
        }
        var target=ResolveTreePhotoFolder(tag);
        if(target is not long id)return false;
        if(BrowseSurface.GetFolderOffset(id) is double top)
        {
            _pendingGalleryAnchor=null;_galleryLayoutRestoreRevision++;_restoringGalleryLayoutAnchor=false;
            ScrollToExplicitGalleryFolder(id,top);
            return true;
        }
        // Preserve the selected exact tree folder without manufacturing
        // a gallery section or changing the active filter.
        if(!tag.PhotoFolderId.HasValue)return false;
        _pendingGalleryAnchor=null;_galleryLayoutRestoreRevision++;_restoringGalleryLayoutAnchor=false;
        return TryNavigateToFilteredEmptyFolder(id);
    }
    private int _galleryLayoutRestoreRevision;

    // A user's explicit folder click supersedes any delayed relocation
    // publication or automatic post-drop scroll. This is view intent, not
    // a separate work queue.
    private long _explicitGalleryNavigationVersion;
    // Explicit tree-folder intent takes precedence over layout/CEF callbacks
    // for photographs previously selected in OTHER folders. GPS status is
    // irrelevant: the guard checks the immutable catalog folder identity.
    private long? _explicitGalleryFolderTargetId;
    private bool _explicitGalleryFolderNavigationPending;
    private int _explicitGalleryScrollRevision;
    private bool _scrollingToExplicitGalleryFolder;

    private bool IsAutomaticAnchorInSelectedFolder(
        (long ImageId, double RelativeY) anchor)
    {
        if (_explicitGalleryFolderTargetId is not long selectedFolderId)
            return true;
        return _displayedBrowseIndex.Any(entry =>
            entry.ImageId == anchor.ImageId &&
            entry.PhotoFolderId == selectedFolderId);
    }

    private void ScrollToExplicitGalleryFolder(long folderId, double offset)
    {
        _activePhotoFolderId = folderId;
        var wasPending=_explicitGalleryFolderNavigationPending;
        _explicitGalleryFolderTargetId = folderId;
        _explicitGalleryFolderNavigationPending = false;
        // A bookmark can have an image-relative offset; a folder click has
        // relative offset zero. Rebase against the CURRENT section at Loaded.
        var relativeToHeader = offset - (BrowseSurface.GetFolderOffset(folderId) ?? offset);
        _scrollingToExplicitGalleryFolder = true;
        var revision = ++_explicitGalleryScrollRevision;
        var navigationVersion = _explicitGalleryNavigationVersion;
        // A newly projected NAS folder can be far beyond WPF's PREVIOUS
        // scroll extent. Update it BEFORE issuing the scroll; otherwise WPF
        // clamps the click to the old maximum, and the user sees no change.
        if (offset > BrowseScrollViewer.ScrollableHeight + 1)
            BrowseScrollViewer.UpdateLayout();
        var currentOffset=(BrowseSurface.GetFolderOffset(folderId)??(offset-relativeToHeader))+relativeToHeader;
        var destination = Math.Clamp(currentOffset, 0,
            Math.Max(0, BrowseScrollViewer.ScrollableHeight));
        if(wasPending)
            PCasaDiagnostics.WriteMessage("Gallery.FolderNavigation",
                $"Version={navigationVersion}; Folder={folderId}; Result=Published; Offset={destination:F0}");
        PicasaGalleryScrollBar.StopMotion();
        BrowseSurface.SetViewport(destination,
            Math.Max(1, BrowseScrollViewer.ViewportHeight));
        BrowseScrollViewer.ScrollToVerticalOffset(destination);
        // ScrollChanged and final extent measurement may be delayed until
        // the next WPF layout. Verify once at Loaded and repair a stale
        // offset without retrying a catalog request. Never override a NEW
        // click or genuine wheel input in the meantime.
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (revision != _explicitGalleryScrollRevision ||
                navigationVersion != _explicitGalleryNavigationVersion ||
                Dispatcher.HasShutdownStarted) return;
            // The same explicit scroll helper is used by remembered
            // picture-relative gallery bookmarks. Never replace the saved
            // requested position with the folder HEADER offset.
            // A folder click already supplied its header as 'offset'.
            if (BrowseSurface.GetFolderOffset(folderId) is double currentHeader)
            {
                var target = Math.Clamp(currentHeader + relativeToHeader, 0,
                    Math.Max(0, BrowseScrollViewer.ScrollableHeight));
                if (Math.Abs(BrowseScrollViewer.VerticalOffset - target) > 2)
                {
                    BrowseScrollViewer.ScrollToVerticalOffset(target);
                    BrowseSurface.SetViewport(target,
                        Math.Max(1, BrowseScrollViewer.ViewportHeight));
                }
            }
        }, DispatcherPriority.Loaded);
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (revision == _explicitGalleryScrollRevision)
                _scrollingToExplicitGalleryFolder = false;
        }, DispatcherPriority.ContextIdle);
    }

    // The catalog can change indefinitely while the user is looking at
    // the middle of the gallery. Never publish those changes just because
    // scrolling stopped: that is exactly when the user needs a stable view.
    // The already-published projection is the virtual view until the user
    // deliberately navigates or follows a live list edge.
    private bool _scanGalleryPublicationDeferred;

    private (long FolderId, bool AtStart, bool AtEnd,
        double StartScreenY, double EndScreenY)? CurrentGalleryLiveEdge(
        long? photoFolderId = null)
        => BrowseSurface.GetLiveFolderEdge(
            BrowseScrollViewer.VerticalOffset,
            Math.Max(1, BrowseScrollViewer.ViewportHeight), photoFolderId);

    private bool GalleryAtLiveEdge()
        => !BrowseSurface.HasVisiblePhotoSections ||
           CurrentGalleryLiveEdge() is not null;

    // Following a folder edge must not jump to the beginning/end of the
    // entire gallery (which could be tens of thousands of photos away).
    // Retain the boundary's screen coordinate. A visible first row need
    // not be at viewport Y=0, and a visible last row need not be at the
    // bottom of the global gallery.
    private void FollowGalleryFolderEdge(long folderId, bool atStart,
        double previousBoundaryScreenY)
    {
        BrowseScrollViewer.UpdateLayout();
        var boundary = atStart
            ? BrowseSurface.GetFolderOffset(folderId)
            : BrowseSurface.GetFolderBottomOffset(folderId);
        if (boundary is double position)
            BrowseScrollViewer.ScrollToVerticalOffset(
                Math.Max(0, position - previousBoundaryScreenY));
        BrowseSurface.SetViewport(BrowseScrollViewer.VerticalOffset,
            Math.Max(1, BrowseScrollViewer.ViewportHeight));
    }

    private void RegisterGalleryUserScroll()
    {
        // The user's scroll/navigation invalidates stale automatic anchors.
        MarkExplicitGalleryNavigation();
        // Only a live edge (or explicit folder/search navigation) publishes
        // the accumulated scanner changes. An idle timer must NEVER do so.
        if (GalleryAtLiveEdge())
            PublishDeferredScanGallery();
    }

    private bool DeferScanGalleryPublication(long? changedFolderId = null)
    {
        // A truly empty gallery must display the first JPEG immediately.
        // The interior of an existing folder also has no live edge, but
        // must remain frozen rather than being mistaken for an empty view.
        if (!BrowseSurface.HasVisiblePhotoSections) return false;
        var edge = CurrentGalleryLiveEdge(changedFolderId);
        if (edge is { } visible && (visible.AtStart || visible.AtEnd))
            return false;
        _scanGalleryPublicationDeferred = true;
        return true;
    }

    private bool ShouldPublishFolderCopyGallery(string target)
    {
        if (!BrowseSurface.HasVisiblePhotoSections ||
            BrowseSurface.ViewportIntersectsFolder(target))
            return true;
        _scanGalleryPublicationDeferred = true;
        return false;
    }

    private void PublishDeferredScanGallery()
    {
        if (!_scanGalleryPublicationDeferred || !_browseInitialized ||
            Dispatcher.HasShutdownStarted || _shutdownStarted)
            return;
        _scanGalleryPublicationDeferred = false;
        // The existing catalog refresh owns publication, sorting, filtering
        // and page cache. No parallel UI list, no extra scheduler or replay.
        System.Threading.Interlocked.Exchange(ref _catalogPublicationPending, 0);
        _catalogPublicationTimer?.Stop();
        _ = RefreshBrowseGalleryAsync(forceIndexReload: true,
            warmViewport: false, fromScanner: true);
    }

    private void MarkExplicitGalleryNavigation(long? folderId = null)
    {
        _explicitGalleryNavigationVersion++;
        _explicitGalleryFolderTargetId = folderId;
        _explicitGalleryFolderNavigationPending = folderId.HasValue;
        _pendingGalleryAnchor = null;
        _galleryLayoutRestoreRevision++;
        _restoringGalleryLayoutAnchor = false;
    }

    // The latest explicit folder click survives a superseded projection.
    // Only successful publication, a proven empty filtered folder, or new
    // explicit user navigation consumes that intent.
    private bool CompletePendingGalleryFolderNavigation()
    {
        if(!_explicitGalleryFolderNavigationPending||
           _explicitGalleryFolderTargetId is not long id||_manualFaceReviewImages is not null||
           _peopleWorkspace||_shutdownStarted)return false;
        if(BrowseSurface.GetFolderOffset(id) is double top)
        {
            _pendingGalleryAnchor=null;_galleryLayoutRestoreRevision++;_restoringGalleryLayoutAnchor=false;
            ScrollToExplicitGalleryFolder(id,top);
            UpdateActiveFolderDisplay(id,updateTreeSelection:false);
            return true;
        }
        return TryNavigateToFilteredEmptyFolder(id);
    }

    private (long ImageId, double RelativeY)? CaptureGalleryAnchor()
        => BrowseSurface.CaptureImageAnchor(BrowseScrollViewer.VerticalOffset);

    private void QueueGalleryAnchorRestore()
        => QueueGalleryAnchorRestore(CaptureGalleryAnchor());

    private void QueueGalleryAnchorRestore((long ImageId, double RelativeY)? anchor)
    {
        // The hidden viewer must not let a scan replace its opening location
        // with the current pixel row as new photos are inserted above it.
        if (_viewerOpen && _viewerOpeningGalleryAnchor is { } viewerAnchor)
            anchor = viewerAnchor;
        // The first index publication starts with the gallery at image zero.
        // That temporary startup anchor must not overwrite the saved user's
        // position before RestoreGalleryPositionOnce has applied it.
        if (!_galleryPositionRestored && _appearance.RestoreGalleryPosition &&
            _explicitGalleryNavigationVersion == 0)
            return;
        if (anchor is { } candidate &&
            !IsAutomaticAnchorInSelectedFolder(candidate))
            return;
        _pendingGalleryAnchor ??= anchor;
        if (_pendingGalleryAnchor is not null)
            _restoringGalleryLayoutAnchor = true;
    }

    private void BrowseSurface_LayoutReflowed(
        object? sender, (long ImageId, double RelativeY) anchor)
    {
        if (_viewerOpen && _viewerOpeningGalleryAnchor is { } viewerAnchor)
            anchor = viewerAnchor;
        if (!_galleryPositionRestored && _appearance.RestoreGalleryPosition &&
            _explicitGalleryNavigationVersion == 0)
            return;
        // A GPS-sidebar resize may reflow the OLD selected photo after
        // the user has clicked another folder. Its old image anchor must
        // never pull the current gallery back to that GPS photo.
        if (!IsAutomaticAnchorInSelectedFolder(anchor)) return;
        _pendingGalleryAnchor ??= anchor;
        _restoringGalleryLayoutAnchor = true;
        RestoreAnchorAfterSidebarLayout();
    }

    private void RestorePendingGalleryAnchor()
    {
        if (_pendingGalleryAnchor is not { } anchor) return;
        if (!IsAutomaticAnchorInSelectedFolder(anchor))
        {
            _pendingGalleryAnchor = null;
            return;
        }
        var revision = ++_galleryLayoutRestoreRevision;
        _restoringGalleryLayoutAnchor = true;
        _pendingGalleryAnchor = null;
        try
        {
            RestoreGalleryAnchor(anchor);
        }
        finally
        {
            // ScrollChanged can be posted by WPF *after* changing the scroll
            // offset. Keep the tree's folder focus frozen until layout settles.
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (revision == _galleryLayoutRestoreRevision)
                    _restoringGalleryLayoutAnchor = false;
            }, DispatcherPriority.ContextIdle);
        }
    }

    private void RestoreGalleryAnchor((long ImageId, double RelativeY) anchor)
    {
        BrowseScrollViewer.UpdateLayout();
        if (BrowseSurface.GetImageAnchorOffset(anchor.ImageId, anchor.RelativeY) is double top)
        {
            BrowseScrollViewer.ScrollToVerticalOffset(Math.Max(0, top));
            BrowseSurface.SetViewport(BrowseScrollViewer.VerticalOffset,
                Math.Max(1, BrowseScrollViewer.ViewportHeight));
        }
    }

    // A settings change is a presentation-only operation, never a gallery
    // navigation. Restore the PRE-DIALOG image identity after WPF finishes
    // resizing/reflowing its rows, and preserve the original active folder.
    // A subsequent explicit user navigation always takes precedence.
    private void RestoreAppearanceGalleryAnchor(
        (long ImageId, double RelativeY)? anchor, double oldOffset,
        long navigationVersion, long? activeFolderId)
    {
        if (_explicitGalleryNavigationVersion != navigationVersion ||
            Dispatcher.HasShutdownStarted) return;
        var revision = ++_galleryLayoutRestoreRevision;
        _restoringGalleryLayoutAnchor = true;
        BrowseScrollViewer.UpdateLayout();
        var target = anchor is { } image
            ? BrowseSurface.GetImageAnchorOffset(image.ImageId, image.RelativeY)
            : null;
        BrowseScrollViewer.ScrollToVerticalOffset(
            Math.Max(0, target ?? oldOffset));
        BrowseSurface.SetViewport(BrowseScrollViewer.VerticalOffset,
            Math.Max(1, BrowseScrollViewer.ViewportHeight));
        _activePhotoFolderId = activeFolderId;
        // A reflow can have published another pending anchor meanwhile.
        // It is never allowed to overwrite the original appearance snapshot.
        _pendingGalleryAnchor = null;
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (revision == _galleryLayoutRestoreRevision)
                _restoringGalleryLayoutAnchor = false;
        }, DispatcherPriority.ContextIdle);
    }

    private void RestoreTagSearchNavigation(
        GallerySearchNavigationSession.Snapshot original)
    {
        // Search-results scrolling and photo clicks are temporary navigation,
        // not a replacement for the folder selection before search began.
        _activePhotoFolderId = original.ActivePhotoFolderId is long id &&
            _photoFolders.Any(folder => folder.Id == id)
                ? id : null;

        var selectedTreeItem = original.SelectedTreePath is string path
            ? _appearance.FlatFolderView
                ? FlatFoldersTree.Items.OfType<TreeViewItem>().FirstOrDefault(item=>
                    item.Tag is FolderTreeTag tag&&string.Equals(tag.FullPath,path,StringComparison.OrdinalIgnoreCase))
                : FindVisibleFolderTreeItemByPath(FoldersTree,path)
            : null;
        // A missing/hidden node must not select an arbitrary first folder
        // or materialize an otherwise collapsed branch.
        if (selectedTreeItem is null && original.SelectedTreePath is null &&
            _activePhotoFolderId is long photoFolderId && !_appearance.FlatFolderView)
            selectedTreeItem = GetCatalogTreeFolder(photoFolderId);
        if (selectedTreeItem is not null)
        {
            _syncingFolderSelection = true;
            try { selectedTreeItem.IsSelected = true; }
            finally { _syncingFolderSelection = false; }
        }

        // First restore the selected folder and its own image anchor.
        // A stale viewport anchor in an unrelated section must never win.
        _pendingGalleryAnchor=null;
        if(RestoreSelectedFilterFolder(original))return;
        if(selectedTreeItem?.Tag is FolderTreeTag visibleAncestor&&original.SelectedTreePath is not null&&
           RestoreSelectedFilterFolder(original with {SelectedTreePath=visibleAncestor.FullPath}))return;
        if(original.SelectedTreePath is not null)return;
        // With no explicit folder selection, the original visible image
        // still provides the independent gallery navigation fallback.
        _pendingGalleryAnchor = original.ImageAnchor;
        _restoringGalleryLayoutAnchor = true;
        if (_pendingGalleryAnchor is not null)
        {
            RestorePendingGalleryAnchor();
        }
        else
        {
            var revision = ++_galleryLayoutRestoreRevision;
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (revision == _galleryLayoutRestoreRevision)
                    _restoringGalleryLayoutAnchor = false;
            }, DispatcherPriority.ContextIdle);
        }
    }

    private void RestoreAnchorAfterSidebarLayout()
    {
        _ = Dispatcher.BeginInvoke(() =>
            RestorePendingGalleryAnchor(), DispatcherPriority.Loaded);
    }
}
