using System.IO;
using System.Text.Json;
using System.Security.Cryptography;
using System.Windows;
using PCasa.App.Services;
using PCasa.App.Models;
using System.Windows.Controls;
using System.Windows.Input;
using PCasa.App.Data;

namespace PCasa.App;

public partial class MainWindow
{
    private sealed record VirtualFolderTag(string Id,string Name);
    private string? _virtualFolderId;
    private bool VirtualCollectionActive => _virtualFolderId is not null || _virtualFavoriteFolder is not null;
    private const string VirtualImageDragFormat="PCasa.VirtualImageIds";
    private const string VirtualFolderDragFormat="PCasa.VirtualFolderId";
    private readonly HashSet<string> _expandedVirtualFolders=new(StringComparer.Ordinal);

    private TreeViewItem BuildVirtualTree()
    {
        var folders=new VirtualFolderRepository(_database).ReadFolders();
        var children=folders.ToLookup(f=>f.ParentId??"");
        TreeViewItem Build(string id,string name)
        {
            var row=new TreeViewItem{Tag=new VirtualFolderTag(id,name),Header=name,AllowDrop=true,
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
                convert.Click+=async (_,_)=>await ChooseVirtualExportAsync(id);
                menu.Items.Add(convert);
                var remove=new MenuItem{Header=UiLanguage.T("Virtuellen Ordner entfernen")};
                remove.Click+=async (_,_)=>await DeleteVirtualFolderAsync(id);
                menu.Items.Add(remove);
                Point start=default;bool pressed=false;
                row.PreviewMouseLeftButtonDown+=(_,e)=>
                {
                    if(FindInlineRenameAncestor<TreeViewItem>(e.OriginalSource as DependencyObject)!=row||
                       FindInlineRenameAncestor<TextBox>(e.OriginalSource as DependencyObject)!=null||
                       FindInlineRenameAncestor<System.Windows.Controls.Primitives.ToggleButton>(e.OriginalSource as DependencyObject)!=null)return;
                    start=e.GetPosition(row);pressed=true;
                };
                row.PreviewMouseLeftButtonUp+=(_,_)=>pressed=false;
                row.PreviewMouseMove+=(_,e)=>
                {
                    if(!pressed||e.LeftButton!=MouseButtonState.Pressed||FaceFileOperationsBlocked)return;
                    var point=e.GetPosition(row);
                    if(Math.Abs(point.X-start.X)<SystemParameters.MinimumHorizontalDragDistance&&
                       Math.Abs(point.Y-start.Y)<SystemParameters.MinimumVerticalDragDistance)return;
                    pressed=false;e.Handled=true;
                    ResetFolderRenameGesture();
                    DragDrop.DoDragDrop(row,new DataObject(VirtualFolderDragFormat,id),DragDropEffects.Move|DragDropEffects.Copy);
                };
            }
            row.ContextMenu=menu;
            row.Expanded+=(_,e)=>{if(ReferenceEquals(e.Source,row))_expandedVirtualFolders.Add(id);};
            row.Collapsed+=(_,e)=>{if(ReferenceEquals(e.Source,row))_expandedVirtualFolders.Remove(id);};
            foreach(var child in children[id])row.Items.Add(Build(child.Id,child.Name));
            return row;
        }
        return Build("",UiLanguage.T("Virtuelle Ordner"));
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
        if(_peopleWorkspace||_manualFaceReviewImages is not null||_viewerOpen)return;
        _virtualFavoriteFolder=null;_virtualFolderId=tag.Id;
        MarkExplicitGalleryNavigation();
        _activePhotoFolderId=null;_searchRootPath=null;
        _selectedImageIds.Clear();_gallerySelection.Reset();ApplyGallerySelection();
        try{await ApplyTagFilterAsync(scrollToTop:true);}
        catch(OperationCanceledException){}
        catch(Exception ex){ShowFileActionError(ex);}
    }

    private void RebuildVirtualTrees()
    {
        _syncingFolderSelection=true;
        try
        {
            foreach(var tree in new[]{FoldersTree,FlatFoldersTree})
            {
                var old=tree.Items.OfType<TreeViewItem>().FirstOrDefault(row=>row.Tag is VirtualFolderTag);
                if(old is not null)tree.Items.Remove(old);
                tree.Items.Add(BuildVirtualTree());
                if(_virtualFolderId is string id&&FindVirtualFolderNode(tree,id) is { } selection)
                    selection.IsSelected=true;
            }
        }
        finally{_syncingFolderSelection=false;}
    }

    private async Task CreateVirtualFolderAsync(string parent)
    {
        try
        {
            string baseName=UiLanguage.T("Neuer Ordner");
            var repo=new VirtualFolderRepository(_database);
            var names=repo.ReadFolders().Where(f=>(f.ParentId??"")==parent).Select(f=>f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string name=baseName;int n=1;
            while(names.Contains(name))name=baseName+" ("+ ++n +")";
            var id=await Task.Run(()=>repo.Create(parent,name));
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
            if(_virtualFolderId is not null)await ApplyTagFilterAsync();
        }
        catch(Exception ex){ShowFileActionError(ex);}
    }

    private async Task RemoveVirtualImagesAsync(string folder,long[] ids)
    {
        try
        {
            await Task.Run(()=>new VirtualFolderRepository(_database).Remove(folder,ids));
            _selectedImageIds.Clear();_gallerySelection.Reset();ApplyGallerySelection();
            await ApplyTagFilterAsync();
        }
        catch(Exception ex){ShowFileActionError(ex);}
    }

    private void AddVirtualAssignmentMenu(ContextMenu menu,long[] ids)
    {
        var folders=new VirtualFolderRepository(_database).ReadFolders();
        if(folders.Length==0||ids.Length==0)return;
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
        if(_virtualFolderId is string current)
        {
            var remove=new MenuItem{Header=UiLanguage.T("Aus virtuellem Ordner entfernen")};
            remove.Click+=async (_,_)=>await RemoveVirtualImagesAsync(current,ids);
            menu.Items.Add(remove);
        }
    }

    private bool TryVirtualDragOver(object sender,DragEventArgs e)
    {
        if(sender is not TreeView tree)return false;
        var hit=FindInlineRenameAncestor<TreeViewItem>(tree.InputHitTest(e.GetPosition(tree)) as DependencyObject);
        if(hit?.Tag is FolderTreeTag && e.Data.GetData(VirtualFolderDragFormat) is string)
        {
            e.Handled=true;e.Effects=FaceFileOperationsBlocked?DragDropEffects.None:DragDropEffects.Copy;HighlightDropFolder(hit);
            return true;
        }
        if(hit?.Tag is not VirtualFolderTag tag)return false;
        e.Effects=DragDropEffects.None;e.Handled=true;
        if(FaceFileOperationsBlocked)return true;
        if(e.Data.GetData(VirtualFolderDragFormat) is string source&&source!=tag.Id)
            e.Effects=e.KeyStates.HasFlag(DragDropKeyStates.ControlKey)?DragDropEffects.Copy:DragDropEffects.Move;
        else if(tag.Id.Length>0&&(e.Data.GetDataPresent(VirtualImageDragFormat)||e.Data.GetDataPresent(DataFormats.FileDrop)))
            e.Effects=DragDropEffects.Copy;
        return true;
    }

    private bool TryVirtualDrop(object sender,DragEventArgs e)
    {
        if(sender is not TreeView tree)return false;
        var hit=FindInlineRenameAncestor<TreeViewItem>(tree.InputHitTest(e.GetPosition(tree)) as DependencyObject);
        if(hit?.Tag is FolderTreeTag physical&&e.Data.GetData(VirtualFolderDragFormat) is string exportId)
        {
            e.Handled=true;e.Effects=DragDropEffects.Copy;HighlightDropFolder(null);
            if(!FaceFileOperationsBlocked)_=AdmitVirtualExportAsync(exportId,physical.FullPath,false);
            else e.Effects=DragDropEffects.None;
            return true;
        }
        if(hit?.Tag is not VirtualFolderTag tag)return false;
        e.Handled=true;e.Effects=DragDropEffects.None;
        HighlightDropFolder(null);
        if(FaceFileOperationsBlocked)return true;
        if(e.Data.GetData(VirtualFolderDragFormat) is string source&&source!=tag.Id)
        {
            var copy=e.KeyStates.HasFlag(DragDropKeyStates.ControlKey);
            e.Effects=copy?DragDropEffects.Copy:DragDropEffects.Move;_=MoveVirtualFolderAsync(source,tag.Id,copy);return true;
        }
        if(tag.Id.Length==0)return true;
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

    private const string VirtualExportRecipeType="virtual-folder-export-v1";
    private sealed record VirtualExportRecipe(string Root,string Target,bool Convert,VirtualFolderRepository.Plan Plan);

    private async Task ChooseVirtualExportAsync(string id)
    {
        var dialog=new Microsoft.Win32.OpenFolderDialog{Title=UiLanguage.T("Zielordner auswählen")};
        if(dialog.ShowDialog(this)==true)await AdmitVirtualExportAsync(id,dialog.FolderName,true);
    }

    private async Task AdmitVirtualExportAsync(string id,string parent,bool convert)
    {
        try
        {
            var plan=await Task.Run(()=>new VirtualFolderRepository(_database).ReadPlan(id));
            var target=Path.Combine(parent,plan.Folders.Single(f=>f.Id==id).Name);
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
        var folders=request.Plan.Folders.ToDictionary(f=>f.Id);
        string Relative(string id)=>id==request.Root?"":Path.Combine(Relative(folders[id].ParentId!),folders[id].Name);
        package.AddStep(token=>
        {
            token.ThrowIfCancellationRequested();
            FolderTreeCopyService.RejectLinkedAncestors(Path.GetDirectoryName(request.Target)!);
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
            foreach(var folder in request.Plan.Folders)Directory.CreateDirectory(Path.Combine(stage,Relative(folder.Id)));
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
                    var directory=Path.Combine(request.Target,Relative(folder.Id));
                    if(!string.Equals(FolderExclusionRules.Normalize(owner.LocalPath),FolderExclusionRules.Normalize(directory),StringComparison.OrdinalIgnoreCase))
                        _folderRepository.RegisterCreatedDirectory(owner.Id,directory);
                }
                using var scan=new CompleteFolderScanStep(this,request.Target,null,expectedMonitoredFolderId:owner.Id,
                    acknowledgeTargetedPending:string.Equals(FolderExclusionRules.Normalize(owner.LocalPath),FolderExclusionRules.Normalize(request.Target),StringComparison.OrdinalIgnoreCase),durableScanKey:key);
                await scan.ExecuteAsync(token);
                if(scan.Result is {Failed:>0})throw new IOException("Virtual folder catalog reconciliation failed.");
            }
            if(request.Convert&&repo.ReadFolders().Any(f=>f.Id==request.Root))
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
                        if(request.Convert&&_virtualFolderId is string id&&!repo.ReadFolders().Any(f=>f.Id==id))_virtualFolderId=null;
                        await RefreshFolderMutationProjectionAsync(copiedTarget:request.Target);
                    }
                    catch(Exception ex){PCasaDiagnostics.Write("VirtualFolder.Projection",ex);}
                }));
        });
        return package;
    }

    private async Task MoveVirtualFolderAsync(string source,string parent,bool copy)
    {
        try
        {
            await Task.Run(()=>{var repository=new VirtualFolderRepository(_database);if(copy)repository.Copy(source,parent);else repository.Move(source,parent);});
            _expandedVirtualFolders.Add(parent);
            RebuildVirtualTrees();
            if(_virtualFolderId is not null)await ApplyTagFilterAsync();
        }
        catch(Exception ex){ShowFileActionError(ex);}
    }
}
