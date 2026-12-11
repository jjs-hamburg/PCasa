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
        return from is not null&&to is not null&&
            !string.Equals(FolderExclusionRules.Normalize(source),FolderExclusionRules.Normalize(from.LocalPath),StringComparison.OrdinalIgnoreCase)&&
            !_dropTargetProjection.Any(entry=>FolderExclusionRules.IsAtOrBelow(entry.Folder.LocalPath,source))&&
            !FolderExclusionRules.IsExcluded(source,DisplayedExcludedPaths(from.Id),DisplayedIncludedPaths(from.Id));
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
            ShowFileActionError(new IOException(UiLanguage.T("Ungültiges Ordnerziel.")));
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
        if(targetOwner is null||
           roots.Any(root=>FolderExclusionRules.IsAtOrBelow(root.LocalPath,source)||FolderExclusionRules.IsAtOrBelow(root.LocalPath,target))||
           FolderExclusionRules.IsAtOrBelow(target,source)||
           FolderExclusionRules.IsExcluded(source,_folderRepository.GetExcludedPaths(owner.Id),_folderRepository.GetIncludedPaths(owner.Id))||
           FolderExclusionRules.IsExcluded(target,_folderRepository.GetExcludedPaths(targetOwner.Id),_folderRepository.GetIncludedPaths(targetOwner.Id)))
            throw new IOException(UiLanguage.T("Ungültiges Ordnerziel."));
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
                UNION ALL SELECT 1 FROM scan_resume_directories WHERE local_directory=$p COLLATE NOCASE OR substr(local_directory,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM automatic_change_jobs WHERE local_path=$p COLLATE NOCASE OR substr(local_path,1,length($prefix))=$prefix COLLATE NOCASE
                UNION ALL SELECT 1 FROM automatic_file_package_progress WHERE directory=$p COLLATE NOCASE OR substr(directory,1,length($prefix))=$prefix COLLATE NOCASE);
            """;
        cmd.Parameters.AddWithValue("$p",target);cmd.Parameters.AddWithValue("$prefix",target+Path.DirectorySeparatorChar);
        return Convert.ToInt32(cmd.ExecuteScalar())!=0;
    }

    // A folder move has ONE durable scheduler identity and uses the existing
    // folder rename receipt for the atomic catalog phase. A cross-volume
    // copy is verified while the source still has its original name.
    private sealed record FolderMoveRecipe(string Source,string Target,
        long? FromRoot=null,long? ToRoot=null,string? CanonicalSource=null,string? CanonicalTarget=null,
        bool CopyPublished=false,bool CrossVolume=false);

    private SchedulerTaskPackage BuildFolderMovePackage(string key,string payload)
    {
        var request=JsonSerializer.Deserialize<FolderMoveRecipe>(payload)??throw new InvalidDataException("Invalid folder move recipe.");
        var rename=new CatalogRenameService(_database);
        var package=new SchedulerTaskPackage(key);
        string source=request.Source,target=request.Target;
        string quarantine=FolderTreeCopyService.QuarantinePath(source,key);
        package.AddStep(token=>
        {
            token.ThrowIfCancellationRequested();
            _scheduler.ReportProgress(key,"Ordner verschieben",0,2,source);
            var receipt=rename.PendingRenames().FirstOrDefault(row=>row.Id==key);
            var roots=_folderRepository.GetAll();
            var from=FolderExclusionRules.FindOwner(source,roots);
            var to=FolderExclusionRules.FindOwner(target,roots);
            if(from is null||to is null)throw new IOException("Monitored folder ownership changed.");
            if(receipt is null)
            {
                ValidateFolderMoveOnWorker(key,source,target,from);
                if(SourceFilePresence.Probe(source)!=FilePresence.Present||!Directory.Exists(source)||
                   SourceFilePresence.Probe(target)!=FilePresence.ConfirmedMissing||
                   SourceFilePresence.Probe(quarantine)!=FilePresence.ConfirmedMissing)
                    throw new IOException("Folder transfer endpoints are not verified.");
                request=request with {FromRoot=from.Id,ToRoot=to.Id,
                    CanonicalSource=FolderScanner.ResolveCanonicalFullPath(from,source),
                    CanonicalTarget=FolderScanner.ResolveCanonicalFullPath(to,target),
                    CrossVolume=!string.Equals(Path.GetPathRoot(source),Path.GetPathRoot(target),StringComparison.OrdinalIgnoreCase)};
                if(FolderExclusionRules.IsAtOrBelow(request.CanonicalTarget!,request.CanonicalSource!))
                    throw new IOException("Destination resolves to the same source subtree.");
                PersistWriteRecipe(key,request);
                rename.PrepareDirectoryRename(key,source,target,request.CanonicalSource!,request.CanonicalTarget!);
                receipt=rename.PendingRenames().Single(row=>row.Id==key);
            }
            if(request.FromRoot!=from.Id||request.ToRoot!=to.Id||
               request.CanonicalSource!=receipt.CanonicalSource||request.CanonicalTarget!=receipt.CanonicalTarget)
                throw new IOException("Folder transfer ownership changed after preparation.");
            if(!receipt.CatalogApplied)
            {
                if(request.CrossVolume)
                {
                    if(!request.CopyPublished)
                    {
                        FolderTreeCopyService.Materialize(source,target,key,false,()=>
                        {
                            request=request with {CopyPublished=true};PersistWriteRecipe(key,request);
                        },token);
                    }
                    // Replay finalizes the stage marker if publication was
                    // persisted immediately before a process interruption.
                    FolderTreeCopyService.Materialize(source,target,key,true,()=>{},token);
                    if(SourceFilePresence.Probe(source)==FilePresence.Present&&
                       SourceFilePresence.Probe(quarantine)==FilePresence.ConfirmedMissing)
                    {
                        FolderTreeCopyService.VerifyTrees(source,target,token);
                        token.ThrowIfCancellationRequested();
                        Directory.Move(source,quarantine);
                    }
                    if(SourceFilePresence.Probe(source)!=FilePresence.ConfirmedMissing||
                       SourceFilePresence.Probe(quarantine)!=FilePresence.Present||
                       SourceFilePresence.Probe(target)!=FilePresence.Present)
                        throw new IOException("Cannot verify the quarantined source and destination.");
                    // Revalidate after the atomic source rename. If another
                    // application changed a file, keep both trees and defer.
                    try { FolderTreeCopyService.VerifyTrees(quarantine,target,token); }
                    catch
                    {
                        // Before the catalog commit a safe atomic rename back
                        // restores the original path. Never remove the target.
                        // If rollback is blocked, the durable receipt remains.
                        if(SourceFilePresence.Probe(source)==FilePresence.ConfirmedMissing&&
                           SourceFilePresence.Probe(quarantine)==FilePresence.Present)
                            Directory.Move(quarantine,source);
                        throw;
                    }
                }
                else
                {
                    if(SourceFilePresence.Probe(source)==FilePresence.Present&&
                       SourceFilePresence.Probe(target)==FilePresence.ConfirmedMissing)
                    {
                        token.ThrowIfCancellationRequested();
                        Directory.Move(source,target);
                    }
                    if(SourceFilePresence.Probe(source)!=FilePresence.ConfirmedMissing||
                       SourceFilePresence.Probe(target)!=FilePresence.Present||!Directory.Exists(target))
                        throw new IOException("Cannot verify the physical folder move.");
                }
                // No token check between the final verified state and its
                // catalog commit. Recovery retains the same primary keys.
                rename.RebaseDirectory(source,target,receipt.CanonicalSource,receipt.CanonicalTarget,key,to.Id);
            }
            _scheduler.ReportProgress(key,"Ordner verschieben",1,2,target);
            return Task.CompletedTask;
        });
        package.AddStep(token=>
        {
            token.ThrowIfCancellationRequested();
            var receipt=rename.PendingRenames().FirstOrDefault(row=>row.Id==key);
            if(receipt is null)return Task.CompletedTask; // finalized before last cursor commit
            if(!receipt.CatalogApplied)throw new IOException("Folder catalog move is incomplete.");
            if(request.CrossVolume)
            {
                var presence=SourceFilePresence.Probe(quarantine);
                if(presence==FilePresence.Unknown)
                    throw new DurablePackageRetryException("Quarantined source is not reachable.");
                if(presence==FilePresence.Present)
                    FolderTreeCopyService.RemoveVerifiedSource(quarantine,target,token);
            }
            new UndoHistoryService(UndoOptions.Load()).RebaseSourcePaths(source,target,subtree:true);
            Dispatcher.Invoke(()=>RebaseRenamedTreePreferences(source,target,receipt.CanonicalSource,receipt.CanonicalTarget));
            rename.CompleteDirectoryRename(key);
            _scheduler.ReportProgress(key,"Ordner verschieben",2,2,target);
            return Task.CompletedTask;
        });
        return package;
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
            _scheduler.ReportProgress(key,"Ordner kopieren",0,0,request.Source);
            var clock=System.Diagnostics.Stopwatch.StartNew();
            int copied=0;
            FolderTreeCopyService.Materialize(request.Source,request.Target,key,request.Published,()=>
            {
                request=request with {Published=true};PersistWriteRecipe(key,request);
            },token,(count,path)=>
            {
                copied=count;
                _scheduler.ReportProgress(key,"Ordner kopieren",count,0,path);
            });
            var materializedMs=clock.ElapsedMilliseconds;
            _folderRepository.RegisterCreatedDirectory(owner.Id,request.Target);
            PCasaDiagnostics.WriteMessage("Folder.CopyRegistered",
                $"Key={key}; Source={request.Source}; Target={request.Target}; MaterializeMs={materializedMs}; RegisterMs={clock.ElapsedMilliseconds-materializedMs}");
            if(copied>0)_scheduler.ReportProgress(key,"Ordner kopieren",copied,copied,request.Source);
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
