using System.IO;
using System.Windows;
using PCasa.App.Services;
using PCasa.App.Data;

namespace PCasa.App;

// Read-only projection of the existing automatic scan queue and current
// scheduler execution. The taskmanager never owns a second scanner or queue.
public sealed record AutomaticScanTask(
    string Key, string Title, string Directory, string Progress,
    string Status, int Priority, long Order, bool CanStop = true,
    string? CatalogDirectory = null);

public partial class MainWindow
{
    private TaskManagerWindow? _taskManagerWindow;

    private async Task RefreshCanceledFolderMoveAsync(FolderMoveRecipe move)
    {
        try
        {
            await RefreshFolderMutationProjectionAsync();
            var roots=_folderRepository.GetAll();
            var scans=new List<Task>();
            foreach(var path in new[]{move.Source,move.Target})
            {
                var owner=FolderExclusionRules.FindOwner(path,roots);
                if(owner is not null&&await Task.Run(()=>Directory.Exists(path)))
                    scans.Add(ScheduleCompleteFolderScanAsync(path,SchedulerPriority.ManualAction,null,
                        CancellationToken.None,expectedMonitoredFolderId:owner.Id));
            }
            await Task.WhenAll(scans);
        }
        catch(Exception ex){PCasaDiagnostics.Write("Folder.MoveCancelProjection",ex);}
    }

    private static bool TryInitialTaskId(string key, out long folderId)
    {
        folderId = 0;
        return key.StartsWith("initial:", StringComparison.Ordinal) &&
            long.TryParse(key.AsSpan("initial:".Length), out folderId);
    }

    // A UI reorder acknowledges the durable scheduler decision immediately.
    // Waiting for a NAS scanner's cancellation callbacks here kept the
    // Taskmanager's _acting flag raised and disabled EVERY action button,
    // even though the new rank was already committed to SQLite.
    private static void RequestTaskManagerYield(CancellationTokenSource cancellation)
    {
        if (cancellation.IsCancellationRequested) return;
        try
        {
            _ = cancellation.CancelAsync().ContinueWith(task =>
            {
                if (task.Exception is not null)
                    PCasaDiagnostics.Write("Taskmanager.Yield", task.Exception);
            }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
        }
        catch (ObjectDisposedException) { }
    }

    // The ONE scheduler owns priority and relative dispatch order for
    // every active task key, independent of original work type. These are
    // owner notifications for the existing physical scanner cursors, not
    // a second Taskmanager queue or a reordered copy of the rows.
    private async Task<bool> MoveGlobalTaskAsync(string key, string targetKey,
        IReadOnlyList<SchedulerTaskOrderItem> allAcceptedKeys)
    {
        return await MoveGlobalTasksAsync(new[]{key},targetKey,allAcceptedKeys);
    }

    private async Task<bool> MoveGlobalTasksAsync(IReadOnlyCollection<string> keys,string targetKey,
        IReadOnlyList<SchedulerTaskOrderItem> allAcceptedKeys)
    {
        if(keys.Contains(PCasaScheduler.ContinuousReviewKey)||
            targetKey==PCasaScheduler.ContinuousReviewKey)return false;
        var moved = await Task.Run(() =>
            _scheduler.MoveTasksGlobally(keys, targetKey, allAcceptedKeys));
        if (!moved) return false;

        // Both ends of a move can change which first import is next.
        // The active import may have been selected before that move, or
        // the pending-root lookup may still be running on a worker.
        bool movedImport=false;
        foreach(var key in keys)
            if(TryInitialTaskId(key,out var importId))
            {
                movedImport=true;_initialScanAttempted.Remove(importId);
            }
        if(movedImport||TryInitialTaskId(targetKey,out _))ReconsiderInitialImportOrder();

        // Every automatic scan (including ScanFile/"Import file") belongs
        // to the SAME scan owner. Previously only full-root reviews received
        // the reorder notification, so moving a waiting ScanFile above other
        // work changed its displayed rank without changing the in-flight
        // batch. This does NOT create or duplicate any scanner work.
        var changesAutomaticOrder =
            keys.Any(key=>key.StartsWith("automatic:",StringComparison.Ordinal)) ||
            targetKey.StartsWith("automatic:", StringComparison.Ordinal);
        if (changesAutomaticOrder)
        {
            ReconsiderBackgroundAdmissionOrder(rebuildBatch: true);
            if (_backgroundScanInitialized && !_backgroundMonitorClosing)
                RefreshBackgroundMonitor();
            _backgroundDebounceTimer?.Start();
        }
        _scheduler.NotifyTaskViewChanged();
        return true;
    }

    private async Task<bool> ResumeAutomaticScanAsync(string key)
    {
        if (!TryInitialTaskId(key, out var folderId)) return false;
        // Resume, like pause, commits a control-plane decision through
        // the existing manual write gate, not a catalog-read recipe.
        var restored = await Task.Run(() =>
            _folderRepository.SetPendingFirstImportPaused(folderId, false));
        if (restored)
        {
            _initialScanAttempted.Remove(folderId);
            QueuePendingInitialScans();
        }
        return restored;
    }

    private async Task<bool> PauseInitialImportAsync(string key)
    {
        if (!TryInitialTaskId(key, out var folderId)) return false;
        // Persist the pause first. Otherwise cancellation is mistaken for a
        // scheduler yield and the initial-import pump can restart immediately.
        var paused = await Task.Run(() =>
            _folderRepository.SetPendingFirstImportPaused(folderId, true));
        if (!paused) return false;
        _initialScanAttempted.Add(folderId);
        if (_initialScanActive && _initialScanTaskKey == key &&
            _initialScanCancellation is { IsCancellationRequested: false } active)
        {
            _initialScanStopRequested = true;
            RequestTaskManagerYield(active);
        }
        _scheduler.NotifyTaskViewChanged();
        return true;
    }

    private async Task<bool> StartTaskNowAsync(string key)
    {
        if(key==FaceRegrouping.FollowUpKey||key=="pixels:backfill")
            return await Task.Run(()=>_scheduler.PromoteLiveTaskNow(key));
        if(key==PCasaScheduler.ContinuousReviewKey)
        {
            if(!_backgroundScanInitialized||_backgroundScanSettings?.Enabled!=true)return false;
            if(!await Task.Run(()=>
                (!_scheduler.IsExternalTaskPaused(key)||_scheduler.SetExternalTaskPaused(key,false))&&
                _scheduler.PromoteTaskNow(key)))return false;
            ReconsiderBackgroundAdmissionOrder();
            _backgroundDebounceTimer?.Start();
            RefreshBackgroundMonitor();
            _scheduler.NotifyTaskViewChanged();
            return true;
        }
        if (!TryInitialTaskId(key, out var folderId))
        {
            if (!key.StartsWith("automatic:", StringComparison.Ordinal))
                return await Task.Run(() => _scheduler.IsSessionTask(key) &&
                    _scheduler.SetSessionTaskPaused(key, false) && _scheduler.PromoteTaskNow(key));
            if (!await Task.Run(() =>
                (!_scheduler.IsExternalTaskPaused(key) || _scheduler.SetExternalTaskPaused(key, false)) &&
                _scheduler.PromoteTaskNow(key))) return false;
            _automaticRetry.Clear(key);
            ReconsiderBackgroundAdmissionOrder(rebuildBatch: true);
            _backgroundDebounceTimer?.Start();
            _scheduler.NotifyTaskViewChanged();
            return true;
        }
        // Promote before releasing the pause so the existing import cannot
        // start with an obsolete rank.
        if (!await Task.Run(() => _scheduler.PromoteTaskNow(key))) return false;
        await Task.Run(() => _folderRepository.SetPendingFirstImportPaused(folderId, false));
        _initialScanAttempted.Remove(folderId);
        ReconsiderInitialImportOrder();
        _scheduler.NotifyTaskViewChanged();
        return true;
    }

    private async Task<bool> PauseAutomaticTaskAsync(string key)
    {
        if (key == PCasaScheduler.ContinuousReviewKey)
        {
            if (!await Task.Run(() => _scheduler.SetExternalTaskPaused(key, true))) return false;
            foreach (var queued in _backgroundPending.Where(entry =>
                entry.Value.Kind == BackgroundFolderChangeKind.RescanRoot).ToArray())
            {
                queued.Value.Resume?.Dispose();
                _backgroundPending.Remove(queued.Key);
            }
            if (_backgroundActiveScanKind == BackgroundFolderChangeKind.RescanRoot &&
                _backgroundCurrentScanCancellation is { IsCancellationRequested: false } review)
                RequestTaskManagerYield(review);
            _scheduler.NotifyTaskViewChanged();
            return true;
        }
        if (!key.StartsWith("automatic:", StringComparison.Ordinal))
            return false;
        var paused = await Task.Run(() => _scheduler.SetExternalTaskPaused(key, true));
        if (!paused) return false;
        if (_backgroundInFlight is { } inflight &&
            inflight.Skip(_backgroundInFlightIndex).Any(scan =>
                string.Equals(AutomaticTaskKey(scan), key, StringComparison.Ordinal)))
        {
            _backgroundOrderChanged = true;
            // Pausing a waiting row must not cancel an unrelated active scan.
            if (_backgroundLiveTaskKey == key &&
                _backgroundCurrentScanCancellation is { IsCancellationRequested: false } running)
                RequestTaskManagerYield(running);
        }
        _scheduler.NotifyTaskViewChanged();
        return true;
    }

    private async Task<bool> ResumePausedTaskAsync(string key)
    {
        if (TryInitialTaskId(key, out _))
            return await ResumeAutomaticScanAsync(key);
        if (!key.StartsWith("automatic:", StringComparison.Ordinal))
            return false;
        var resumed = await Task.Run(() => _scheduler.SetExternalTaskPaused(key, false));
        if (resumed)
        {
            _backgroundDebounceTimer?.Start();
            if (_backgroundScanInitialized && !_backgroundMonitorClosing)
                RefreshBackgroundMonitor();
        }
        return resumed;
    }

    private Task<bool> PauseTaskAsync(string key)
        => TryInitialTaskId(key, out _) ? PauseInitialImportAsync(key)
         : PauseAutomaticTaskAsync(key);

    private void TaskManagerMenu_Click(object sender, RoutedEventArgs e)
    {
        if (!IsWorkspaceHost) { _workspaceHost.TaskManagerMenu_Click(sender,e); return; }
        if (_taskManagerWindow is { IsVisible: true } existing)
        {
            existing.Activate();
            existing.RequestRefresh();
            return;
        }
        var manager = new TaskManagerWindow(_scheduler, _database,
            RetryOriginalWriteAsync, DiscardOriginalWriteAsync,
            SnapshotAutomaticScans, StopAutomaticScanAsync,
            () => _backgroundIdleStatus,
            resumeAutomaticScan: ResumeAutomaticScanAsync,
            startAutomaticNow: StartTaskNowAsync,
            pauseInitialImport: PauseTaskAsync,
            resumePausedTask: ResumePausedTaskAsync,
            moveGlobalTask: MoveGlobalTaskAsync,
            moveGlobalTasks: MoveGlobalTasksAsync,
            stopFilePackages: StopAutomaticFilePackagesAsync,
            createWriteErrorsView: CreateWriteErrorsView,
            externalBatch: () => WorkspaceWindows.Select(w => w.SnapshotExternalBatchTask()).FirstOrDefault(task => task is not null),
            deleteDurableTask: async key =>
            {
                const string sessionPrefix = "external:session:";
                if (key.StartsWith(sessionPrefix, StringComparison.Ordinal))
                    return Guid.TryParse(key[sessionPrefix.Length..], out var sessionId) &&
                        await (WorkspaceWindows.FirstOrDefault(w => w._externalEditReview?.Snapshot.Id == sessionId) ?? this).DiscardExternalSessionAsync(sessionId);
                if (key.StartsWith("external:commit:", StringComparison.Ordinal))
                {
                    var recipe = ReadWriteRecipe<ExternalCommitRecipe>(key);
                    var owner=WorkspaceWindows.FirstOrDefault(w=>w._externalEditReview?.Snapshot.Id==recipe.Snapshot.Id)??this;
                    if(!recipe.IndependentWorkspace)return await owner.DiscardExternalSessionAsync(recipe.Snapshot.Id);
                    var externalCanceled=await Task.Run(()=>_scheduler.DeleteDurableTaskAsync(key));
                    if(externalCanceled)
                    {
                        // The independent accepted save no longer belongs to
                        // the interactive editor; discard only its own workspace.
                        var settled=ReadWriteRecipe<ExternalCommitRecipe>(key);
                        if(settled.CandidateHash is null)
                            await Task.Run(()=>ExternalEditTransaction.CleanupAcceptedResult(settled.Snapshot));
                        if(owner._externalEditReview?.Snapshot.Id==recipe.Snapshot.Id)
                        {
                            var review=owner._externalEditReview;owner.ClearExternalReviewPresentation(review);
                            owner.RestoreViewerAfterExternalDiscard(review.ImageId);
                        }
                    }
                    return externalCanceled;
                }
                var move=key.StartsWith("folder:move:",StringComparison.Ordinal)
                    ?ReadWriteRecipe<FolderMoveRecipe>(key):null;
                var canceled = await Task.Run(() => _scheduler.DeleteDurableTaskAsync(key));
                if(canceled&&move is not null)
                {
                    _=RefreshCanceledFolderMoveAsync(move);
                }
                if (canceled && key.StartsWith("tags:", StringComparison.Ordinal))
                {
                    await RefreshTagSidebarAsync();
                    await RefreshPendingTagDotsAsync();
                    if (CurrentGallerySearch.Length!=0)
                        await ApplyTagFilterAsync();
                }
                return canceled;
            })
        {
            Owner = WorkspaceWindows.FirstOrDefault(w => w.IsActive && w.IsVisible) ?? this
        };
        _taskManagerWindow = manager;
        manager.Closed += (_, _) =>
        {
            if (ReferenceEquals(_taskManagerWindow, manager))
                _taskManagerWindow = null;
        };
        manager.Show();
    }
}

