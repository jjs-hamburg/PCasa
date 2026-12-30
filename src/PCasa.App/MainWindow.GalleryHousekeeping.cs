using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private bool _bulkFolderExpansion;
    private bool _spacingPreviewActive;
    private bool _spacingFrameScheduled;
    private DispatcherTimer? _footerSettingsTimer;

    private void CompactThumbnailSlider_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Slider slider) return;
        slider.ApplyTemplate();
        var track = slider.Template.FindName("PART_Track", slider) as Track;
        if (track?.Thumb is not Thumb thumb) return;
        // Preserve a comfortable invisible hit target around the new
        // 12px visual grip, without restoring the old bulky capsule.
        thumb.Width = 20;
        thumb.Height = 24;
        thumb.Template = (ControlTemplate)FindResource("PcasaCompactSliderThumbTemplate");

        if (ReferenceEquals(slider, ThumbnailSpacingSlider))
        {
            thumb.DragStarted -= ThumbnailSpacingThumb_DragStarted;
            thumb.DragCompleted -= ThumbnailSpacingThumb_DragCompleted;
            thumb.DragStarted += ThumbnailSpacingThumb_DragStarted;
            thumb.DragCompleted += ThumbnailSpacingThumb_DragCompleted;
        }
        if (ReferenceEquals(slider, ThumbnailSizeSlider))
        {
            thumb.DragStarted -= ThumbnailSizeThumb_DragStarted;
            thumb.DragCompleted -= ThumbnailSizeThumb_DragCompleted;
            thumb.DragStarted += ThumbnailSizeThumb_DragStarted;
            thumb.DragCompleted += ThumbnailSizeThumb_DragCompleted;
        }
    }

    private void ThumbnailSpacingThumb_DragStarted(object sender, DragStartedEventArgs e)
    {
        if (!_browseInitialized || _spacingPreviewActive||_gedcomToolbar) return;
        _spacingPreviewActive = true;
    }

    private void ThumbnailSpacingThumb_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if(_gedcomToolbar){SaveFooterSettingsNow();return;}
        if (_spacingPreviewActive)
        {
            _spacingPreviewActive = false;
        }
        SaveFooterSettingsNow();
    }

    private void ThumbnailSpacingSlider_ValueChanged(
        object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ThumbnailSpacingSlider is null || !_browseInitialized||_switchingGedcomToolbar) return;
        if(_gedcomToolbar){_appearance.GedcomSpacing=Math.Clamp(e.NewValue,4,70);ScheduleGedcomReflow();ScheduleFooterSettingsSave();return;}
        var spacing = Math.Clamp(e.NewValue, 0, 160);
        if (Math.Abs(_appearance.ThumbnailSpacing - spacing) < 0.01) return;
        _appearance.ThumbnailSpacing = spacing;

        // One final-layout computation per WPF frame; no drag-only geometry.
        if (!_spacingFrameScheduled)
        {
            _spacingFrameScheduled = true;
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                _spacingFrameScheduled = false;
                if (!_browseInitialized || Dispatcher.HasShutdownStarted) return;
                ApplySpacingPreservingScroll(_appearance.ThumbnailSpacing);
            }), DispatcherPriority.Render);
        }
        if (!_spacingPreviewActive) ScheduleFooterSettingsSave();
    }

    private void ScheduleFooterSettingsSave()
    {
        _footerSettingsTimer ??= CreateFooterSettingsTimer();
        _footerSettingsTimer.Stop();
        _footerSettingsTimer.Start();
    }

    private DispatcherTimer CreateFooterSettingsTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(450)
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            SaveAppearance();
        };
        return timer;
    }

    private void SaveFooterSettingsNow()
    {
        _footerSettingsTimer?.Stop();
        SaveAppearance();
    }

    private void ApplySpacingPreservingScroll(double value)
        => ReflowSpacingPreservingScroll(() => BrowseSurface.SetThumbnailSpacing(value));

    private void ReflowSpacingPreservingScroll(Action update)
    {
        QueueGalleryAnchorRestore();
        update();
        BrowseScrollViewer.UpdateLayout();
        RestorePendingGalleryAnchor();
        BrowseSurface.SetViewport(
            BrowseScrollViewer.VerticalOffset,
            Math.Max(1, BrowseScrollViewer.ViewportHeight));
    }

    private void FoldersTree_ExpansionChanged(object sender, RoutedEventArgs e)
    {
        if (_bulkFolderExpansion || _rebuildingFolderTree || !_folderTreeInitialized)
            return;
        if(_explorerModeActive&&e.OriginalSource is TreeViewItem{Tag:FolderTreeTag tag})
        {
            ExplorerFolders_Expanded(e);
            // Temporary branches must not change catalog gallery visibility.
            if(_explorerInsertedPaths.Contains(tag.FullPath))return;
        }
        if(_syncingFolderSelection)return;
        SaveFolderTreeState();
        // Tree buttons may modify the hidden tree while flat stays visible.
        if (_appearance.FlatFolderView)
        {
            UpdateFlatCollapsedPathsFromTree();
            if (_appearance.HideCollapsedInFlatView)
                RefreshFlatFolderList();
        }
        if (_appearance.HideCollapsedFolders)
            UpdateGalleryFolderVisibility();
        RefreshGallerySearchAfterTreeVisibilityChange();
    }

    private void FolderExpandAll_Click(object sender, RoutedEventArgs e)
        => SetAllFolderExpansion(true);

    private void FolderCollapseAll_Click(object sender, RoutedEventArgs e)
        => SetAllFolderExpansion(false);

    private void SetAllFolderExpansion(bool expanded)
    {
        _bulkFolderExpansion = true;
        try
        {
            if (FoldersTree.SelectedItem is TreeViewItem selected)
                SetFolderExpansion(selected, expanded);
            else
                foreach (var root in FoldersTree.Items.OfType<TreeViewItem>())
                    SetFolderExpansion(root, expanded);
        }
        finally { _bulkFolderExpansion = false; }
        if(expanded&&_explorerModeActive)ProbeOpenedExplorerFolders();
        SaveFolderTreeState();
        if (_appearance.FlatFolderView)
        {
            UpdateFlatCollapsedPathsFromTree();
            if (_appearance.HideCollapsedInFlatView)
                RefreshFlatFolderList();
        }
        UpdateGalleryFolderVisibility();
        RefreshGallerySearchAfterTreeVisibilityChange();
    }

    private void SetFolderExpansion(TreeViewItem item, bool expanded)
    {
        if (expanded) MaterializeFolderChildren(item);
        else if (_deferredFolderChildren.TryGetValue(item, out var deferred))
            foreach (var node in EnumerateLogicalNodes(deferred))
                _deferredExpansionPaths.Remove(node.FullPath);
        foreach (var child in item.Items.OfType<TreeViewItem>())
            SetFolderExpansion(child, expanded);
        item.IsExpanded = expanded;
    }

    private void RefreshGallerySearchAfterTreeVisibilityChange()
    {
        if (_browsePageCache is null ||
            GalleryViewFilterToggle.IsChecked != true ||
            (CurrentGallerySearch.Length==0&&CurrentAttributeFilter!="People"))
            return;
        _ = ReapplyGalleryViewSearchAsync();
    }

    private async Task ReapplyGalleryViewSearchAsync()
    {
        try { await ApplyTagFilterAsync(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { PCasaDiagnostics.Write("Search.GalleryViewRefresh", ex); }
    }

    // Single owner for the gallery-only collapsed-folder policy. Both the
    // ordinary gallery and the optional search universe use this exact set;
    // no second tree walk with different hide semantics.
    private IReadOnlySet<long> GetGalleryHiddenFolderIds()
        {
        var physical=GetHiddenFolderIdsFor(CurrentCountFolders());
        if(!IntegratedVirtualGallery||!_appearance.HideCollapsedFolders)return physical;
        var hidden=physical.ToHashSet();
        void Visit(ItemsControl parent,bool ancestorHidden)
        {
            foreach(var row in parent.Items.OfType<TreeViewItem>())
            {
                if(ancestorHidden&&row.Tag is VirtualFolderTag {Id.Length:>0} album)
                    hidden.Add(VirtualGalleryId("folder:"+album.Id));
                else if(ancestorHidden&&row.Tag is VirtualFavoriteTag favorite)
                    hidden.Add(VirtualGalleryId("favorite:"+favorite.SourceId));
                Visit(row,ancestorHidden||!row.IsExpanded);
            }
        }
        Visit(FoldersTree,false);return hidden;
    }

    private IReadOnlySet<long> GetHiddenFolderIdsFor(IReadOnlyList<PhotoFolderSummary> folders)
    {
        // In the person workspace identities, not tree expansion, define
        // visibility. Normal gallery filters retain the appearance option.
        if (VirtualCollectionActive&&!IntegratedVirtualGallery || _peopleWorkspace || _manualFaceReviewImages is not null || !_appearance.HideCollapsedFolders)
            return new HashSet<long>();
        // A flat list has no expandable ancestors. Preserve the ORIGINAL
        // tree's collapsed state independently of the current projection.
        if (_appearance.FlatFolderView)
            return folders
                .Where(folder => !_flatExplicitRevealIds.Contains(folder.Id) &&
                    IsDescendantOfCollapsedPath(
                        folder.LocalPath, _collapsedTreePathsForFlat))
                .Select(folder => folder.Id).ToHashSet();
        var paths = new List<string>();
        foreach (var root in FoldersTree.Items.OfType<TreeViewItem>())
            GatherCollapsedPaths(root, paths);
        if (paths.Count == 0) return new HashSet<long>();

        var collapsed = paths.Select(FolderExclusionRules.Normalize)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The old nested Any() probed every collapsed node for every photo
        // directory (O(folders * collapsed folders)). On large S: trees
        // this ran millions of GetFullPath checks ON the WPF thread after
        // a click and made the gallery look completely unresponsive.
        // A photo can only be hidden by its actual path ancestors.
        return folders
            .Where(folder => IsDescendantOfCollapsedPath(
                folder.LocalPath, collapsed))
            .Select(folder => folder.Id)
            .ToHashSet();
    }

    // Exact directory components, not arbitrary string prefixes: collapsing
    // S:\\Photos hides S:\\Photos\\2026 but not S:\\PhotosBackup. The
    // collapsed node's OWN pictures remain visible.
    internal static bool IsDescendantOfCollapsedPath(
        string photoPath, IReadOnlySet<string> collapsedPaths)
    {
        var ancestors = GetFolderPathHierarchy(photoPath);
        for (var i = 0; i < ancestors.Count - 1; i++)
            if (collapsedPaths.Contains(
                FolderExclusionRules.Normalize(ancestors[i].FullPath)))
                return true;
        return false;
    }

    private IReadOnlySet<long> GetEffectiveGalleryHiddenFolderIds()
        => CaptureTransferActive||IsDuplicateAttribute(CurrentAttributeFilter)||!string.IsNullOrWhiteSpace(TagSearchBox?.Text) || CurrentAttributeFilter=="People" ||
                (CurrentAttributeFilter == "ImportError" && !_appearance.GalleryAttributeFilterInverted)
                ? new HashSet<long>() : GetGalleryHiddenFolderIds();

    private void UpdateGalleryFolderVisibility(bool preserveGalleryAnchor = true)
    {
        IReadOnlySet<long> hidden = GetEffectiveGalleryHiddenFolderIds();

        if(_peopleWorkspace&&_matchingFolderCounts is not null)
            hidden=hidden.Concat(_photoFolders.Where(folder=>!_matchingFolderCounts.ContainsKey(folder.Id))
                .Select(folder=>folder.Id)).ToHashSet();

        if(BrowseSurface.HiddenFolderIds.SetEquals(hidden)) { UpdateGalleryInformation(); return; }

        // Save the *folder-relative viewport pixel*, independent of image
        // selection, before the old layout is invalidated. This captures
        // arbitrary rows, headers and gaps, not just a live folder edge.
        var position = preserveGalleryAnchor && _browseInitialized
            ? BrowseSurface.CaptureVisibilityPosition(
                BrowseScrollViewer.VerticalOffset,
                Math.Max(1, BrowseScrollViewer.ViewportHeight),
                hidden, _activePhotoFolderId)
            : null;
        var visibilityChanged = BrowseSurface.SetHiddenFolders(hidden);
        UpdateGalleryInformation();
        if (!visibilityChanged) return;
        if (position is not { } original)
            return;

        // One synchronous geometry update and position restoration. Do not
        // queue a second Loaded-priority image restore: it can scroll into
        // another folder after the first frame has already been painted.
        var revision = ++_galleryLayoutRestoreRevision;
        _pendingGalleryAnchor = null;
        _restoringGalleryLayoutAnchor = true;
        BrowseScrollViewer.UpdateLayout();
        if (BrowseSurface.GetFolderOffset(original.FolderId) is double newStart)
            BrowseScrollViewer.ScrollToVerticalOffset(
                Math.Max(0, newStart + original.RelativeTop));
        BrowseSurface.SetViewport(BrowseScrollViewer.VerticalOffset,
            Math.Max(1, BrowseScrollViewer.ViewportHeight));
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (revision == _galleryLayoutRestoreRevision)
                _restoringGalleryLayoutAnchor = false;
        }, DispatcherPriority.ContextIdle);
    }

    private void GatherCollapsedPaths(TreeViewItem item,List<string> paths)
    {
        if(item.Tag is not FolderTreeTag tag||_explorerInsertedPaths.Contains(tag.FullPath))return;
        // An Explorer-only sentinel or a physical branch is not a catalog
        // child and must not hide a compact catalog shortcut elsewhere.
        bool hasCatalogChildren=_deferredFolderChildren.ContainsKey(item)||
            item.Items.OfType<TreeViewItem>().Any(child=>child.Tag is FolderTreeTag c&&
                !_explorerInsertedPaths.Contains(c.FullPath));
        if(!hasCatalogChildren)return;
        if(!item.IsExpanded){paths.Add(tag.FullPath);return;}
        foreach(var child in item.Items.OfType<TreeViewItem>())GatherCollapsedPaths(child,paths);
    }
}

