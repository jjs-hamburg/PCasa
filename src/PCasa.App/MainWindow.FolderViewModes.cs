using System.IO;
using System.Windows;
using System.Windows.Controls;
using PCasa.App.Models;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    // Derived only from the real catalog/tree model. The flat projection
    // never becomes a second folder hierarchy or modifies scan ownership.
    private HashSet<string> _collapsedTreePathsForFlat =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _flatFolderDisplayNames =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<long> _flatExplicitRevealIds = new();
    private bool _updatingFolderViewButtons;
    private void FlatFoldersTree_PreviewMouseRightButtonDown(object sender,System.Windows.Input.MouseButtonEventArgs e)
    {
        if(FindInlineRenameAncestor<TreeViewItem>(e.OriginalSource as DependencyObject) is {Tag:FolderTreeTag tag} row)
            row.ContextMenu=CreateFlatFavoriteMenu(tag);
    }

    private void FolderViewMode_Changed(object sender, RoutedEventArgs e)
    {
        if (_updatingFolderViewButtons || !_folderTreeInitialized ||
            sender is not System.Windows.Controls.RadioButton { IsChecked: true } button)
            return;

        var flat = ReferenceEquals(button, FolderFlatViewRadio);
        if (_appearance.FlatFolderView == flat) return;
        if (flat)
        {
            // Flat is strictly a presentation; the real TreeView's
            // children, expansion and vertical offset remain untouched.
            SaveFolderTreeState();
            RefreshFlatFolderList();
        }
        _appearance.FlatFolderView = flat;
        if(_virtualFolderId is string collectionId&&FindVirtualFolderNode(flat?FlatFoldersTree:FoldersTree,collectionId) is { } collectionRow)
        {
            _syncingFolderSelection=true;
            try{collectionRow.IsSelected=true;}finally{_syncingFolderSelection=false;}
        }
        if(_virtualFavoriteFolder is long virtualId&&FindVirtualFavoriteNode(flat?FlatFoldersTree:FoldersTree,virtualId) is { } favoriteRow)
        {
            _syncingFolderSelection=true;
            try{favoriteRow.IsSelected=true;}finally{_syncingFolderSelection=false;}
        }
        _flatExplicitRevealIds.Clear();
        ApplyFolderViewVisibility();
        UpdateGalleryFolderVisibility();
        SaveAppearance();
    }

    private void SyncFolderViewModeButtons()
    {
        if (FolderTreeViewRadio is null || FolderFlatViewRadio is null)
            return;
        _updatingFolderViewButtons = true;
        try
        {
            FolderTreeViewRadio.IsChecked = !_appearance.FlatFolderView;
            FolderFlatViewRadio.IsChecked = _appearance.FlatFolderView;
            SyncVirtualDisplayButtons();
        }
        finally { _updatingFolderViewButtons = false; }
    }

    private void ApplyFolderViewVisibility()
    {
        if (FoldersTree is null || FlatFoldersTree is null) return;
        // Hidden (not Collapsed) keeps the actual tree's scroll extent and
        // pixel position measured while only the flat list receives clicks.
        bool register=PeopleRegisterVisible;
        FoldersTree.Visibility = register||_appearance.FlatFolderView ? Visibility.Hidden : Visibility.Visible;
        // Retain the flat collection, but remove its viewport from layout while inactive.
        FlatFoldersTree.Visibility = !register&&_appearance.FlatFolderView ? Visibility.Visible : Visibility.Collapsed;
        if(PeopleRegisterHost is not null)PeopleRegisterHost.Visibility=register?Visibility.Visible:Visibility.Collapsed;
        if(FolderSidebarHeader is not null)FolderSidebarHeader.Visibility=register?Visibility.Collapsed:Visibility.Visible;
        if(PeopleFolderSelectionRows is not null)PeopleFolderSelectionRows.Visibility=_peopleWorkspace&&!register?Visibility.Visible:Visibility.Collapsed;
    }

    private void UpdateFlatCollapsedPathsFromTree()
    {
        var collapsed = new List<string>();
        foreach (var root in FoldersTree.Items.OfType<TreeViewItem>())
            GatherCollapsedPaths(root, collapsed);
        _collapsedTreePathsForFlat = collapsed
            .Select(FolderExclusionRules.Normalize)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private void RefreshFlatFolderList()
    {
        if (FlatFoldersTree is null) return;
        UpdateFlatCollapsedPathsFromTree();
        var previousId = _activePhotoFolderId ?? ((FlatFoldersTree.SelectedItem as TreeViewItem)?.Tag
            is FolderTreeTag { PhotoFolderId: long selectedId }
                ? (long?)selectedId : null);
        var oldScroll = FindTreeScrollViewer(FlatFoldersTree)?.VerticalOffset;
        var roots = _dropTargetProjection
            .Where(root => !IsPendingFolderRemovalHidden(root.Folder.LocalPath)
                && !FolderExclusionRules.IsExcluded(root.Folder.LocalPath,
                    root.ExcludedPaths, root.IncludedPaths))
            .ToArray();
        var monitored = roots.Select(root => root.Folder.Id).ToHashSet();
        bool structureChanged=false;
        _syncingFolderSelection = true;
        try
        {
            structureChanged=PopulateFlatFolderList(monitored, roots);
            if(_virtualFolderId is string collectionId&&FindVirtualFolderNode(FlatFoldersTree,collectionId) is { } collectionRow)
                collectionRow.IsSelected=true;
            else if(_virtualFavoriteFolder is long favoriteId&&FindVirtualFavoriteNode(FlatFoldersTree,favoriteId) is { } favoriteRow)
                favoriteRow.IsSelected=true;
            else if (previousId is long id)
            {
                var selection = FlatFolderRows()
                    .FirstOrDefault(item =>
                        item.Tag is FolderTreeTag { PhotoFolderId: long folderId } &&
                        folderId == id);
                if(_virtualFavoriteFolder is long virtualId)
                    selection=FindVirtualFavoriteNode(FlatFoldersTree,virtualId)??selection;
                if (selection is not null) selection.IsSelected = true;
            }
        }
        finally { _syncingFolderSelection = false; }
        if (structureChanged && oldScroll is double offset && offset > 0)
            _ = Dispatcher.BeginInvoke(new Action(() =>
                FindTreeScrollViewer(FlatFoldersTree)?.ScrollToVerticalOffset(offset)),
                System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void FolderSidebarPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateSearchFolderToolbarWidth();
        LayoutFolderHeader();
    }

    private void LayoutFolderHeader()
    {
        if(FolderHeaderCaption is null||FolderHeaderButtons is null||FolderSidebarPanel.ActualWidth<=0)return;
        var available=new Size(double.PositiveInfinity,double.PositiveInfinity);
        FolderHeaderCaption.Measure(available);
        FolderHeaderButtons.Measure(available);
        bool wrap=FolderHeaderCaption.DesiredSize.Width+FolderHeaderButtons.DesiredSize.Width>FolderSidebarPanel.ActualWidth;
        // Keep the entire right-aligned tool group together even at the
        // minimum sidebar width; the folder total must never be clipped.
        FolderSidebarHeader.Height=wrap?54:34;
        FolderHeaderSecondRow.Height=new GridLength(wrap?30:0);
        Grid.SetColumnSpan(FolderHeaderCaption,wrap?2:1);
        Grid.SetRow(FolderHeaderButtons,wrap?1:0);
        Grid.SetColumn(FolderHeaderButtons,wrap?0:1);
        Grid.SetColumnSpan(FolderHeaderButtons,wrap?2:1);
    }

    private void UpdateSearchFolderToolbarWidth()
    {
        if (SearchFolderToolbarColumn is null || FolderSidebarPanel is null ||
            FolderViewModeChoices is null)
            return;
        var visible = FolderSidebarPanel.Visibility == Visibility.Visible;
        FolderViewModeChoices.Visibility = visible&&!PeopleRegisterVisible
            ? Visibility.Visible : Visibility.Collapsed;
        var width = visible && FolderSidebarPanel.ActualWidth > 0
            ? FolderSidebarPanel.ActualWidth
            : 190;
        double required=visible?270:210;
        if(WorkspaceModeTabs is not null)
        {
            // Reserve actual tab and mode-button widths, including their
            // margins, rather than allowing them to overlap at narrow panes.
            var unconstrained=new Size(double.PositiveInfinity,double.PositiveInfinity);
            WorkspaceModeTabs.Measure(unconstrained);
            FolderViewModeChoices.Measure(unconstrained);
            required=Math.Max(required,WorkspaceModeTabs.DesiredSize.Width+
                FolderViewModeChoices.DesiredSize.Width+4);
        }
        SearchFolderToolbarColumn.Width = new GridLength(Math.Max(required,width));
    }

    private bool PopulateFlatFolderList(
        HashSet<long> monitoredIds,
        IReadOnlyList<(MonitoredFolder Folder, IReadOnlyList<string> ExcludedPaths,
            IReadOnlyList<string> IncludedPaths)> roots)
    {
        _flatFolderDisplayNames.Clear();
        var catalog = _photoFolders.ToDictionary(folder => folder.Id);
        foreach (var (id, latest) in _liveFolderCountSummaries)
        {
            if (latest is null) catalog.Remove(id);
            else catalog[id] = latest;
        }
        var ownersById = roots.ToDictionary(root => root.Folder.Id);
        var folders = catalog.Values
            .Where(folder => folder.ImageCount > 0 &&
                monitoredIds.Contains(folder.MonitoredFolderId) &&
                !IsPendingFolderRemovalHidden(folder.LocalPath))
            .Where(folder =>
            {
                return ownersById.TryGetValue(folder.MonitoredFolderId, out var owner) &&
                    !FolderExclusionRules.IsExcluded(folder.LocalPath,
                        owner.ExcludedPaths, owner.IncludedPaths);
            })
            .Where(folder => !_appearance.HideCollapsedInFlatView ||
                !IsDescendantOfCollapsedPath(folder.LocalPath,
                    _collapsedTreePathsForFlat))
            .ToArray();

        var duplicateNames = folders.GroupBy(folder =>
            Path.GetFileName(Path.TrimEndingDirectorySeparator(folder.LocalPath)),
            StringComparer.CurrentCultureIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.CurrentCultureIgnoreCase);

        var existing=FlatFoldersTree.Items.OfType<TreeViewItem>().ToArray();
        var physicalRows=FlatFolderRows().Where(row=>row.Tag is FolderTreeTag {PhotoFolderId:not null})
            .ToDictionary(row=>((FolderTreeTag)row.Tag).PhotoFolderId!.Value);
        var virtualRows=existing.Where(row=>row.Tag is VirtualFavoriteTag)
            .ToDictionary(row=>((VirtualFavoriteTag)row.Tag).SourceId);
        var desired=new List<TreeViewItem>();
        TreeViewItem VirtualRow(long id,string name,string header)
        {
            if(!virtualRows.TryGetValue(id,out var row)||row.Tag is not VirtualFavoriteTag tag||tag.Name!=name)
                row=CreateVirtualFavoriteRow(id,name);
            var caption=VirtualFolderHeader(header,_virtualFavoriteCounts.GetValueOrDefault(id));
            if(!Equals(row.Header,caption))row.Header=caption;
            return row;
        }
        foreach (var folder in folders
            .OrderBy(folder => Path.GetFileName(
                Path.TrimEndingDirectorySeparator(folder.LocalPath)),
                StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(folder => folder.LocalPath,
                StringComparer.CurrentCultureIgnoreCase))
        {
            var name = Path.GetFileName(
                Path.TrimEndingDirectorySeparator(folder.LocalPath));
            if (string.IsNullOrWhiteSpace(name)) name = folder.LocalPath;
            var label = duplicateNames.Contains(name)
                ? name + " — " + Path.GetDirectoryName(
                    Path.TrimEndingDirectorySeparator(folder.LocalPath))
                : name;
            _flatFolderDisplayNames[folder.LocalPath] = label;
            if(!physicalRows.TryGetValue(folder.Id,out var item)||
               item.Tag is not FolderTreeTag tag||tag.FullPath!=folder.LocalPath)
            {
                item=new TreeViewItem{Tag=CreateFolderTreeTag(folder.LocalPath,folder.Id),AllowDrop=true};
                ToolTipService.SetIsEnabled(item,false);
            }
            if(item.Tag is FolderTreeTag favoriteTag)favoriteTag.IsFavorite=IsPhysicalFavoritePath(folder.LocalPath);
            var header=$"{label} ({(_matchingFolderCounts is not null?_matchingFolderCounts.GetValueOrDefault(folder.Id):folder.ImageCount):N0})";
            if(!Equals(item.Header,header))item.Header=header;
            item.Visibility=_matchingFolderCounts is not null&&_peopleWorkspace&&_matchingFolderCounts.GetValueOrDefault(folder.Id)==0?Visibility.Collapsed:Visibility.Visible;
            desired.Add(item);
            if(_appearance.VirtualFoldersEnabled&&_favoriteFolders.TryGetValue(folder.Id,out var definition)&&definition.Mode=="Virtual"&&!_appearance.VirtualAlbumPlacements.ContainsKey("favorite:"+folder.Id)&&definition.Placement!="Custom")
            {
                var favoriteName=definition.DisplayName;
                desired.Add(VirtualRow(folder.Id,favoriteName,favoriteName));
            }
        }
        foreach(var group in _favoriteFolders.Values
            .Where(f=>_appearance.VirtualFoldersEnabled&&f.Mode=="Virtual"&&!_appearance.VirtualAlbumPlacements.ContainsKey("favorite:"+f.SourceId)&&f.Placement=="Custom"&&f.CustomRoot is not null&&f.TargetPath is not null)
            .GroupBy(f=>f.CustomRoot!,StringComparer.OrdinalIgnoreCase)
            .OrderBy(g=>g.Key,StringComparer.CurrentCultureIgnoreCase))
            foreach(var definition in group.OrderBy(f=>f.TargetPath,StringComparer.CurrentCultureIgnoreCase))
            {
                var name=Path.GetFileName(definition.TargetPath!)!;
                desired.Add(VirtualRow(definition.SourceId,name,name+" — "+group.Key));
            }
        if(_appearance.VirtualFoldersEnabled)
            InsertFlatVirtualAlbums(desired);
        // The flat view still lists individual photo folders, but the
        // converted physical paths share a single top-level collection.
        var convertedChildren=desired.Where(row=>row.Tag is FolderTreeTag tag&&IsConvertedVirtualFolder(tag.FullPath)).ToArray();
        var convertedRoot=existing.FirstOrDefault(row=>row.Tag is FolderTreeTag tag&&IsConvertedVirtualFolderRoot(tag.FullPath));
        bool convertedChanged=false;
        if(convertedChildren.Length>0)
        {
            convertedRoot??=new TreeViewItem{Tag=CreateFolderTreeTag(ConvertedVirtualFolderRoot,null),
                Header=UiLanguage.T("Konvertierte virtuelle Ordner"),IsExpanded=true,AllowDrop=true};
            if(!convertedRoot.Items.OfType<TreeViewItem>().SequenceEqual(convertedChildren))
            {
                convertedChanged=true;
                convertedRoot.Items.Clear();
                foreach(var child in convertedChildren)
                {
                    if(FlatFoldersTree.Items.Contains(child))FlatFoldersTree.Items.Remove(child);
                    convertedRoot.Items.Add(child);
                }
            }
            foreach(var child in convertedChildren)desired.Remove(child);
            desired.Insert(0,convertedRoot);
        }
        var shortcuts=BuildFavoriteShortcutRoot(existing.FirstOrDefault(row=>row.Tag is FavoriteShortcutsRootTag),BindFavoriteProjection(FlatFoldersTree,desired));
        if(shortcuts is not null)desired.Insert(convertedChildren.Length>0?1:0,shortcuts);
        InsertFolderSectionDivider(desired,existing.FirstOrDefault(row=>row.Tag is FolderSectionDividerTag));
        if(existing.SequenceEqual(desired))return convertedChanged;
        var keep=desired.ToHashSet();
        var present=existing.ToHashSet();
        for(int i=FlatFoldersTree.Items.Count-1;i>=0;i--)
            if(FlatFoldersTree.Items[i] is TreeViewItem row&&!keep.Contains(row))FlatFoldersTree.Items.RemoveAt(i);
        for(int i=0;i<desired.Count;i++)
        {
            if(i<FlatFoldersTree.Items.Count&&ReferenceEquals(FlatFoldersTree.Items[i],desired[i]))continue;
            if(present.Contains(desired[i]))FlatFoldersTree.Items.Remove(desired[i]);
            FlatFoldersTree.Items.Insert(i,desired[i]);
        }
        return true;
    }

    private IEnumerable<TreeViewItem> FlatFolderRows()
    {
        foreach(var row in FlatFoldersTree.Items.OfType<TreeViewItem>())
        {
            yield return row;
            if(row.Tag is FolderTreeTag tag&&IsConvertedVirtualFolderRoot(tag.FullPath))
                foreach(var child in row.Items.OfType<TreeViewItem>())yield return child;
        }
    }

    private void RefreshFlatFolderCounts()
    {
        var catalog = _photoFolders.ToDictionary(folder => folder.Id);
        foreach (var (id, latest) in _liveFolderCountSummaries)
        {
            if (latest is null) catalog.Remove(id);
            else catalog[id] = latest;
        }
        foreach (var item in FlatFolderRows())
        {
            if (item.Tag is not FolderTreeTag { PhotoFolderId: long id } tag ||
                !catalog.TryGetValue(id, out var folder)) continue;
            var label = _flatFolderDisplayNames.GetValueOrDefault(tag.FullPath);
            if (label is null) continue;
            var expected = $"{label} ({(_matchingFolderCounts is not null?_matchingFolderCounts.GetValueOrDefault(id):folder.ImageCount):N0})";
            if (!string.Equals(item.Header as string, expected,
                    StringComparison.Ordinal))
                item.Header = expected;
        }
    }
}
