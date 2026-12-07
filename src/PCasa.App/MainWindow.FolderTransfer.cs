using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private const string FolderTransferFormat="PCasa.FolderTreeTransfer.v1";
    private string? _folderDragSource;
    private Point _folderDragStart;
    private bool _folderDragActive;
    private DispatcherTimer? _folderDropHighlightTimer;

    private static bool FolderTransferSourceAllowed(string path)
        => !string.IsNullOrEmpty(Path.GetFileName(Path.TrimEndingDirectorySeparator(path))) &&
           !FolderTreeCopyService.IsStagingPath(path);

    private bool FolderMoveAllowed(string source,string targetParent)
    {
        var from=DisplayedMonitoredRoot(source);
        var to=DisplayedMonitoredRoot(targetParent);
        return from is not null&&to is not null&&from.Id==to.Id&&
            !string.Equals(FolderExclusionRules.Normalize(source),FolderExclusionRules.Normalize(from.LocalPath),StringComparison.OrdinalIgnoreCase)&&
            !_dropTargetProjection.Any(entry=>FolderExclusionRules.IsAtOrBelow(entry.Folder.LocalPath,source))&&
            !FolderExclusionRules.IsExcluded(source,DisplayedExcludedPaths(from.Id),DisplayedIncludedPaths(from.Id))&&
            string.Equals(Path.GetPathRoot(source),Path.GetPathRoot(targetParent),StringComparison.OrdinalIgnoreCase);
    }

    private bool FolderTransferTargetAllowed(string source,string targetParent,bool move)
        =>!FaceFileOperationsBlocked&&FolderTransferSourceAllowed(source)&&
          !FolderTreeCopyService.IsStagingPath(targetParent)&&
          !FolderExclusionRules.IsAtOrBelow(targetParent,source)&&
          !string.Equals(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(source)),targetParent,StringComparison.OrdinalIgnoreCase)&&
          ValidDragTarget(targetParent)&&(!move||FolderMoveAllowed(source,targetParent));

    internal static DragDropEffects FolderDropEffect(string source,string target,DragDropKeyStates keys)
    {
        bool ctrl=(keys&DragDropKeyStates.ControlKey)!=0,shift=(keys&DragDropKeyStates.ShiftKey)!=0;
        if(ctrl&&shift)return DragDropEffects.None; // no link creation
        return shift||!ctrl&&string.Equals(Path.GetPathRoot(source),Path.GetPathRoot(target),StringComparison.OrdinalIgnoreCase)
            ?DragDropEffects.Move:DragDropEffects.Copy;
    }

    private void FolderTransfer_PreviewMouseLeftButtonUp(object sender,MouseButtonEventArgs e)
        =>_folderDragSource=null;
    private void FolderTransfer_MouseLeave(object sender,MouseEventArgs e)
    {
        if(!_folderDragActive)_folderDragSource=null;
    }

    private void FolderTransfer_PreviewMouseMove(object sender,MouseEventArgs e)
    {
        if(e.LeftButton!=MouseButtonState.Pressed){_folderDragSource=null;return;}
        if(_folderDragSource is not string source||_folderDragActive||FaceFileOperationsBlocked)return;
        var point=e.GetPosition(FoldersTree);
        if(Math.Abs(point.X-_folderDragStart.X)<Math.Max(20,SystemParameters.MinimumHorizontalDragDistance)&&
           Math.Abs(point.Y-_folderDragStart.Y)<Math.Max(20,SystemParameters.MinimumVerticalDragDistance))return;
        _folderDragSource=null;_folderDragActive=true;
        _folderDropHighlightTimer?.Stop();
        using var interaction=_scheduler.BeginNativeDragInteraction();
        try
        {
            // Private format: no external OLE target can move originals
            // outside the catalog-owned transfer operation.
            var data=new DataObject(FolderTransferFormat,source);
            DragDrop.DoDragDrop(FoldersTree,data,DragDropEffects.Copy|DragDropEffects.Move);
        }
        catch(Exception ex){PCasaDiagnostics.Write("Folder.TransferDrag",ex);}
        finally
        {
            _folderDragActive=false;
            if(_folderDropHighlightTimer?.IsEnabled!=true)HighlightDropFolder(null);
        }
        e.Handled=true;
    }

    private bool TryFolderTransferDragOver(object sender,DragEventArgs e)
    {
        if(!e.Data.GetDataPresent(FolderTransferFormat,false))return false;
        e.Handled=true;e.Effects=DragDropEffects.None;
        if(sender!=FoldersTree||!_folderDragActive||
           e.Data.GetData(FolderTransferFormat,false) is not string source)
        {HighlightDropFolder(null);return true;}
        if(FindTreeScrollViewer(FoldersTree) is { } scroller)
            AutoScrollOnDrag(scroller,e.GetPosition(scroller));
        var item=TreeDropItem(e);
        if(item?.Tag is FolderTreeTag tag)
        {
            var effect=FolderDropEffect(source,tag.FullPath,e.KeyStates);
            if(effect!=DragDropEffects.None&&(e.AllowedEffects&effect)!=0&&
               FolderTransferTargetAllowed(source,tag.FullPath,effect==DragDropEffects.Move))
            {e.Effects=effect;HighlightDropFolder(item);return true;}
        }
        HighlightDropFolder(null);return true;
    }

    private bool TryFolderTransferDrop(object sender,DragEventArgs e)
    {
        if(!e.Data.GetDataPresent(FolderTransferFormat,false))return false;
        TryFolderTransferDragOver(sender,e);
        if(e.Effects==DragDropEffects.None||_highlightedDropFolder?.Tag is not FolderTreeTag target||
           e.Data.GetData(FolderTransferFormat,false) is not string source)return true;
        bool move=e.Effects==DragDropEffects.Move;
        _folderDropHighlightTimer??=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(650)};
        _folderDropHighlightTimer.Stop();
        _folderDropHighlightTimer.Tick-=ClearFolderDropHighlight;
        _folderDropHighlightTimer.Tick+=ClearFolderDropHighlight;
        _folderDropHighlightTimer.Start();
        _=Dispatcher.BeginInvoke(new Action(()=>_=TransferFolderAsync(source,target.FullPath,move)),DispatcherPriority.Background);
        return true;
    }

    private void ClearFolderDropHighlight(object? sender,EventArgs e)
    {
        _folderDropHighlightTimer?.Stop();HighlightDropFolder(null);
    }

    private void CopyFolderToClipboard(bool cut)
    {
        if(RejectFaceFileOperation("FolderClipboard")||ContextFolder() is not { } folder||
           !FolderTransferSourceAllowed(folder.FullPath))return;
        try
        {
            var data=new DataObject(FolderTransferFormat,folder.FullPath);
            data.SetData(FolderTransferFormat+".Move",cut?"1":"0");
            Clipboard.SetDataObject(data,true);
        }
        catch(Exception ex){ShowFileActionError(ex);}
    }

    private static (string Path,bool Move)? ReadFolderClipboard()
    {
        try
        {
            if(Clipboard.GetData(FolderTransferFormat) is string path)
                return (path,Equals(Clipboard.GetData(FolderTransferFormat+".Move"),"1"));
        }
        catch(Exception ex){PCasaDiagnostics.Write("Folder.Clipboard",ex);}
        return null;
    }

    private async Task PasteFolderAsync()
    {
        if(RejectFaceFileOperation("FolderPaste")||ContextFolder() is not { } target)return;
        if(ReadFolderClipboard() is not { } request)return;
        if(await TransferFolderAsync(request.Path,target.FullPath,request.Move)&&request.Move)
        {
            try{if(ReadFolderClipboard()==request)Clipboard.Clear();}
            catch(Exception ex){PCasaDiagnostics.Write("Folder.ClipboardClear",ex);}
        }
    }

    private void FolderTransfer_Cut_Click(object sender,RoutedEventArgs e)=>CopyFolderToClipboard(true);
    private void FolderTransfer_Copy_Click(object sender,RoutedEventArgs e)=>CopyFolderToClipboard(false);
    private async void FolderTransfer_Paste_Click(object sender,RoutedEventArgs e)=>await PasteFolderAsync();

    private void UpdateFolderTransferMenu(FolderTreeTag? tag)
    {
        var path=tag?.FullPath;
        bool source=path is not null&&!FaceFileOperationsBlocked&&FolderTransferSourceAllowed(path);
        ContextCopyFolderMenuItem.IsEnabled=source;
        var owner=path is not null?DisplayedMonitoredRoot(path):null;
        ContextCutFolderMenuItem.IsEnabled=source&&owner is not null&&
            !string.Equals(FolderExclusionRules.Normalize(path!),FolderExclusionRules.Normalize(owner.LocalPath),StringComparison.OrdinalIgnoreCase)&&
            !_dropTargetProjection.Any(entry=>FolderExclusionRules.IsAtOrBelow(entry.Folder.LocalPath,path!));
        ContextPasteFolderMenuItem.IsEnabled=path is not null&&ReadFolderClipboard() is { } request&&
            FolderTransferTargetAllowed(request.Path,path,request.Move);
    }

    private async Task<bool> TransferFolderAsync(string source,string parent,bool move)
    {
        if(RejectFaceFileOperation("FolderTransfer",source))return false;
        if(move&&!FolderMoveAllowed(source,parent))
        {
            ShowFileActionError(new IOException(UiLanguage.T("Ordner können zurzeit nur innerhalb desselben überwachten Bereichs verschoben werden.")));
            return false;
        }
        if(!FolderTransferTargetAllowed(source,parent,move))return false;
        var target=Path.Combine(parent,Path.GetFileName(Path.TrimEndingDirectorySeparator(source)));
        if(move)return await MoveCatalogFolderAsync(source,target,transfer:true);
        var key="folder:copy:"+Guid.NewGuid().ToString("N");
        BeginVisibleManualOperation(key,UiLanguage.T("Ordner kopieren"),1);
        try
        {
            await _scheduler.EnqueueDurableRecipeAsync(key,"folder-copy-v1",
                JsonSerializer.Serialize(new FolderCopyRecipe(source,target)),SchedulerPriority.ManualAction);
            if(!_shutdownStarted)await RefreshFolderMutationProjectionAsync();
            return true;
        }
        catch(OperationCanceledException){return false;}
        catch(Exception ex){ShowFileActionError(ex);return false;}
        finally{EndVisibleManualOperation(key);}
    }

    private void ValidateFolderMoveOnWorker(string key,string source,string target,MonitoredFolder owner)
    {
        var parent=Path.GetDirectoryName(target)??throw new IOException("Invalid folder destination.");
        var roots=_folderRepository.GetAll();
        var targetOwner=FolderExclusionRules.FindOwner(target,roots);
        if(targetOwner?.Id!=owner.Id||
           roots.Any(root=>FolderExclusionRules.IsAtOrBelow(root.LocalPath,source)||FolderExclusionRules.IsAtOrBelow(root.LocalPath,target))||
           FolderExclusionRules.IsAtOrBelow(target,source)||
           !string.Equals(Path.GetPathRoot(source),Path.GetPathRoot(target),StringComparison.OrdinalIgnoreCase)||
           FolderExclusionRules.IsExcluded(source,_folderRepository.GetExcludedPaths(owner.Id),_folderRepository.GetIncludedPaths(owner.Id))||
           FolderExclusionRules.IsExcluded(target,_folderRepository.GetExcludedPaths(owner.Id),_folderRepository.GetIncludedPaths(owner.Id)))
            throw new IOException(UiLanguage.T("Ordner können zurzeit nur innerhalb desselben überwachten Bereichs verschoben werden."));
        FolderTreeCopyService.RejectLinkedAncestors(source);
        FolderTreeCopyService.RejectLinkedAncestors(parent);
        // Existing ID-based metadata jobs resolve the new image path.
        // Do not invalidate an accepted recipe that contains a literal
        // source/destination path in the moving subtree.
        foreach(var pending in new DurablePackageJournal(_database).Pending())
        {
            if(pending.Key==key)continue;
            using var document=JsonDocument.Parse(pending.Payload);
            if(ReferencesSubtree(document.RootElement))
                throw new IOException(UiLanguage.T("Der Ordner wird von einem anderen vorgemerkten Auftrag verwendet."));
        }
        bool ReferencesSubtree(JsonElement element)
        {
            if(element.ValueKind==JsonValueKind.String)
            {
                var value=element.GetString();
                if(string.IsNullOrEmpty(value)||!Path.IsPathFullyQualified(value))return false;
                try{return FolderExclusionRules.IsAtOrBelow(value,source)||FolderExclusionRules.IsAtOrBelow(value,target);}
                catch(ArgumentException){return false;}
                catch(NotSupportedException){return false;}
            }
            if(element.ValueKind==JsonValueKind.Array)return element.EnumerateArray().Any(ReferencesSubtree);
            if(element.ValueKind==JsonValueKind.Object)return element.EnumerateObject().Any(property=>ReferencesSubtree(property.Value));
            return false;
        }
        // A stale catalog destination is a collision too; never move disk
        // data first and discover that the atomic SQLite rebase cannot commit.
        if(FolderCatalogTargetExists(target))throw new IOException(UiLanguage.T("Der Zielordner existiert bereits."));
    }

    private bool FolderCatalogTargetExists(string target)
    {
        using var db=_database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT EXISTS(SELECT 1 FROM images WHERE local_path=$p COLLATE NOCASE OR substr(local_path,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM photo_folders WHERE local_path=$p COLLATE NOCASE OR substr(local_path,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM created_photo_directories WHERE local_path=$p COLLATE NOCASE OR substr(local_path,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM monitored_folders WHERE local_path=$p COLLATE NOCASE OR substr(local_path,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM excluded_folders WHERE local_path=$p COLLATE NOCASE OR substr(local_path,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM included_folders WHERE local_path=$p COLLATE NOCASE OR substr(local_path,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM face_folder_rules WHERE local_path=$p COLLATE NOCASE OR substr(local_path,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM initial_scan_directories WHERE local_path=$p COLLATE NOCASE OR substr(local_path,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM initial_scan_file_cursors WHERE local_directory=$p COLLATE NOCASE OR substr(local_directory,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM scan_directory_first_pass WHERE local_directory=$p COLLATE NOCASE OR substr(local_directory,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM scan_directory_verified WHERE local_directory=$p COLLATE NOCASE OR substr(local_directory,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM scan_resume_directories WHERE local_directory=$p COLLATE NOCASE OR substr(local_directory,1,length($prefix))=$prefix COLLATE NOCASE);
            """;
        cmd.Parameters.AddWithValue("$p",target);cmd.Parameters.AddWithValue("$prefix",target+Path.DirectorySeparatorChar);
        return Convert.ToInt32(cmd.ExecuteScalar())!=0;
    }

    private sealed record FolderCopyRecipe(string Source,string Target,bool Published=false);
    private SchedulerTaskPackage BuildFolderCopyPackage(string key,string payload)
    {
        var request=JsonSerializer.Deserialize<FolderCopyRecipe>(payload)??throw new InvalidDataException("Invalid folder copy recipe.");
        var package=new SchedulerTaskPackage(key);
        package.AddStep(token=>
        {
            token.ThrowIfCancellationRequested();
            var owner=FolderExclusionRules.FindOwner(request.Target,_folderRepository.GetAll());
            if(owner is null||FolderExclusionRules.IsExcluded(request.Target,_folderRepository.GetExcludedPaths(owner.Id),_folderRepository.GetIncludedPaths(owner.Id)))
                throw new IOException("Destination is not monitored.");
            if(!request.Published&&FolderCatalogTargetExists(request.Target))
                throw new IOException(UiLanguage.T("Der Zielordner existiert bereits."));
            _scheduler.ReportProgress(key,"Ordner kopieren",0,1,request.Source);
            FolderTreeCopyService.Materialize(request.Source,request.Target,key,request.Published,()=>
            {
                request=request with {Published=true};PersistWriteRecipe(key,request);
            },token);
            _folderRepository.RegisterCreatedDirectory(owner.Id,request.Target);
            return Task.CompletedTask;
        });
        var scan=new CompleteFolderScanStep(this,request.Target,new ScanJobProgress(_scheduler,key,null,false),durableScanKey:key);
        package.AddStep(async token=>
        {
            try{await scan.ExecuteAsync(token);}
            finally{if(!token.IsCancellationRequested)scan.Dispose();}
        });
        return package;
    }
}
