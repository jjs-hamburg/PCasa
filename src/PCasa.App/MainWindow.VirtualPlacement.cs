using System.Windows;
using System.Windows.Controls;
using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private bool GroupVirtualFolders => _appearance.VirtualFolderDisplayMode is "Top" or "Bottom";

    private void SyncVirtualDisplayButtons()
    {
        if(VirtualDisplayModes is null)return;
        VirtualDisplayModes.Visibility=_appearance.VirtualFoldersEnabled?Visibility.Visible:Visibility.Collapsed;
        VirtualDisplayTop.Tag=_appearance.VirtualFolderDisplayMode=="Top"?"Active":null;
        VirtualDisplayFree.Tag=!GroupVirtualFolders?"Active":null;
        VirtualDisplayBottom.Tag=_appearance.VirtualFolderDisplayMode=="Bottom"?"Active":null;
        LayoutFolderHeader();
    }

    private async void VirtualDisplayMode_Click(object sender,RoutedEventArgs e)
    {
        var mode=ReferenceEquals(sender,VirtualDisplayTop)?"Top":ReferenceEquals(sender,VirtualDisplayBottom)?"Bottom":"Free";
        if(!_appearance.VirtualFoldersEnabled||_appearance.VirtualFolderDisplayMode==mode)return;
        var folder=_virtualFolderId;
        var favorite=_virtualFavoriteFolder;
        _appearance.VirtualFolderDisplayMode=mode;
        SaveAppearance();
        RefreshFolderTree(preserveGalleryAnchor:true);
        try
        {
            await ApplyTagFilterAsync(scrollToTop:false);
            var tree=_appearance.FlatFolderView?FlatFoldersTree:FoldersTree;
            var row=folder is not null?FindVirtualFolderNode(tree,folder):
                favorite is long id?FindVirtualFavoriteNode(tree,id):null;
            if(row is null||(folder!=_virtualFolderId||favorite!=_virtualFavoriteFolder))return;
            _syncingFolderSelection=true;
            try
            {
                FolderTreeNavigation.ExpandAncestors(tree,row);
                row.IsSelected=true;tree.UpdateLayout();row.BringIntoView();
                if(folder is not null)ScrollToVirtualFolderTree(row);
                else if(favorite is long source)ScrollToVirtualGallerySection("favorite:"+source);
            }
            finally{_syncingFolderSelection=false;}
        }
        catch(OperationCanceledException){}
        catch(Exception ex){ShowFileActionError(ex);}
    }

    private sealed record VirtualPlacementContainerTag(string Path);
    private long NextVirtualOrder()=>_appearance.VirtualAlbumPlacements.Values.Select(p=>p.Order).DefaultIfEmpty(0).Max()+1;
    private void PruneVirtualPlacements(VirtualFolderRepository.Folder[] folders)
    {
        var ids=folders.Select(f=>f.Id).Concat(_favoriteFolders.Values.Where(f=>f.Mode=="Virtual").Select(f=>"favorite:"+f.SourceId)).ToHashSet(StringComparer.Ordinal);
        foreach(var id in _appearance.VirtualAlbumPlacements.Keys.Where(id=>!ids.Contains(id)).ToArray())
            _appearance.VirtualAlbumPlacements.Remove(id);
        SaveAppearance();
    }

    private void RemoveGeneralVirtualRows(ItemsControl parent)
    {
        foreach(var row in parent.Items.OfType<TreeViewItem>().ToArray())
        {
            if(row.Tag is VirtualFolderTag or VirtualPlacementContainerTag||row.Tag is VirtualFavoriteTag favorite&&(_appearance.VirtualAlbumPlacements.ContainsKey("favorite:"+favorite.SourceId)))parent.Items.Remove(row);
            else RemoveGeneralVirtualRows(row);
        }
    }

    private void PlaceVirtualRoot(TreeView tree,VirtualFolderRepository.Folder[]? folders=null)
    {
        var divider=tree.Items.OfType<TreeViewItem>().FirstOrDefault(r=>r.Tag is FolderSectionDividerTag);
        if(divider is not null)tree.Items.Remove(divider);
        PlaceVirtualRootCore(tree,folders);
        var converted=tree.Items.OfType<TreeViewItem>().FirstOrDefault(row=>row.Tag is FolderTreeTag tag&&IsConvertedVirtualFolderRoot(tag.FullPath));
        if(converted is not null&&tree.Items.IndexOf(converted)>0)
        {tree.Items.Remove(converted);tree.Items.Insert(0,converted);}
        PlaceFavoriteShortcuts(tree);
        UpdateFolderSectionDivider(tree);
    }

    private void PlaceVirtualRootCore(TreeView tree,VirtualFolderRepository.Folder[]? folders)
    {
        if(!_appearance.VirtualFoldersEnabled)return;
        var root=BuildVirtualTree(folders);
        var placed=GroupVirtualFolders?new List<(TreeViewItem Row,VirtualAlbumPlacement Placement)>():DetachPlacedAlbums(root);
        if(GroupVirtualFolders)tree.Items.Insert(_appearance.VirtualFolderDisplayMode=="Top"?0:tree.Items.Count,root);
        else if(root.HasItems||!_virtualHasFolders)PlaceLegacyVirtualRoot(tree,root);
        AddPlacedFavorites(placed);
        var paths=_photoFolders.ToDictionary(f=>f.Id,f=>f.LocalPath);
        var containers=new Dictionary<string,TreeViewItem>(StringComparer.OrdinalIgnoreCase);
        foreach(var (row,placement) in placed.OrderBy(p=>p.Placement.Order))
        {
            var path=placement.ResolvePath(paths);
            var anchor=path is null?null:FindFolderTreeItemByPath(tree,path);
            if(anchor is not null)
            {
                if(placement.Kind=="Child"&&!ReferenceEquals(tree,FlatFoldersTree))
                {anchor.Items.Add(row);continue;}
                if(FindTreeRowParent(tree,anchor) is { } parent)
                {
                    int index=parent.Items.IndexOf(anchor)+(placement.Kind=="Before"?0:1);
                    // Preserve order for multiple albums at the same gap.
                    while(index<parent.Items.Count&&parent.Items[index] is TreeViewItem sibling&&VirtualPlacementKey(sibling) is string other&&
                        _appearance.VirtualAlbumPlacements.TryGetValue(other,out var otherPlacement)&&
                        otherPlacement.Kind==placement.Kind&&string.Equals(otherPlacement.ResolvePath(paths),path,StringComparison.OrdinalIgnoreCase))index++;
                    parent.Items.Insert(index,row);continue;
                }
            }
            if(placement.Kind=="Child"&&!string.IsNullOrWhiteSpace(path)&&!ReferenceEquals(tree,FlatFoldersTree))
            {
                if(!containers.TryGetValue(path,out var container))
                {
                    container=new TreeViewItem{Tag=new VirtualPlacementContainerTag(path),Header=path,
                        HeaderTemplate=(DataTemplate)FindResource("VirtualFolderHeaderTemplate"),IsExpanded=true};
                    containers[path]=container;tree.Items.Add(container);
                }
                container.Items.Add(row);
            }
            else tree.Items.Add(row);
        }
        if(_appearance.VirtualFolderDisplayMode=="Bottom"&&tree.Items.IndexOf(root)!=tree.Items.Count-1)
        {tree.Items.Remove(root);tree.Items.Add(root);}
    }

    private List<(TreeViewItem Row,VirtualAlbumPlacement Placement)> DetachPlacedAlbums(TreeViewItem root)
    {
        var result=new List<(TreeViewItem,VirtualAlbumPlacement)>();
        foreach(var row in root.Items.OfType<TreeViewItem>().ToArray())
        {
            var id=((VirtualFolderTag)row.Tag).Id;
            if(!_appearance.VirtualAlbumPlacements.TryGetValue(id,out var placement)||placement.Kind=="Legacy")continue;
            root.Items.Remove(row);result.Add((row,placement));
        }
        return result.OrderBy(p=>p.Item2.Order).ToList();
    }

    private void InsertFlatVirtualAlbums(List<TreeViewItem> desired)
    {
        var existing=FlatFoldersTree.Items.OfType<TreeViewItem>().Where(row=>VirtualPlacementKey(row) is not null)
            .ToDictionary(row=>VirtualPlacementKey(row)!,StringComparer.Ordinal);
        bool Same(TreeViewItem a,TreeViewItem b)=>Equals(a.Tag,b.Tag)&&a.Items.Count==b.Items.Count&&
            a.Items.OfType<TreeViewItem>().Zip(b.Items.OfType<TreeViewItem>()).All(pair=>Same(pair.First,pair.Second));
        TreeViewItem Stable(TreeViewItem row)=>existing.TryGetValue(VirtualPlacementKey(row)!,out var previous)&&Same(previous,row)?previous:row;
        var root=BuildVirtualTree();
        var placed=GroupVirtualFolders?new List<(TreeViewItem Row,VirtualAlbumPlacement Placement)>():DetachPlacedAlbums(root);
        root=Stable(root);
        if(GroupVirtualFolders)desired.Insert(_appearance.VirtualFolderDisplayMode=="Top"?0:desired.Count,root);
        else if(root.HasItems||!_virtualHasFolders)desired.Insert(FlatVirtualRootIndex(desired),root);
        AddPlacedFavorites(placed);
        var paths=_photoFolders.ToDictionary(f=>f.Id,f=>f.LocalPath);
        foreach(var (row,placement) in placed.OrderBy(p=>p.Placement.Order))
        {
            var path=placement.ResolvePath(paths);
            int index=desired.FindIndex(item=>item.Tag is FolderTreeTag tag&&string.Equals(tag.FullPath,path,StringComparison.OrdinalIgnoreCase));
            if(index<0){desired.Add(Stable(row));continue;}
            if(placement.Kind!="Before")index++;
            while(index<desired.Count&&VirtualPlacementKey(desired[index]) is string sibling&&
                _appearance.VirtualAlbumPlacements.TryGetValue(sibling,out var p)&&
                p.Kind==placement.Kind&&string.Equals(p.ResolvePath(paths),path,StringComparison.OrdinalIgnoreCase))index++;
            desired.Insert(index,Stable(row));
        }
        if(_appearance.VirtualFolderDisplayMode=="Bottom"&&desired.IndexOf(root)!=desired.Count-1)
        {desired.Remove(root);desired.Add(root);}
    }

    private static string? VirtualPlacementKey(TreeViewItem row)=>row.Tag switch
    {VirtualFolderTag folder=>folder.Id,VirtualFavoriteTag favorite=>"favorite:"+favorite.SourceId,_=>null};

    private void AddPlacedFavorites(List<(TreeViewItem Row,VirtualAlbumPlacement Placement)> placed)
    {
        foreach(var definition in _favoriteFolders.Values.Where(f=>f.Mode=="Virtual"))
        {
            if(!_appearance.VirtualAlbumPlacements.TryGetValue("favorite:"+definition.SourceId,out var position))continue;
            var name=definition.DisplayName;
            if(string.IsNullOrEmpty(name))continue;
            placed.Add((CreateVirtualFavoriteRow(definition.SourceId,name),position));
        }
    }

    private bool TryIndividualVirtualPlacement(TreeView tree,TreeViewItem? hit,DragEventArgs e,bool drop)
    {
        if(e.Data.GetData(VirtualFolderDragFormat) is not string source||
            GroupVirtualFolders&&(!source.StartsWith("favorite:",StringComparison.Ordinal)||hit?.Tag is VirtualFolderTag)||
            hit?.Template?.FindName("PART_Header",hit) is not FrameworkElement header)return false;
        var gap=VirtualRootGapPlacement(e.GetPosition(header).Y,header.ActualHeight,hit.IsExpanded&&hit.HasItems);
        if(hit.Tag is FolderTreeTag&&gap is null&&WorkspaceWindows.Any(window=>window._virtualFolderShellDragActive))
        {ClearVirtualRootInsertion();return false;}
        if(hit.Tag is not FolderTreeTag&&!(VirtualPlacementKey(hit) is {Length:>0}&&gap is not null))
        {ClearVirtualRootInsertion();return false;}
        e.Handled=true;e.Effects=DragDropEffects.None;
        if(FaceFileOperationsBlocked||!_appearance.VirtualFoldersEnabled||VirtualPlacementKey(hit)==source)
        {ClearVirtualRootInsertion();return true;}
        if(gap is not null)ShowVirtualRootInsertion(header,gap=="Before");else ClearVirtualRootInsertion();
        HighlightDropFolder(gap is null?hit:null);
        bool copy=e.KeyStates.HasFlag(DragDropKeyStates.ControlKey)&&!source.StartsWith("favorite:",StringComparison.Ordinal);
        e.Effects=copy?DragDropEffects.Copy:DragDropEffects.Move;
        if(!drop)return true;
        ClearVirtualRootInsertion();HighlightDropFolder(null);
        if(WorkspaceWindows.FirstOrDefault(window=>window._virtualFolderShellDragActive) is { } owner)
            owner._virtualFolderInternalDropAccepted=true;
        if(hit.Tag is FolderTreeTag physical)
            _=PlaceAlbumAsync(source,new VirtualAlbumPlacement(gap??"Child",physical.FullPath,physical.PhotoFolderId,NextVirtualOrder()),null,null,false,copy);
        else if(VirtualPlacementKey(hit) is string target)
            _=PlaceAlbumAsync(source,null,target,gap=="Before",true,copy);
        return true;
    }

    private async Task PlaceAlbumAsync(string source,VirtualAlbumPlacement? position,string? relative,bool? before,bool reorder,bool copy)
    {
        try
        {
            var repo=new VirtualFolderRepository(_database);
            var folders=await Task.Run(repo.ReadFolders);
            bool favoriteSource=source.StartsWith("favorite:",StringComparison.Ordinal);
            bool favoriteTarget=relative?.StartsWith("favorite:",StringComparison.Ordinal)==true;
            var target=relative is null||favoriteTarget?null:folders.Single(f=>f.Id==relative);
            var parent=target?.ParentId;
            if(favoriteSource&&parent is not null)throw new InvalidOperationException(UiLanguage.T("Favoritenordner sind eigenständige virtuelle Ordner."));
            if(!favoriteSource)
            {
                if(copy)source=await Task.Run(()=>repo.Copy(source,parent));
                else await Task.Run(()=>repo.Move(source,parent));
            }
            if(reorder&&relative is not null)
            {
                var targetPlacement=_appearance.VirtualAlbumPlacements.GetValueOrDefault(relative);
                if(targetPlacement is null&&favoriteTarget&&long.TryParse(relative[9..],out var favoriteId)&&_favoriteFolders.TryGetValue(favoriteId,out var favorite))
                    targetPlacement=new(favorite.Placement=="Parallel"?"After":"Child",favorite.CustomRoot??favorite.SourcePath,favorite.Placement=="Custom"?null:favorite.SourceId);
                targetPlacement??=new();
                // A favorite is always a separate reference collection.
                // Relative positioning beside an unplaced legacy album uses
                // the legacy root anchor, without changing its memberships.
                if(favoriteSource&&targetPlacement.Kind=="Legacy")
                    targetPlacement=new(_appearance.VirtualFolderAnchorPlacement,_appearance.VirtualFolderAnchorPath);
                var siblings=folders.Where(f=>f.ParentId==parent&&f.Id!=source).Select(f=>f.Id)
                    .Concat(parent is null?_favoriteFolders.Values.Where(f=>f.Mode=="Virtual").Select(f=>"favorite:"+f.SourceId):Enumerable.Empty<string>())
                    .Where(id=>id!=source)
                    .Where(id=>{var p=_appearance.VirtualAlbumPlacements.GetValueOrDefault(id)??new();return p.Kind==targetPlacement.Kind&&p.AnchorId==targetPlacement.AnchorId&&p.AnchorPath==targetPlacement.AnchorPath;})
                    .OrderBy(id=>_appearance.VirtualAlbumPlacements.GetValueOrDefault(id)?.Order??0).ThenBy(id=>folders.FirstOrDefault(f=>f.Id==id)?.Name??id,StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
                if(!siblings.Contains(relative))siblings.Add(relative);
                var index=siblings.IndexOf(relative);
                siblings.Insert(index+(before==true?0:1),source);
                for(int i=0;i<siblings.Count;i++)_appearance.VirtualAlbumPlacements[siblings[i]]=targetPlacement with {Order=i+1};
            }
            else if(position is not null)_appearance.VirtualAlbumPlacements[source]=position;
            SaveAppearance();
            RebuildVirtualTrees();
            await ApplyTagFilterAsync(scrollToTop:false);
        }
        catch(Exception ex){ShowFileActionError(ex);}
    }

    private async void CreateVirtualFolderContext_Click(object sender,RoutedEventArgs e)
    {
        if(_appearance.VirtualFoldersEnabled&&!FaceFileOperationsBlocked&&ContextFolder() is { } physical)
            await CreateVirtualFolderAsync("",physical);
    }
}
