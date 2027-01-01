using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using PCasa.App.Services;
using PCasa.App.Models;

namespace PCasa.App;

public partial class MainWindow
{
    private static bool ValidRenamePart(string text) =>
        !string.IsNullOrWhiteSpace(text) && text is not "." and not ".." &&
        text.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        !text.EndsWith(' ') && !text.EndsWith('.');

    private async Task<bool> ImageRenameAvailableAsync(long imageId)
    {
        try
        {
            var paths = await SelectedGalleryPathsAsync([imageId]);
            if (paths.Length != 1) return false;
            return await Task.Run(() => File.Exists(paths[0]));
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Rename.ImageAvailability", ex);
            return false;
        }
    }

    private async Task<bool> FolderRenameAvailableAsync(string path)
    {
        try
        {
            if (Path.GetPathRoot(path)?.TrimEnd('\\') ==
                path.TrimEnd('\\')) return false;
            return await Task.Run(() => Directory.Exists(path));
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Rename.FolderAvailability", ex);
            return false;
        }
    }

    private readonly HashSet<string> _renameAdmissions=new(StringComparer.OrdinalIgnoreCase);

    private bool _imageRenameInProgress;

    private System.Windows.Controls.Primitives.Popup? _inlineImageRenamePopup;
    private void BeginImageInlineRename(long id,string filename,Rect bounds)
        => OpenImageInlineRename(id,filename,BrowseSurface,bounds);

    private void OpenImageInlineRename(long id,string filename,FrameworkElement target,Rect bounds)
    {
        if(_imageRenameInProgress||RejectFaceFileOperation("RenameImage",id.ToString())||string.IsNullOrWhiteSpace(filename))return;
        if(_inlineImageRenamePopup is { } old)old.IsOpen=false;
        var text=new TextBox{Text=Path.GetFileNameWithoutExtension(filename),MinWidth=Math.Max(100,bounds.Width),MinHeight=23};
        var popup=new System.Windows.Controls.Primitives.Popup
        {
            PlacementTarget=target,Placement=System.Windows.Controls.Primitives.PlacementMode.Relative,
            HorizontalOffset=bounds.X,VerticalOffset=bounds.Y,StaysOpen=false,Child=text
        };
        _inlineImageRenamePopup=popup;
        ScrollChangedEventHandler closeOnScroll=(_,e)=>
        {
            if(e.HorizontalChange!=0||e.VerticalChange!=0)popup.IsOpen=false;
        };
        bool gallery=ReferenceEquals(target,BrowseSurface);
        if(gallery)BrowseScrollViewer.ScrollChanged+=closeOnScroll;
        popup.Closed+=(_,_)=>{
            if(gallery)BrowseScrollViewer.ScrollChanged-=closeOnScroll;
            if(ReferenceEquals(_inlineImageRenamePopup,popup))_inlineImageRenamePopup=null;
        };
        text.Loaded+=(_,_)=>{text.Focus();text.SelectAll();};
        text.PreviewKeyDown+=async (_,e)=>
        {
            if(e.Key==System.Windows.Input.Key.Escape){e.Handled=true;popup.IsOpen=false;return;}
            if(e.Key!=System.Windows.Input.Key.Enter)return;
            e.Handled=true;
            var candidate=text.Text.Trim();
            if(!ValidBatchName(candidate))
            {
                PcasaDialog.Show(this,UiLanguage.T("Ungültiger Name."),"PCasa",MessageBoxButton.OK,MessageBoxImage.Warning);
                return;
            }
            popup.IsOpen=false;
            await RenameImageWithNameAsync(id,candidate);
        };
        popup.IsOpen=true;
    }

    private Task RenameImageAsync(long imageId)
    {
        if(_imageRenameInProgress||RejectFaceFileOperation("RenameImage",imageId.ToString()))
            return Task.CompletedTask;
        if(_viewerOpen&&_viewerImageInfo is { } info&&info.Id==imageId)
        {
            if(_viewerFullscreenWindow?.Content is FrameworkElement fullscreen)
                OpenImageInlineRename(imageId,info.FileName,fullscreen,
                    new Rect(16,Math.Max(0,fullscreen.ActualHeight-40),Math.Min(360,Math.Max(100,fullscreen.ActualWidth-32)),24));
            else
                OpenImageInlineRename(imageId,info.FileName,ViewerToolbarImageTitle,
                    new Rect(0,0,Math.Min(360,Math.Max(100,ViewerToolbarImageTitle.ActualWidth)),24));
            return Task.CompletedTask;
        }
        if(BrowseSurface.TryGetFilenameRenameBounds(imageId,out var filename,out var bounds))
        {
            var top=BrowseScrollViewer.VerticalOffset;
            var height=BrowseScrollViewer.ViewportHeight;
            if(bounds.Top<top||bounds.Bottom>top+height)
            {
                BrowseScrollViewer.ScrollToVerticalOffset(Math.Max(0,bounds.Top-height/2));
                BrowseScrollViewer.UpdateLayout();
                if(!BrowseSurface.TryGetFilenameRenameBounds(imageId,out filename,out bounds))
                    return Task.CompletedTask;
            }
            BeginImageInlineRename(imageId,filename,bounds);
        }
        return Task.CompletedTask;
    }

    private async Task RenameImageWithNameAsync(long imageId,string requestedName)
    {
        if (_imageRenameInProgress || RejectFaceFileOperation("RenameImage",imageId.ToString()) || !ValidBatchName(requestedName)) return;
        _imageRenameInProgress=true;
        try { await RenameImageCoreAsync(imageId,requestedName); }
        finally { _imageRenameInProgress=false; }
    }

    private async Task RenameImageCoreAsync(long imageId,string requestedName)
    {
        if(RejectFaceFileOperation("RenameImage",imageId.ToString()))return;
        string source;
        try
        {
            var paths = await SelectedGalleryPathsAsync([imageId]);
            if (paths.Length != 1) return;
            source = paths[0];
            if (!await Task.Run(()=>File.Exists(source))) return;
        }
        catch (Exception ex) { ShowFileActionError(ex); return; }
        var ext = Path.GetExtension(source);
        var currentName = Path.GetFileNameWithoutExtension(source);
        var name = requestedName;
        if (name == currentName) return;
        var target = Path.Combine(Path.GetDirectoryName(source)!, name + ext);
        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
            return; // No overwrite or ambiguous case-only rename.
        if(RejectFaceFileOperation("RenameImageBeforeCommit",source))return;
        var identity=imageId+"|"+source+"|"+target;
        if(!_renameAdmissions.Add(identity))return;
        var key = "image:rename:" + Guid.NewGuid().ToString("N");
        BeginVisibleManualOperation(key, UiLanguage.T("Bild umbenennen"), 1);
        try
        {
            var request = new ImageRenameRecipe(imageId, source, target);
            // Reuse an unresolved identical rename rather than creating
            // another identity after a temporary OS sharing violation.
            var pending=await Task.Run(()=>DurablePackageJournal.OpenExisting(_database).Pending()
                .Where(row=>row.Type=="image-rename-v1")
                .FirstOrDefault(row=>JsonSerializer.Deserialize<ImageRenameRecipe>(row.Payload) is { } prior&&
                    prior.ImageId==imageId&&string.Equals(prior.Path,source,StringComparison.OrdinalIgnoreCase)&&
                    string.Equals(prior.Destination,target,StringComparison.OrdinalIgnoreCase)));
            if(pending is not null)
            {
                // A deliberate second attempt may also resume a previously
                // manually deferred legacy task, using its original identity.
                if(pending.State=="deferred"&&pending.RetryAfterUtc is null)
                    await Task.Run(()=>_scheduler.RetryDurableTask(pending.Key));
                return;
            }
            var completion=await _scheduler.AdmitDurableRecipeAsync(key, "image-rename-v1",
                JsonSerializer.Serialize(request), SchedulerPriority.ManualAction);
            await completion;
            if (_shutdownStarted || Dispatcher.HasShutdownStarted) return;
            if (_viewerOpen && _viewerImageInfo is { } current && current.Id==imageId)
            {
                // Renaming does not change the image or its edit history.
                // Keep the loaded pixels and use the newly committed path.
                _viewerImageInfo=current with { LocalPath=target,FileName=Path.GetFileName(target) };
                UpdateViewerSequenceTitle();
                _=UpdateSidebarContentAsync();
            }
            await RefreshCommittedGalleryImagesAsync(new[]{imageId});
            _ = RefreshRestoreBadgesAsync();
            StatusText.Text = UiLanguage.T("Umbenannt: ") + Path.GetFileName(target);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_shutdownStarted) ShowFileActionError(ex); }
        finally { _renameAdmissions.Remove(identity); EndVisibleManualOperation(key); }
    }

    private sealed record ImageRenameRecipe(long ImageId, string Path,
        string Destination, string? OriginalHash = null);

    private SchedulerTaskPackage BuildImageRenamePackage(string key, string payload)
    {
        var request = JsonSerializer.Deserialize<ImageRenameRecipe>(payload)
            ?? throw new InvalidDataException("Invalid image rename recipe.");
        var package = new SchedulerTaskPackage(key);
        package.AddStep(token =>
        {
            token.ThrowIfCancellationRequested();
            _scheduler.ReportProgress(key,UiLanguage.T("Bild umbenennen"),0,1,request.Path);
            ApplyImageRenameStep(key,key,request,value=>{request=value;PersistWriteRecipe(key,request);},token);
            _scheduler.ReportProgress(key,UiLanguage.T("Bild umbenennen"),1,1,request.Destination);
            return Task.CompletedTask;
        });
        return package;
    }

    private void ApplyImageRenameStep(string key,string intent,ImageRenameRecipe request,
        Action<ImageRenameRecipe> persist,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var source = request.Path;
        var target = request.Destination;
        RequireEarlierImageFileOperations(key,source,target);
        var root = _folderRepository.GetAll().Where(entry =>
            FolderExclusionRules.IsAtOrBelow(source, entry.LocalPath))
            .OrderByDescending(entry => entry.LocalPath.Length)
            .FirstOrDefault() ?? throw new IOException(
                "Bild liegt nicht in einem überwachten Ordner.");
        using var ownSource=OriginalFileMutationReceipts.Begin(source);
        using var ownTarget=OriginalFileMutationReceipts.Begin(target);
        using var guard = SourceFileLocks.EnterPair(source, target, token);
        var sourcePresence = SourceFilePresence.Probe(source);
        var targetPresence = SourceFilePresence.Probe(target);
        if (sourcePresence == FilePresence.Present &&
            targetPresence == FilePresence.ConfirmedMissing &&
            CatalogImageIdAtPath(source) == request.ImageId)
        {
            if(_imageCatalog.HasRelocationTargetConflict(request.ImageId,target,root))
                throw new IOException("Datei bereits vorhanden: "+target);
            var hash = WriteHash(source);
            if (request.OriginalHash is not null && hash != request.OriginalHash)
                throw new IOException("Rename source changed after preparation.");
            request = request with { OriginalHash = hash };
            persist(request);
            if (!_imageCatalog.PendingRelocationIds().Contains(intent))
                _imageCatalog.BeginRelocationIntent(intent, request.ImageId, source, target, root.Id);
            File.Move(source, target);
        }
        else if (sourcePresence != FilePresence.ConfirmedMissing ||
            targetPresence != FilePresence.Present || request.OriginalHash is null ||
            WriteHash(target) != request.OriginalHash)
            throw new IOException("Unklarer oder inzwischen veränderter Dateizustand: " + source);

        if (CatalogImageIdAtPath(target) != request.ImageId &&
            !_imageCatalog.RelocateImage(request.ImageId, source, target, root,
                token, relocationIntentId: intent))
            throw new IOException("Datei wurde umbenannt; Katalogaktualisierung ausstehend.");
        new UndoHistoryService(UndoOptions.Load())
            .RebaseSourcePaths(source, target, subtree: false);
        ownSource.ConfirmMissing();
        var renamedFile=new FileInfo(target);
        ownTarget.Confirm(renamedFile.Length,renamedFile.LastWriteTimeUtc.Ticks);
    }

    private Task<bool> MoveCatalogFolderAsync(string source,string destination,bool transfer)
        =>MoveCatalogFolderCoreAsync(source,destination,transfer,FolderCopyMonitoringRequested(source));

    private Task<bool> MoveCatalogFolderCoreAsync(string source,string destination,bool transfer,bool monitorTarget)
        => MoveCatalogFolderCoreWithErrorAsync(source,destination,transfer,monitorTarget,null);

    private async Task<bool> MoveCatalogFolderCoreWithErrorAsync(string source,string destination,bool transfer,bool monitorTarget,
        Action<Exception>? reportError)
    {
        void ReportError(Exception ex)
        {
            if (reportError is null) ShowFileActionError(ex);
            else reportError(ex);
        }
        if(RejectFaceFileOperation("RenameFolderAfterDialog",source))return false;
        string title=transfer?"Ordner verschieben":"Ordner umbenennen";
        // Stop stale producer callbacks; the source-generation fence below
        // independently protects committed SQLite state.
        _backgroundCurrentScanCancellation?.Cancel();
        _activeScanCancellation?.Cancel();
        _backgroundDebounceTimer?.Stop();
        bool physicalRename=!transfer&&DisplayedMonitoredRoot(source) is null;
        if(!transfer&&!physicalRename&&_explorerModeActive)HideExplorerFolders();
        // Keep Explorer active for the explicitly requested tree transfer.
        source=FolderExclusionRules.Normalize(source);
        destination=FolderExclusionRules.Normalize(destination);
        if(!transfer&&!physicalRename)
        {
            // A second click must resume a prepared rename rather than
            // produce another durable identity for the same endpoints.
            try
            {
                var old=await Task.Run(()=>
                {
                    var receipts=new CatalogRenameService(_database).PendingRenames();
                    var matches=DurablePackageJournal.OpenExisting(_database).Pending()
                        .Where(row=>row.Type=="folder-rename-v1")
                        .Select(row=>(Row:row,Recipe:JsonSerializer.Deserialize<FolderRenameRecipe>(row.Payload)))
                        .Where(item=>item.Recipe is not null&&
                            string.Equals(item.Recipe.Path,source,StringComparison.OrdinalIgnoreCase)&&
                            string.Equals(item.Recipe.Destination,destination,StringComparison.OrdinalIgnoreCase))
                        .OrderBy(item=>item.Row.Sequence).ToArray();
                    var prepared=matches.Where(item=>item.Row.CompletedSteps>0||
                        receipts.Any(r=>r.Id==item.Row.Key)||item.Recipe!.CanonicalSource is not null||
                        item.Row.State is "running" or "queued").ToArray();
                    if(prepared.Length>1)throw new IOException("Mehrere vorbereitete Umbenennungsaufträge für dieselben Ordner.");
                    var selected=prepared.Length==1?prepared[0]:matches.FirstOrDefault();
                    var duplicates=matches.Where(item=>item.Row.Key!=selected.Row?.Key&&
                        item.Row.State=="deferred"&&item.Row.CompletedSteps==0&&
                        item.Recipe!.CanonicalSource is null&&!receipts.Any(r=>r.Id==item.Row.Key))
                        .Select(item=>item.Row.Key).ToArray();
                    return (selected.Row,duplicates);
                });
                if(old.Row is not null)
                {
                    foreach(var duplicate in old.duplicates)
                        await _scheduler.DeleteDurableTaskAsync(duplicate);
                    if(old.Row.State=="deferred"&&old.Row.RetryAfterUtc is null)
                        await Task.Run(()=>_scheduler.RetryDurableTask(old.Row.Key));
                    else if(old.Row.State=="paused")
                        await Task.Run(()=>_scheduler.ResumeDurableTask(old.Row.Key));
                    return true;
                }
            }
            catch(Exception ex){ReportError(ex);return false;}
        }
        // New physical renames and all moves use the same persistent move
        // strategy. Legacy monitored renames retain their recovery protocol.
        bool useMove=transfer||physicalRename;
        if(useMove)
        {
            try
            {
                var pending=await Task.Run(()=>DurablePackageJournal.OpenExisting(_database).Pending()
                    .Where(row=>row.Type=="folder-move-v1")
                    .FirstOrDefault(row=>JsonSerializer.Deserialize<FolderMoveRecipe>(row.Payload) is { } prior&&
                        string.Equals(prior.Source,source,StringComparison.OrdinalIgnoreCase)&&
                        string.Equals(prior.Target,destination,StringComparison.OrdinalIgnoreCase)));
                if(pending is not null)
                {
                    if(pending.State=="deferred")await Task.Run(()=>_scheduler.RetryDurableTask(pending.Key));
                    else if(pending.State=="paused")await Task.Run(()=>_scheduler.ResumeDurableTask(pending.Key));
                    return false;
                }
            }
            catch(Exception ex){ReportError(ex);return false;}
        }
        var key = (useMove?"folder:move:":"folder:rename:") + Guid.NewGuid().ToString("N");
        BeginVisibleManualOperationForDirectory(key, UiLanguage.T(title), 0,destination);
        bool completed=false;
        try
        {
            var completion=useMove
                ?await _scheduler.AdmitDurableRecipeAsync(key,"folder-move-v1",
                    JsonSerializer.Serialize(new FolderMoveRecipe(source,destination,AutoMonitorTarget:monitorTarget,RenameOnly:physicalRename)),SchedulerPriority.ManualAction)
                :await _scheduler.AdmitDurableRecipeAsync(key,"folder-rename-v1",
                    JsonSerializer.Serialize(new FolderRenameRecipe(source,destination)),SchedulerPriority.ManualAction);
            await completion;
            if(await Task.Run(()=>DurablePackageJournal.OpenExisting(_database).CompletedPayload(key)) is null)return false;
            if (_shutdownStarted || Dispatcher.HasShutdownStarted) return true;
            // The durable package has already published the new tree and
            // gallery. Only independent housekeeping runs after completion.
            RefreshBackgroundMonitor();
            _ = RefreshRestoreBadgesAsync();
            completed=true;
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (DurablePackageRetryException ex) when(useMove)
        {
            // Only a published move with a persisted cache remainder counts
            // as successful. Earlier copy/verification failures still report.
            var cleanup=await Task.Run(()=>DurablePackageJournal.OpenExisting(_database).Pending()
                .FirstOrDefault(row=>row.Key==key&&row.CompletedSteps>=4&&row.State=="deferred"));
            if(cleanup is null||JsonSerializer.Deserialize<FolderMoveRecipe>(cleanup.Payload)?.CacheCleanup is not {Length:>0})
            {ReportError(ex);return false;}
            completed=true;
            if(!_shutdownStarted&&!Dispatcher.HasShutdownStarted)
            {
                RefreshBackgroundMonitor();
                _=RefreshRestoreBadgesAsync();
            }
            return true;
        }
        catch (Exception ex) { ReportError(ex);return false; }
        finally
        {
            EndVisibleManualOperation(key);
            if(completed&&!_shutdownStarted&&!Dispatcher.HasShutdownStarted)
                PublishTransferCompletionStatus(UiLanguage.T(transfer?"Ordner verschoben: ":"Ordner umbenannt: ")+destination);
        }
    }

    private sealed record FolderRenameRecipe(string Path, string Destination,
        string? CanonicalSource = null, string? CanonicalTarget = null,bool Transfer=false);

    private SchedulerTaskPackage BuildFolderRenamePackage(string key, string payload)
    {
        var request = JsonSerializer.Deserialize<FolderRenameRecipe>(payload)
            ?? throw new InvalidDataException("Invalid folder rename recipe.");
        var package = new SchedulerTaskPackage(key);
        package.AddStep(token =>
        {
            token.ThrowIfCancellationRequested();
            var source = request.Path;
            var target = request.Destination;
            using var ownSource=OriginalFileMutationReceipts.Begin(source);
            using var ownTarget=OriginalFileMutationReceipts.Begin(target);
            var rename = new CatalogRenameService(_database);
            var receipt = rename.PendingRenames().FirstOrDefault(row => row.Id == key);
            var sourcePresence = SourceFilePresence.Probe(source);
            var targetPresence = SourceFilePresence.Probe(target);
            PCasaDiagnostics.WriteMessage("Folder.RenameEndpoints",
                $"Key={key}; Source={source}; SourcePresence={sourcePresence}; Target={target}; TargetPresence={targetPresence}; Receipt={receipt?.Id??"-"}; CatalogApplied={receipt?.CatalogApplied}");
            if(sourcePresence==FilePresence.Unknown||targetPresence==FilePresence.Unknown)
                throw new DurablePackageRetryException("Ordnerzustand vorübergehend nicht überprüfbar: "+source+" → "+target);
            if(sourcePresence==FilePresence.Present&&targetPresence==FilePresence.Present)
                throw new IOException("Der Zielname ist bereits vorhanden: "+target);
            if (sourcePresence == FilePresence.Present &&
                targetPresence == FilePresence.ConfirmedMissing &&
                receipt?.CatalogApplied != true)
            {
                if (!Directory.Exists(source))
                    throw new IOException("Rename source is not a directory.");
                var owner = _folderRepository.GetAll().Where(entry =>
                    FolderExclusionRules.IsAtOrBelow(source, entry.LocalPath))
                    .OrderByDescending(entry => entry.LocalPath.Length)
                    .FirstOrDefault() ?? throw new IOException(
                        "Ordner liegt nicht innerhalb eines überwachten Bereichs.");
                if(request.Transfer)
                    ValidateFolderMoveOnWorker(key,source,target,owner);
                var canonicalSource = FolderScanner.ResolveCanonicalFullPath(owner, source);
                var canonicalTarget = CatalogRenameService.CanonicalTarget(owner, source, target);
                if (request.CanonicalSource is not null &&
                    (!string.Equals(request.CanonicalSource, canonicalSource, StringComparison.OrdinalIgnoreCase) ||
                     !string.Equals(request.CanonicalTarget, canonicalTarget, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("Folder rename source changed after preparation.");
                request = request with { CanonicalSource = canonicalSource, CanonicalTarget = canonicalTarget };
                PersistWriteRecipe(key, request);
                if (receipt is null)
                    rename.PrepareDirectoryRename(key, source, target, canonicalSource, canonicalTarget);
                token.ThrowIfCancellationRequested();
                Directory.Move(source, target);
                rename.RebaseDirectory(source, target, canonicalSource, canonicalTarget, key);
            }
            else if (sourcePresence == FilePresence.ConfirmedMissing &&
                targetPresence == FilePresence.Present && Directory.Exists(target) &&
                receipt is not null)
            {
                if (!receipt.CatalogApplied)
                    rename.RebaseDirectory(source, target, receipt.CanonicalSource, receipt.CanonicalTarget, key);
                request = request with { CanonicalSource = receipt.CanonicalSource,
                    CanonicalTarget = receipt.CanonicalTarget };
                PersistWriteRecipe(key, request);
            }
            else throw new IOException("Ordnerumbenennung nicht eindeutig: "+source+" ("+sourcePresence+") → "+target+" ("+targetPresence+").");
            ownSource.ConfirmMissing();
            var renamedDirectory=new DirectoryInfo(target);
            ownTarget.ConfirmDirectory(renamedDirectory.CreationTimeUtc.Ticks,renamedDirectory.LastWriteTimeUtc.Ticks);
            _scheduler.ReportProgress(key, UiLanguage.T(request.Transfer?"Ordner verschieben":"Ordner umbenennen"), 1, 2, target);
            return Task.CompletedTask;
        });
        package.AddStep(token =>
        {
            token.ThrowIfCancellationRequested();
            if (request.CanonicalSource is not { } oldCanonical ||
                request.CanonicalTarget is not { } newCanonical)
                throw new IOException("Folder rename receipt incomplete.");
            new UndoHistoryService(UndoOptions.Load())
                .RebaseSourcePaths(request.Path, request.Destination, subtree: true);
            Dispatcher.Invoke(() => RebaseRenamedTreePreferences(request.Path,
                request.Destination, oldCanonical, newCanonical));
            var rename = new CatalogRenameService(_database);
            if (rename.PendingRenames().Any(row => row.Id == key && row.CatalogApplied))
                rename.CompleteDirectoryRename(key);
            _scheduler.ReportProgress(key, UiLanguage.T(request.Transfer?"Ordner verschieben":"Ordner umbenennen"), 2, 2, request.Destination);
            return Task.CompletedTask;
        });
        AddFolderMutationPublication(package, key, request.Path, request.Destination);
        return package;
    }

    // One publication step for both rename and move, also on restart. The
    // scheduler retains P0 until the catalog-backed tree/gallery are current.
    private void AddFolderMutationPublication(SchedulerTaskPackage package,
        string key, string source, string destination)
    {
        package.AddStep(async token =>
        {
            token.ThrowIfCancellationRequested();
            _scheduler.RefreshRebasedAutomaticPlacements(source, destination);
            await Dispatcher.InvokeAsync(async () =>
            {
                if (_shutdownStarted || Dispatcher.HasShutdownStarted) return;
                await _scheduler.ExecuteDependentStepAsync(key, async () =>
                {
                    if (FoldersTree.SelectedItem is TreeViewItem selected &&
                        selected.Tag is FolderTreeTag selectedTag &&
                        FolderExclusionRules.IsAtOrBelow(selectedTag.FullPath, source))
                        selected.Tag = CreateFolderTreeTag(
                            destination + selectedTag.FullPath[source.Length..],
                            selectedTag.PhotoFolderId);
                    // The old visual expansion set must not override the
                    // preferences already rebased by the committed operation.
                    // Only retire stale UI projections; durable receipts at
                    // either name are reconstructed from the committed queue.
                    foreach (var pending in _backgroundPending.Values.Where(item =>
                        item.Kind == BackgroundFolderChangeKind.ScanFilePackage &&
                        FolderExclusionRules.IsAtOrBelow(item.Path, source)).ToArray())
                    {
                        var oldKey = AutomaticTaskKey(pending);
                        _backgroundPending.Remove(oldKey);
                        _filePackageReadVersions.Remove(oldKey);
                        _automaticRetry.Clear(oldKey);
                    }
                    _folderTreeInitialized = false;
                    await RefreshFolderMutationProjectionAsync(refreshMonitor: false);
                    if (_explorerModeActive) PublishPhysicalCopyRoot(destination);
                });
            }).Task.Unwrap();
        });
    }

    private async Task ObserveRecoveredFolderMutationAsync(Task completion, string key)
    {
        string? status=null;
        try
        {
            await completion;
            var payload=await Task.Run(()=>DurablePackageJournal.OpenExisting(_database).CompletedPayload(key));
            if(payload is null)return;
            if (!_shutdownStarted && !Dispatcher.HasShutdownStarted)
            {
                bool publishedByPackage = key.StartsWith("folder:move:",StringComparison.Ordinal) ||
                    key.StartsWith("folder:rename:",StringComparison.Ordinal);
                if (publishedByPackage) RefreshBackgroundMonitor();
                else await RefreshFolderMutationProjectionAsync();
                if(key.StartsWith("folder:copy:",StringComparison.Ordinal)||
                   key.StartsWith("folder:move:",StringComparison.Ordinal))
                {
                    using var document=JsonDocument.Parse(payload);
                    if(document.RootElement.TryGetProperty("Target",out var target)&&target.GetString() is string path)
                    {
                        bool renameOnly=document.RootElement.TryGetProperty("RenameOnly",out var flag)&&flag.ValueKind==JsonValueKind.True;
                        status=UiLanguage.T(key.StartsWith("folder:copy:",StringComparison.Ordinal)
                            ?"Ordner kopiert: ":renameOnly?"Ordner umbenannt: ":"Ordner verschoben: ")+path;
                        if(_explorerModeActive&&!publishedByPackage)PublishPhysicalCopyRoot(path);
                    }
                }
                else if(key.StartsWith("folder:filesystem-delete:",StringComparison.Ordinal))
                {
                    using var document=JsonDocument.Parse(payload);
                    if(document.RootElement.TryGetProperty("Path",out var field)&&field.GetString() is string path)
                    {
                        ForgetDeletedFolderProjection(path);
                        status=UiLanguage.T("Ordner dauerhaft gelöscht: ")+path;
                        if(_explorerModeActive)PublishPhysicalCopyRoot(path);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { PCasaDiagnostics.Write("Folder.Mutation.Recovery", ex); }
        finally
        {
            if (!_shutdownStarted && !Dispatcher.HasShutdownStarted)
            {
                EndVisibleManualOperation(key);
                if(status is not null)
                {
                    if(IsVisibleTransfer(key))PublishTransferCompletionStatus(status);
                    else if(_visibleManualOperations.Count==0)StatusText.Text=status;
                }
            }
        }
    }

    private void RebaseRenamedTreePreferences(string oldPath, string newPath,
        string oldCanonical, string newCanonical)
    {
        static string? Rewrite(string? value, string before, string after)
            => value is not null &&
               FolderExclusionRules.IsAtOrBelow(value, before)
                ? after + value[before.Length..] : value;

        _appearance.SelectedTreePath = Rewrite(
            _appearance.SelectedTreePath, oldPath, newPath);
        _appearance.ExpandedTreePaths = (_appearance.ExpandedTreePaths ?? [])
            .Select(path => Rewrite(path, oldPath, newPath)!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _appearance.LastFolderCanonicalPath = Rewrite(
            _appearance.LastFolderCanonicalPath, oldCanonical, newCanonical);
        foreach(var (id,placement) in _appearance.VirtualAlbumPlacements.ToArray())
        {
            var anchor=Rewrite(placement.AnchorPath,oldPath,newPath);
            if(anchor!=placement.AnchorPath)_appearance.VirtualAlbumPlacements[id]=placement with {AnchorPath=anchor};
        }
        var empties = _createdEmptyFolderPaths
            .Select(path => Rewrite(path, oldPath, newPath)!)
            .ToArray();
        _createdEmptyFolderPaths.Clear();
        foreach (var path in empties) _createdEmptyFolderPaths.Add(path);
        SaveAppearance();
    }
}
