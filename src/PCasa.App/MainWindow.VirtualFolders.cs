using System.IO;
using System.Text.Json;
using System.Security.Cryptography;
using System.Windows;
using PCasa.App.Services;
using PCasa.App.Models;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Documents;
using System.Windows.Media;
using PCasa.App.Data;

namespace PCasa.App;

public partial class MainWindow
{
    private sealed record VirtualFolderTag(string Id,string Name);
    private string? _virtualFolderId;
    private bool VirtualCollectionActive => _virtualFolderId is not null || _virtualFavoriteFolder is not null;
    private const string VirtualImageDragFormat="PCasa.VirtualImageIds";
    private const string VirtualFolderDragFormat="PCasa.VirtualFolderId";
    private const string VirtualFolderCutFormat="PCasa.VirtualFolderCut";
    private const string VirtualRootDragFormat="PCasa.VirtualRootPlacement";
    private long _virtualCountVersion;
    private Dictionary<string,int> _virtualFolderCounts=new(StringComparer.Ordinal);
    private Dictionary<long,int> _virtualFavoriteCounts=new();
    private bool _virtualCountRunning,_virtualCountRequested;
    private bool _virtualHasFolders;
    private readonly HashSet<string> _expandedVirtualFolders=new(StringComparer.Ordinal);

    private TreeViewItem BuildVirtualTree(VirtualFolderRepository.Folder[]? folders=null)
    {
        folders??=new VirtualFolderRepository(_database).ReadFolders();
        _virtualHasFolders=folders.Length>0;
        var children=folders.ToLookup(f=>f.ParentId??"");
        TreeViewItem Build(string id,string name)
        {
            var row=new TreeViewItem{Tag=new VirtualFolderTag(id,name),Header=VirtualFolderHeader(name,_virtualFolderCounts.GetValueOrDefault(id)),AllowDrop=true,
                HeaderTemplate=(DataTemplate)FindResource("VirtualFolderHeaderTemplate"),
                IsExpanded=id.Length==0||_expandedVirtualFolders.Contains(id)};
            var menu=new ContextMenu();
            var add=new MenuItem{Header=UiLanguage.T("Neuer virtueller Ordner")};
            add.Click+=async (_,_)=>await CreateVirtualFolderAsync(id);
            menu.Items.Add(add);
            if(id.Length>0)
            {
                var rename=new MenuItem{Header=UiLanguage.T("Umbenennen")};
                rename.Click+=(_,_)=>{if(FindFolderRenameLabel(row) is { } label)BeginFolderInlineRename(row,label);};
                menu.Items.Add(rename);
                var convert=new MenuItem{Header=UiLanguage.T("In physischen Ordner umwandeln")};
                convert.Click+=async (_,_)=>await AdmitVirtualExportAsync(id,ConvertedVirtualFolderRoot,true);
                menu.Items.Add(WorkspaceFolderMenuItem(row.Tag));
                menu.Items.Add(convert);
                var remove=new MenuItem{Header=UiLanguage.T("Virtuellen Ordner entfernen")};
                remove.Click+=async (_,_)=>await DeleteVirtualFolderAsync(id);
                menu.Items.Add(remove);
            }
            {
                Point start=default;bool pressed=false;
                row.PreviewMouseLeftButtonDown+=(_,e)=>
                {
                    if(FindInlineRenameAncestor<TreeViewItem>(e.OriginalSource as DependencyObject)!=row||
                       FindInlineRenameAncestor<TextBox>(e.OriginalSource as DependencyObject)!=null||
                       FindInlineRenameAncestor<System.Windows.Controls.Primitives.ToggleButton>(e.OriginalSource as DependencyObject)!=null)return;
                    start=e.GetPosition(row);pressed=true;
                };
                row.PreviewMouseLeftButtonUp+=(_,_)=>pressed=false;
                row.PreviewMouseMove+=async (_,e)=>
                {
                    if(!pressed||e.LeftButton!=MouseButtonState.Pressed||FaceFileOperationsBlocked)return;
                    var point=e.GetPosition(row);
                    if(Math.Abs(point.X-start.X)<SystemParameters.MinimumHorizontalDragDistance&&
                       Math.Abs(point.Y-start.Y)<SystemParameters.MinimumVerticalDragDistance)return;
                    pressed=false;e.Handled=true;
                    ResetFolderRenameGesture();
                    if(id.Length==0&&GroupVirtualFolders)return;
                    if(id.Length==0)
                    {
                        try{DragDrop.DoDragDrop(row,new DataObject(VirtualRootDragFormat,true),DragDropEffects.Move);}
                        finally{ClearWorkspaceVirtualDrag();}
                    }
                    else await DragVirtualFolderAsync(row,id);
                };
            }
            menu.Items.Add(new Separator());
            if(id.Length>0)
            {
                foreach(bool cut in new[]{true,false})
                {
                    var item=new MenuItem{Header=UiLanguage.T(cut?"Ausschneiden":"Kopieren")};
                    item.Click+=(_,_)=>CopyVirtualFolderToClipboard(id,cut);
                    menu.Items.Add(item);
                }
            }
            var paste=new MenuItem{Header=UiLanguage.T("Einfügen")};
            paste.Click+=async (_,_)=>await PasteVirtualFolderAsync(id);
            menu.Items.Add(paste);
            menu.Opened+=(_,_)=>paste.IsEnabled=!FaceFileOperationsBlocked&&ReadVirtualFolderClipboard() is { } clip&&clip.Id!=id;
            row.ContextMenu=menu;
            row.Expanded+=(_,e)=>{if(ReferenceEquals(e.Source,row)){_expandedVirtualFolders.Add(id);if(_browseInitialized&&!_syncingFolderSelection&&!_rebuildingFolderTree)UpdateGalleryFolderVisibility();}};
            row.Collapsed+=(_,e)=>{if(ReferenceEquals(e.Source,row)){_expandedVirtualFolders.Remove(id);if(_browseInitialized&&!_syncingFolderSelection&&!_rebuildingFolderTree)UpdateGalleryFolderVisibility();}};
            foreach(var child in children[id].OrderBy(f=>_appearance.VirtualAlbumPlacements.GetValueOrDefault(f.Id)?.Order??0).ThenBy(f=>f.Name,StringComparer.CurrentCultureIgnoreCase))row.Items.Add(Build(child.Id,child.Name));
            return row;
        }
        return Build("",UiLanguage.T("Virtuelle Ordner"));
    }

    private bool _virtualFolderShellDragActive;
    private bool _virtualFolderInternalDropAccepted;

    // Explorer receives a real directory containing independent verified copies,
    // never a list of original paths or links to the originals. The same plan
    // as the durable internal conversion supplies hierarchy and collision names.
    private async Task DragVirtualFolderAsync(TreeViewItem row,string id)
    {
        if(WorkspaceWindows.Any(window=>window._virtualFolderShellDragActive)||FaceFileOperationsBlocked)return;
        _virtualFolderShellDragActive=true;
        _virtualFolderInternalDropAccepted=false;
        var root=Path.Combine(FavoriteExportRoot,Guid.NewGuid().ToString("N"));
        var staged=Path.Combine(root,row.Tag switch {VirtualFolderTag folder=>folder.Name,VirtualFavoriteTag favorite=>favorite.Name,_=>throw new InvalidOperationException("Invalid virtual album.")});
        VirtualFolderRepository.Plan? plan=null;
        bool handedToShell=false;
        try
        {
            var repo=new VirtualFolderRepository(_database);
            // Create only an empty directory for native Shell identity.
            // The private PCasa drag format remains usable even when an
            // original is offline; no image is copied for internal moves.
            ExpireFavoriteExports();
            FolderTreeCopyService.EnsureUnlinkedDirectory(staged);
            var data=new DataObject(VirtualFolderDragFormat,id);
            using var shell=new ShellFolderDrag(staged,data,()=>
            {
                try
                {
                    var snapshot=repo.ReadPlan(id);
                    if(!string.Equals(snapshot.Folders.Single(f=>f.Id==id).Name,Path.GetFileName(staged),StringComparison.Ordinal))
                        throw new IOException("Virtual folder was renamed during dragging.");
                    var relative=VirtualExportDirectories(id,snapshot);
                    foreach(var folder in snapshot.Folders)
                        Directory.CreateDirectory(Path.Combine(staged,relative[folder.Id]));
                    foreach(var entry in snapshot.Entries)
                    {
                        var source=repo.ImagePath(entry.ImageId);
                        var destination=Path.Combine(staged,entry.RelativeDirectory,entry.FileName);
                        using var pair=SourceFileLocks.EnterPair(source,destination,CancellationToken.None);
                        FolderTreeCopyService.CopyVerifiedFile(source,destination,"virtual-shell:"+id,CancellationToken.None);
                    }
                    plan=snapshot;
                    handedToShell=true;
                }
                catch(Exception ex){PCasaDiagnostics.Write("VirtualFolder.ShellPreparation",ex);throw;}
            });
            // The Alpha.283 transport and deferred preparation stay intact.
            // Feedback is owned by the drag source only.
            row.GiveFeedback+=VirtualFolderDragFeedback.Show;
            try
            {
                using(_scheduler.BeginNativeDragInteraction())
                    DragDrop.DoDragDrop(row,shell.Data,DragDropEffects.Copy|DragDropEffects.Move);
            }
            finally{row.GiveFeedback-=VirtualFolderDragFeedback.Show;}
            if(_virtualFolderInternalDropAccepted){handedToShell=false;return;}
            // Optimized Explorer moves may return NONE from DoDragDrop. Only
            // the logical shell receipt AND complete disappearance of the
            // staged directory authorize removing virtual assignments.
            if(plan is not null&&shell.ConfirmedMove && await Task.Run(()=>SourceFilePresence.Probe(staged)==FilePresence.ConfirmedMissing))
            {
                if(!await Task.Run(()=>repo.DeleteIfUnchanged(id,plan)))
                    throw new IOException("Virtual folder changed during copying; the virtual folder was retained.");
                if(_virtualFolderId is string current&&!repo.ReadFolders().Any(f=>f.Id==current))_virtualFolderId="";
                if(id.StartsWith("favorite:",StringComparison.Ordinal))
                {await ReloadWorkspaceFavoriteFoldersAsync();ClearVirtualFavoriteScope();RefreshFolderTree(preserveGalleryAnchor:true);}
                else RebuildVirtualTrees();
                await ApplyTagFilterAsync();
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex){if(!_shutdownStarted)ShowFileActionError(ex);}
        finally
        {
            _virtualFolderShellDragActive=false;
            ClearWorkspaceVirtualDrag();
            // Explorer may consume a successful copy after OLE returns.
            // Use the existing expiring staging root instead of removing its
            // contents while the native target might still be reading them.
            if(!handedToShell)
                _=Task.Run(()=>{try{if(Directory.Exists(root))Directory.Delete(root,true);}catch(IOException){}catch(UnauthorizedAccessException){}});
        }
    }

    private static string VirtualFolderHeader(string name,int count)=>count>0?$"{name} ({count:N0})":name;

    private static (ItemsControl Parent,TreeViewItem Row)? FindVirtualRoot(ItemsControl parent)
    {
        foreach(var row in parent.Items.OfType<TreeViewItem>())
        {
            if(row.Tag is VirtualFolderTag {Id:""})return (parent,row);
            if(row.Tag is FolderTreeTag&&FindVirtualRoot(row) is { } nested)return nested;
        }
        return null;
    }

    private static ItemsControl? FindTreeRowParent(ItemsControl parent,TreeViewItem target)
    {
        foreach(var row in parent.Items.OfType<TreeViewItem>())
        {
            if(ReferenceEquals(row,target))return parent;
            if(FindTreeRowParent(row,target) is { } found)return found;
        }
        return null;
    }

    // Only the presentation row is inserted/reparented. The anchor is a
    // stored catalog path; it is never probed on the filesystem.
    private void PlaceLegacyVirtualRoot(TreeView tree,TreeViewItem root)
    {
        if(_appearance.VirtualFolderPosition=="Top"||(_appearance.VirtualFolderPosition=="Free"&&
            string.IsNullOrEmpty(_appearance.VirtualFolderAnchorPath)&&_appearance.VirtualFolderAnchorPlacement=="Before"))
        {tree.Items.Insert(0,root);return;}
        if(_appearance.VirtualFolderPosition=="Free"&&!string.IsNullOrEmpty(_appearance.VirtualFolderAnchorPath)&&
            (ReferenceEquals(tree,FlatFoldersTree)||!IsPathKnownOffline(_appearance.VirtualFolderAnchorPath))&&
            FindFolderTreeItemByPath(tree,_appearance.VirtualFolderAnchorPath) is { } anchor)
        {
            // Older "Child" anchors are now rendered in the gap after the
            // physical row, just like the flat projection. Never create a
            // child-drop placement again.
            if(FindTreeRowParent(tree,anchor) is { } parent)
            {
                int index=parent.Items.IndexOf(anchor);
                parent.Items.Insert(index+(_appearance.VirtualFolderAnchorPlacement=="Before"?0:1),root);return;
            }
        }
        // Keep the saved anchor even if the drive is absent from the model.
        tree.Items.Add(root);
    }

    private int FlatVirtualRootIndex(List<TreeViewItem> rows)
    {
        if(_appearance.VirtualFolderPosition=="Top"||(_appearance.VirtualFolderPosition=="Free"&&
            string.IsNullOrEmpty(_appearance.VirtualFolderAnchorPath)&&_appearance.VirtualFolderAnchorPlacement=="Before"))return 0;
        if(_appearance.VirtualFolderPosition=="Free")
        {
            int anchor=rows.FindIndex(row=>row.Tag is FolderTreeTag tag&&
                string.Equals(tag.FullPath,_appearance.VirtualFolderAnchorPath,StringComparison.OrdinalIgnoreCase));
            if(anchor>=0)return anchor+(_appearance.VirtualFolderAnchorPlacement=="Before"?0:1);
        }
        return rows.Count;
    }

    private async Task RefreshVirtualCountsAsync()
    {
        _virtualCountRequested=true;
        if(_virtualCountRunning)return;
        _virtualCountRunning=true;
        try
        {
            do
            {
                _virtualCountRequested=false;
                if(!_appearance.VirtualFoldersEnabled||_shutdownStarted)return;
                bool general=_virtualHasFolders;
                bool favorites=_favoriteFolders.Values.Any(f=>f.Mode=="Virtual");
                // Empty folders/favorites are meaningful: apply an empty snapshot
                // too, so removal of the final album clears its root counter.
                var version=++_virtualCountVersion;
                var snapshot=await Task.Run(()=>(
                    General:general?new VirtualFolderRepository(_database).ReadCounts():new Dictionary<string,int>(StringComparer.Ordinal),
                    Favorites:favorites?new FavoriteRepository(_database).ReadVirtualFolderCounts():new Dictionary<long,int>()));
                if(version!=_virtualCountVersion||_shutdownStarted||!_appearance.VirtualFoldersEnabled)continue;
                _virtualFolderCounts=snapshot.General;_virtualFavoriteCounts=snapshot.Favorites;
                void Apply(ItemsControl parent,bool flat)
                {
                    foreach(var row in parent.Items.OfType<TreeViewItem>())
                    {
                        if(row.Tag is VirtualFolderTag tag)
                        {
                            var header=VirtualFolderHeader(tag.Name,_virtualFolderCounts.GetValueOrDefault(tag.Id));
                            if(!Equals(row.Header,header))row.Header=header;
                        }
                        else if(row.Tag is VirtualFavoriteTag favorite)
                        {
                            var name=favorite.Name;
                            if(flat&&_favoriteFolders.GetValueOrDefault(favorite.SourceId)?.CustomRoot is string custom)
                                name+=" — "+custom;
                            var header=VirtualFolderHeader(name,_virtualFavoriteCounts.GetValueOrDefault(favorite.SourceId));
                            if(!Equals(row.Header,header))row.Header=header;
                        }
                        Apply(row,flat);
                    }
                }
                Apply(FoldersTree,false);Apply(FlatFoldersTree,true);
            }while(_virtualCountRequested);
        }
        catch(Exception ex){if(!_shutdownStarted)PCasaDiagnostics.Write("VirtualFolder.Counts",ex);}
        finally{_virtualCountRunning=false;}
    }

    private static TreeViewItem? FindVirtualFolderNode(ItemsControl parent,string id)
    {
        foreach(var row in parent.Items.OfType<TreeViewItem>())
        {
            if(row.Tag is VirtualFolderTag tag&&tag.Id==id)return row;
            if(FindVirtualFolderNode(row,id) is { } found)return found;
        }
        return null;
    }

    private async Task OpenVirtualFolderAsync(VirtualFolderTag tag)
    {
        if(!_appearance.VirtualFoldersEnabled||_peopleWorkspace||_manualFaceReviewImages is not null||_viewerOpen)return;
        _virtualFavoriteFolder=null;_virtualFolderId=tag.Id;
        MarkExplicitGalleryNavigation();
        _activePhotoFolderId=null;_searchRootPath=null;
        if(_searchWithinTree){_searchVirtualFolderId=tag.Id;_searchVirtualFavoriteId=null;}
        _selectedImageIds.Clear();_gallerySelection.Reset();ApplyGallerySelection();
        try
        {
            if(IntegratedVirtualGallery)
            {
                await ApplyTagFilterAsync(scrollToTop:false);
                var tree=_appearance.FlatFolderView?FlatFoldersTree:FoldersTree;
                ScrollToVirtualFolderTree(FindVirtualFolderNode(tree,tag.Id));
            }
            else await ApplyTagFilterAsync(scrollToTop:true);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){ShowFileActionError(ex);}
    }

    private void RebuildVirtualTrees(bool publishToWorkspaces=true)
    {
        ++_virtualCountVersion;
        var folders=_appearance.VirtualFoldersEnabled?new VirtualFolderRepository(_database).ReadFolders():Array.Empty<VirtualFolderRepository.Folder>();
        _virtualHasFolders=folders.Length>0;
        if(!_virtualHasFolders)_virtualFolderCounts.Clear();
        _syncingFolderSelection=true;
        try
        {
            foreach(var tree in new[]{FoldersTree,FlatFoldersTree})
            {
                RemoveGeneralVirtualRows(tree);
                PlaceVirtualRoot(tree,folders);
                if(_virtualFolderId is string id&&FindVirtualFolderNode(tree,id) is { } selection)
                {
                    FolderTreeNavigation.ExpandAncestors(tree,selection);
                    selection.IsSelected=true;
                }
            }
        }
        finally{_syncingFolderSelection=false;}
        _=RefreshVirtualCountsAsync();
        if(publishToWorkspaces)
            foreach(var window in WorkspaceWindows.Where(w=>w!=this&&w._browseInitialized&&!w._shutdownStarted).ToArray())
            {
                if(window._virtualFolderId is {Length:>0} current&&!folders.Any(f=>f.Id==current))
                    window._virtualFolderId="";
                window.RebuildVirtualTrees(false);
                if(window._appearance.VirtualFoldersEnabled)_=window.ApplyTagFilterAsync(scrollToTop:false);
            }
    }

    private async Task RefreshOtherVirtualMembershipAsync()
    {
        foreach(var window in WorkspaceWindows.Where(w=>w!=this&&w._browseInitialized&&!w._shutdownStarted).ToArray())
        {
            await window.RefreshVirtualCountsAsync();
            if(window._appearance.VirtualFoldersEnabled)await window.ApplyTagFilterAsync(scrollToTop:false);
        }
    }

    private bool CanCreateVirtualFolder => _appearance.VirtualFoldersEnabled &&
        !FaceFileOperationsBlocked && !_viewerOpen && !_shutdownStarted;

    private void FileMenu_SubmenuOpened(object sender,RoutedEventArgs e)
    {
        NewVirtualFolderMenuItem.Visibility=_appearance.VirtualFoldersEnabled?Visibility.Visible:Visibility.Collapsed;
        NewVirtualFolderMenuItem.IsEnabled=CanCreateVirtualFolder;
    }

    private async void NewVirtualFolder_Click(object sender,RoutedEventArgs e)
        => await CreateVirtualFolderAsync("");

    private async Task CreateVirtualFolderAsync(string parent,FolderTreeTag? physical=null,
        long[]? selectedImages=null)
    {
        if(!CanCreateVirtualFolder)return;
        try
        {
            string baseName=physical is null?UiLanguage.T("Neuer Ordner"):
                Path.GetFileName(Path.TrimEndingDirectorySeparator(physical.FullPath))+_appearance.VirtualFolderSuffix;
            if(string.IsNullOrWhiteSpace(baseName))baseName=UiLanguage.T("Neuer Ordner");
            var repo=new VirtualFolderRepository(_database);
            var id=await Task.Run(()=>repo.CreateUnique(parent,baseName,physical?.PhotoFolderId,selectedImages));
            if(physical is not null)
            {
                var kind=_appearance.VirtualFolderPlacement;
                var anchor=kind=="Custom"?_appearance.VirtualFolderCustomRoot:physical.FullPath;
                _appearance.VirtualAlbumPlacements[id]=new(kind=="Parallel"?"After":"Child",anchor,kind=="Custom"?null:physical.PhotoFolderId,NextVirtualOrder());
                SaveAppearance();
            }
            _expandedVirtualFolders.Add(parent);_virtualFolderId=id;
            RebuildVirtualTrees();
            var tree=_appearance.FlatFolderView?FlatFoldersTree:FoldersTree;
            if(FindVirtualFolderNode(tree,id) is { } row)
            {
                await OpenVirtualFolderAsync((VirtualFolderTag)row.Tag);
                row.BringIntoView();row.Focus();
                await Dispatcher.InvokeAsync(()=>{if(FindFolderRenameLabel(row) is { } label)BeginFolderInlineRename(row,label);},System.Windows.Threading.DispatcherPriority.Loaded);
            }
        }
        catch(Exception ex){ShowFileActionError(ex);}
    }

    private async Task DeleteVirtualFolderAsync(string id)
    {
        try
        {
            if(MessageBox.Show(this,UiLanguage.T("Virtuellen Ordner einschließlich seiner Unterordner entfernen? Originaldateien bleiben erhalten."),"PCasa",MessageBoxButton.OKCancel,MessageBoxImage.Question,MessageBoxResult.Cancel)!=MessageBoxResult.OK)return;
            var repo=new VirtualFolderRepository(_database);
            await Task.Run(()=>repo.Delete(id));
            PruneVirtualPlacements(repo.ReadFolders());
            if(_virtualFolderId is string current&&!repo.ReadFolders().Any(f=>f.Id==current))_virtualFolderId="";
            RebuildVirtualTrees();
            await ApplyTagFilterAsync();
        }
        catch(Exception ex){ShowFileActionError(ex);}
    }

    private static long[] ParseVirtualImageIds(object? data) =>
        data is string text?text.Split(',').Select(s=>long.TryParse(s,out var id)?id:0).Where(id=>id>0).Distinct().ToArray():[];

    private async Task AssignVirtualImagesAsync(string folder,long[] ids)
    {
        if(ids.Length==0)return;
        try
        {
            await Task.Run(()=>new VirtualFolderRepository(_database).Assign(folder,ids));
            await RefreshVirtualCountsAsync();
            await RefreshOtherVirtualMembershipAsync();
            if(_appearance.VirtualFoldersEnabled)await ApplyTagFilterAsync();
        }
        catch(Exception ex){ShowFileActionError(ex);}
    }

    // null means physical; an empty folder ID deliberately represents
    // an unresolved/aggregate virtual occurrence, never physical deletion.
    private sealed record VirtualDeleteScope(string? FolderId,long? FavoriteSourceId);

    private VirtualDeleteScope? ResolveVirtualDeleteScope(long? section=null)
    {
        if(section is <0)
        {
            var key=VirtualGalleryKey(section.Value);
            if(key?.StartsWith("folder:",StringComparison.Ordinal)==true)
                return new(key[7..],null);
            if(key?.StartsWith("favorite:",StringComparison.Ordinal)==true&&long.TryParse(key[9..],out var source))
                return new(null,source);
            return new("",null);
        }
        if(section is >0&&IntegratedVirtualGallery&&VirtualCollectionActive)
            return new("",null); // inconsistent physical occurrence: fail closed
        if(_virtualFolderId is string folder)return new(folder,null);
        if(_virtualFavoriteFolder is long favorite)return new(null,favorite);
        return null;
    }

    private VirtualDeleteScope? CurrentVirtualDeleteScope()
    {
        // The viewer's actual occurrence wins over stale tree/sidebar scope.
        long? section=_viewerOpen&&_viewerSequence is { } sequence&&_viewerCurrentIndex>=0&&
            _viewerCurrentIndex<sequence.Count?sequence.At(_viewerCurrentIndex).GallerySectionId:null;
        return ResolveVirtualDeleteScope(section);
    }

    private async Task RemoveVirtualImagesAsync(VirtualDeleteScope scope,long[] ids)
    {
        if(ids.Length==0||RejectFaceFileOperation("VirtualDelete"))return;
        try
        {
            var repo=new VirtualFolderRepository(_database);
            var requested=ids.Distinct().ToArray();
            string name;
            long[] direct;
            if(scope.FolderId is {Length:>0} folder)
            {
                var snapshot=await Task.Run(()=>(repo.ReadFolders().FirstOrDefault(f=>f.Id==folder)?.Name,
                    repo.ReadDirectIds(folder)));
                name=snapshot.Item1??"";
                direct=requested.Where(snapshot.Item2.Contains).ToArray();
            }
            else if(scope.FavoriteSourceId is long source)
            {
                var store=new FavoriteRepository(_database);
                var snapshot=await Task.Run(()=>
                {
                    if(!store.ReadFolders().TryGetValue(source,out var definition)||definition.Mode!="Virtual")
                        return (Name:"",Ids:new HashSet<long>());
                    return (Name:definition.DisplayName,Ids:store.ReadSource(source).Files.Select(f=>f.Id).ToHashSet());
                });
                name=snapshot.Name;
                direct=requested.Where(snapshot.Ids.Contains).ToArray();
            }
            else {name="";direct=[];}
            if(_shutdownStarted||Dispatcher.HasShutdownStarted)return;
            if(direct.Length==0)
            {StatusText.Text=UiLanguage.T("Keine direkte Zuordnung zum ausgewählten virtuellen Ordner.");return;}
            if(_appearance.ConfirmVirtualImageDeletion)
            {
                var prompt=UiLanguage.Format("{0:N0} Bildzuordnung(en) aus „{1}“ löschen?",direct.Length,name)+"\n\n"+
                    UiLanguage.T("Originaldateien bleiben erhalten.");
                if(scope.FavoriteSourceId.HasValue)
                    prompt+="\n"+UiLanguage.T("Die Favoritenmarkierung dieser Bilder wird entfernt.");
                if(PcasaDialog.Show(this,prompt,UiLanguage.T("Löschen (aus virtuellem Ordner)"),
                    MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
            }
            if(RejectFaceFileOperation("VirtualDeleteAfterConfirmation"))return;
            HashSet<long> removed=[];
            if(scope.FavoriteSourceId is long favorite)
            {
                if(_favoriteWriteActive)return;
                await ApplyFavoriteMutationAsync(store=>removed=store.RemoveVirtualMemberships(favorite,direct));
            }
            else if(scope.FolderId is {Length:>0} id)
            {
                removed=await Task.Run(()=>repo.Remove(id,direct));
            }
            if(_shutdownStarted||Dispatcher.HasShutdownStarted||removed.Count==0)return;
            // Do not touch another selection or jump back to an album after
            // the user has navigated away during the catalog write.
            foreach(var window in WorkspaceWindows.ToArray())
            {
                if(window._shutdownStarted||window.CurrentVirtualDeleteScope()!=scope)continue;
                window._selectedImageIds.ExceptWith(removed);
                if(window._selectedImageIds.Count==0)window._gallerySelection.Reset();
                window.ApplyGallerySelection();
            }
            if(scope.FolderId is {Length:>0})
            {
                await RefreshVirtualCountsAsync();
                if(_appearance.VirtualFoldersEnabled)await ApplyTagFilterAsync(scrollToTop:false);
                await RefreshOtherVirtualMembershipAsync();
            }
            foreach(var window in WorkspaceWindows.ToArray())
                if(!window._shutdownStarted&&!window.Dispatcher.HasShutdownStarted)
                    window.AdvanceViewerAfterVirtualRemoval(scope,removed);
            StatusText.Text=UiLanguage.Format("{0:N0} Bildzuordnung(en) gelöscht",removed.Count);
        }
        catch(Exception ex){ShowFileActionError(ex);}
    }

    private void AdvanceViewerAfterVirtualRemoval(VirtualDeleteScope scope,HashSet<long> removed)
    {
        if(!_viewerOpen||CurrentVirtualDeleteScope()!=scope||_viewerSequence is not { } old||
            _viewerCurrentIndex<0||_viewerCurrentIndex>=old.Count)return;
        var current=old.At(_viewerCurrentIndex).ImageId;
        var next=old.Without(removed);
        if(next.Count==old.Count)return;
        if(removed.Contains(current)&&!ConfirmCropExit())return;
        if(_gpsSelectionBeforeViewer is { } gps)
            _gpsSelectionBeforeViewer=gps.Where(id=>!removed.Contains(id)).ToArray();
        if(_viewerOpeningFocusedImageId is long opening&&removed.Contains(opening))
            _viewerOpeningFocusedImageId=null;
        if(next.Count==0)
        {
            ClosePhotoViewer();
            if(!_viewerOpen)
            {
                _selectedImageIds.ExceptWith(removed);
                if(_selectedImageIds.Count==0)_gallerySelection.Reset();
                ApplyGallerySelection();
            }
            return;
        }
        var keep=next.IndexOfImage(current);
        if(keep<0)
        {
            // Same order and occurrence even when the image also exists in
            // a physical folder or a second album.
            for(int offset=1;offset<old.Count;offset++)
            {
                var candidate=old.At(old.Move(_viewerCurrentIndex,offset)).ImageId;
                if(removed.Contains(candidate))continue;
                keep=next.IndexOfImage(candidate);
                if(keep>=0)break;
            }
        }
        if(keep<0)return;
        _viewerSequence=next;
        _viewerCurrentIndex=keep;
        UpdateViewerCacheWindow();
        UpdateViewerSequenceTitle();
        if(next.At(keep).ImageId!=current)
        {
            ClearViewerPersonFocus();
            SelectViewerImage(next.At(keep).ImageId);
            ShowViewerImage();
        }
    }

    private void AddVirtualAssignmentMenu(ContextMenu menu,long[] ids)
    {
        if(!_appearance.VirtualFoldersEnabled||ids.Length==0)return;
        var create=new MenuItem{Header=UiLanguage.T("Virtuellen Ordner erstellen"),IsEnabled=CanCreateVirtualFolder};
        create.Click+=async (_,_)=>await CreateVirtualFolderAsync("",selectedImages:ids);
        menu.Items.Add(create);
        var folders=new VirtualFolderRepository(_database).ReadFolders();
        if(folders.Length==0)return;
        var children=folders.ToLookup(f=>f.ParentId??"");
        var root=new MenuItem{Header=UiLanguage.T("Zu virtuellem Ordner hinzufügen")};
        void Add(ItemsControl parent,string id)
        {
            foreach(var folder in children[id])
            {
                var item=new MenuItem{Header=folder.Name};
                if(children[folder.Id].Any())
                {
                    var here=new MenuItem{Header=UiLanguage.T("Hier hinzufügen")};
                    here.Click+=async (_,_)=>await AssignVirtualImagesAsync(folder.Id,ids);
                    item.Items.Add(here);Add(item,folder.Id);
                }
                else item.Click+=async (_,_)=>await AssignVirtualImagesAsync(folder.Id,ids);
                parent.Items.Add(item);
            }
        }
        Add(root,"");menu.Items.Add(root);
    }

    private VirtualRootInsertionAdorner? _virtualRootInsertion;
    private AdornerLayer? _virtualRootInsertionLayer;

    private sealed class VirtualRootInsertionAdorner(FrameworkElement target,bool before):Adorner(target)
    {
        internal bool Before=>before;
        protected override void OnRender(DrawingContext dc)
        {
            var y=before?0:AdornedElement.RenderSize.Height;
            var pen=new Pen(new SolidColorBrush(Color.FromRgb(57,164,218)),2);
            dc.DrawLine(pen,new Point(0,y),new Point(AdornedElement.RenderSize.Width,y));
        }
    }

    private void ClearVirtualRootInsertion()
    {
        if(_virtualRootInsertion is not null)_virtualRootInsertionLayer?.Remove(_virtualRootInsertion);
        _virtualRootInsertion=null;_virtualRootInsertionLayer=null;
    }

    private void ShowVirtualRootInsertion(FrameworkElement header,bool before)
    {
        if(_virtualRootInsertion?.AdornedElement==header&&_virtualRootInsertion.Before==before)return;
        ClearVirtualRootInsertion();
        if(AdornerLayer.GetAdornerLayer(header) is not { } layer)return;
        _virtualRootInsertion=new VirtualRootInsertionAdorner(header,before){IsHitTestVisible=false};
        _virtualRootInsertionLayer=layer;layer.Add(_virtualRootInsertion);
    }

    internal static string? VirtualRootGapPlacement(double y,double height,bool expandedWithChildren)
    {
        if(height<=0||y<0||y>height)return null;
        if(y<=height*.25)return "Before";
        if(y>=height*.75&&!expandedWithChildren)return "After";
        return null;
    }

    private bool TryVirtualRootDrop(TreeView tree,TreeViewItem? hit,DragEventArgs e,bool drop)
    {
        if(!e.Data.GetDataPresent(VirtualRootDragFormat,false))return false;
        if(GroupVirtualFolders){e.Handled=true;e.Effects=DragDropEffects.None;return true;}
        e.Handled=true;e.Effects=DragDropEffects.None;
        HighlightDropFolder(null);
        if(FaceFileOperationsBlocked||!_appearance.VirtualFoldersEnabled||
            hit?.Tag is not FolderTreeTag physical||
            hit.Template?.FindName("PART_Header",hit) is not FrameworkElement header||
            VirtualRootGapPlacement(e.GetPosition(header).Y,header.ActualHeight,hit.IsExpanded&&hit.HasItems) is not { } placement)
        {ClearVirtualRootInsertion();return true;}
        e.Effects=DragDropEffects.Move;
        if(!drop){ShowVirtualRootInsertion(header,placement=="Before");return true;}
        ClearVirtualRootInsertion();
        _appearance.VirtualFolderPosition="Free";
        _appearance.VirtualFolderAnchorPath=physical.FullPath;
        _appearance.VirtualFolderAnchorPlacement=placement;
        SaveAppearance();
        RebuildVirtualTrees();
        _=ApplyTagFilterAsync();
        return true;
    }

    private static DragDropEffects VirtualPhysicalDropEffect(DragDropKeyStates keys) =>
        keys.HasFlag(DragDropKeyStates.ShiftKey)&&!keys.HasFlag(DragDropKeyStates.ControlKey)?DragDropEffects.Move:DragDropEffects.Copy;

    private bool TryVirtualDragOver(object sender,DragEventArgs e)
    {
        if(sender is not TreeView tree)return false;
        var hit=FindInlineRenameAncestor<TreeViewItem>(tree.InputHitTest(e.GetPosition(tree)) as DependencyObject);
        if(TryVirtualRootDrop(tree,hit,e,false)||TryIndividualVirtualPlacement(tree,hit,e,false))return true;
        if(hit?.Tag is FolderTreeTag && e.Data.GetData(VirtualFolderDragFormat) is string)
        {
            e.Handled=true;e.Effects=FaceFileOperationsBlocked||!WorkspaceWindows.Any(window=>window._virtualFolderShellDragActive)?DragDropEffects.None:VirtualPhysicalDropEffect(e.KeyStates);HighlightDropFolder(hit);
            return true;
        }
        if(hit?.Tag is not VirtualFolderTag tag)
        {
            if(!e.Data.GetDataPresent(VirtualFolderDragFormat,false))return false;
            e.Handled=true;e.Effects=DragDropEffects.None;HighlightDropFolder(null);return true;
        }
        e.Effects=DragDropEffects.None;e.Handled=true;
        if(FaceFileOperationsBlocked){HighlightDropFolder(null);return true;}
        if(e.Data.GetData(VirtualFolderDragFormat) is string source&&source!=tag.Id&&!source.StartsWith("favorite:",StringComparison.Ordinal))
            e.Effects=e.KeyStates.HasFlag(DragDropKeyStates.ControlKey)?DragDropEffects.Copy:DragDropEffects.Move;
        else if(!e.Data.GetDataPresent(VirtualFolderDragFormat,false)&&tag.Id.Length>0&&(e.Data.GetDataPresent(VirtualImageDragFormat)||e.Data.GetDataPresent(DataFormats.FileDrop)))
            e.Effects=DragDropEffects.Copy;
        HighlightDropFolder(e.Effects==DragDropEffects.None?null:hit);
        return true;
    }

    private bool TryVirtualDrop(object sender,DragEventArgs e)
    {
        if(sender is not TreeView tree)return false;
        var hit=FindInlineRenameAncestor<TreeViewItem>(tree.InputHitTest(e.GetPosition(tree)) as DependencyObject);
        if(TryVirtualRootDrop(tree,hit,e,true)||TryIndividualVirtualPlacement(tree,hit,e,true))return true;
        if(hit?.Tag is FolderTreeTag physical&&e.Data.GetData(VirtualFolderDragFormat) is string exportId)
        {
            e.Handled=true;e.Effects=VirtualPhysicalDropEffect(e.KeyStates);HighlightDropFolder(null);
            if(!FaceFileOperationsBlocked&&WorkspaceWindows.FirstOrDefault(window=>window._virtualFolderShellDragActive) is { } owner){owner._virtualFolderInternalDropAccepted=true;_=AdmitVirtualExportAsync(exportId,physical.FullPath,e.Effects==DragDropEffects.Move);}
            else e.Effects=DragDropEffects.None;
            return true;
        }
        if(hit?.Tag is not VirtualFolderTag tag)
        {
            if(!e.Data.GetDataPresent(VirtualFolderDragFormat,false))return false;
            e.Handled=true;e.Effects=DragDropEffects.None;HighlightDropFolder(null);return true;
        }
        e.Handled=true;e.Effects=DragDropEffects.None;
        HighlightDropFolder(null);
        if(FaceFileOperationsBlocked){HighlightDropFolder(null);return true;}
        if(e.Data.GetData(VirtualFolderDragFormat) is string source&&source!=tag.Id&&!source.StartsWith("favorite:",StringComparison.Ordinal))
        {
            var copy=e.KeyStates.HasFlag(DragDropKeyStates.ControlKey);
            if(WorkspaceWindows.FirstOrDefault(window=>window._virtualFolderShellDragActive) is { } dragOwner)
                dragOwner._virtualFolderInternalDropAccepted=true;
            e.Effects=copy?DragDropEffects.Copy:DragDropEffects.Move;_=MoveVirtualFolderAsync(source,tag.Id,copy);return true;
        }
        if(tag.Id.Length==0||e.Data.GetDataPresent(VirtualFolderDragFormat,false))return true;
        var ids=ParseVirtualImageIds(e.Data.GetData(VirtualImageDragFormat));
        if(ids.Length==0&&e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            ids=paths.Select(CatalogImageIdAtPath).OfType<long>().ToArray();
        if(ids.Length>0)
        {
            e.Effects=DragDropEffects.Copy;RecordAcceptedInternalGalleryDrop(e);
            _=AssignVirtualImagesAsync(tag.Id,ids);
        }
        return true;
    }

    private sealed record VirtualFolderChoice(string Id,string Display);

    private async Task<string[]?> ChooseVirtualAlbumFoldersAsync(Window owner,bool export)
    {
        var folders=await Task.Run(()=>new VirtualFolderRepository(_database).ReadFolders());
        var children=folders.ToLookup(f=>f.ParentId??"");
        var choices=new List<VirtualFolderChoice>{new("",UiLanguage.T(export?"Alle virtuellen Ordner":"Virtuelle Ordner"))};
        void Add(string parent,string prefix)
        {
            foreach(var folder in children[parent])
            {
                var label=prefix+folder.Name;
                choices.Add(new(folder.Id,label));
                Add(folder.Id,label+" / ");
            }
        }
        Add("","");
        var picker=new Window{Owner=owner,Title=UiLanguage.T(export?"Virtuelle Ordner exportieren":"Virtuellen Zielordner auswählen"),
            Width=480,Height=440,MinWidth=320,MinHeight=240,WindowStartupLocation=WindowStartupLocation.CenterOwner,
            ShowInTaskbar=false};
        picker.SetResourceReference(Window.BackgroundProperty,"PcasaPanelBrush");
        picker.SetResourceReference(Window.ForegroundProperty,"PcasaTextBrush");
        var panel=new DockPanel{Margin=new Thickness(16)};
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,12,0,0)};
        DockPanel.SetDock(buttons,Dock.Bottom);panel.Children.Add(buttons);
        var ok=new Button{Content=UiLanguage.T(export?"Exportieren …":"Importieren …"),IsDefault=true,MinWidth=100,Margin=new Thickness(0,0,6,0)};
        var cancel=new Button{Content=UiLanguage.T("Abbrechen"),IsCancel=true,MinWidth=90};
        buttons.Children.Add(ok);buttons.Children.Add(cancel);
        var list=new ListBox{ItemsSource=choices,DisplayMemberPath=nameof(VirtualFolderChoice.Display),
            SelectionMode=export?SelectionMode.Multiple:SelectionMode.Single};
        list.SelectedItem=choices.FirstOrDefault(c=>c.Id==_virtualFolderId)??choices[0];
        panel.Children.Add(list);picker.Content=panel;
        list.SelectionChanged+=(_,_)=>ok.IsEnabled=list.SelectedItems.Count>0;
        ok.Click+=(_,_)=>picker.DialogResult=true;
        return picker.ShowDialog()==true?list.SelectedItems.Cast<VirtualFolderChoice>().Select(c=>c.Id).ToArray():null;
    }

    private async Task ExportVirtualAlbumAsync(Window owner)
    {
        var selected=await ChooseVirtualAlbumFoldersAsync(owner,true);
        if(selected is not {Length:>0})return;
        var dialog=new Microsoft.Win32.SaveFileDialog{Title=UiLanguage.T("Virtuelle Ordner exportieren"),
            Filter="PCasa (*.pcasa-album.json)|*.pcasa-album.json|JSON (*.json)|*.json",
            DefaultExt=".pcasa-album.json",FileName="PCasa-VirtualFolders.pcasa-album.json",AddExtension=true,OverwritePrompt=true};
        if(dialog.ShowDialog(owner)!=true)return;
        var album=await Task.Run(()=>new VirtualFolderRepository(_database).Export(selected));
        var target=dialog.FileName;
        await Task.Run(async ()=>
        {
            var temp=target+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                await using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    await JsonSerializer.SerializeAsync(stream,album,new JsonSerializerOptions{WriteIndented=true});
                File.Move(temp,target,true);
            }
            finally{if(File.Exists(temp))File.Delete(temp);}
        });
        PcasaDialog.Show(owner,UiLanguage.Format("{0:N0} virtuelle Ordner mit {1:N0} Bildreferenzen exportiert.",album.Folders.Length,album.Images.Length),
            "PCasa",MessageBoxButton.OK,MessageBoxImage.Information);
    }

    private async Task ImportVirtualAlbumAsync(Window owner)
    {
        var dialog=new Microsoft.Win32.OpenFileDialog{Title=UiLanguage.T("Virtuelle Ordner importieren"),
            Filter="PCasa (*.pcasa-album.json)|*.pcasa-album.json|JSON (*.json)|*.json",CheckFileExists=true};
        if(dialog.ShowDialog(owner)!=true)return;
        var destination=await ChooseVirtualAlbumFoldersAsync(owner,false);
        if(destination is not {Length:1})return;
        var result=await Task.Run(async ()=>
        {
            await using var stream=File.OpenRead(dialog.FileName);
            var album=await JsonSerializer.DeserializeAsync<VirtualFolderRepository.PortableAlbum>(stream)
                ??throw new InvalidDataException("Invalid virtual folder archive.");
            return new VirtualFolderRepository(_database).Import(album,destination[0]);
        });
        if(_appearance.VirtualFoldersEnabled)
        {
            RebuildVirtualTrees();
            await ApplyTagFilterAsync();
        }
        PcasaDialog.Show(owner,UiLanguage.Format("{0:N0} neue virtuelle Ordner, {1:N0} Bildreferenzen verarbeitet. Offene Zuordnungen: {2:N0}",result.Folders,result.References,result.Pending),
            "PCasa",MessageBoxButton.OK,MessageBoxImage.Information);
    }

    private static Dictionary<string,string> VirtualExportDirectories(string root,VirtualFolderRepository.Plan plan)
    {
        var folders=plan.Folders.ToDictionary(f=>f.Id);
        var relative=new Dictionary<string,string>{{root,""}};
        string Relative(string id)
        {
            if(relative.TryGetValue(id,out var path))return path;
            var folder=folders[id];
            return relative[id]=Path.Combine(Relative(folder.ParentId!),folder.Name);
        }
        foreach(var folder in plan.Folders)Relative(folder.Id);
        return relative;
    }

    private const string VirtualExportRecipeType="virtual-folder-export-v1";
    private sealed record VirtualExportRecipe(string Root,string Target,bool Convert,VirtualFolderRepository.Plan Plan);

    private static string ConvertedVirtualFolderRoot {get;}=Path.Combine(PcasaDataPaths.SharedDataRoot,"ConvertedFolders");
    internal static bool IsConvertedVirtualFolderRoot(string path)=>string.Equals(
        FolderExclusionRules.Normalize(path),FolderExclusionRules.Normalize(ConvertedVirtualFolderRoot),StringComparison.OrdinalIgnoreCase);
    internal static bool IsConvertedVirtualFolder(string path)=>FolderExclusionRules.IsAtOrBelow(path,ConvertedVirtualFolderRoot)&&!IsConvertedVirtualFolderRoot(path);

    private async Task AdmitVirtualExportAsync(string id,string parent,bool convert)
    {
        try
        {
            var plan=await Task.Run(()=>new VirtualFolderRepository(_database).ReadPlan(id));
            var name=plan.Folders.Single(f=>f.Id==id).Name;
            var target=Path.Combine(parent,name);
            if(IsConvertedVirtualFolderRoot(parent))
            {
                // Same-name albums may come from different virtual branches.
                // Keep both without asking; the existing durable publication
                // still rejects any concurrent destination collision.
                int suffix=2;
                while(File.Exists(target)||Directory.Exists(target))
                    target=Path.Combine(parent,name+" ("+suffix++ + ")");
            }
            var recipe=new VirtualExportRecipe(id,target,convert,plan);
            var key="virtual:export:"+Guid.NewGuid().ToString("N");
            BeginVisibleManualOperationForDirectory(key,UiLanguage.T("Virtuellen Ordner kopieren"),plan.Entries.Length,target);
            try
            {
                var completion=await _scheduler.AdmitDurableRecipeAsync(key,VirtualExportRecipeType,JsonSerializer.Serialize(recipe),SchedulerPriority.ManualAction);
                await completion;
            }
            finally{EndVisibleManualOperation(key);}
        }
        catch(Exception ex){ShowFileActionError(ex);}
    }

    private SchedulerTaskPackage BuildVirtualExportPackage(string key,string payload)
    {
        var request=JsonSerializer.Deserialize<VirtualExportRecipe>(payload)??throw new InvalidDataException("Invalid virtual export recipe.");
        var package=new SchedulerTaskPackage(key);
        var repo=new VirtualFolderRepository(_database);
        var stageName="PCasa-FolderCopy-"+key.Split(':')[^1];
        var stage=Path.Combine(Path.GetDirectoryName(request.Target)!,stageName+".pending");
        string Marker(string path)=>Path.Combine(path,stageName+".receipt");
        bool Owns(string path)=>Directory.Exists(path)&&File.Exists(Marker(path))&&File.ReadAllText(Marker(path))==key;
        var relative=VirtualExportDirectories(request.Root,request.Plan);
        package.AddStep(token=>
        {
            token.ThrowIfCancellationRequested();
            var parent=Path.GetDirectoryName(request.Target)!;
            if(IsConvertedVirtualFolderRoot(parent))
                FolderTreeCopyService.EnsureUnlinkedDirectory(parent);
            else
                FolderTreeCopyService.RejectLinkedAncestors(parent);
            if(Directory.Exists(request.Target)||File.Exists(request.Target))throw new IOException("Destination already exists: "+request.Target);
            if(Directory.Exists(stage))
            {
                FolderTreeCopyService.RejectLinkedAncestors(stage);
                if(!Owns(stage))throw new IOException("Unowned export stage: "+stage);
            }
            else
            {
                Directory.CreateDirectory(stage);
                using var marker=new FileStream(Marker(stage),FileMode.CreateNew,FileAccess.Write,FileShare.None);
                using var writer=new StreamWriter(marker);writer.Write(key);
            }
            foreach(var folder in request.Plan.Folders)Directory.CreateDirectory(Path.Combine(stage,relative[folder.Id]));
            return Task.CompletedTask;
        });
        int done=0;
        foreach(var entry in request.Plan.Entries)
        {
            package.AddStep(token=>
            {
                token.ThrowIfCancellationRequested();
                var source=repo.ImagePath(entry.ImageId);
                var dest=Path.Combine(stage,entry.RelativeDirectory,entry.FileName);
                if(!Owns(stage))throw new IOException("Unowned export stage: "+stage);
                FolderTreeCopyService.RejectLinkedAncestors(Path.GetDirectoryName(dest)!);
                using var pair=SourceFileLocks.EnterPair(source,dest,token);
                if(File.Exists(dest))
                {
                    using var src=File.OpenRead(source);using var dst=File.OpenRead(dest);
                    if(!ContentHashService.Hash(src,token).SequenceEqual(ContentHashService.Hash(dst,token)))
                        throw new IOException("Unverified existing export file: "+dest);
                }
                else
                {
                    var temp=dest+"."+Guid.NewGuid().ToString("N")+".tmp";
                    try{FolderTreeCopyService.CopyVerifiedFile(source,temp,key,token);File.Move(temp,dest,false);}
                    finally{if(File.Exists(temp)){File.SetAttributes(temp,FileAttributes.Normal);File.Delete(temp);}}
                }
                _scheduler.ReportProgress(key,"Virtuellen Ordner kopieren",++done,request.Plan.Entries.Length,dest);
                return Task.CompletedTask;
            });
        }
        package.AddStep(token=>
        {
            token.ThrowIfCancellationRequested();
            // The final directory appears only after every file was verified.
            if(!Directory.Exists(stage)&&Owns(request.Target))return Task.CompletedTask;
            if(!Owns(stage))throw new IOException("Unowned export stage: "+stage);
            FolderTreeCopyService.RejectLinkedAncestors(stage);
            Directory.Move(stage,request.Target);
            return Task.CompletedTask;
        });
        package.AddStep(async token=>
        {
            token.ThrowIfCancellationRequested();
            if(!Owns(request.Target))throw new IOException("Unowned export destination: "+request.Target);
            FolderTreeCopyService.RejectLinkedAncestors(request.Target);
            var covering=FolderExclusionRules.FindOwner(request.Target,_folderRepository.GetAll());
            if(covering is null&&!IsRemovableFolderTarget(request.Target))
                new FolderManagerSelectionService(_database).EnsureMonitoredFolder(request.Target,token);
            var owner=FavoriteTargetOwner(request.Target);
            if(owner is not null)
            {
                foreach(var folder in request.Plan.Folders)
                {
                    var directory=Path.Combine(request.Target,relative[folder.Id]);
                    if(!string.Equals(FolderExclusionRules.Normalize(owner.LocalPath),FolderExclusionRules.Normalize(directory),StringComparison.OrdinalIgnoreCase))
                        _folderRepository.RegisterCreatedDirectory(owner.Id,directory);
                }
                using var scan=new CompleteFolderScanStep(this,request.Target,null,expectedMonitoredFolderId:owner.Id,
                    acknowledgeTargetedPending:string.Equals(FolderExclusionRules.Normalize(owner.LocalPath),FolderExclusionRules.Normalize(request.Target),StringComparison.OrdinalIgnoreCase),durableScanKey:key);
                await scan.ExecuteAsync(token);
                if(scan.Result is {Failed:>0})throw new IOException("Virtual folder catalog reconciliation failed.");
            }
            bool favorite=request.Root.StartsWith("favorite:",StringComparison.Ordinal);
            if(request.Convert&&(favorite?
                new FavoriteRepository(_database).ReadFolders().GetValueOrDefault(long.Parse(request.Root[9..]))?.Mode=="Virtual":
                repo.ReadFolders().Any(f=>f.Id==request.Root)))
            {
                if(!repo.DeleteIfUnchanged(request.Root,request.Plan))throw new IOException("Virtual folder changed during copying; the virtual folder was retained.");
            }
            if(Owns(request.Target))File.Delete(Marker(request.Target));
            if(!Dispatcher.HasShutdownStarted)
                _=Dispatcher.BeginInvoke(new Action(async ()=>
                {
                    if(_shutdownStarted)return;
                    try
                    {
                        if(request.Convert&&favorite)
                        {
                            await ReloadWorkspaceFavoriteFoldersAsync();
                            if(_virtualFavoriteFolder==long.Parse(request.Root[9..]))ClearVirtualFavoriteScope();
                            _appearance.VirtualAlbumPlacements.Remove(request.Root);SaveAppearance();
                        }
                        if(request.Convert&&_virtualFolderId is string id&&!repo.ReadFolders().Any(f=>f.Id==id))_virtualFolderId=null;
                        await RefreshFolderMutationProjectionAsync(copiedTarget:request.Target);
                        if(request.Convert&&(favorite||IsConvertedVirtualFolderRoot(Path.GetDirectoryName(request.Target)!)))
                        {
                            var tree=SelectedGalleryNavigationTree;
                            var row=FindFolderTreeItemByPath(tree,request.Target);
                            // The flat view only lists folders with photos. An empty
                            // converted parent must still be selectable in the real tree.
                            if(row is null&&ReferenceEquals(tree,FlatFoldersTree)&&
                               FindFolderTreeItemByPath(FoldersTree,request.Target) is { } physicalRow)
                            {
                                FolderTreeViewRadio.IsChecked=true;
                                tree=FoldersTree;row=physicalRow;
                            }
                            if(row is not null)
                            {
                                FolderTreeNavigation.ExpandAncestors(tree,row);
                                row.IsSelected=true;row.BringIntoView();
                            }
                        }
                    }
                    catch(Exception ex){PCasaDiagnostics.Write("VirtualFolder.Projection",ex);}
                }));
        });
        return package;
    }

    private void CopyVirtualFolderToClipboard(string id,bool cut)
    {
        if(FaceFileOperationsBlocked)return;
        try
        {
            var data=new DataObject(VirtualFolderDragFormat,id);
            data.SetData(VirtualFolderCutFormat,cut);
            Clipboard.SetDataObject(data,true);
        }
        catch(Exception ex){ShowFileActionError(ex);}
    }

    private (string Id,bool Cut)? ReadVirtualFolderClipboard()
    {
        try
        {
            var data=Clipboard.GetDataObject();
            return data?.GetData(VirtualFolderDragFormat) is string id&&id.Length>0&&
                data.GetData(VirtualFolderCutFormat) is bool cut ? (id,cut):null;
        }
        catch(Exception ex){PCasaDiagnostics.Write("VirtualFolder.Clipboard",ex);return null;}
    }

    private async Task PasteVirtualFolderAsync(string parent)
    {
        if(FaceFileOperationsBlocked||ReadVirtualFolderClipboard() is not { } clip||clip.Id==parent)return;
        if(await MoveVirtualFolderAsync(clip.Id,parent,!clip.Cut)&&clip.Cut)
        {
            try{if(ReadVirtualFolderClipboard()==clip)Clipboard.Clear();}
            catch(Exception ex){PCasaDiagnostics.Write("VirtualFolder.ClipboardClear",ex);}
        }
    }

    private void ClearWorkspaceVirtualDrag()
    {
        foreach(var window in WorkspaceWindows.ToArray())
        {window.ClearVirtualRootInsertion();window.HighlightDropFolder(null);}
    }

    private async Task<bool> MoveVirtualFolderAsync(string source,string parent,bool copy)
    {
        try
        {
            await Task.Run(()=>{var repository=new VirtualFolderRepository(_database);if(copy)repository.Copy(source,parent);else repository.Move(source,parent);});
            if(!copy){_appearance.VirtualAlbumPlacements.Remove(source);SaveAppearance();}
            _expandedVirtualFolders.Add(parent);
            RebuildVirtualTrees();
            if(_appearance.VirtualFoldersEnabled)await ApplyTagFilterAsync();
            return true;
        }
        catch(Exception ex){ShowFileActionError(ex);return false;}
    }
}

