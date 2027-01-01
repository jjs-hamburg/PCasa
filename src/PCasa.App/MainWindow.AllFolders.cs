using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    // Explorer Ansicht is a temporary projection WITHIN the existing
    // FoldersTree. It never replaces the tree, its visual nodes, or the
    // catalog/gallery folder-order owner.
    private bool _explorerModeActive;
    private CancellationTokenSource? _explorerSession;
    private int _explorerGeneration;
    // Compact catalog shortcuts may skip physical path ancestors. Never
    // duplicate an already represented catalog directory under a new branch.
    private HashSet<string> _explorerCatalogPaths=new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _explorerInsertedPaths =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _explorerLoadedPaths =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _explorerPending =
        new(StringComparer.OrdinalIgnoreCase);

    private void UpdateAllFoldersButtonState()
    {
        if(ShowAllFilesystemFoldersButton is null)return;
        ShowAllFilesystemFoldersButton.Tag=_explorerModeActive?"ActiveGold":null;
        ShowAllFilesystemFoldersButton.ToolTip=UiLanguage.T("Explorer Ansicht");
    }

    private void ShowAllFilesystemFolders_Click(object sender,RoutedEventArgs e)
    {
        if(_explorerModeActive){HideExplorerFolders();return;}
        var anchor=CaptureExplorerAnchor();
        _explorerModeActive=true;
        _explorerCatalogPaths=CaptureRenderedFolderPaths();
        _explorerSession=new CancellationTokenSource();
        ++_explorerGeneration;
        UpdateAllFoldersButtonState();
        // Keep the entire existing tree, including collapsed nodes.
        // Sentinels are UI only; only already open branches are read.
        AddExplorerExpanders(FoldersTree);
        RestoreExplorerAnchor(anchor);
        ProbeOpenedExplorerFolders();
    }

    private TreeViewItem? ExplorerPermanentSelection()
    {
        var item=FoldersTree.SelectedItem as TreeViewItem;
        while(item?.Tag is FolderTreeTag tag&&_explorerInsertedPaths.Contains(tag.FullPath))
            item=ItemsControl.ItemsControlFromItemContainer(item) as TreeViewItem;
        return item;
    }

    private string? ExplorerPermanentSelectionPath()
        =>ExplorerPermanentSelection()?.Tag is FolderTreeTag tag?tag.FullPath:null;

    private void HideExplorerFolders()
    {
        ++_explorerGeneration; // fence late NAS/drive completions
        _explorerSession?.Cancel();_explorerSession?.Dispose();_explorerSession=null;
        var anchor=CaptureExplorerAnchor();
        _bulkFolderExpansion=true;
        var syncing=_syncingFolderSelection;_syncingFolderSelection=true;
        try
        {
            // If a temporary node is selected, keep focus on its nearest
            // permanent ancestor without changing the current gallery.
            if(FoldersTree.SelectedItem is TreeViewItem{Tag:FolderTreeTag current}&&
                _explorerInsertedPaths.Contains(current.FullPath)&&ExplorerPermanentSelection() is { } permanent)
            {
                permanent.IsSelected=true;
                _appearance.SelectedTreePath=(permanent.Tag as FolderTreeTag)?.FullPath;
            }
            var customFavorites=_favoriteFolders.Values.Any(f=>f.Mode=="Virtual"&&f.Placement=="Custom");
            if(customFavorites)RememberVirtualFavoriteExpansion(FoldersTree);
            RemoveTemporaryExplorerNodes(FoldersTree);
            _explorerInsertedPaths.Clear();_explorerCatalogPaths.Clear();
            _explorerLoadedPaths.Clear();_explorerPending.Clear();
            _explorerModeActive=false;
            // Recreate only the custom projection; the existing real tree,
            // expansion state and ordinary virtual albums stay in place.
            if(customFavorites)
            {
                RemoveCustomVirtualFavoriteProjection(FoldersTree);
                AppendCustomVirtualFavorites(FoldersTree,false);
                PlaceFavoriteShortcuts(FoldersTree);
                UpdateFolderSectionDivider(FoldersTree);
                if(_virtualFavoriteFolder is long virtualId&&FindVirtualFavoriteNode(FoldersTree,virtualId) is { } favoriteRow)
                    favoriteRow.IsSelected=true;
            }
            UpdateAllFoldersButtonState();
        }
        finally{_syncingFolderSelection=syncing;_bulkFolderExpansion=false;}
        // No catalog expansion is forced or restored: genuine changes
        // made by the user while Explorer is active remain valid.
        SaveFolderTreeState();
        RestoreExplorerAnchor(anchor);
    }

    // Tree rows are 22 px high. Windows' default wheel handling can move
    // several rows per notch and makes long NAS folder trees hard to aim at.
    // Limit each physical notch to one row, while retaining fractional
    // high-resolution touchpad deltas. This affects only the folder tree,
    // not the gallery, viewer or other scroll controls.
    internal const double FolderWheelPixelsPerNotch = 22.0;

    internal static double FolderWheelTargetOffset(
        double current, double delta, double maximum)
        => Math.Clamp(current -
            delta * FolderWheelPixelsPerNotch / 120.0,
            0, Math.Max(0, maximum));

    private void FoldersTree_PreviewMouseWheel(
        object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || sender is not TreeView tree) return;
        var scroll = FindTreeScrollViewer(tree);
        if (scroll is null || !scroll.IsVisible ||
            scroll.ScrollableHeight <= 0) return;
        scroll.ScrollToVerticalOffset(FolderWheelTargetOffset(
            scroll.VerticalOffset, e.Delta, scroll.ScrollableHeight));
        e.Handled = true; // Do not also run WPF's faster default wheel step.
    }

    private static ScrollViewer? FindTreeScrollViewer(DependencyObject parent)
    {
        if (parent is ScrollViewer scroll) return scroll;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var found = FindTreeScrollViewer(VisualTreeHelper.GetChild(parent, i));
            if (found is not null) return found;
        }
        return null;
    }

    private (double? HeaderY,double Offset)? CaptureExplorerAnchor()
    {
        var scroll=FindTreeScrollViewer(FoldersTree);
        if(scroll is null)return null;
        return (FoldersTree.SelectedItem is TreeViewItem selected
            ?FolderTreeNavigation.HeaderViewportY(selected,scroll):null,scroll.VerticalOffset);
    }

    private void RestoreExplorerAnchor((double? HeaderY,double Offset)? anchor)
    {
        if(anchor is not { } saved||Dispatcher.HasShutdownStarted||
           FindTreeScrollViewer(FoldersTree) is not { } scroll)return;
        // This runs in the same dispatcher turn as the insertion/removal.
        // No stale callback can undo a later user scroll or folder selection.
        if(saved.HeaderY is double y&&FoldersTree.SelectedItem is TreeViewItem selected&&
            FolderTreeNavigation.RestoreHeaderViewportY(FoldersTree,selected,scroll,y))return;
        scroll.ScrollToVerticalOffset(saved.Offset);
    }

    private void RemoveTemporaryExplorerNodes(ItemsControl parent)
    {
        foreach (var item in parent.Items.OfType<TreeViewItem>().ToArray())
        {
            if (item.Tag is FolderTreeTag tag &&
                _explorerInsertedPaths.Contains(tag.FullPath))
            {
                RemoveTemporaryExplorerNodes(item);
                if(tag.PhotoFolderId is long id&&_folderTreeItems.GetValueOrDefault(id)==item)
                    _folderTreeItems.Remove(id);
                parent.Items.Remove(item);
                continue;
            }

            if (item.Tag is FolderTreeTag)
                RemoveTemporaryExplorerNodes(item);
            // A placeholder never has a FolderTreeTag, and belongs only to
            // the temporary projection.
            foreach (var placeholder in item.Items.OfType<TreeViewItem>()
                         .Where(child => child.Tag is null).ToArray())
                item.Items.Remove(placeholder);
        }
    }

    // WPF TreeViewItem shows its expander only when Items.Count > 0.
    // This UI-only sentinel enables lazy Explorer enumeration for folders
    // with no indexed children. It is NEVER a directory and must not
    // appear among real folders, even during slow NAS operations.
    private static TreeViewItem CreateExplorerExpanderSentinel() => new()
    {
        Visibility = Visibility.Collapsed,
        IsEnabled = false
    };

    private void AddExplorerExpanders(ItemsControl parent)
    {
        // Only materialized nodes receive UI sentinels. Deferred catalog
        // branches stay deferred; no directory I/O occurs here.
        if (parent is TreeViewItem { Tag: FolderTreeTag } parentItem &&
            parentItem.Items.Count == 0)
            parentItem.Items.Add(CreateExplorerExpanderSentinel());
        foreach (var item in parent.Items.OfType<TreeViewItem>())
        {
            if (item.Tag is FolderTreeTag)
                AddExplorerExpanders(item);
        }
    }

    private void ProbeOpenedExplorerFolders()=>ProbeOpenedExplorerBranch(FoldersTree);

    private void ProbeOpenedExplorerBranch(ItemsControl parent)
    {
        if(!_explorerModeActive)return;
        // An expanded descendant of a collapsed parent is not visible.
        // Snapshot currently visible opened nodes before asynchronous loads
        // can insert physical children; never traverse the filesystem here.
        foreach(var node in Opened(parent).ToArray())
            _=LoadExplorerChildrenAsync(node);

        static IEnumerable<TreeViewItem> Opened(ItemsControl owner)
        {
            foreach(var node in owner.Items.OfType<TreeViewItem>())
            {
                if(node.Tag is not FolderTreeTag||!node.IsExpanded)continue;
                yield return node;
                foreach(var descendant in Opened(node))yield return descendant;
            }
        }
    }

    private void ExplorerFolders_Expanded(RoutedEventArgs e)
    {
        if(!_explorerModeActive||e.OriginalSource is not TreeViewItem{Tag:FolderTreeTag,IsExpanded:true} item)return;
        _=LoadExplorerChildrenAsync(item);
        // Expanding a parent may reveal descendants that were already open.
        // Probe only those visible opened descendants, not collapsed siblings.
        ProbeOpenedExplorerBranch(item);
    }

    private async Task LoadExplorerChildrenAsync(TreeViewItem item)
    {
        if (!_explorerModeActive||_explorerSession is null||
            item.Tag is not FolderTreeTag folder||!item.IsExpanded) return;
        MaterializeFolderChildren(item);
        var path = folder.FullPath;
        if (_explorerLoadedPaths.Contains(path) || !_explorerPending.Add(path))
            return;

        var session = _explorerSession;
        var generation = _explorerGeneration;
        try
        {
            // Enumerate one real directory level without the global
            // scheduler queue. Slow/deferred original-file writes cannot
            // starve the selected Explorer subtree.
            var children = await _foregroundReadService.ReadFoldersAsync(
                path, session.Token);

            if (generation != _explorerGeneration ||
                !ReferenceEquals(session, _explorerSession) ||
                Dispatcher.HasShutdownStarted) return;

            // Capture the CURRENT selection immediately before publishing
            // this asynchronous batch, not the selection at request time.
            var anchor=CaptureExplorerAnchor();
            var existing = item.Items.OfType<TreeViewItem>()
                .Where(node => node.Tag is FolderTreeTag)
                .Select(node => ((FolderTreeTag)node.Tag).FullPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var child in children)
            {
                if (FolderTreeCopyService.IsStagingPath(child)||!existing.Add(child)||_explorerCatalogPaths.Contains(child)||_explorerInsertedPaths.Contains(child)) continue;
                var indexed = _photoFolders.FirstOrDefault(f =>
                    string.Equals(FolderExclusionRules.Normalize(f.LocalPath),
                        child, StringComparison.OrdinalIgnoreCase));
                var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(child));
                if (string.IsNullOrWhiteSpace(name)) name = child;
                var newNode = new TreeViewItem
                {
                    Header = indexed is { ImageCount: > 0 }
                        ? $"{name} ({indexed.ImageCount:N0})" : name,
                    Tag = CreateFolderTreeTag(child, indexed?.Id),
                    FontStyle=FontStyles.Italic
                };
                ToolTipService.SetIsEnabled(newNode, false);
                newNode.Items.Add(CreateExplorerExpanderSentinel());
                _explorerInsertedPaths.Add(child);
                // Insert alphabetically among *existing* catalog items.
                // Items.Sort/Items.Clear would replace open WPF nodes and
                // would make the NAS scrollbar jump, so only insert ONE row.
                var expandVirtual=AdoptVirtualFavoriteContainer(item,newNode,child);
                var insertAt = item.Items.Count;
                for (var i = 0; i < item.Items.Count; i++)
                {
                    if (item.Items[i] is not TreeViewItem
                        { Tag: FolderTreeTag sibling }) continue;
                    var siblingName = Path.GetFileName(
                        Path.TrimEndingDirectorySeparator(sibling.FullPath));
                    if (StringComparer.CurrentCultureIgnoreCase.Compare(
                            name, siblingName) >= 0) continue;
                    insertAt = i;
                    break;
                }
                item.Items.Insert(insertAt, newNode);
                if (indexed is not null) _folderTreeItems[indexed.Id] = newNode;
                if(expandVirtual)newNode.IsExpanded=true;
                if(_virtualFavoriteFolder is long virtualId&&FindVirtualFavoriteNode(newNode,virtualId) is { } favoriteRow)
                {
                    var previousSync=_syncingFolderSelection;_syncingFolderSelection=true;
                    try{favoriteRow.IsSelected=true;}finally{_syncingFolderSelection=previousSync;}
                }
            }

            foreach (var placeholder in item.Items.OfType<TreeViewItem>()
                .Where(node => node.Tag is null).ToArray())
                item.Items.Remove(placeholder);
            _explorerLoadedPaths.Add(path);
            RestoreExplorerAnchor(anchor);
            // A global mode may have several independent visible reads.
            // Do not replace the status bar with the last completed folder.
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or
            UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            PCasaDiagnostics.Write("Explorer.EnumerateDirectory", ex);
            if (generation == _explorerGeneration)
                StatusText.Text = "Explorer: Ordner konnten nicht gelesen werden: " + ex.Message;
            // Keep the placeholder to allow another attempt after the
            // network share becomes reachable.
        }
        finally
        {
            if (generation == _explorerGeneration)
                _explorerPending.Remove(path);
        }
    }

    // Existing photo-folder rows can become known after a manual scan.
    // Update tags and image counts in place; never clear the TreeView.
    private void RefreshExplorerIndexedFolders()
    {
        if (!_explorerModeActive) return;
        var byPath = _photoFolders.GroupBy(
            f => FolderExclusionRules.Normalize(f.LocalPath),
            StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(),
                StringComparer.OrdinalIgnoreCase);
        Refresh(FoldersTree);

        void Refresh(ItemsControl parent)
        {
            foreach (var item in parent.Items.OfType<TreeViewItem>())
            {
                if (item.Tag is not FolderTreeTag existing) continue;
                if (byPath.TryGetValue(existing.FullPath, out var indexed))
                {
                    if (existing.PhotoFolderId != indexed.Id)
                        item.Tag = CreateFolderTreeTag(existing.FullPath, indexed.Id);
                    _folderTreeItems[indexed.Id] = item;
                    if(indexed.ImageCount>0&&_explorerInsertedPaths.Contains(existing.FullPath)&&
                        DisplayedMonitoredRoot(existing.FullPath) is { } owner&&
                        !FolderExclusionRules.IsExcluded(existing.FullPath,DisplayedExcludedPaths(owner.Id),DisplayedIncludedPaths(owner.Id)))
                        PromoteExplorerMonitoredPath(existing.FullPath);
                    var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(
                        existing.FullPath));
                    if (string.IsNullOrWhiteSpace(name)) name = existing.FullPath;
                    item.Header = indexed.ImageCount > 0
                        ? $"{name} ({indexed.ImageCount:N0})" : name;
                }
                Refresh(item);
            }
        }
    }

    // A newly registered root must survive Explorer-mode deactivation.
    // Promote its full existing WPF ancestry from temporary to permanent.
    private void PromoteExplorerMonitoredPath(string path)
    {
        var selected = FindFolderTreeItemByPath(FoldersTree, path);
        while (selected is not null)
        {
            if (selected.Tag is FolderTreeTag tag)
            {
                if(_explorerInsertedPaths.Remove(tag.FullPath))
                    selected.ClearValue(Control.FontStyleProperty);
                _explorerCatalogPaths.Add(tag.FullPath);
            }
            selected = ItemsControl.ItemsControlFromItemContainer(selected)
                as TreeViewItem;
        }
    }

    // Existing catalog refresh is still allowed when the source changes.
    // Re-attach only Explorer's temporary lazy expanders afterward; never
    // create a second logical tree or perform recursive filesystem scans.
    private void ExplorerCatalogTreeRebuilt()
    {
        if (!_explorerModeActive) return;
        ++_explorerGeneration;
        _explorerSession?.Cancel();
        _explorerSession?.Dispose();
        _explorerSession = new CancellationTokenSource();
        _explorerPending.Clear();
        _explorerLoadedPaths.Clear();
        _explorerInsertedPaths.Clear();
        _explorerCatalogPaths=CaptureRenderedFolderPaths();
        AddExplorerExpanders(FoldersTree);
        _=Dispatcher.BeginInvoke(new Action(ProbeOpenedExplorerFolders),DispatcherPriority.Background);
    }
}
