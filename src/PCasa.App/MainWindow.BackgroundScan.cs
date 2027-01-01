using System.IO;
using System.Windows;
using System.Windows.Threading;
using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private readonly Dictionary<string, PendingBackgroundScan> _backgroundPending =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _backgroundOrderChanged;
    private readonly SemaphoreSlim _automaticAdmissionGate=new(1,1);
    private readonly Dictionary<string,long> _filePackageReadVersions=new(StringComparer.OrdinalIgnoreCase);
    private long _filePackageReadVersion;

    private async Task<T> ReadOrAcceptAutomaticAsync<T>(Func<T> operation)
    {
        await _automaticAdmissionGate.WaitAsync();
        try{return await Task.Run(operation);}
        finally{_automaticAdmissionGate.Release();}
    }
    // These are references into the already existing one-batch scan dispatcher;
    // they expose its real waiting tasks without spawning extra operations.
    private PendingBackgroundScan[]? _backgroundInFlight;
    private int _backgroundInFlightIndex;
    private readonly HashSet<string> _backgroundSuppressed =
        new(StringComparer.OrdinalIgnoreCase);
    // Holds selected identities across the async SQLite transaction, even
    // if the current dispatch batch unwinds in the meantime.
    private readonly HashSet<string> _filePackagesBeingDiscarded=new(StringComparer.OrdinalIgnoreCase);
    private string? _backgroundLiveTaskKey;
    private int _backgroundLiveChecked;
    private readonly HashSet<long> _backgroundKnownFolderIds = new();
    private readonly HashSet<long> _backgroundDeferredInventoryRoots = new();
    private bool _backgroundFirstMonitorSnapshot = true;
    // One idle verification selects the least recently checked reachable
    // root. Only a source failure needs retry backoff; no time interval
    // or mandatory round completion limits successful checks.
    private static readonly TimeSpan SourceRetryInterval = TimeSpan.FromSeconds(10);
    private readonly AutomaticRetryReadiness _automaticRetry=new(SourceRetryInterval);
    private BackgroundFolderChangeKind? _backgroundActiveScanKind;
    private string? _backgroundActiveRootReviewPath;
    private readonly Dictionary<long, IReadOnlyList<string>> _backgroundExcludedPaths = new();
    private readonly Dictionary<long, IReadOnlyList<string>> _backgroundIncludedPaths = new();

    private BackgroundFolderMonitor? _backgroundFolderMonitor;
    private BackgroundScanSettings? _backgroundScanSettings;
    private CatalogRemovalService? _catalogRemovalService;
    private DispatcherTimer? _backgroundDebounceTimer;
    private DispatcherTimer? _backgroundMonitorRefreshTimer;
    private DispatcherTimer? _cacheMaintenanceTimer;
    private CancellationTokenSource? _cacheMaintenanceCancellation;
    private bool _cacheMaintenanceRunning;
    private CancellationTokenSource? _backgroundLifetime;
    private CancellationTokenSource? _backgroundCurrentScanCancellation;
    private bool _backgroundScanInitialized;
    private bool _backgroundWorkerRunning;
    private bool _manualFolderScanWaiting;
    private bool _backgroundMonitorRefreshRunning;
    private bool _backgroundMonitorRefreshRequested;
    private bool _backgroundMonitorClosing;
    // A single external edit owns a P0 admission lease. Automatic ingestion
    // is canceled/yielded but gallery/viewer reads remain independent.
    private bool _externalEditPauseActive;

    private void PauseBackgroundForExternalEdit()
    {
        if (!IsWorkspaceHost) { _workspaceHost.PauseBackgroundForExternalEdit(); return; }
        _externalEditPauseActive = true;
        _backgroundDebounceTimer?.Stop();
        _backgroundCurrentScanCancellation?.Cancel();
        // The first-import pump is distinct from background reconciliation.
        // Stop its current file step too; its durable cursor survives.
        _initialScanCancellation?.Cancel();
        _cacheMaintenanceCancellation?.Cancel();
        _scheduler.NotifyTaskViewChanged();
    }

    private void ResumeBackgroundAfterExternalEdit()
    {
        if (!IsWorkspaceHost) { _workspaceHost.ResumeBackgroundAfterExternalEdit(); return; }
        if (!_externalEditPauseActive) return;
        _externalEditPauseActive = false;
        if (!_backgroundMonitorClosing && _backgroundPending.Count > 0 &&
            _backgroundScanSettings?.Enabled == true)
            _backgroundDebounceTimer?.Start();
        // A yielded first import must be re-admitted only AFTER the lease
        // has been released. Do not silently strand its saved file cursor.
        if (!Dispatcher.HasShutdownStarted)
        {
            if (_initialScanPumpRunning)
                _initialScanResumeAfterExternalEdit = true;
            else
            {
                _initialScanResumeAfterExternalEdit = false;
                QueuePendingInitialScans();
            }
        }
        _scheduler.NotifyTaskViewChanged();
    }
    // Human-readable reason when Taskmanager has no actionable work.
    // Updated only by the existing 30-second source/eligibility probe.
    private string _backgroundIdleStatus =
        "Status der automatischen Bestandsprüfung wird ermittelt";
    private string[] _backgroundOfflineRootPaths = Array.Empty<string>();

    private void BackgroundScan_WindowLoaded(object sender, RoutedEventArgs e)
    {
        if (!IsWorkspaceHost) return;
        // Window.Loaded can occur before the async gallery finishes. Starting
        // monitor reconciliation now would compete with the first thumbnails.
        // BrowseGallery releases this gate only after first paint AND durable
        // user-package recovery, preserving existing P0-before-P4 ordering.
        if (!_startupGalleryPresented || !_startupRecoveryComplete)
            return;
        if (_backgroundScanInitialized)
        {
            return;
        }

        _backgroundScanInitialized = true;
        _backgroundScanSettings = BackgroundScanSettings.Load();
        _catalogRemovalService = new CatalogRemovalService(_database);
        _backgroundLifetime = new CancellationTokenSource();
        _backgroundFolderMonitor = new BackgroundFolderMonitor(
            sources: _scheduler.SourceAvailability, database: _database);
        _backgroundFolderMonitor.Changed += BackgroundFolderMonitor_Changed;
        BackgroundScanSettings.Changed += BackgroundScanSettings_Changed;

        _backgroundDebounceTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(850)
        };
        _backgroundDebounceTimer.Tick += BackgroundDebounceTimer_Tick;

        _backgroundMonitorRefreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            // Probe network availability periodically, never on Dispatcher.
            Interval = TimeSpan.FromSeconds(30)
        };
        _backgroundMonitorRefreshTimer.Tick += (_, _) =>
        {
            // A dead SMB share can stall an OS probe for longer than the
            // timer interval. Never stack probes while one is unfinished.
            // Explicit settings changes are still coalesced separately.
            if (!_externalEditPauseActive && !_backgroundMonitorRefreshRunning)
                RefreshBackgroundMonitor();
        };
        _backgroundMonitorRefreshTimer.Start();

        // Physical cache reclamation never delays removing a folder. The
        // persistent maintenance marker is picked up during idle periods,
        // including after restart if the previous session was interrupted.
        _cacheMaintenanceTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(10)
        };
        _cacheMaintenanceTimer.Tick += (_, _) => _ = RunDeferredCacheMaintenanceAsync();
        _cacheMaintenanceTimer.Start();

        // A recovered session also suspends background ingestion. The
        // scheduler lease is established by the external editing owner.
        if (!_externalEditPauseActive) RefreshBackgroundMonitor();
    }

    private async Task RunDeferredCacheMaintenanceAsync()
    {
        if (_externalEditPauseActive) return;
        if (_updateDownloadActive || _cacheMaintenanceRunning || _folderRemovalPending ||
            _backgroundMonitorClosing || _folderManagerOpen ||
            _isScanning || _backgroundWorkerRunning || _browseCacheBuilding ||
            _backgroundPending.Count > 0 || _catalogRemovalService is null)
            return;

        _cacheMaintenanceRunning = true;
        using var cancellation = new CancellationTokenSource();
        _cacheMaintenanceCancellation = cancellation;
        var started = false;
        try
        {
            var service = _catalogRemovalService;
            await _scheduler.EnqueueAsync(
                "cache-maintenance",
                SchedulerPriority.Idle,
                token =>
                {
                    // Compaction commits each pack separately. A later cancel
                    // can leave already committed index offsets changed.
                    started = true;
                    service.RunPendingMaintenance(token);
                    return Task.CompletedTask;
                },
                cancellationToken: cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            // Interrupted maintenance remains durable; even a canceled run
            // can have committed pack-index changes before it was interrupted.
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Cache.DeferredMaintenance", ex);
        }
        finally
        {
            // Always re-read the index after an ATTEMPTED compaction,
            // including cancellation/failure after the first pack commit.
            // A folder-removal action already owns its final gallery refresh.
            if (started && !_backgroundMonitorClosing && !_folderRemovalPending &&
                _browseInitialized && !Dispatcher.HasShutdownStarted)
            {
                try
                {
                    await RefreshBrowseGalleryAsync(forceIndexReload: true, warmViewport: false,
                    fromScanner: true);
                }
                catch (Exception ex)
                {
                    PCasaDiagnostics.Write("Cache.DeferredIndexRefresh", ex);
                }
            }
            if (ReferenceEquals(_cacheMaintenanceCancellation, cancellation))
                _cacheMaintenanceCancellation = null;
            _cacheMaintenanceRunning = false;
        }
    }

    private void BackgroundScanSettings_Changed(object? sender, EventArgs e)
    {
        if (Dispatcher.HasShutdownStarted)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(() =>
        {
            var nextSettings = BackgroundScanSettings.Load();
            var wasEnabled = _backgroundScanSettings?.Enabled == true;
            _backgroundScanSettings = nextSettings;

            // BackgroundScanSettings.Save() raises Changed even when an
            // unrelated settings dialog saves the SAME Enabled=true value.
            // Previously every such save cleared the known-root set and
            // manufactured another complete RescanRoot of every catalogued
            // folder. Only an actual enabled-state transition may do that.
            if (wasEnabled == nextSettings.Enabled)
                return;

            if (nextSettings.Enabled)
            {
                _backgroundKnownFolderIds.Clear();
                // This is a REAL disabled->enabled transition: changes made
                // while the watcher was absent require one reconciliation.
                _backgroundFirstMonitorSnapshot = false;
            }
            else
            {
                DisposeQueuedScanCursors();
                _backgroundPending.Clear();
                _automaticRetry.Reset();
                _backgroundCurrentScanCancellation?.Cancel();
            }

            RefreshBackgroundMonitor();
        });
    }

    private long _automaticDeletionVersion;
    private readonly HashSet<long> _backgroundReconnectPending = new();
    private bool _backgroundReconnectRunning;

    // Reconnect bookkeeping is a catalog mutation, but publication of the
    // independent monitor snapshot must not await the catalog owner. An
    // unrelated first import can be suspended in source I/O indefinitely.
    private void QueueReconnectHousekeeping(IEnumerable<MonitoredFolder> folders,
        IEnumerable<long> reconnectedIds)
    {
        _backgroundReconnectPending.UnionWith(reconnectedIds);
        var roots = folders.ToArray();
        _backgroundReconnectPending.IntersectWith(roots.Select(root => root.Id));
        if (_backgroundReconnectRunning || _backgroundReconnectPending.Count == 0)
            return;
        var pending = roots.Where(root => _backgroundReconnectPending.Contains(root.Id)).ToArray();
        _backgroundReconnectRunning = true;
        _ = CompleteReconnectHousekeepingAsync(pending);
    }

    private async Task CompleteReconnectHousekeepingAsync(MonitoredFolder[] pending)
    {
        try
        {
            await _scheduler.RunAsync(
                $"background:monitor-reconnect:{Guid.NewGuid():N}",
                SchedulerPriority.Background,
                token =>
                {
                    foreach (var root in pending)
                    {
                        token.ThrowIfCancellationRequested();
                        _folderRepository.ReleaseRootReviewRetryOnReconnect(root.Id);
                        if (_faceRuntimeAvailable)
                            _faceCatalog.ReleaseSourceFailures(root.LocalPath);
                    }
                    return true;
                }, cancellationToken: _backgroundLifetime?.Token ?? default,
                workKind: SchedulerWorkKind.Catalog);
            foreach (var root in pending)
                _backgroundReconnectPending.Remove(root.Id);
        }
        catch (OperationCanceledException) when (_backgroundMonitorClosing ||
            _backgroundLifetime?.IsCancellationRequested == true)
        {
            // Startup performs the idempotent reconnect housekeeping again.
        }
        catch (Exception ex)
        {
            // Retain pending IDs for the next monitor tick.
            PCasaDiagnostics.Write("Background.ReconnectHousekeeping", ex);
        }
        finally
        {
            _backgroundReconnectRunning = false;
        }
    }

    private async void RefreshBackgroundMonitor()
    {
        if (!IsWorkspaceHost) { _workspaceHost.RefreshBackgroundMonitor(); return; }
        if (_updateDownloadActive || !_backgroundScanInitialized ||
            _backgroundMonitorClosing ||
            _backgroundFolderMonitor is null || _backgroundScanSettings is null)
            return;
        if (_backgroundMonitorRefreshRunning)
        {
            // A settings change while an older probe is in flight MUST NOT
            // wait for the next 30-second timer tick. Coalesce one refresh
            // request and execute it once the current scheduled probe ends.
            _backgroundMonitorRefreshRequested = true;
            return;
        }

        _backgroundMonitorRefreshRunning = true;
        var monitor = _backgroundFolderMonitor;
        var enabled = _backgroundScanSettings.Enabled;
        // Capture UI snapshot before entering the scheduled source worker.
        // Only this single monitor owner detects offline -> available.
        var wasOffline = _backgroundOfflineRootPaths.ToArray();
        var initialAvailabilitySnapshot = _backgroundFirstMonitorSnapshot;
        var deletionVersion = _automaticDeletionVersion;

        try
        {
            // Both Directory.Exists on a dead UNC share and FileSystemWatcher
            // construction can block in the OS. Never do either on Dispatcher.
            var (folders, availability, exclusions, inclusions,
                reconnectedFolderIds) = await _scheduler.RunAsync(
                $"background:monitor-probe:{Guid.NewGuid():N}",
                SchedulerPriority.Background,
                token =>
                {
                    token.ThrowIfCancellationRequested();
                    var roots = _folderRepository.GetAll();
                    var rules = roots.ToDictionary(
                        folder => folder.Id,
                        folder => _folderRepository.GetExcludedPaths(folder.Id));
                    var includedRules = roots.ToDictionary(
                        folder => folder.Id,
                        folder => _folderRepository.GetIncludedPaths(folder.Id));
                    var states = monitor.Refresh(roots, enabled);
                    // An SMB share may return before an old six-hour retry
                    // window expires. Clear that deadline immediately after
                    // confirming the ACTUAL monitored root exists; never
                    // touch any scan receipt or manufacture a new scan key.
                    var reconnected = roots.Where(folder =>
                        states.TryGetValue(folder.Id, out var available) &&
                        available && (initialAvailabilitySnapshot ||
                            wasOffline.Any(path => string.Equals(path,
                                folder.LocalPath,
                                StringComparison.OrdinalIgnoreCase))))
                        .Select(folder => folder.Id).ToArray();
                    return (roots, states, rules, includedRules, reconnected);
                }, cancellationToken: _backgroundLifetime?.Token ?? default,
                workKind: SchedulerWorkKind.MonitorProbe);

            if (_backgroundMonitorClosing || Dispatcher.HasShutdownStarted)
                return;

            // Schedule reconnect writes without making the independent
            // monitor or watcher publication wait for their completion.
            QueueReconnectHousekeeping(folders, reconnectedFolderIds);

            var (pendingInitialIds, interruptedInventories, durableChanges,
                dueRootReviews) = await _scheduler.RunAsync(
                $"background:monitor-snapshot:{Guid.NewGuid():N}",
                SchedulerPriority.Background,
                token =>
                {
                    token.ThrowIfCancellationRequested();
                    // Read the currently committed catalog independently of
                    // queued reconnect writes. The next monitor tick observes
                    // their effects; never hold watcher publication for them.
                    var pending = _folderRepository.GetPendingInitialScans()
                        .Select(root => root.Id).ToHashSet();
                    // Read the already committed inventory identities in
                    // the SAME scheduler snapshot. A process restart must
                    // continue an unfinished automatic scan, not manufacture
                    // another root scan with a different checkpoint key.
                    var inventories = _folderRepository.GetPendingAutomaticInventories();
                    // Read dates while already on the scheduled probe lane.
                    // Never schedule a new review from a WPF timer alone.
                    var due = _folderRepository.GetDueRootReviewIds(DateTime.UtcNow, TimeSpan.FromMinutes(1));
                    var changes = _folderRepository.GetPendingAutomaticChanges();
                    return (pending, inventories, changes, due);
                }, cancellationToken: _backgroundLifetime?.Token ?? default,
                workKind: SchedulerWorkKind.CatalogRead);

            if (_backgroundMonitorClosing || Dispatcher.HasShutdownStarted)
            {
                return;
            }

            // A paused watcher request may have been queued but not yet
            // started when PCasa exited. Rebuild its SAME accepted identity
            // from the scheduler's persisted hold rather than losing the
            // user's pause or inventing a second scanner.
            if(durableChanges.Any(j=>CatalogMediaFormats.IsInternalMetadataStagingPath(j.Change.Path)))
                durableChanges=await ReadOrAcceptAutomaticAsync(()=>_folderRepository.RetireInternalAutomaticChanges(durableChanges));

            foreach (var pausedKey in _scheduler.RecoverableExternalTaskKeys())
            {
                var request = ParsePausedAutomaticTask(pausedKey);
                if(request is not null&&CatalogMediaFormats.IsInternalMetadataStagingPath(request.Path))
                {
                    await Task.Run(()=>_scheduler.SetExternalTaskPaused(pausedKey,false));
                    await _scheduler.CompleteTaskPromotionAsync(pausedKey);
                    _scheduler.AcknowledgeRecoveredExternalTask(pausedKey);
                    continue;
                }
                if (request is null ||
                    _backgroundPending.ContainsKey(pausedKey) ||
                    _backgroundInFlight?.Any(inflight =>
                        string.Equals(AutomaticTaskKey(inflight), pausedKey,
                            StringComparison.Ordinal)) == true)
                    continue;
                var owner = folders.FirstOrDefault(root =>
                    root.Id == request.MonitoredFolderId);
                if (owner is null ||
                    !FolderExclusionRules.IsAtOrBelow(
                        request.Path, owner.LocalPath) ||
                    exclusions.TryGetValue(owner.Id, out var excluded) &&
                    FolderExclusionRules.IsExcluded(request.Path, excluded,
                        inclusions.GetValueOrDefault(owner.Id) ?? Array.Empty<string>()) &&
                    !FolderExclusionRules.MayContainIncludedDescendant(request.Path,
                        inclusions.GetValueOrDefault(owner.Id) ?? Array.Empty<string>()))
                    continue;
                if(FolderRepository.IsFilePackageMember(request.Kind))
                {
                    // Upgrade an old explicitly held file to its directory
                    // package. Never silently release the user's hold.
                    var directory=FolderRepository.FilePackageDirectory(request);
                    var packageKey=FolderRepository.FilePackageKey(request.MonitoredFolderId,directory);
                    if(_scheduler.IsExternalTaskPaused(pausedKey))
                    {
                        await Task.Run(()=>_scheduler.SetExternalTaskPaused(packageKey,true));
                        await Task.Run(()=>_scheduler.SetExternalTaskPaused(pausedKey,false));
                    }
                    await _scheduler.CompleteTaskPromotionAsync(pausedKey);
                    await PublishFilePackageAsync(request.MonitoredFolderId,directory);
                }
                else await QueueBackgroundChangeAsync(request);
                _scheduler.AcknowledgeRecoveredExternalTask(pausedKey);
            }
            // The initial-import retry guard is session-only. After a
            // confirmed reconnect it may be retried immediately; a
            // deliberately paused first import stays paused in SQLite.
            var retriedFirstImport = false;
            // A short interruption can recover between two monitor snapshots.
            // Remember the actual deferred first import as well as root transitions.
            foreach (var id in _initialScanAwaitingReconnect.Where(id=>availability.GetValueOrDefault(id)).ToArray())
            {
                _initialScanAwaitingReconnect.Remove(id);
                if (_initialScanAttempted.Remove(id)) retriedFirstImport=true;
            }
            foreach (var id in reconnectedFolderIds)
                if (_initialScanAttempted.Remove(id))
                    retriedFirstImport = true;
            if (retriedFirstImport)
                QueuePendingInitialScans();

            _backgroundExcludedPaths.Clear();
            _backgroundIncludedPaths.Clear();
            foreach (var (folderId, excluded) in exclusions)
            {
                _backgroundExcludedPaths[folderId] = excluded;
                _backgroundIncludedPaths[folderId] = inclusions.GetValueOrDefault(folderId)
                    ?? Array.Empty<string>();
            }

            var offlineRoots = folders
                .Where(folder => availability.TryGetValue(folder.Id, out var reachable) &&
                                 !reachable)
                .Select(folder => folder.LocalPath)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (!_backgroundOfflineRootPaths.SequenceEqual(
                    offlineRoots, StringComparer.OrdinalIgnoreCase))
            {
                _backgroundOfflineRootPaths = offlineRoots;
                // Probe offline roots frequently but leave healthy roots at
                // the lower-overhead normal cadence. Both checks run on the
                // existing scheduler's bounded source lane, never on Dispatcher.
                if (_backgroundMonitorRefreshTimer is not null)
                    _backgroundMonitorRefreshTimer.Interval =
                        TimeSpan.FromSeconds(offlineRoots.Length > 0 ? 10 : 30);
                // Only touch WPF TreeViewItems when reachability actually changes.
                // Iterating a large folder tree every 30 seconds would stutter.
                foreach(var window in WorkspaceWindows)
                {
                    window.ApplyFolderAvailabilityToTree();
                    window.RefreshFolderStatusVisuals();
                }
            }

            if (!enabled || _backgroundScanSettings?.Enabled != true)
            {
                _backgroundIdleStatus =
                    "Automatische Überwachung deaktiviert – keine Leerlaufprüfung";
                _backgroundKnownFolderIds.Clear();
                await _scheduler.CompleteTaskPromotionAsync(PCasaScheduler.ContinuousReviewKey);
                return;
            }

            // The durable queue is restored even when an individual root is
            // offline. Dispatch, not acceptance, depends on reachability.
            if (deletionVersion == _automaticDeletionVersion)
            {
                foreach(var group in durableChanges.Where(j=>FolderRepository.IsFilePackageMember(j.Change.Kind))
                    .GroupBy(j=>FolderRepository.FilePackageKey(j.Change.MonitoredFolderId,FolderRepository.FilePackageDirectory(j.Change)),StringComparer.OrdinalIgnoreCase))
                {
                    if(_backgroundPending.ContainsKey(group.Key)||
                        _backgroundInFlight?.Any(item=>AutomaticTaskKey(item)==group.Key)==true)continue;
                    var first=group.First().Change;
                    await PublishFilePackageAsync(first.MonitoredFolderId,FolderRepository.FilePackageDirectory(first));
                }
                foreach (var saved in durableChanges.Where(j=>!FolderRepository.IsFilePackageMember(j.Change.Kind)))
                {
                    if (_backgroundPending.ContainsKey(saved.Key) ||
                        _backgroundInFlight?.Any(item =>
                            AutomaticTaskKey(item) == saved.Key) == true)
                        continue;
                    await QueueBackgroundChangeAsync(saved.Change, persisted: saved);
                }
            }
            if (HasRunnableBackgroundRequests())
                _backgroundDebounceTimer?.Start();

            var currentIds = folders.Select(folder => folder.Id).ToHashSet();
            _backgroundKnownFolderIds.RemoveWhere(id => !currentIds.Contains(id));
            _backgroundDeferredInventoryRoots.RemoveWhere(id => !currentIds.Contains(id));

            // Installing a watcher on startup does NOT prove the directory
            // changed. The old code manufactured a full RescanRoot on every
            // process launch, ahead of unfinished first imports.
            // Concrete watcher events or an explicit monitoring re-enable
            // justify reconciliation. Offline/online transitions DO NOT.
            var firstSnapshot = _backgroundFirstMonitorSnapshot;
            // Pick exactly one eligible root in persisted oldest-first order.
            // No backlog of thousands of independent repeat root scans.
            // An unfinished import on S: must NOT block a P4 check of G:
            // forever when S: is unreachable. The scan itself runs through
            // the SAME scheduler, and an actually active first import still
            // has precedence. A different pending root is not a global lock.
            var idleSlotFree = !_backgroundWorkerRunning &&
                !_backgroundPending.Values.Any(task=>IsRunnableBackgroundRequest(task)&&
                    (task.Kind==BackgroundFolderChangeKind.RescanRoot||
                     _scheduler.EffectiveTaskPlacement(BackgroundSchedulerKey(task),
                        (SchedulerPriority)AutomaticTaskPriority(task.Kind,task.Origins),task.QueueOrder).Priority
                        <SchedulerPriority.Idle)) &&
                !_initialScanActive && !_initialScanPumpRunning &&
                !_manualContextScanActive && !_manualScanAllActive &&
                !_manualFileTransferActive;
            var reachableDue = dueRootReviews.Count(id =>
                availability.TryGetValue(id, out var reachable) && reachable);
            // Only one permanent review can run. Its next root comes
            // exclusively from the persisted catalog sequence.
            var reviewPaused = _scheduler.IsExternalTaskPaused(
                PCasaScheduler.ContinuousReviewKey);
            var idleCandidate = !reviewPaused && idleSlotFree
                ? dueRootReviews.FirstOrDefault(id =>
                    availability.TryGetValue(id, out var reachable) && reachable)
                : 0L;
            if(!_backgroundWorkerRunning&&!_backgroundPending.Values.Any(task=>task.Kind==BackgroundFolderChangeKind.RescanRoot)&&
                (reachableDue==0||reviewPaused))
                await _scheduler.CompleteTaskPromotionAsync(PCasaScheduler.ContinuousReviewKey);
            var priorIdleStatus=_backgroundIdleStatus;
            _backgroundIdleStatus = reviewPaused ? "Angehalten" :
                dueRootReviews.Count == 0
                ? "Keine abgeschlossenen, prüfbaren Ordner verfügbar"
                : reachableDue == 0
                    ? "Keine erreichbaren Ordner zur Bestandsprüfung"
                    : !idleSlotFree
                        ? "Bestandsprüfung wartet auf andere Aufträge"
                        : "Nächster Ordner wird geprüft";
            if(priorIdleStatus!=_backgroundIdleStatus)
                PCasaDiagnostics.WriteMessage("Scan.IdleAdmission",
                    $"Status={_backgroundIdleStatus}; Worker={_backgroundWorkerRunning}; Pending={_backgroundPending.Count}; Initial={_initialScanActive}/{_initialScanPumpRunning}; ManualScan={_manualContextScanActive}/{_manualScanAllActive}; Transfer={_manualFileTransferActive}; ReachableDue={reachableDue}");
            foreach (var folder in folders)
            {
                if (!availability.TryGetValue(folder.Id, out var reachable) || !reachable)
                {
                    // A temporarily absent NAS is not a source change. Keep
                    // its monitor identity across reconnect so the next
                    // availability probe cannot manufacture RescanRoot.
                    _backgroundKnownFolderIds.Add(folder.Id);
                    continue;
                }

                var firstKnown = _backgroundKnownFolderIds.Add(folder.Id);
                if (pendingInitialIds.Contains(folder.Id))
                    continue; // The durable initial-import scanner owns this root.

                var deferred = _backgroundDeferredInventoryRoots.Contains(folder.Id);
                var idleReviewDue = folder.Id == idleCandidate;
                // Reconnect can happen long after the first availability
                // snapshot. Recover the accepted inventory identity on any
                // available probe, not only the first time a root is seen.

                // Resume real interrupted inventory receipts without inventing
                // a second scan key, but defer them until all first imports
                // have finished. Live file watcher events are not deferred.
                var restored = interruptedInventories
                    .Where(receipt => deletionVersion == _automaticDeletionVersion &&
                        receipt.MonitoredFolderId == folder.Id)
                    .Select(TryRecoverAutomaticInventory)
                    .Where(request => request is not null &&
                        request.Kind != BackgroundFolderChangeKind.RescanRoot)
                    .Cast<BackgroundFolderChange>()
                    .Where(request =>
                    {
                        var key = FolderRepository.IsFilePackageMember(request.Kind)
                            ? FolderRepository.FilePackageKey(request.MonitoredFolderId,
                                FolderRepository.FilePackageDirectory(request))
                            : AutomaticTaskKey(new PendingBackgroundScan(
                                request.MonitoredFolderId, request.Path,
                                request.Kind, request.Recursive));
                        return !_backgroundPending.ContainsKey(key) &&
                            !(_backgroundInFlight?.Any(item =>
                                string.Equals(AutomaticTaskKey(item), key,
                                    StringComparison.OrdinalIgnoreCase)) ?? false);
                    })
                    .ToArray();

                var reconcile = idleReviewDue;
                if (pendingInitialIds.Count > 0 &&
                    (restored.Length > 0 || reconcile) &&
                    // A new eligible P4 cycle on ANOTHER root may run when
                    // the first-import executor is idle. Keep the existing
                    // deferral for restored/explicit re-enable inventories
                    // until the original import batch is no longer active.
                    !idleReviewDue)
                {
                    _backgroundDeferredInventoryRoots.Add(folder.Id);
                    continue;
                }

                _backgroundDeferredInventoryRoots.Remove(folder.Id);
                if (restored.Length > 0)
                {
                    foreach (var request in restored)
                        await QueueBackgroundChangeAsync(request);
                }
                else if (reconcile)
                {
                    await QueueBackgroundChangeAsync(new BackgroundFolderChange(
                        folder.Id, folder.LocalPath,
                        BackgroundFolderChangeKind.RescanRoot,
                        Recursive: true));
                    // A newly queued cycle is not followed by a second one
                    // before the first has completed. Watcher events retain
                    // their own higher placement in the same scheduler.
                    if (idleReviewDue)
                    {
                        idleCandidate = 0;

                    }
                }
            }
            _backgroundFirstMonitorSnapshot = false;
            _scheduler.NotifyTaskViewChanged();
            if (idleCandidate == 0L && dueRootReviews.Count > 0 &&
                reachableDue > 0 && idleSlotFree &&
                _backgroundPending.Count == 0)
                PCasaDiagnostics.WriteMessage("Scan.IdleQueue",
                    "Eligible idle root did not enter the scan queue. " +
                    $"Due={dueRootReviews.Count}; Reachable={reachableDue}; " +
                    $"PendingInitial={pendingInitialIds.Count}.");
        }
        catch (Exception ex)
        {
            _backgroundIdleStatus = "Leerlaufprüfung derzeit nicht ermittelbar";
            // Errors from an unavailable source must never crash Dispatcher.
            // Preserve a diagnostic without continually showing popup dialogs.
            PCasaDiagnostics.Write("RefreshBackgroundMonitor", ex);
        }
        finally
        {
            _backgroundMonitorRefreshRunning = false;
            if (_backgroundMonitorClosing)
                monitor.Dispose();
            else if (_backgroundMonitorRefreshRequested)
            {
                _backgroundMonitorRefreshRequested = false;
                RefreshBackgroundMonitor();
            }
        }
    }

    // Held or unreachable work remains accepted, but does not reserve the
    // idle slot. Use the same readiness predicate for admission and dispatch.
    private static string BackgroundSchedulerKey(PendingBackgroundScan request)=>
        request.Kind==BackgroundFolderChangeKind.RescanRoot?PCasaScheduler.ContinuousReviewKey:AutomaticTaskKey(request);

    private bool IsRunnableBackgroundRequest(PendingBackgroundScan request) =>
        !_filePackagesBeingDiscarded.Contains(AutomaticTaskKey(request)) &&
        !_automaticRetry.IsDeferred(AutomaticTaskKey(request)) &&
        !_scheduler.IsExternalTaskPaused(BackgroundSchedulerKey(request)) &&
        !IsPathKnownOffline(request.Path);

    private bool HasRunnableBackgroundRequests() =>
        _backgroundPending.Values.Any(IsRunnableBackgroundRequest);

    // Only the scheduler may interrupt the currently admitted scan. This
    // producer supplies accepted but not-yet-admitted directory receipts.
    private void ReconsiderBackgroundAdmissionOrder(bool rebuildBatch = false)
    {
        if (_backgroundInFlight is not { Length: > 0 } batch) return;
        if (rebuildBatch) _backgroundOrderChanged = true;
        if (_backgroundLiveTaskKey is not { } current ||
            _backgroundCurrentScanCancellation is not { IsCancellationRequested: false } cancellation)
            return;
        if (_backgroundActiveScanKind == BackgroundFolderChangeKind.RescanRoot)
            current = PCasaScheduler.ContinuousReviewKey;
        var candidates = _backgroundPending.Values.Concat(batch.Skip(_backgroundInFlightIndex + 1))
            .Where(request => IsRunnableBackgroundRequest(request) &&
                !_backgroundSuppressed.Contains(AutomaticTaskKey(request)))
            .Select(request => (BackgroundSchedulerKey(request),
                (SchedulerPriority)AutomaticTaskPriority(request.Kind, request.Origins), request.QueueOrder))
            .ToArray();
        if (_scheduler.TryRequestProducerHandoff(current, candidates, cancellation))
            _backgroundOrderChanged = true;
    }

    // Keep the accepted identity visible and non-runnable. No new revision,
    // no new queue, no immediate remove/reload cycle. The monitor wakes
    // eligible work on its ordinary timer; explicit Run Now may override.
    private void DeferAutomaticRequest(PendingBackgroundScan request)
    {
        var key=AutomaticTaskKey(request);
        if(_backgroundSuppressed.Contains(key)||_filePackagesBeingDiscarded.Contains(key)||
            _backgroundMonitorClosing||_shutdownStarted||_backgroundScanSettings?.Enabled!=true)return;
        _automaticRetry.Defer(key);
        if(!_backgroundPending.ContainsKey(key))
            _backgroundPending[key]=request with {Resume=null,ResumeGeneration=null};
        PCasaDiagnostics.WriteMessage("Automatic.Deferred",
            $"Key={key}; RetryAfterSeconds={SourceRetryInterval.TotalSeconds}");
    }

    private bool IsPathKnownOffline(string path)
        => _workspaceHost._backgroundOfflineRootPaths.Any(root => PathIsAtOrUnderRoot(path, root));

    private static bool PathIsAtOrUnderRoot(string path, string root)
    {
        var normalized = root.TrimEnd('\\', '/');
        return string.Equals(path.TrimEnd('\\', '/'), normalized,
                   StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(normalized + "\\", StringComparison.OrdinalIgnoreCase);
    }

    private void ApplyFolderAvailabilityToTree()
    {
        foreach (var root in FoldersTree.Items.OfType<System.Windows.Controls.TreeViewItem>())
        {
            SetFolderTreeAvailability(root, inheritedOffline: false);
        }
    }

    private void SetFolderTreeAvailability(
        System.Windows.Controls.TreeViewItem item, bool inheritedOffline)
    {
        var unavailable = item.Tag is FolderTreeTag tag &&
                          IsPathKnownOffline(tag.FullPath);
        // Opacity is multiplicative in WPF. Apply it just once at the first
        // offline node, or deeper children would fade nearly to invisibility.
        item.Opacity = unavailable && !inheritedOffline ? 0.50 : 1.0;

        foreach (var child in item.Items.OfType<System.Windows.Controls.TreeViewItem>())
        {
            SetFolderTreeAvailability(child, inheritedOffline || unavailable);
        }
    }

    // Legacy EXIF repair belongs to a successful ordinary P4 inventory.
    // No startup/reconnect audit or per-file Dispatcher admission.
    private IReadOnlyList<BackgroundFolderChange> CollectLegacyExifRepairs(
        MonitoredFolder folder,IReadOnlyList<BackgroundFolderChange> inventory,
        IReadOnlyCollection<string> exclusions,IReadOnlyCollection<string> inclusions,
        CancellationToken token)
    {
        var result=inventory.ToList();
        var paths=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        for(int i=0;i<result.Count;i++)paths[result[i].Path]=i;
        var audit=new GpsSourceIntegrityAudit(_database);
        long after=0;int source=0,coordinates=0,unverified=0;
        while(true)
        {
            token.ThrowIfCancellationRequested();
            var page=audit.ReadPage(folder.Id,after,1000,token);
            if(page.Checked==0)break;
            after=page.LastImageId;unverified+=page.UnverifiedGpsRows;
            var coordinatePaths=page.CoordinateMismatchedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach(var path in page.MismatchedPaths)
            {
                token.ThrowIfCancellationRequested();
                if(!FolderExclusionRules.IsAtOrBelow(path,folder.LocalPath)||
                   FolderExclusionRules.IsExcluded(path,exclusions,inclusions))continue;
                var origin=coordinatePaths.Contains(path)?AutomaticChangeOrigin.ExifCoordinates:AutomaticChangeOrigin.ExifSource;
                if(origin==AutomaticChangeOrigin.ExifCoordinates)coordinates++;else source++;
                if(paths.TryGetValue(path,out var i))
                {
                    var known=result[i];
                    if(known.Kind==BackgroundFolderChangeKind.ScanFile)
                        result[i]=known with {ForceExifRefresh=true,Origins=known.EffectiveOrigins|origin};
                    continue; // normal inventory owns proven removals
                }
                paths[path]=result.Count;
                result.Add(new BackgroundFolderChange(folder.Id,path,BackgroundFolderChangeKind.ScanFile,false,true)
                    {Origins=origin,DiagnosticReason=origin==AutomaticChangeOrigin.ExifCoordinates?"LegacyExif.Coordinates":"LegacyExif.SourcePath"});
            }
        }
        PCasaDiagnostics.WriteMessage("EXIF.LegacyAudit",
            $"Root={folder.Id}; SourcePathDifferences={source}; CoordinateDifferences={coordinates}; Unverified={unverified}");
        return result;
    }

    private static BackgroundFolderChange? TryRecoverAutomaticInventory(
        FolderRepository.PendingAutomaticInventory receipt)
    {
        var prefix = $"background:inventory:{receipt.MonitoredFolderId}:" +
                     $"{receipt.SourceGeneration}:";
        if (!receipt.ScanKey.StartsWith(prefix, StringComparison.Ordinal))
            return null;
        var parts = receipt.ScanKey[prefix.Length..]
            .Split(new[] { ':' }, 3);
        if (parts.Length != 3 ||
            !Enum.TryParse<BackgroundFolderChangeKind>(parts[0], out var kind) ||
            kind is not (BackgroundFolderChangeKind.RescanRoot or
                         BackgroundFolderChangeKind.ScanDirectory) ||
            !bool.TryParse(parts[1], out var recursive))
            return null;
        try
        {
            var path = Path.GetFullPath(parts[2]).Replace('/', '\\');
            if (!string.Equals(path, receipt.ScanRoot,
                    StringComparison.OrdinalIgnoreCase))
                return null;
            return new BackgroundFolderChange(
                receipt.MonitoredFolderId, path, kind, recursive);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                                   or PathTooLongException)
        {
            return null;
        }
    }

    private void BackgroundFolderMonitor_Changed(object? sender, BackgroundFolderChange change)
    {
        if (_backgroundMonitorClosing || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        try
        {
            _ = Dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    if (!_backgroundMonitorClosing && !Dispatcher.HasShutdownStarted)
                        await QueueBackgroundChangeAsync(change);
                }
                catch(Exception ex){PCasaDiagnostics.Write("BackgroundFolderMonitor_Changed",ex);}
            }),DispatcherPriority.Background);
        }
        catch (Exception ex)
        {
            // FileSystemWatcher raises callbacks on thread-pool threads.
            // An exception here could otherwise terminate the process.
            PCasaDiagnostics.Write("BackgroundFolderMonitor_Changed", ex);
        }
    }

    // Identity is stable across watcher coalescing, scanner preemption and
    // taskmanager refresh; it is unrelated to a volatile WPF row index.
    private static string AutomaticTaskKey(PendingBackgroundScan task)
        => task.Kind==BackgroundFolderChangeKind.ScanFilePackage
            ?FolderRepository.FilePackageKey(task.MonitoredFolderId,task.Path)
            :$"automatic:{task.MonitoredFolderId}:{task.Kind}:{task.Path}";

    private static BackgroundFolderChange? ParsePausedAutomaticTask(string key)
    {
        // Only parse our own stable key format, never accept arbitrary paths
        // as a new source. The calling monitor also validates root ownership.
        var parts = key.Split(':', 4);
        if (parts.Length != 4 || parts[0] != "automatic" ||
            !long.TryParse(parts[1], out var id) ||
            !Enum.TryParse<BackgroundFolderChangeKind>(parts[2], out var kind) ||
            kind is not (BackgroundFolderChangeKind.ScanFile or
                BackgroundFolderChangeKind.ScanDirectory or
                BackgroundFolderChangeKind.RemovePath or
                BackgroundFolderChangeKind.RescanRoot) ||
            string.IsNullOrWhiteSpace(parts[3]))
            return null;
        return new BackgroundFolderChange(id, parts[3], kind,
            Recursive: kind != BackgroundFolderChangeKind.ScanFile,
            ForceExifRefresh: kind == BackgroundFolderChangeKind.ScanFile);
    }

    private static string AutomaticTaskTitle(BackgroundFolderChangeKind kind)
        => kind switch
        {
            BackgroundFolderChangeKind.ScanFile => "Datei einlesen",
            BackgroundFolderChangeKind.ScanFilePackage => "Dateien einlesen",
            BackgroundFolderChangeKind.ScanDirectory => "Neue Fotos einsammeln",
            BackgroundFolderChangeKind.RescanRoot => "Bestand überprüfen",
            BackgroundFolderChangeKind.RemovePath => "Gelöschte Dateien abgleichen",
            _ => "Vorschaubilder aktualisieren"
        };

    private static string AutomaticScanCaption(PendingBackgroundScan task)
    {
        if((task.Kind is BackgroundFolderChangeKind.ScanDirectory or BackgroundFolderChangeKind.ScanFilePackage)&&
           (task.Origins&AutomaticChangeOrigin.Reinclude)!=0)return UiLanguage.T("Ordner wieder erfassen");
        if(task.Kind is not (BackgroundFolderChangeKind.ScanFile or BackgroundFolderChangeKind.ScanFilePackage))
            return UiLanguage.T(AutomaticTaskTitle(task.Kind));
        var origin=task.Origins;
        var labels=new List<string>();
        void Add(AutomaticChangeOrigin flag,string title)
        {if((origin&flag)!=0)labels.Add(UiLanguage.T(title));}
        Add(AutomaticChangeOrigin.Unknown,"Altauftrag – Grund unbekannt");
        Add(AutomaticChangeOrigin.WatcherCreated|AutomaticChangeOrigin.InventoryNew,"Neue Dateien erfassen");
        Add(AutomaticChangeOrigin.WatcherChanged|AutomaticChangeOrigin.InventoryChanged,"Dateiänderungen abgleichen");
        Add(AutomaticChangeOrigin.WatcherRenamed,"Umbenennung abgleichen");
        Add(AutomaticChangeOrigin.WatcherRemoved|AutomaticChangeOrigin.InventoryRemoved|AutomaticChangeOrigin.RemovalNotice,"Gelöschte Dateien abgleichen");
        Add(AutomaticChangeOrigin.HashVerification,"Dateiinhalt verifizieren");
        Add(AutomaticChangeOrigin.DecoderRetry,"Fehlerhafte Bilder erneut einlesen");
        Add(AutomaticChangeOrigin.ExifSource,"EXIF-Quelle prüfen");
        Add(AutomaticChangeOrigin.ExifCoordinates,"GPS-Zuordnung prüfen");
        return labels.Count==0?UiLanguage.T("Dateien einlesen – Grund unbekannt"):string.Join(" / ",labels);
    }

    private static int AutomaticTaskPriority(BackgroundFolderChangeKind kind,AutomaticChangeOrigin origins)
        => kind == BackgroundFolderChangeKind.RescanRoot || AutomaticChangeAdmission.IsMaintenanceOnly(origins)
            ? (int)SchedulerPriority.Idle
            : kind == BackgroundFolderChangeKind.ScanDirectory ||
              (origins & (AutomaticChangeOrigin.WatcherCreated | AutomaticChangeOrigin.InventoryNew)) != 0
                ? (int)SchedulerPriority.UserAction : (int)SchedulerPriority.Background;

    // Called only on the WPF dispatcher. The scheduler reports the actual
    // running state; staging/queued requests come from the one existing
    // FileSystemWatcher debounce and execution batch.
    private IReadOnlyList<AutomaticScanTask> SnapshotAutomaticScans()
    {
        // Initial imports are automatic even when the optional watcher is
        // disabled. NEVER let the watcher preference hide a running first
        // import from Taskmanager while its progress window is advancing.
        var snapshots = _scheduler.Snapshot();
        var latest = snapshots
            .Where(job => job.Key.StartsWith("automatic:", StringComparison.Ordinal))
            .GroupBy(job => job.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key,
                group => group.OrderByDescending(job => job.Id).First(),
                StringComparer.Ordinal);
        var rows = new List<AutomaticScanTask>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long rank = 0;

        void Add(PendingBackgroundScan task, bool current)
        {
            // Cache rebuilds are technical work; watcher removals are
            // actionable catalog jobs with their own cancellation token.
            if (task.Kind is BackgroundFolderChangeKind.RecoverCache or
                BackgroundFolderChangeKind.RescanRoot) return;
            var key = AutomaticTaskKey(task);
            var stopping = _backgroundSuppressed.Contains(key)||_filePackagesBeingDiscarded.Contains(key);
            // A non-interruptible SMB operation may continue briefly after
            // Stop was requested. Keep that live task visible until it
            // actually exits, rather than recreating the empty-manager bug.
            if (stopping && !current) return;
            if(key!=_backgroundLiveTaskKey&&task.Kind==BackgroundFolderChangeKind.ScanFilePackage&&
               task.FileKeys is {Count:>0} members&&_backgroundPending.Any(pair=>pair.Key!=key&&
                pair.Value.FileKeys is { } owner&&members.IsSubsetOf(owner)))return;
            if(!keys.Add(key))return;
            var path = task.Kind == BackgroundFolderChangeKind.ScanFile
                ? Path.GetDirectoryName(task.Path) ?? task.Path : task.Path;
            var paused = _scheduler.IsExternalTaskPaused(key);
            // The in-flight scheduler snapshot, not merely a queued WPF
            // request, decides whether a scanner is really running.
            var runningSnapshot = current && key == _backgroundLiveTaskKey
                && latest.TryGetValue(key, out var snapshot) &&
                    snapshot.State is SchedulerJobState.Running or SchedulerJobState.YieldRequested
                ? snapshot : null;
            // Show the directory actually being visited, rather than
            // merely the monitored root. During a scan of G:\Bilder the
            // user needs to see that Camera Roll is currently being checked.
            if (runningSnapshot?.CurrentPath is { Length: > 0 } currentPath)
            {
                var suffix = Path.GetExtension(currentPath);
                path = suffix.Length is > 1 and <= 8 &&
                    suffix.Skip(1).All(char.IsLetterOrDigit)
                    ? Path.GetDirectoryName(currentPath) ?? path
                    : currentPath;
            }
            var packageProgress=current&&key==_backgroundLiveTaskKey&&latest.TryGetValue(key,out var packageSnapshot)&&
                packageSnapshot.Total>0?packageSnapshot:null;
            var checkedFiles = current && key == _backgroundLiveTaskKey
                ? Math.Max(_backgroundLiveChecked,
                    runningSnapshot?.Processed ?? 0)
                : task.Resume?.CommittedFiles ?? 0;
            // Cursor receipts remain durable after a restart even when the
            // current in-memory enumerator has not produced its first file.
            var progress = stopping
                ? UiLanguage.T("Abbruch angefordert")
                : task.Kind==BackgroundFolderChangeKind.ScanFilePackage
                    ? $"{(packageProgress?.Processed??task.FileCompleted):N0} / {(packageProgress?.Total??(task.FileCompleted+(task.FileKeys?.Count??0))):N0}"
                    : checkedFiles > 0
                        ? UiLanguage.Format("{0:N0} eingelesen", checkedFiles)
                        : "–";
            rows.Add(new AutomaticScanTask(key,
                AutomaticScanCaption(task), path,
                progress,
                paused ? "Angehalten" :
                    runningSnapshot is not null ? "Läuft" :
                    IsPathKnownOffline(task.Path) ? "Nicht erreichbar" : "Wartet",
                AutomaticTaskPriority(task.Kind,task.Origins),
                task.QueueOrder == long.MaxValue ? rank++ : task.QueueOrder,
                CanStop: !stopping,
                CatalogDirectory: task.Kind == BackgroundFolderChangeKind.ScanDirectory
                    ? task.Path : null));
        }

        if (_backgroundScanInitialized &&
            _backgroundScanSettings?.Enabled == true)
        {
            if (_backgroundInFlight is { } inFlight)
                for (var i = _backgroundInFlightIndex; i < inFlight.Length; i++)
                    Add(inFlight[i], i == _backgroundInFlightIndex);
            foreach (var task in _backgroundPending.Values
                         .OrderBy(row => AutomaticTaskPriority(row.Kind,row.Origins))
                         .ThenBy(row => row.QueueOrder)
                         .ThenBy(row => row.Path, StringComparer.OrdinalIgnoreCase))
                Add(task, false);
        }

        // One permanent review row, even if no root is reachable.
        var review = snapshots.LastOrDefault(job =>
            job.Key == PCasaScheduler.ContinuousReviewKey);
        var reviewing = review?.State is SchedulerJobState.Running or SchedulerJobState.YieldRequested;
        var pausedReview = _scheduler.IsExternalTaskPaused(
            PCasaScheduler.ContinuousReviewKey);
        rows.Add(new AutomaticScanTask(PCasaScheduler.ContinuousReviewKey,
            UiLanguage.T("Bestand überprüfen"),
            reviewing ? review?.CurrentPath ?? _backgroundActiveRootReviewPath ?? "–" : "–",
            reviewing ? UiLanguage.Format("{0:N0} geprüft", _backgroundLiveChecked)
                : UiLanguage.T(_backgroundIdleStatus),
            pausedReview ? "Angehalten" : SchedulerTaskView.IdleMaintenanceStatus(review),
            (int)SchedulerPriority.Idle, long.MaxValue, CanStop: false));

        // A pending first import is not a watcher event. Its persistent
        // identity is also the scheduler key. Retain its root for display
        // even when the transient progress snapshot is unavailable.
        if (_initialScanActive &&
            _initialScanTaskKey is { } initialKey &&
            _initialScanTaskDirectory is { } initialRoot)
        {
            var job = snapshots.LastOrDefault(snapshot =>
                snapshot.Key == initialKey &&
                snapshot.WorkKind == SchedulerWorkKind.InitialImport);
            var active = job?.State is SchedulerJobState.Running or SchedulerJobState.YieldRequested ||
                (job is null && _initialScanWorkerStarted);
            // The row identifies its entire pending root, not the last
            // child directory reached by enumeration. Scope and progress
            // are separate; an apparent child row is not a second owner.
            var directory = initialRoot;
            var checkedCount = Math.Max(_initialScanTaskChecked,
                job?.Processed ?? 0);
            var stopping = _initialScanStopRequested;
            rows.Add(new AutomaticScanTask(
                initialKey,
                UiLanguage.T("Erstimport"), directory,
                stopping
                    ? UiLanguage.T("Abbruch angefordert")
                    : UiLanguage.Format("{0:N0} eingelesen", checkedCount),
                active ? "Läuft" : "Wartet",
                (int)SchedulerPriority.UserAction, _initialScanTaskQueueOrder,
                CanStop: !stopping));
        }
        return rows;
    }

    // Stop removes the pending request and its restart receipt, never a
    // catalogued photo. The permanent background check cannot be deleted.
    private async Task<bool> StopAutomaticScanAsync(string key)
    {
        if (key == PCasaScheduler.ContinuousReviewKey) return false;
        // Delete applies to BOTH waiting and explicitly held imports.
        // It removes the persistent queue intent, never the catalog or
        // committed first-pass receipts. A later explicit scan can resume
        // those saved file/directory frontiers without recreating this task.
        if (TryInitialTaskId(key, out var initialFolderId))
        {
            _initialScanAttempted.Add(initialFolderId);
            _initialScanOrderVersion++;
            if (_initialScanActive &&
                _initialScanTaskKey == key &&
                _initialScanCancellation is
                    { IsCancellationRequested: false } activeImport)
            {
                // Request cancellation BEFORE dropping the persistent marker:
                // the running worker must not commit further initial-import
                // receipts after its intent is removed.
                _initialScanStopRequested = true;
                try { await activeImport.CancelAsync(); }
                catch (ObjectDisposedException) { }
            }
            var deletion = await _scheduler.RunAsync(
                $"taskmanager:first-import-delete:{Guid.NewGuid():N}",
                SchedulerPriority.UserAction,
                token =>
                {
                    token.ThrowIfCancellationRequested();
                    var path = _folderRepository.GetPendingInitialImportPath(initialFolderId);
                    return (Deleted: _folderRepository.DeletePendingFirstImport(initialFolderId), Path: path);
                }, workKind: SchedulerWorkKind.CatalogRead);
            if (deletion.Deleted)
            {
                if (deletion.Path is { } path)
                {
                    _folderScanStatuses.FinishActivity(path, null);
                    RefreshFolderStatusVisuals();
                }
                _initialScanAwaitingReconnect.Remove(initialFolderId);
                await _scheduler.CompleteTaskPromotionAsync(key);
                // Release any other pending work through the same scheduler
                // owners. The deleted root is no longer a queued import.
                QueuePendingInitialScans();
                if (_backgroundScanInitialized && !_backgroundMonitorClosing)
                    RefreshBackgroundMonitor();
            }
            return deletion.Deleted;
        }
        if (!key.StartsWith("automatic:", StringComparison.Ordinal))
            return false;
        if(FolderRepository.IsFilePackageKey(key))
            return await StopAutomaticFilePackagesAsync(new[]{key});

        // Prefer the currently executing request over a duplicate follow-up
        // watcher event. One user action stops BOTH; otherwise an ongoing
        // scan could appear to ignore the Taskmanager's Delete button.
        if (_backgroundInFlight is { } inFlight)
            for (var index = _backgroundInFlightIndex;
                 index < inFlight.Length; index++)
            {
                var task = inFlight[index];
                if (!string.Equals(AutomaticTaskKey(task), key,
                        StringComparison.OrdinalIgnoreCase))
                    continue;
                _automaticDeletionVersion++;
                _scheduler.AcknowledgeRecoveredExternalTask(key);
                await Task.Run(()=>_scheduler.SetExternalTaskPaused(key,false));
                await _scheduler.CompleteTaskPromotionAsync(key);
                if (index == _backgroundInFlightIndex)
                {
                    _backgroundSuppressed.Add(key);
                    if (_backgroundPending.Remove(key, out var followup))
                        followup.Resume?.Dispose();
                    // The current source may still be in its network
                    // reachability probe. In that case the worker will
                    // acknowledge the stop BEFORE starting the scanner.
                    if (key == _backgroundLiveTaskKey &&
                        _backgroundCurrentScanCancellation is
                            { IsCancellationRequested: false } active)
                    {
                        try { await active.CancelAsync(); }
                        catch (ObjectDisposedException) { }
                    }
                    await ReadOrAcceptAutomaticAsync(()=>_folderRepository.RetireAutomaticChange(key));
                    _automaticRetry.Clear(key);
                    await DeleteAutomaticInventoryReceiptAsync(task);
                    _scheduler.NotifyTaskViewChanged();
                    return true;
                }

                _backgroundSuppressed.Add(key);
                if (_backgroundPending.Remove(key, out var pendingFollowup))
                    pendingFollowup.Resume?.Dispose();
                await ReadOrAcceptAutomaticAsync(()=>_folderRepository.RetireAutomaticChange(key));
                _automaticRetry.Clear(key);
                await DeleteAutomaticInventoryReceiptAsync(task);
                _scheduler.NotifyTaskViewChanged();
                return true;
            }

        if (_backgroundPending.Remove(key, out var queued))
        {
            queued.Resume?.Dispose();
            _automaticDeletionVersion++;
            _scheduler.AcknowledgeRecoveredExternalTask(key);
            await Task.Run(()=>_scheduler.SetExternalTaskPaused(key,false));
            await _scheduler.CompleteTaskPromotionAsync(key);
            await ReadOrAcceptAutomaticAsync(()=>_folderRepository.RetireAutomaticChange(key));
            _automaticRetry.Clear(key);
            await DeleteAutomaticInventoryReceiptAsync(queued);
            RefreshFolderStatusVisuals();
            _scheduler.NotifyTaskViewChanged();
            return true;
        }
        return false;
    }

    private async Task<bool> StopAutomaticFilePackagesAsync(IReadOnlyCollection<string> keys)
    {
        var requested=keys.Where(FolderRepository.IsFilePackageKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tasks=_backgroundPending.Values.Concat(_backgroundInFlight?.Skip(_backgroundInFlightIndex)
                ??Enumerable.Empty<PendingBackgroundScan>())
            .Where(task=>task.Kind==BackgroundFolderChangeKind.ScanFilePackage&&requested.Contains(AutomaticTaskKey(task)))
            .GroupBy(AutomaticTaskKey,StringComparer.OrdinalIgnoreCase).Select(group=>group.First()).ToArray();
        if(tasks.Length==0)return false;
        var identities=tasks.Select(AutomaticTaskKey).ToArray();
        foreach(var key in identities)_filePackagesBeingDiscarded.Add(key);
        _automaticDeletionVersion++;
        try
        {
            // Cancel only the selected active package, at its existing safe
            // boundary. Other queued operations keep their order and cursors.
            if(_backgroundLiveTaskKey is string live&&requested.Contains(live)&&
                _backgroundCurrentScanCancellation is {IsCancellationRequested:false} active)
                try{await active.CancelAsync();}catch(ObjectDisposedException){}
            var removed=await ReadOrAcceptAutomaticAsync(()=>_folderRepository.DiscardFilePackages(
                tasks.Select(task=>(task.MonitoredFolderId,task.Path)).ToArray()));
            _automaticDeletionVersion++;
            foreach(var key in identities)
            {
                _backgroundPending.Remove(key);
                _automaticRetry.Clear(key);
                _filePackageReadVersions.Remove(key);
                if(_backgroundInFlight?.Skip(_backgroundInFlightIndex)
                    .Any(task=>string.Equals(AutomaticTaskKey(task),key,StringComparison.OrdinalIgnoreCase))==true)
                    _backgroundSuppressed.Add(key);
            }
            _scheduler.ForgetDiscardedExternalTasks(identities);
            PCasaDiagnostics.WriteMessage("Automatic.PackageDiscard",
                $"Packages={identities.Length}; Receipts={removed}");
            return true;
        }
        finally
        {
            foreach(var key in identities)_filePackagesBeingDiscarded.Remove(key);
            RefreshFolderStatusVisuals();
            _scheduler.NotifyTaskViewChanged();
            // The persistent remainder, including receipts accepted after
            // the deletion transaction, is authoritative after failure too.
            if(!_backgroundMonitorClosing&&!_shutdownStarted&&_backgroundScanSettings?.Enabled==true)
                RefreshBackgroundMonitor();
        }
    }

    private async Task CompleteAutomaticChangeAsync(PendingBackgroundScan task,bool absentDirectory=false)
    {
        if(task.Kind==BackgroundFolderChangeKind.ScanFilePackage)
        {
            await ReadOrAcceptAutomaticAsync(()=>{_folderRepository.FinishFilePackage(task.MonitoredFolderId,task.Path,discard:true);return true;});
            _automaticDeletionVersion++;
            _backgroundPending.Remove(AutomaticTaskKey(task));
            _automaticRetry.Clear(AutomaticTaskKey(task));
            await _scheduler.CompleteTaskPromotionAsync(AutomaticTaskKey(task));
            return;
        }
        if (task.Revision is not null)
        {
            var key = AutomaticTaskKey(task);
            var retired = await ReadOrAcceptAutomaticAsync(()=>absentDirectory
                ?_folderRepository.RetireAbsentDirectoryChange(key,task.Revision,task.MonitoredFolderId,task.Path)
                :_folderRepository.RetireAutomaticChange(key,task.Revision));
            if(retired)_automaticRetry.Clear(key);
            // A newer accepted revision is still the same logical task.
            // Preserve its user placement even if its publication to the
            // Dispatcher has not happened yet.
            if (retired && !_backgroundPending.ContainsKey(key))
                await _scheduler.CompleteTaskPromotionAsync(key);
            // Discard monitor snapshots made before this acknowledgement.
            _automaticDeletionVersion++;
        }
    }

    private async Task DeleteAutomaticInventoryReceiptAsync(PendingBackgroundScan task)
    {
        if (task.Kind == BackgroundFolderChangeKind.ScanDirectory)
            await ReadOrAcceptAutomaticAsync(()=>{_folderRepository.DeleteAutomaticDirectoryInventory(
                task.MonitoredFolderId,task.Path);return true;});
    }

    private void DeferStoppedRootReview(PendingBackgroundScan task)
    {
        if (task.Kind != BackgroundFolderChangeKind.RescanRoot) return;
        var folder = _folderRepository.GetAll()
            .FirstOrDefault(row => row.Id == task.MonitoredFolderId);
        if (folder is null) return;
        var source = _folderRepository.GetSourceState(folder.CanonicalPath);
        if (source is { DesiredPresent: true })
            _folderRepository.DeferRootReview(folder.Id,
                source.Value.Generation, DateTime.UtcNow + SourceRetryInterval);
    }

    private async Task RequeueBackgroundRequestAsync(PendingBackgroundScan request,
        FolderScanner.ScanResumeState? cursor, long? generation)
    {
        if(request.Kind==BackgroundFolderChangeKind.ScanFilePackage)
        {
            cursor?.Dispose();
            await PublishFilePackageAsync(request.MonitoredFolderId,request.Path);
            return;
        }
        FolderRepository.AutomaticChangeJob? receipt = null;
        if (request.Revision is not null)
        {
            receipt = await ReadOrAcceptAutomaticAsync(()=>
                _folderRepository.GetPendingAutomaticChange(AutomaticTaskKey(request)));
            if (receipt is null)
            {
                cursor?.Dispose();
                return; // Explicitly retired; do not recreate the job.
            }
            if (receipt.Revision != request.Revision)
            {
                // A newer notification requires a fresh comparison. The
                // catalog retains all already committed image work.
                cursor?.Dispose();
                cursor = null;
                generation = null;
            }
        }
        await QueueBackgroundChangeAsync(new BackgroundFolderChange(request.MonitoredFolderId,
            request.Path, request.Kind, request.Recursive, request.ForceExifRefresh),
            cursor, generation, receipt);
    }

    private async Task QueueBackgroundChangeAsync(BackgroundFolderChange change,
        FolderScanner.ScanResumeState? interruptedCursor = null,
        long? cursorGeneration = null,
        FolderRepository.AutomaticChangeJob? persisted = null)
    {
        if (!_backgroundScanInitialized || _backgroundMonitorClosing || _shutdownStarted ||
            _backgroundScanSettings?.Enabled != true)
        {
            interruptedCursor?.Dispose();
            return;
        }

        if (change.Kind == BackgroundFolderChangeKind.RescanRoot &&
            _scheduler.IsExternalTaskPaused(PCasaScheduler.ContinuousReviewKey))
        {
            interruptedCursor?.Dispose();
            return;
        }

        string normalized;
        try
        {
            normalized = Path.GetFullPath(change.Path).Replace('/', '\\');
        }
        catch
        {
            return;
        }

        if(CatalogMediaFormats.IsInternalMetadataStagingPath(normalized))
        {
            interruptedCursor?.Dispose();
            if(persisted is not null)
                await ReadOrAcceptAutomaticAsync(()=>_folderRepository.RetireAutomaticChange(persisted.Key,persisted.Revision));
            return;
        }

        if (_backgroundExcludedPaths.TryGetValue(
                change.MonitoredFolderId, out var excludedPaths) &&
            FolderExclusionRules.IsExcluded(normalized, excludedPaths,
                _backgroundIncludedPaths.GetValueOrDefault(change.MonitoredFolderId)
                    ?? Array.Empty<string>()) &&
            !FolderExclusionRules.MayContainIncludedDescendant(normalized,
                _backgroundIncludedPaths.GetValueOrDefault(change.MonitoredFolderId)
                    ?? Array.Empty<string>()))
        {
            return;
        }

        var key = AutomaticTaskKey(new PendingBackgroundScan(
            change.MonitoredFolderId, normalized, change.Kind, change.Recursive));
        if (change.Kind is BackgroundFolderChangeKind.ScanFile or
            BackgroundFolderChangeKind.ScanDirectory or BackgroundFolderChangeKind.RemovePath)
        {
            // Persist before publishing. SQLite busy waits and the write gate
            // are never allowed to occupy Dispatcher. No new scheduler identity.
            var deletionVersion=_automaticDeletionVersion;
            var oldReceipt=persisted;
            try
            {
                // Evaluate new observations off Dispatcher, before the
                // admission gate. Never reclassify durable/forced work.
                if(oldReceipt is null&&interruptedCursor is null)
                {
                    string? obsolete=null;
                    try{obsolete=await Task.Run(()=>AutomaticChangeAdmission.ObsoleteReason(
                        _database,change with {Path=normalized}));}
                    catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or
                        Microsoft.Data.Sqlite.SqliteException or ArgumentException or NotSupportedException)
                    {PCasaDiagnostics.Write("Automatic.AdmissionProbe",ex);}
                    if(obsolete is not null)
                    {
                        PCasaDiagnostics.WriteMessage("Automatic.Admission",
                            $"Decision={obsolete}; Origin={change.EffectiveOrigins}; File={normalized}");
                        return;
                    }
                }
                var activePackageKey=_backgroundLiveTaskKey;
                persisted=await ReadOrAcceptAutomaticAsync(()=>
                    Volatile.Read(ref _backgroundMonitorClosing)?null:
                    oldReceipt is null
                        ?_folderRepository.TryAcceptWatcherChange(key,change with {Path=normalized},activePackageKey)
                        :_folderRepository.GetPendingAutomaticChange(key));
            }
            catch(Exception ex)
            {
                PCasaDiagnostics.Write("Background.AcceptChange",ex);
                interruptedCursor?.Dispose();
                return;
            }
            if(persisted is null||_backgroundMonitorClosing||_shutdownStarted||
               _backgroundScanSettings?.Enabled!=true||deletionVersion!=_automaticDeletionVersion)
            {
                interruptedCursor?.Dispose();
                // A concurrently acknowledged/deleted receipt must not be
                // resurrected by an old read. The monitor restores committed
                // remaining work from SQLite, not from this stale callback.
                if((oldReceipt is not null||persisted is not null||deletionVersion!=_automaticDeletionVersion)&&
                    !_backgroundMonitorClosing&&!_shutdownStarted&&_backgroundScanSettings?.Enabled==true)
                    RefreshBackgroundMonitor();
                return;
            }
            if(oldReceipt is not null&&oldReceipt.Revision!=persisted.Revision)
            {
                interruptedCursor?.Dispose();
                interruptedCursor=null;cursorGeneration=null;
            }
            change=persisted.Change;
            if(_backgroundExcludedPaths.TryGetValue(change.MonitoredFolderId,out var currentExcluded)&&
               FolderExclusionRules.IsExcluded(normalized,currentExcluded,
                   _backgroundIncludedPaths.GetValueOrDefault(change.MonitoredFolderId)??Array.Empty<string>())&&
               !FolderExclusionRules.MayContainIncludedDescendant(normalized,
                   _backgroundIncludedPaths.GetValueOrDefault(change.MonitoredFolderId)??Array.Empty<string>()))
            {
                interruptedCursor?.Dispose();
                return;
            }
        }
        if(FolderRepository.IsFilePackageMember(change.Kind))
        {
            // The individual row is a checkpoint, not a scheduler job.
            interruptedCursor?.Dispose();
            var directory=FolderRepository.FilePackageDirectory(change with { Path=normalized });
            var packageKey=FolderRepository.FilePackageKey(change.MonitoredFolderId,directory);
            if(change.Kind!=BackgroundFolderChangeKind.ScanDirectory&&
               _backgroundPending.TryGetValue(packageKey,out var package)&&package.FileKeys is not null)
            {
                _filePackageReadVersions.Remove(packageKey);
                package.FileKeys.Add(persisted!.Key);
                _backgroundPending[packageKey]=package with {QueueOrder=Math.Min(package.QueueOrder,persisted.Order),
                    Origins=package.Origins|persisted.Change.EffectiveOrigins};
            }
            else await PublishFilePackageAsync(change.MonitoredFolderId,directory);
            TrackFolderActivity(directory,"Pending",false);
            ReconsiderBackgroundAdmissionOrder();
            _cacheMaintenanceCancellation?.Cancel();
            _backgroundDebounceTimer?.Stop();_backgroundDebounceTimer?.Start();
            _scheduler.NotifyTaskViewChanged();
            return;
        }
        if (_backgroundPending.TryGetValue(key, out var existing))
        {
            var revisionChanged = persisted is not null &&
                existing.Revision != persisted.Revision;
            var retained = interruptedCursor ?? (revisionChanged ? null : existing.Resume);
            if (revisionChanged && existing.Resume is not null &&
                !ReferenceEquals(existing.Resume, retained))
                existing.Resume.Dispose();
            if (!revisionChanged && interruptedCursor is not null &&
                existing.Resume is not null &&
                !ReferenceEquals(interruptedCursor, existing.Resume))
                existing.Resume.Dispose();
            _backgroundPending[key] = existing with
            {
                Recursive = existing.Recursive || change.Recursive,
                QueueOrder = persisted?.Order ?? existing.QueueOrder,
                Revision = persisted?.Revision ?? existing.Revision,
                Resume = retained,
                ResumeGeneration = interruptedCursor is not null
                    ? cursorGeneration : revisionChanged ? null : existing.ResumeGeneration,
                ForceExifRefresh = existing.ForceExifRefresh ||
                    change.ForceExifRefresh,
                Origins=existing.Origins|change.EffectiveOrigins
            };
        }
        else
        {
            _backgroundPending[key] = new PendingBackgroundScan(
                change.MonitoredFolderId,
                normalized,
                change.Kind,
                change.Recursive,
                interruptedCursor,
                cursorGeneration,
                ForceExifRefresh: change.ForceExifRefresh,
                QueueOrder: persisted?.Order ?? long.MaxValue,
                Revision: persisted?.Revision,Origins:change.EffectiveOrigins);
        }

        if (change.Kind is not (BackgroundFolderChangeKind.RemovePath or BackgroundFolderChangeKind.RecoverCache))
        {
            TrackFolderActivity(
                change.Kind == BackgroundFolderChangeKind.ScanFile
                    ? Path.GetDirectoryName(normalized) ?? normalized
                    : normalized, "Pending", change.Recursive);
        }

        ReconsiderBackgroundAdmissionOrder();
        _cacheMaintenanceCancellation?.Cancel();
        _backgroundDebounceTimer?.Stop();
        _backgroundDebounceTimer?.Start();
        _scheduler.NotifyTaskViewChanged();
    }

    private async Task PublishFilePackageAsync(long rootId,string directory)
    {
        var key=FolderRepository.FilePackageKey(rootId,directory);
        if(_backgroundSuppressed.Contains(key)||_filePackagesBeingDiscarded.Contains(key))return;
        var deletionVersion=_automaticDeletionVersion;
        var version=++_filePackageReadVersion;
        _filePackageReadVersions[key]=version;
        FolderRepository.FilePackage saved;
        try
        {
            saved=await ReadOrAcceptAutomaticAsync(()=>_folderRepository.ReadFilePackage(rootId,directory));
        }
        catch(Exception ex){PCasaDiagnostics.Write("Background.PackageRead",ex);return;}
        if(_backgroundMonitorClosing||_shutdownStarted||_backgroundScanSettings?.Enabled!=true||
           _backgroundSuppressed.Contains(key)||_filePackagesBeingDiscarded.Contains(key)||deletionVersion!=_automaticDeletionVersion||
           _filePackageReadVersions.GetValueOrDefault(key)!=version)return;
        _filePackageReadVersions.Remove(key);
        if(saved.Files.Count==0)
        {
            _backgroundPending.Remove(key);
            _automaticRetry.Clear(key);
            // The final member acknowledgement already clears progress.
            // Do not write to SQLite just to publish an empty package.
            return;
        }
        var memberKeys=saved.Files.Select(f=>f.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A child snapshot may have started before ownership changed, even
        // if its old UI row has not yet been published.
        foreach(var old in saved.Files.Select(f=>FolderRepository.FilePackageKey(rootId,
            FolderRepository.FilePackageDirectory(f.Change with {PackageDirectory=null})))
            .Distinct(StringComparer.OrdinalIgnoreCase))
            if(!string.Equals(old,key,StringComparison.OrdinalIgnoreCase))_filePackageReadVersions.Remove(old);
        // Out-of-order child notices have been adopted by this recursive
        // owner. Remove only fully covered obsolete presentation rows.
        foreach(var old in _backgroundPending.Where(pair=>pair.Key!=key&&
            pair.Value.Kind==BackgroundFolderChangeKind.ScanFilePackage&&
            pair.Value.MonitoredFolderId==rootId&&pair.Value.FileKeys is {Count:>0} child&&
            child.IsSubsetOf(memberKeys)).Select(pair=>pair.Key).ToArray())
        {
            _backgroundPending.Remove(old);_filePackageReadVersions.Remove(old);_automaticRetry.Clear(old);
        }
        _backgroundPending[key]=new PendingBackgroundScan(rootId,directory,BackgroundFolderChangeKind.ScanFilePackage,false,
            QueueOrder:saved.Order,FileCompleted:saved.Completed,
            FileKeys:memberKeys,
            Origins:saved.Files.Aggregate(AutomaticChangeOrigin.None,(mask,file)=>mask|file.Change.EffectiveOrigins));
    }

    private async Task<bool> ExecuteFilePackageAsync(PendingBackgroundScan request,MonitoredFolder folder,
        IReadOnlyCollection<string> exclusions,IReadOnlyCollection<string> inclusions)
    {
        var key=AutomaticTaskKey(request);
        var source=await ReadOrAcceptAutomaticAsync(()=>_folderRepository.GetSourceState(folder.CanonicalPath));
        if(source is not {DesiredPresent:true}||_shutdownStarted||_backgroundMonitorClosing||
            _backgroundSuppressed.Contains(key)||_filePackagesBeingDiscarded.Contains(key))return false;
        // A late parent discovery can have adopted every receipt of a
        // previously staged child. Do not admit an empty scheduler task.
        if((await ReadOrAcceptAutomaticAsync(()=>_folderRepository.ReadFilePackage(folder.Id,request.Path))).Files.Count==0)
            return false;
        var generation=source.Value.Generation;
        bool changed=false,unavailable=false,failed=false;
        using var cancel=CancellationTokenSource.CreateLinkedTokenSource(_backgroundLifetime!.Token);
        _backgroundCurrentScanCancellation=cancel;
        _backgroundLiveTaskKey=key;_backgroundLiveChecked=request.FileCompleted;
        _backgroundActiveScanKind=BackgroundFolderChangeKind.ScanFilePackage;
        TrackFolderActivity(request.Path,"Working",false);RefreshFolderStatusVisuals();
        var packageTitle=AutomaticScanCaption(request);
        try
        {
            // ONE scheduler admission per directory package. An interruption
            // reloads the durable remainder; completed file revisions never
            // start again. New notifications can extend the same package.
            var execution = _scheduler.EnqueueAsync(key,(SchedulerPriority)AutomaticTaskPriority(request.Kind,request.Origins),token=>
            {
                unavailable=false;
                var saved=_folderRepository.ReadFilePackage(folder.Id,request.Path);
                int done=saved.Completed,total=done+saved.Files.Count;
                _scheduler.ReportProgress(key,packageTitle,done,total,request.Path);
                int checkedPaths=0,unchangedPaths=0,obsoletePaths=0,ownWrites=0,mergedNotices=0,satisfiedRepairs=0;
                var audit=new GpsSourceIntegrityAudit(_database);
                using var exifReader=_folderScanner.CreateExifReader();
                // A mixed directory package retains its one identity.
                // Handle real changes before historical repair members.
                foreach(var group in saved.Files.GroupBy(f=>f.Change.Path,StringComparer.OrdinalIgnoreCase)
                    .OrderBy(g=>g.Any(f=>f.Change.Kind==BackgroundFolderChangeKind.ScanDirectory)?0:1)
                    .ThenBy(g=>g.Any(f=>f.Change.Kind==BackgroundFolderChangeKind.ScanDirectory)?g.Key.Length:0)
                    .ThenBy(g=>AutomaticChangeAdmission.IsMaintenanceOnly(
                        g.Aggregate(AutomaticChangeOrigin.None,(mask,f)=>mask|f.Change.EffectiveOrigins))?1:0))
                {
                    token.ThrowIfCancellationRequested();
                    if(!_folderRepository.IsCurrentSourceGeneration(folder.CanonicalPath,generation,true))
                        throw new OperationCanceledException();
                    var accepted=group.Where(f=>_folderRepository.GetPendingAutomaticChange(f.Key)?.Revision==f.Revision).ToArray();
                    if(accepted.Length==0)continue;
                    var path=group.Key;
                    var excluded=FolderExclusionRules.IsExcluded(path,exclusions,inclusions);
                    var directoryReceipt=accepted.FirstOrDefault(f=>f.Change.Kind==BackgroundFolderChangeKind.ScanDirectory);
                    if(directoryReceipt is not null)
                    {
                        if(!excluded||FolderExclusionRules.MayContainIncludedDescendant(path,inclusions))
                        {
                            if(!_scheduler.SourceAvailability.CanAccess(path,token))
                            {unavailable=true;break;}
                            var directoryPresence=SourceFilePresence.ProbeWithinRoot(path,folder.LocalPath);
                            if(directoryPresence==FilePresence.Unknown)
                            {
                                _scheduler.SourceAvailability.CheckAfterSourceError(path,token);
                                unavailable=true;break;
                            }
                            if(directoryPresence==FilePresence.ConfirmedMissing)
                            {
                                if(!Directory.Exists(folder.LocalPath))
                                {unavailable=true;break;}
                                if(AutomaticChangeAdmission.IsRelevantRemoval(_database,folder.Id,path))
                                    changed|=_catalogRemovalService!.RemovePath(folder.Id,path,cancellationToken:token,
                                        sourceCanonicalPath:folder.CanonicalPath,expectedGeneration:generation,deferCleanup:true)>0;
                            }
                            else
                            {
                                var recursive=directoryReceipt.Change.Recursive;
                                var before=_folderRepository.CataloguedPackagePaths(folder.Id,path,recursive);
                                // Retain every existing-file, repair and deletion receipt.
                                // Only an actual first import can satisfy a captured
                                // Created/Changed notice, never a later revision.
                                const AutomaticChangeOrigin discovery=AutomaticChangeOrigin.WatcherCreated|
                                    AutomaticChangeOrigin.WatcherChanged|AutomaticChangeOrigin.InventoryNew;
                                var captured=saved.Files.Where(f=>f.Change.Kind==BackgroundFolderChangeKind.ScanFile&&
                                    (f.Change.EffectiveOrigins&(AutomaticChangeOrigin.WatcherCreated|AutomaticChangeOrigin.InventoryNew))!=0&&
                                    (f.Change.EffectiveOrigins&~discovery)==0&&
                                    (recursive?FolderExclusionRules.IsAtOrBelow(f.Change.Path,path):
                                        string.Equals(Path.GetDirectoryName(f.Change.Path),path,StringComparison.OrdinalIgnoreCase))&&
                                    !before.Contains(f.Change.Path)).ToArray();
                                var coveredDirectories=recursive?saved.Files.Where(f=>
                                    f.Key!=directoryReceipt.Key&&f.Change.Kind==BackgroundFolderChangeKind.ScanDirectory&&
                                    (f.Change.EffectiveOrigins&~(AutomaticChangeOrigin.WatcherCreated|AutomaticChangeOrigin.WatcherRenamed))==0&&
                                    FolderExclusionRules.IsAtOrBelow(f.Change.Path,path)).ToArray():Array.Empty<FolderRepository.AutomaticChangeJob>();
                                var inventoryKey=$"background:inventory:{folder.Id}:{generation}:ScanDirectory:{directoryReceipt.Change.Recursive}:{path}";
                                var result=_folderScanner.ScanDirectory(folder,path,directoryReceipt.Change.Recursive,
                                    cancellationToken:token,durableScanKey:inventoryKey,catalogOwnedProgress:true);
                                changed|=result.CatalogChanged;
                                failed|=result.Failed>0;
                                if(result.Failed==0)
                                {
                                    var after=captured.Length>0?_folderRepository.CataloguedPackagePaths(folder.Id,path,recursive):null;
                                    var covered=captured.Where(f=>after?.Contains(f.Change.Path)==true)
                                        .Concat(coveredDirectories.Where(f=>result.VerifiedDirectories.Contains(
                                            FolderExclusionRules.Normalize(f.Change.Path)))).ToArray();
                                    done+=_folderRepository.CompleteFilePackageMembers(folder.Id,request.Path,covered);
                                }
                            }
                        }
                        done+=_folderRepository.CompleteFilePackageMembers(folder.Id,request.Path,new[]{directoryReceipt});
                        _scheduler.ReportProgress(key,packageTitle,done,total,path);
                        continue;
                    }
                    var scan=accepted.Where(f=>f.Change.Kind==BackgroundFolderChangeKind.ScanFile&&!excluded).ToArray();
                    var removal=accepted.Any(f=>f.Change.Kind==BackgroundFolderChangeKind.RemovePath)&&
                        (!excluded||FolderExclusionRules.MayContainIncludedDescendant(path,inclusions));
                    var relevant=!CatalogMediaFormats.IsInternalMetadataStagingPath(path)&&
                        (scan.Length>0||removal&&AutomaticChangeAdmission.IsRelevantRemoval(_database,folder.Id,path));
                    if(relevant)
                    {
                        if(!_scheduler.SourceAvailability.CanAccess(path,token))
                        {unavailable=true;break;}
                        var presence=SourceFilePresence.ProbeWithinRoot(path,folder.LocalPath);
                        if(presence==FilePresence.Unknown)
                        {
                            _scheduler.SourceAvailability.CheckAfterSourceError(path,token);
                            unavailable=true;break;
                        }
                        checkedPaths++;
                        if(presence==FilePresence.ConfirmedMissing)
                        {
                            if(!Directory.Exists(folder.LocalPath))
                            {unavailable=true;break;}
                            var removed=_catalogRemovalService!.RemovePath(folder.Id,path,cancellationToken:token,
                                sourceCanonicalPath:folder.CanonicalPath,expectedGeneration:generation,deferCleanup:true);
                            changed|=removed>0;
                            if(removed==0)obsoletePaths++;
                        }
                        else if(scan.Length>0)
                        {
                            var force=scan.Any(f=>f.Change.ForceExifRefresh);
                            if(!force&&OriginalFileMutationReceipts.IsConfirmedNotification(_database,path))
                            {
                                ownWrites++;
                                PCasaDiagnostics.WriteMessage("Automatic.FileNotice",$"Decision=VerifiedOwnMutation; File={path}");
                            }
                            else
                            {
                                try
                                {
                                    var origins=scan.Aggregate(AutomaticChangeOrigin.None,
                                        (flags,file)=>flags|file.Change.EffectiveOrigins);
                                    var transferDecision=!removal&&OnlyTransferWatcherOrigins(origins)
                                        ?VerifyRecentTransferNotice(path,token):TransferNoticeDecision.None;
                                    if(transferDecision==TransferNoticeDecision.Verified)
                                    {
                                        ownWrites++;
                                        PCasaDiagnostics.WriteMessage("Automatic.FileNotice",$"Decision=VerifiedTransfer; File={path}");
                                    }
                                    else if(!removal&&audit.IsRepairSatisfied(folder,path,origins,token))
                                    {
                                        satisfiedRepairs++;obsoletePaths++;
                                        PCasaDiagnostics.WriteMessage("Automatic.FileNotice",
                                            $"Decision=RepairAlreadySatisfied; Origin={origins}; File={path}");
                                    }
                                    else
                                    {
                                        var result=_folderScanner.ScanFile(folder,path,cancellationToken:token,
                                            forceExifRefresh:force,
                                            forceContentRefresh:transferDecision==TransferNoticeDecision.Changed,
                                            sharedExifReader:exifReader);
                                        changed|=result.CatalogChanged;
                                        failed|=result.Failed>0;
                                        if(result.Unchanged>0&&!result.CatalogChanged&&result.Failed==0)unchangedPaths++;
                                    }
                                }
                                catch(IOException ex) when(SourceAvailabilityGate.IsTransientNetworkError(ex))
                                {
                                    _scheduler.SourceAvailability.CheckAfterSourceError(path,token);
                                    unavailable=true;break;
                                }
                            }
                        }
                        else obsoletePaths++; // removal notice, but the path is present
                    }
                    else obsoletePaths++;
                    // All observations of this exact path share one evaluation.
                    // Never acknowledge a newer revision accepted while it ran.
                    done+=_folderRepository.CompleteFilePackageMembers(folder.Id,request.Path,accepted);
                    mergedNotices+=accepted.Length-1;
                    _scheduler.ReportProgress(key,packageTitle,done,total,path);
                }
                PCasaDiagnostics.WriteMessage("Automatic.PackageReconcile",
                    $"Directory={request.Path}; Receipts={saved.Files.Count}; CheckedPaths={checkedPaths}; Unchanged={unchangedPaths}; Obsolete={obsoletePaths}; OwnWrites={ownWrites}; SatisfiedRepairs={satisfiedRepairs}; MergedNotices={mergedNotices}; Deferred={unavailable}");
                return Task.CompletedTask;
            },()=>_folderRepository.IsCurrentSourceGeneration(folder.CanonicalPath,generation,true),
                cancel.Token,workKind:SchedulerWorkKind.CatalogScan,queueOrder:request.QueueOrder,
                fixedLocalScope: folder.IsNetwork ? null : request.Path);
            ReconsiderBackgroundAdmissionOrder();
            await execution;
        }
        catch(OperationCanceledException)
        {
            // A controller yield resumes the original WorkItem internally.
            // A canceled task without a producer request is invalidated,
            // not a reason to run the very same receipt immediately again.
            if (!cancel.IsCancellationRequested)
                unavailable = true;
        }
        catch(Exception ex)
        {
            failed=true;unavailable=true;
            if(SourceAvailabilityGate.IsTransientNetworkError(ex))
                _scheduler.SourceAvailability.MarkUnavailable(request.Path);
            PCasaDiagnostics.Write("Background.FilePackage",ex);
        }
        finally
        {
            _backgroundActiveScanKind=null;_backgroundLiveTaskKey=null;_backgroundLiveChecked=0;
            if(ReferenceEquals(_backgroundCurrentScanCancellation,cancel))_backgroundCurrentScanCancellation=null;
            _automaticDeletionVersion++;
            if(!_backgroundSuppressed.Contains(key)&&!_filePackagesBeingDiscarded.Contains(key))
            {
                await ReadOrAcceptAutomaticAsync(()=>{_folderRepository.FinishFilePackage(folder.Id,request.Path);return true;});
                if(!_shutdownStarted&&!_backgroundMonitorClosing&&_backgroundScanSettings?.Enabled==true)
                {
                    if(unavailable)
                        DeferAutomaticRequest(request);
                    else
                        _automaticRetry.Clear(key);
                    await PublishFilePackageAsync(folder.Id,request.Path);
                    if(!_backgroundPending.ContainsKey(key))await _scheduler.CompleteTaskPromotionAsync(key);
                }
            }
            TrackFolderActivity(request.Path,_backgroundPending.ContainsKey(key)||unavailable?"Pending":failed?"Failed":"Ready",false);
            RefreshFolderStatusVisuals();_scheduler.NotifyTaskViewChanged();
        }
        return changed;
    }

    private async void BackgroundDebounceTimer_Tick(object? sender, EventArgs e)
    {
        if (_externalEditPauseActive || _shutdownStarted || _backgroundMonitorClosing)
        {
            _backgroundDebounceTimer?.Stop();
            return;
        }
        _backgroundDebounceTimer?.Stop();

        // Accepted watcher jobs enter the same scheduler arbitration as
        // manual scans and first imports. Only actual foreground/exclusive
        // interactions, not the presence of another queued scan, gate admission.
        if (_shutdownStarted || _backgroundMonitorClosing ||
            _updateDownloadActive || _backgroundWorkerRunning ||
            _folderRemovalPending || _manualFileTransferActive ||
            _backgroundScanSettings?.Enabled != true || !_browseInitialized)
        {
            if (!_folderRemovalPending && _backgroundScanSettings?.Enabled == true &&
                HasRunnableBackgroundRequests())
            {
                _backgroundDebounceTimer?.Start();
            }

            return;
        }

        if (_backgroundPending.Count == 0 ||
            _backgroundLifetime is null ||
            _catalogRemovalService is null)
        {
            return;
        }

        // Keep paused requests with their original cursor and queue identity.
        // A paused-only queue must not spin the debounce timer.
        if (!HasRunnableBackgroundRequests())
            return;
        var pausedRequests = _backgroundPending
            .Where(entry => !IsRunnableBackgroundRequest(entry.Value))
            .ToArray();
        var requests = _backgroundPending.Values
            .Where(IsRunnableBackgroundRequest)
            .Select(request =>
            {
                var defaultPriority = (SchedulerPriority)AutomaticTaskPriority(request.Kind,request.Origins);
                var defaultOrder = request.QueueOrder;
                return (Request: request, Placement:
                    _scheduler.EffectiveTaskPlacement(
                        BackgroundSchedulerKey(request), defaultPriority, defaultOrder));
            })
            .OrderBy(item => item.Placement.Priority)
            .ThenBy(item => item.Placement.QueueOrder)
            .ThenBy(item => item.Request.Path,
                StringComparer.OrdinalIgnoreCase)
            .Select(item => item.Request)
            .ToArray();
        // Retain the existing publication batch to avoid a gallery rebuild
        // per watcher event. Every individual request enters the scheduler
        // separately, and new ranks are reconsidered at every boundary.
        _backgroundPending.Clear();
        foreach (var pausedRequest in pausedRequests)
            _backgroundPending[pausedRequest.Key] = pausedRequest.Value;
        _backgroundInFlight = requests;
        _backgroundInFlightIndex = 0;
        RefreshFolderStatusVisuals();

        _backgroundWorkerRunning = true;
        _isScanning = true;
        UpdateManualScanControls();
        var catalogChanged = false;
        var reviewCompleted = false;
        BrowseCacheProgressWindow? activityWindow = null;
        var backgroundPresenterOwner = new object();
        var scanOwner = new object();
        var nextRequestIndex = 0;

        try
        {
            for (; nextRequestIndex < requests.Length; nextRequestIndex++)
            {
                _backgroundInFlightIndex = nextRequestIndex;
                if (_externalEditPauseActive)
                    throw new OperationCanceledException(
                        "External image editing has foreground priority.");
                // A user can change queued P4 order while an earlier
                // automatic request is blocked behind a manual task.
                // Rebuild from the same persisted ranks, not the old array.
                if (_backgroundOrderChanged)
                    throw new OperationCanceledException(
                        "Taskmanager changed the pending root-review order.");
                var request = requests[nextRequestIndex];
                var taskKey = AutomaticTaskKey(request);
                // A newly accepted/promoted watcher job must not wait
                // behind the remainder of an older in-flight array.
                var placement = _scheduler.EffectiveTaskPlacement(BackgroundSchedulerKey(request),
                    (SchedulerPriority)AutomaticTaskPriority(request.Kind,request.Origins), request.QueueOrder);
                if (_backgroundPending.Values.Where(IsRunnableBackgroundRequest)
                    .Select(pending => _scheduler.EffectiveTaskPlacement(
                        BackgroundSchedulerKey(pending),
                        (SchedulerPriority)AutomaticTaskPriority(pending.Kind,pending.Origins), pending.QueueOrder))
                    .Any(other => other.Priority < placement.Priority ||
                        (other.Priority == placement.Priority &&
                         other.QueueOrder < placement.QueueOrder)))
                {
                    _backgroundOrderChanged = true;
                    throw new OperationCanceledException();
                }
                // A newer revision may have arrived while this request was
                // waiting in the array. Do not execute an obsolete receipt.
                if (request.Revision is not null)
                {
                    var latestReceipt = await ReadOrAcceptAutomaticAsync(()=>_folderRepository.GetPendingAutomaticChange(taskKey));
                    if (latestReceipt?.Revision != request.Revision)
                    {
                        await RequeueBackgroundRequestAsync(request, request.Resume, request.ResumeGeneration);
                        requests[nextRequestIndex] = request with
                        {
                            Resume = null, ResumeGeneration = null
                        };
                        continue;
                    }
                }
                if (request.Kind == BackgroundFolderChangeKind.RescanRoot &&
                    _scheduler.IsExternalTaskPaused(PCasaScheduler.ContinuousReviewKey))
                {
                    request.Resume?.Dispose();
                    continue;
                }
                if (_scheduler.IsExternalTaskPaused(taskKey))
                {
                    _backgroundOrderChanged = true;
                    throw new OperationCanceledException(
                        "Automatic scan paused by the scheduler controller.");
                }
                if (_backgroundSuppressed.Contains(taskKey)||_filePackagesBeingDiscarded.Contains(taskKey))
                {
                    request.Resume?.Dispose();
                    await DeleteAutomaticInventoryReceiptAsync(request);
                    continue; // stopped before the operation began
                }
                // The resume state belongs to this queued scan request, not
                // to an individual worker attempt. Manual preemption may
                // requeue this SAME request without revisiting old files.
                FolderScanner.ScanResumeState? scanResume = request.Resume;
                var resumeGeneration = request.ResumeGeneration;
                _backgroundLifetime.Token.ThrowIfCancellationRequested();
                if (_manualFileTransferActive || _folderRemovalPending)
                    throw new OperationCanceledException("Exclusive folder operation has priority.");

                var (folder,currentExclusions,currentInclusions)=await ReadOrAcceptAutomaticAsync(()=>
                {
                    var candidate=_folderRepository.GetAll().FirstOrDefault(row=>row.Id==request.MonitoredFolderId);
                    IReadOnlyList<string> excluded=candidate is null?Array.Empty<string>():_folderRepository.GetExcludedPaths(candidate.Id);
                    IReadOnlyList<string> included=candidate is null?Array.Empty<string>():_folderRepository.GetIncludedPaths(candidate.Id);
                    return (candidate,excluded,included);
                });
                if(_shutdownStarted||_backgroundMonitorClosing)throw new OperationCanceledException();
                if(_filePackagesBeingDiscarded.Contains(taskKey)||_backgroundSuppressed.Contains(taskKey))
                {
                    scanResume?.Dispose();
                    continue;
                }
                if (folder is null)
                {
                    await CompleteAutomaticChangeAsync(request);
                    scanResume?.Dispose();
                    continue;
                }

                // Watcher queue admission uses a cached rule snapshot; execution
                // must use the current committed rules after a folder edit.
                if (FolderExclusionRules.IsExcluded(request.Path, currentExclusions,
                        currentInclusions) &&
                    !FolderExclusionRules.MayContainIncludedDescendant(request.Path,
                        currentInclusions))
                {
                    await CompleteAutomaticChangeAsync(request);
                    scanResume?.Dispose();
                    continue;
                }

                if(request.Kind==BackgroundFolderChangeKind.ScanFilePackage)
                {
                    catalogChanged|=await ExecuteFilePackageAsync(request,folder,currentExclusions,currentInclusions);
                    continue;
                }

                if (request.Kind == BackgroundFolderChangeKind.RecoverCache)
                {
                    using var recovery = CancellationTokenSource.CreateLinkedTokenSource(
                        _backgroundLifetime.Token);
                    _backgroundCurrentScanCancellation = recovery;
                    try
                    {
                        if (_browseCacheRepository is not null &&
                            _browseProfileRepository is not null &&
                            await ReadOrAcceptAutomaticAsync(()=>_browseCacheRepository.CountMissing(_browseProfileRepository.Get())) > 0)
                            await RefreshBrowseAfterBackgroundScanAsync(recovery.Token, null);
                    }
                    finally
                    {
                        if (ReferenceEquals(_backgroundCurrentScanCancellation, recovery))
                            _backgroundCurrentScanCancellation = null;
                    }
                    continue;
                }

                var scanPath = request.Kind == BackgroundFolderChangeKind.RescanRoot
                    ? folder.LocalPath
                    : request.Path;
                if (IsPathKnownOffline(scanPath))
                {
                    scanResume?.Dispose();
                    if(request.Kind!=BackgroundFolderChangeKind.RescanRoot)
                        DeferAutomaticRequest(request);
                    continue;
                }
                // Reachability and existence checks are part of the
                // accepted scan's own execution, not separate P1 probes.
                if (request.Kind == BackgroundFolderChangeKind.RescanRoot &&
                    _scheduler.IsExternalTaskPaused(PCasaScheduler.ContinuousReviewKey))
                {
                    scanResume?.Dispose();
                    continue;
                }
                if (_backgroundOrderChanged)
                    throw new OperationCanceledException(
                        "Taskmanager changed the pending root-review order.");
                if (_manualFileTransferActive || _folderRemovalPending)
                    throw new OperationCanceledException("Exclusive folder operation has priority.");

                TrackFolderActivity(
                    request.Kind == BackgroundFolderChangeKind.ScanFile
                        ? Path.GetDirectoryName(scanPath) ?? scanPath
                        : scanPath, "Working", request.Recursive);
                RefreshFolderStatusVisuals();

                using var scanCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                    _backgroundLifetime.Token);
                _backgroundCurrentScanCancellation = scanCancellation;
                _activeScanCancellation = scanCancellation;
                _backgroundLiveTaskKey = taskKey;
                _backgroundLiveChecked = scanResume?.CommittedFiles ?? 0;
                _activeScanFolderId = folder.Id;

                var acceptsScanProgress = true;
                _backgroundActiveScanKind = request.Kind;
                _backgroundActiveRootReviewPath =
                    request.Kind == BackgroundFolderChangeKind.RescanRoot
                        ? scanPath : null;
                try
                {
                    // A Stop request may arrive during the preceding SMB
                    // source probe. Honor it here before touching an image;
                    // the scanner's committed SQLite cursor remains intact.
                    if (_backgroundSuppressed.Contains(taskKey))
                    {
                        scanResume?.Dispose();
                        scanResume = null;
                        requests[nextRequestIndex] = request with
                        {
                            Resume = null, ResumeGeneration = null
                        };
                        await DeleteAutomaticInventoryReceiptAsync(request);
                        continue;
                    }
                    // Every active NAS scan is visible, even if it only
                    // checks existing photos or finds zero new files.
                    // The scanner is already executing when this callback
                    // arrives, so it is not a speculative queued indicator.
                    string? schedulerScanKey = null;
                    IProgress<ScanProgress> scanProgress = new Progress<ScanProgress>(value =>
                    {
                        // Progress<T> posts to the Dispatcher. A callback
                        // queued before Close can execute after the WPF owner
                        // is already closed (including during a new session).
                        if (!acceptsScanProgress || _manualFileTransferActive ||
                            _shutdownStarted || _backgroundMonitorClosing ||
                            Dispatcher.HasShutdownStarted || !IsLoaded) return;
                        _backgroundLiveChecked = value.CatalogIndexed ?? value.ImageFilesSeen;
                        if (schedulerScanKey is not null)
                            _scheduler.ReportProgress(schedulerScanKey,
                                AutomaticTaskTitle(request.Kind), value.CatalogIndexed ?? value.ImageFilesSeen,
                                0, value.CurrentFile);
                        // Continuous checks are passive, never foreground
                        // import presentations. In particular, do not steal
                        // search status or gallery focus every idle pass.
                        if (request.Kind == BackgroundFolderChangeKind.RescanRoot)
                            return;
                        // The same scheduler snapshot drives both the small
                        // progress window and the taskmanager live row.
                        activityWindow ??= AcquireProgressPresenter(backgroundPresenterOwner);
                        activityWindow.UpdateScan(value,
                            showWhileManualWaiting: ScanMayReplaceWaitingManualPresentation(),
                            scanOwner: scanOwner);
                        // Do not overwrite the shared Tag/scan presenter's
                        // authoritative status-bar projection.
                        if (_visibleManualOperations.Count == 0 &&
                            string.IsNullOrWhiteSpace(TagSearchBox?.Text))
                            PublishPassiveStatus(
                                $"Hintergrund: {value.Added:N0} neu · {value.Changed:N0} geändert · " +
                                $"{value.CacheRepaired:N0} Cache-Reparaturen · {value.Unchanged:N0} unverändert" +
                                (value.Failed > 0 ? $" · {value.Failed:N0} Fehler" : string.Empty));
                    });
                    var sourceState = await ReadOrAcceptAutomaticAsync(()=>_folderRepository.GetSourceState(folder.CanonicalPath));
                    if (sourceState is not { DesiredPresent: true })
                    {
                        scanResume?.Dispose();
                        continue;
                    }
                    ScanResult? scanResult = null;
                    CatalogInventoryCheckResult? inventoryResult = null;
                    IReadOnlyList<FolderRepository.AutomaticChangeJob>? acceptedReviewChanges = null;
                    bool unavailablePath = false,absentDirectory=false;
                    var reviewEpoch = await ReadOrAcceptAutomaticAsync(()=>_folderRepository.GetScanEpoch(folder.CanonicalPath));
                    // One confirmed count belongs to the original
                    // directory-inventory receipt, not to a newly allocated
                    // WPF progress object or a new scheduler attempt.
                    var inventoryKey =
                        $"background:inventory:{folder.Id}:{sourceState.Value.Generation}:{request.Kind}:{request.Recursive}:{scanPath}";
                    // Discard only a genuinely obsolete cursor (removed
                    // source or changed inclusion/exclusion generation).
                    // Preemption itself never invalidates the iterator.
                    if (scanResume is not null &&
                        resumeGeneration != sourceState.Value.Generation)
                    {
                        scanResume.Dispose();
                        scanResume = null;
                    }
                    scanResume ??= new FolderScanner.ScanResumeState();
                    _backgroundLiveChecked = scanResume.ImageFilesSeen;
                    resumeGeneration = sourceState.Value.Generation;
                    request = request with
                    {
                        Resume = scanResume,
                        ResumeGeneration = resumeGeneration
                    };
                    // The outer finally requeues the original array on a
                    // manual interruption: keep its receipt up to date.
                    requests[nextRequestIndex] = request;
                    if (request.Kind == BackgroundFolderChangeKind.RescanRoot)
                        PCasaDiagnostics.WriteMessage("Scan.RootStart",
                            $"Folder={folder.LocalPath}; Generation={sourceState.Value.Generation}; " +
                            $"ResumeInMemory={scanResume.ImageFilesSeen}; Kind={request.Kind}");
                    schedulerScanKey = BackgroundSchedulerKey(request);
                    // Use the accepted task identity directly. Generation and
                    // scan receipts belong to the source, not the scheduler key.
                    var execution = _scheduler.EnqueueAsync(
                        schedulerScanKey,
                        // A startup root verification is idle work (P4),
                        // never a P2 user action. Concrete watcher changes
                        // outrank it at P3; dedicated initial imports and
                        // all manual P0/P1 packages keep their existing lanes.
                        (SchedulerPriority)AutomaticTaskPriority(request.Kind,request.Origins),
                        token =>
                        {
                            token.ThrowIfCancellationRequested();
                            unavailablePath = false;
                            if (!_scheduler.SourceAvailability.CanAccess(scanPath, token))
                            {
                                unavailablePath = true;
                                return Task.CompletedTask;
                            }
                            var presence=SourceFilePresence.ProbeWithinRoot(scanPath,folder.LocalPath);
                            token.ThrowIfCancellationRequested();
                            if(presence==FilePresence.ConfirmedMissing&&
                                (request.Kind is BackgroundFolderChangeKind.ScanFile or BackgroundFolderChangeKind.ScanDirectory))
                            {
                                // Only an absent child of a reachable monitored root.
                                // Do not turn a missing root/share into catalog deletion.
                                var relevant=AutomaticChangeAdmission.IsRelevantRemoval(_database,folder.Id,scanPath);
                                if(relevant&&SourceFilePresence.ProbeWithinRoot(scanPath,folder.LocalPath)!=FilePresence.ConfirmedMissing)
                                {
                                    unavailablePath=true;
                                    return Task.CompletedTask;
                                }
                                var removed=relevant?_catalogRemovalService!.RemovePath(
                                    folder.Id,scanPath,cancellationToken:token,
                                    sourceCanonicalPath:folder.CanonicalPath,
                                    expectedGeneration:sourceState.Value.Generation,deferCleanup:true):0;
                                absentDirectory=request.Kind==BackgroundFolderChangeKind.ScanDirectory;
                                scanResult=new ScanResult(0,0,0,0,removed);
                                PCasaDiagnostics.WriteMessage("Automatic.AbsentPath",
                                    $"Path={scanPath}; Kind={request.Kind}; CatalogRemovalNeeded={relevant}; Removed={removed}");
                                return Task.CompletedTask;
                            }
                            if(presence!=FilePresence.Present||
                                (request.Kind!=BackgroundFolderChangeKind.ScanFile&&!Directory.Exists(scanPath)))
                            {
                                _scheduler.SourceAvailability.CheckAfterSourceError(scanPath,token);
                                unavailablePath=true;
                                return Task.CompletedTask;
                            }
                            // A watcher request may have been admitted BEFORE
                            // the parent metadata job committed. Revalidate its
                            // acknowledged fingerprint now, under scheduler order.
                            // This is completion of the old observation, not a
                            // second decoder/EXIF operation.
                            if (request.Kind == BackgroundFolderChangeKind.ScanFile &&
                                OriginalFileMutationReceipts.IsConfirmedNotification(_database, scanPath))
                            {
                                scanResult = new ScanResult(0, 0, 0, 0);
                                return Task.CompletedTask;
                            }
                            // Running (not queued) scan: make progress visible
                            // even before a NAS directory yields its first file.
                            scanProgress.Report(new ScanProgress(
                                scanResume.ImageFilesSeen, scanResume.Updated,
                                scanResume.Unchanged, scanResume.Failed, scanPath,
                                scanResume.Added, scanResume.Changed,
                                scanResume.CacheRepaired,
                                CatalogIndexed: request.Kind == BackgroundFolderChangeKind.RescanRoot
                                    ? null : new ImageCatalogRepository(_database).CountIndexedImages(
                                        folder.Id, request.Kind == BackgroundFolderChangeKind.ScanFile
                                            ? Path.GetDirectoryName(scanPath)! : scanPath, request.Recursive)));
                            // P4 detects only; accepted changes enter the existing
                            // automatic queue. The detector shares the scanner's walker.
                            if (request.Kind == BackgroundFolderChangeKind.RescanRoot)
                            {
                                long reviewSlice=Environment.TickCount64;
                                inventoryResult = new CatalogInventoryCheck(_database).CheckRoot(
                                    folder,sourceState.Value.Generation,reviewEpoch,
                                    _folderRepository.GetExcludedPaths(folder.Id),
                                    _folderRepository.GetIncludedPaths(folder.Id), token,scanResume,
                                    (count, path) => scanProgress.Report(new ScanProgress(count, 0, count, 0, path)),
                                    checkpoint:()=>
                                    {
                                        // CheckRoot owns the resumable directory frontier.
                                        // Only entry/directory boundaries may rotate; the final
                                        // reconciliation must finish instead of restarting.
                                        if(Environment.TickCount64-reviewSlice<2000)return;
                                        _scheduler.YieldToIdlePeer(token);
                                        reviewSlice=Environment.TickCount64;
                                    });
                                token.ThrowIfCancellationRequested();
                                var legacyAudit=_folderRepository.LegacyExifAuditPending(folder.Id);
                                var detected=legacyAudit?CollectLegacyExifRepairs(folder,inventoryResult.Changes,
                                    _folderRepository.GetExcludedPaths(folder.Id),_folderRepository.GetIncludedPaths(folder.Id),token)
                                    :inventoryResult.Changes;
                                token.ThrowIfCancellationRequested();
                                acceptedReviewChanges = _folderRepository.CompleteRootCheck(
                                    folder.Id, sourceState.Value.Generation, reviewEpoch,
                                    detected,finishLegacyExifAudit:legacyAudit);
                                if (acceptedReviewChanges is null)
                                    throw new OperationCanceledException("Review source changed.");
                                scanResult = new ScanResult(inventoryResult.CheckedFiles, 0,
                                    inventoryResult.CheckedFiles, 0);
                            }
                            else
                                scanResult = request.Kind == BackgroundFolderChangeKind.ScanFile
                                    ? _folderScanner.ScanFile(folder, scanPath, scanProgress, token,
                                        forceExifRefresh: request.ForceExifRefresh)
                                    : _folderScanner.ScanDirectory(
                                        folder, scanPath, request.Recursive,
                                        progress: scanProgress, token, scanResume,
                                        durableScanKey: inventoryKey,
                                        catalogOwnedProgress: true);
                            return Task.CompletedTask;
                        },
                        () => _folderRepository.IsCurrentSourceGeneration(
                            folder.CanonicalPath, sourceState.Value.Generation, true),
                        scanCancellation.Token,
                        workKind: SchedulerWorkKind.CatalogScan,
                        queueOrder: request.QueueOrder == long.MaxValue
                            ? null : request.QueueOrder,
                        fixedLocalScope: folder.IsNetwork || request.Kind == BackgroundFolderChangeKind.RescanRoot
                            ? null : scanPath);
                    ReconsiderBackgroundAdmissionOrder();
                    await execution;
                    if (unavailablePath)
                    {
                        // Keep accepted watcher receipts for the normal
                        // monitor retry. A failed check cannot advance order.
                        if (request.Kind == BackgroundFolderChangeKind.RescanRoot)
                            await ReadOrAcceptAutomaticAsync(()=>
                            {
                                _folderRepository.DeferRootReview(folder.Id,
                                    sourceState.Value.Generation,DateTime.UtcNow+SourceRetryInterval);
                                return true;
                            });
                        scanResume.Dispose();
                        scanResume = null;
                        requests[nextRequestIndex] = request with
                        {
                            Resume = null, ResumeGeneration = null
                        };
                        if(request.Kind!=BackgroundFolderChangeKind.RescanRoot)
                            DeferAutomaticRequest(request);
                        TrackFolderActivity(scanPath, "Pending", request.Recursive);
                        RefreshFolderStatusVisuals();
                        continue;
                    }
                    var result = scanResult ?? throw new OperationCanceledException();
                    if (inventoryResult is not null)
                    {
                        _backgroundActiveScanKind = null;
                        reviewCompleted = true;
                        foreach(var group in acceptedReviewChanges!.Where(j=>FolderRepository.IsFilePackageMember(j.Change.Kind))
                            .GroupBy(j=>FolderRepository.FilePackageKey(j.Change.MonitoredFolderId,FolderRepository.FilePackageDirectory(j.Change)),StringComparer.OrdinalIgnoreCase))
                        {
                            var first=group.First().Change;
                            await PublishFilePackageAsync(first.MonitoredFolderId,FolderRepository.FilePackageDirectory(first));
                            TrackFolderActivity(FolderRepository.FilePackageDirectory(first),"Pending",false);
                        }
                        foreach (var accepted in acceptedReviewChanges!.Where(j=>!FolderRepository.IsFilePackageMember(j.Change.Kind)))
                            await QueueBackgroundChangeAsync(accepted.Change, persisted: accepted);
                    }
                    await CompleteAutomaticChangeAsync(request,absentDirectory);
                    _automaticRetry.Clear(taskKey);

                    scanResume.Dispose();
                    scanResume = null;
                    request = request with
                    {
                        Resume = null,
                        ResumeGeneration = null
                    };
                    requests[nextRequestIndex] = request;
                    catalogChanged |= result.CatalogChanged;
                    TrackFolderActivity(
                        request.Kind == BackgroundFolderChangeKind.ScanFile
                            ? Path.GetDirectoryName(scanPath) ?? scanPath
                            : scanPath, result.Failed > 0 ? "Failed" : "Ready",
                        request.Recursive);
                    RefreshFolderStatusVisuals();
                }
                catch (OperationCanceledException)
                {
                    if (_backgroundOrderChanged)
                    {
                        // Requeue the SAME unfinished scanner + receipts
                        // in the outer finally, then sort by durable P4 rank.
                        requests[nextRequestIndex] = request with
                        {
                            Resume = scanResume,
                            ResumeGeneration = resumeGeneration
                        };
                        scanResume = null;
                        throw;
                    }
                    // An explicit deletion retires the durable request,
                    // but leaves the committed catalog untouched.
                    if (_backgroundSuppressed.Contains(taskKey))
                    {
                        scanResume?.Dispose();
                        scanResume = null;
                        requests[nextRequestIndex] = request with
                        {
                            Resume = null, ResumeGeneration = null
                        };
                        await DeleteAutomaticInventoryReceiptAsync(request);
                        TrackFolderActivity(scanPath, "Ready");
                        RefreshFolderStatusVisuals();
                        continue;
                    }
                    // Preserve a scanner's live iterator on scheduler/manual
                    // preemption. Shutdown and disabled monitoring release it.
                    if (_backgroundLifetime.IsCancellationRequested ||
                        _backgroundMonitorClosing ||
                        _backgroundScanSettings?.Enabled != true)
                    {
                        scanResume?.Dispose();
                        scanResume = null;
                        request = request with { Resume = null, ResumeGeneration = null };
                        requests[nextRequestIndex] = request;
                    }
                    // A preempted scan is NOT running. The old code left
                    // "Working" in the tree indefinitely and recursively
                    // painted unrelated descendants with spinning arrows.
                    // Preserve pending work; only the scheduler may run it.
                    TrackFolderActivity(
                        request.Kind == BackgroundFolderChangeKind.ScanFile
                            ? Path.GetDirectoryName(scanPath) ?? scanPath
                            : scanPath, "Pending", request.Recursive);
                    RefreshFolderStatusVisuals();
                    if (_backgroundLifetime.IsCancellationRequested ||
                        _manualFileTransferActive || _folderRemovalPending ||
                        _externalEditPauseActive)
                    {
                        throw;
                    }
                    if (!scanCancellation.IsCancellationRequested)
                    {
                        // Source/revision invalidation is not a rank change.
                        // Release the obsolete in-memory iterator and use
                        // the existing retry cadence rather than a tight loop.
                        scanResume?.Dispose();
                        scanResume = null;
                        requests[nextRequestIndex] = request with { Resume=null, ResumeGeneration=null };
                        if (request.Kind == BackgroundFolderChangeKind.RescanRoot &&
                            resumeGeneration is long invalidatedGeneration)
                            await ReadOrAcceptAutomaticAsync(() =>
                            {
                                _folderRepository.DeferRootReview(folder.Id, invalidatedGeneration,
                                    DateTime.UtcNow + SourceRetryInterval);
                                return true;
                            });
                        else
                            DeferAutomaticRequest(request);
                        continue;
                    }
                    await RequeueBackgroundRequestAsync(request, scanResume, resumeGeneration);
                    scanResume = null;
                }
                catch (Exception scanError)
                {
                    // A failed check never advances catalog order. Retry
                    // on the existing source-availability cadence, not a
                    // separate multi-hour background-review cooldown.
                    if (request.Kind == BackgroundFolderChangeKind.RescanRoot &&
                        resumeGeneration is long failedGeneration)
                    {
                        await ReadOrAcceptAutomaticAsync(()=>
                        {
                            _folderRepository.DeferRootReview(folder.Id,
                                failedGeneration,DateTime.UtcNow+SourceRetryInterval);
                            return true;
                        });
                        PCasaDiagnostics.Write("Background.RootCheck", scanError);
                    }
                    if (scanError is IOException && (SourceAvailabilityGate.IsTransientNetworkError(scanError) ||
                        !await Task.Run(()=>_scheduler.SourceAvailability.CheckAfterSourceError(scanPath, _backgroundLifetime?.Token??default))))
                    {
                        scanResume?.Dispose();
                        scanResume = null;
                        if(request.Kind!=BackgroundFolderChangeKind.RescanRoot)
                            DeferAutomaticRequest(request);
                        TrackFolderActivity(request.Path, "Pending", request.Recursive);
                        RefreshFolderStatusVisuals();
                        continue;
                    }
                    scanResume?.Dispose();
                    scanResume = null;
                    request = request with { Resume = null, ResumeGeneration = null };
                    requests[nextRequestIndex] = request;
                    TrackFolderActivity(
                        request.Kind == BackgroundFolderChangeKind.ScanFile
                            ? Path.GetDirectoryName(scanPath) ?? scanPath
                            : scanPath,
                        "Failed", request.Recursive);
                    RefreshFolderStatusVisuals();
                    // Unknown failures must not immediately re-enter the
                    // same durable queue and starve unrelated automatic work.
                    if(request.Kind!=BackgroundFolderChangeKind.RescanRoot)
                        DeferAutomaticRequest(request);
                    PCasaDiagnostics.Write("Background.ScanAttempt",scanError);
                }
                finally
                {
                    _backgroundActiveScanKind = null;
                    _backgroundActiveRootReviewPath = null;
                    _backgroundLiveTaskKey = null;
                    _backgroundLiveChecked = 0;
                    acceptsScanProgress = false;
                    // A passive check has no presenter ownership. Likewise
                    // a scan that never published cannot clear someone else's
                    // preview or restore their waiting tag caption.
                    if (activityWindow?.EndScanPhase(scanOwner) == true)
                        RestoreWaitingManualPresentationAfterScan();
                    if (ReferenceEquals(_activeScanCancellation, scanCancellation))
                    {
                        _activeScanCancellation = null;
                        _activeScanFolderId = null;
                    }

                    if (ReferenceEquals(_backgroundCurrentScanCancellation, scanCancellation))
                    {
                        _backgroundCurrentScanCancellation = null;
                    }
                    if(request.Kind==BackgroundFolderChangeKind.RescanRoot&&(!_backgroundOrderChanged||reviewCompleted))
                    {
                        try{await _scheduler.CompleteTaskPromotionAsync(PCasaScheduler.ContinuousReviewKey);}
                        catch(Exception ex){PCasaDiagnostics.Write("Scan.ReviewPromotion",ex);}
                    }
                }
            }

            if (catalogChanged && !_manualContextScanActive &&
                !_manualScanAllActive && !_manualFileTransferActive)
            {
                using var recovery = CancellationTokenSource.CreateLinkedTokenSource(
                    _backgroundLifetime.Token);
                _backgroundCurrentScanCancellation = recovery;
                try
                {
                    await RefreshBrowseAfterBackgroundScanAsync(recovery.Token, activityWindow);
                }
                finally
                {
                    if (ReferenceEquals(_backgroundCurrentScanCancellation, recovery))
                        _backgroundCurrentScanCancellation = null;
                }
            }
            else
            {
                // The catalog summary already owns this count. Never open a new
                // SQLite connection to update a cosmetic WPF status label.
                if (!reviewCompleted && _visibleManualOperations.Count == 0 &&
                    string.IsNullOrWhiteSpace(TagSearchBox?.Text))
                    PublishPassiveStatus($"{_lastCatalogImageCount:N0} Bilder");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            // Network loss during a scan/cache rebuild must never escape
            // this async void Dispatcher event handler and terminate PCasa.
            PCasaDiagnostics.Write("BackgroundDebounceTimer_Tick", ex);
            if (string.IsNullOrWhiteSpace(TagSearchBox?.Text) &&
                _visibleManualOperations.Count == 0)
                StatusText.Text = "Hintergrundprüfung unterbrochen – erneuter Versuch später";
        }
        finally
        {
            if (activityWindow is not null)
            {
                activityWindow.EndScanPhase(scanOwner);
                activityWindow.EndCachePhase();
                ReleaseProgressPresenter(backgroundPresenterOwner);
            }
            // Do not clear a manual scan's token or progress state if the
            // background worker finishes after manual work has already started.
            if (!_manualScanRunning)
            {
                _activeScanCancellation = null;
                _activeScanFolderId = null;
            }
            _backgroundCurrentScanCancellation = null;
            var reordered = _backgroundOrderChanged;
            _backgroundOrderChanged = false;
            _backgroundInFlight = null;
            _backgroundInFlightIndex = 0;
            // A cancellation can arrive before scanner receipt creation.
            // Retire any late receipt only after the worker has unwound.
            var deleted = requests.Where(item =>
                _backgroundSuppressed.Contains(AutomaticTaskKey(item))).ToArray();
            foreach (var item in deleted)
                await DeleteAutomaticInventoryReceiptAsync(item);
            var deletedKeys = _backgroundSuppressed.ToHashSet(StringComparer.OrdinalIgnoreCase);
            _backgroundSuppressed.Clear();
            _backgroundWorkerRunning = false;
            _isScanning = _manualScanRunning;
            UpdateManualScanControls();
            _scheduler.NotifyTaskViewChanged();

            // A manual scan preempts background work at a cancellation boundary.
            // Never lose deferred SMB notifications when yielding priority.
            if (reordered || _manualFileTransferActive ||
                _folderRemovalPending || _externalEditPauseActive)
            {
                foreach (var remaining in requests.Skip(nextRequestIndex))
                {
                    if (deletedKeys.Contains(AutomaticTaskKey(remaining)))
                    {
                        remaining.Resume?.Dispose();
                        continue;
                    }
                    await RequeueBackgroundRequestAsync(remaining,
                        remaining.Resume, remaining.ResumeGeneration);
                }

                // Scans already completed before preemption can leave durable
                // cache jobs. Resume that work later without rescanning images.
                if (catalogChanged)
                {
                    var firstRoot = _dropTargetProjection
                        .Select(root => root.Folder).FirstOrDefault();
                    if (firstRoot is not null)
                        await QueueBackgroundChangeAsync(new BackgroundFolderChange(
                            firstRoot.Id, firstRoot.LocalPath,
                            BackgroundFolderChangeKind.RecoverCache, false));
                }
            }

            if (!_updateDownloadActive && !_folderRemovalPending &&
                !_externalEditPauseActive && _backgroundScanSettings?.Enabled == true)
            {
                if (HasRunnableBackgroundRequests())
                    _backgroundDebounceTimer?.Start();
                else if (!_backgroundMonitorClosing)
                    // Immediately re-evaluate the next eligible root after
                    // any batch, even if offline/paused requests remain.
                    RefreshBackgroundMonitor();
            }
        }
    }

    private async Task RefreshBrowseAfterBackgroundScanAsync(
        CancellationToken cancellationToken, BrowseCacheProgressWindow? activityWindow)
    {
        if (!_browseInitialized ||
            _browseProfileRepository is null ||
            _browseCacheRepository is null ||
            _browseCacheBuilder is null)
        {
            return;
        }

        var profile = _browseProfileRepository.Get();
        var missing = _browseCacheRepository.CountMissing(profile);

        if (missing > 0)
        {
            _browseCacheBuilding = true;
            var cacheOwner = new object();
            try
            {
                if (string.IsNullOrWhiteSpace(TagSearchBox?.Text) &&
                    _visibleManualOperations.Count == 0)
                    PublishPassiveStatus($"Hintergrund: {missing:N0} Vorschaudaten vorbereiten");
                activityWindow?.BeginCachePhase(cacheOwner);
                var currentWindow = activityWindow;
                var cacheProgress = currentWindow is null ? null
                    : new Progress<BrowseCacheBuildProgress>(value =>
                        currentWindow.Update(value, cacheOwner));
                await _scheduler.EnqueueAsync(
                    "browse-cache:background",
                    SchedulerPriority.Background,
                    token =>
                    {
                        _browseCacheBuilder.BuildMissing(
                            progress: cacheProgress, token);
                        return Task.CompletedTask;
                    },
                    cancellationToken: cancellationToken);
            }
            finally
            {
                _browseCacheBuilding = false;
                activityWindow?.EndCachePhase(cacheOwner);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        await RefreshBrowseGalleryAsync(forceIndexReload: true, warmViewport: false,
            fromScanner: true);
    }

    private void BackgroundScan_WindowClosed(object? sender, EventArgs e)
    {
        if (!_backgroundScanInitialized)
        {
            return;
        }

        _backgroundMonitorClosing = true;
        BackgroundScanSettings.Changed -= BackgroundScanSettings_Changed;

        if (_backgroundFolderMonitor is not null)
        {
            _backgroundFolderMonitor.Changed -= BackgroundFolderMonitor_Changed;
            // The worker owns the monitor until its in-flight SMB check ends.
            if (!_backgroundMonitorRefreshRunning)
            {
                _backgroundFolderMonitor.Dispose();
            }

            _backgroundFolderMonitor = null;
        }

        _backgroundDebounceTimer?.Stop();
        _backgroundMonitorRefreshTimer?.Stop();
        _cacheMaintenanceTimer?.Stop();
        _cacheMaintenanceCancellation?.Cancel();
        _backgroundCurrentScanCancellation?.Cancel();
        _backgroundLifetime?.Cancel();
        _backgroundCurrentScanCancellation?.Dispose();
        _backgroundLifetime?.Dispose();
        _backgroundCurrentScanCancellation = null;
        _backgroundLifetime = null;
        DisposeQueuedScanCursors();
        _backgroundPending.Clear();
    }

    private void DisposeQueuedScanCursors()
    {
        foreach (var request in _backgroundPending.Values)
            request.Resume?.Dispose();
    }

    private sealed record PendingBackgroundScan(
        long MonitoredFolderId,
        string Path,
        BackgroundFolderChangeKind Kind,
        bool Recursive,
        FolderScanner.ScanResumeState? Resume = null,
        long? ResumeGeneration = null,
        bool ForceExifRefresh = false,
        long QueueOrder = long.MaxValue,
        string? Revision = null,
        int FileCompleted=0,
        HashSet<string>? FileKeys=null,
        AutomaticChangeOrigin Origins=AutomaticChangeOrigin.None);
}

