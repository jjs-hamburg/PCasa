using PCasa.App.Data;
using System.Text.Json;
using System.IO;

namespace PCasa.App.Services;

// P0 direct actions/local intent, P1 interactive, P2 new images,
// P3 background propagation/reconciliation, P4 idle maintenance.
// Persisted acceptance rank and execution phase are distinct.
public enum SchedulerPriority { ManualAction = 0, Interactive = 1, UserAction = 2, Background = 3, Idle = 4 }
public enum SchedulerJobState { Queued, Running, YieldRequested, Completed, Canceled, Failed }
public enum SchedulerWorkKind { Catalog, CatalogScan, CatalogRead, ViewerRead, ThumbnailRead, SourceProbe, InitialImport, DatabaseBackup, BrowseRead, FacePreviewRead, MonitorProbe, LocalFaceDecision, ExternalStaging }

public sealed record SchedulerJobSnapshot(
    long Id, string Key, SchedulerPriority Priority, SchedulerJobState State,
    DateTimeOffset SubmittedAt, string? Error,
    DateTimeOffset? StartedAt = null, DateTimeOffset? FinishedAt = null)
{
    public TimeSpan? Duration =>
        StartedAt is null ? null : (FinishedAt ?? DateTimeOffset.UtcNow) - StartedAt;
    public string? Phase { get; init; }
    public int Processed { get; init; }
    public int Total { get; init; }
    public string? CurrentPath { get; init; }
    public GalleryTransferOutcome? TransferOutcome { get; init; }
    public bool SessionWrite { get; init; }
    public bool Paused { get; init; }
    public string? WaitReason { get; init; }
    public long QueueOrder { get; init; }
    // A priority alone is not proof of a write: interactive catalog reads
    // must never force shutdown to wait for a blocked network source.
    public SchedulerWorkKind WorkKind { get; init; } = SchedulerWorkKind.Catalog;
}

/// <summary>
/// The one operation coordinator. The running work set is authoritative;
/// bounded executors provide technical capacity, not independent job order.
/// Only one logical catalog owner may mutate at a time. Gallery reads keep
/// their independent capacity.
/// </summary>
public sealed class PCasaScheduler : IAsyncDisposable
{
    public const string ContinuousReviewKey = "automatic:continuous-review";
    private const int MaximumHistory = 512;
    // Catalog admission is by logical owner, never by priority or work type.
    // Technical reads/probes retain bounded, independent capacity.
    private const int ExecutorCatalog = 0;
    private const int ExecutorViewer = 1;
    private const int ExecutorThumbnail = 2;
    private const int ExecutorCatalogRead = 3;
    private const int ExecutorSourceProbe = 4;
    private const int ExecutorManualSourceProbe = 5;
    private const int ExecutorInteractiveSourceProbe = 6;
    private const int ExecutorGalleryRead = 7;
    // Only private external workspaces are written here; the catalog and
    // original-file publication continue to use their existing owner.
    private const int ExecutorExternalStaging = 8;
    private readonly object _gate = new();
    private DurablePackageJournal? _durableJournal;
    public Action<DurablePackageRecord>? ReconcileCanceledFolderMove { private get; set; }
    private LocalDatabase? _sessionAcceptanceDatabase;
    private SchedulerTaskOrderStore? _taskOrderStore;
    private readonly Dictionary<string,long> _userDispatchOrder =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string,SchedulerPriority> _userPriorityOverrides =
        new(StringComparer.Ordinal);
    // Exact one-shot promotions, not arbitrary saved user ranks. Loaded
    // from the existing durable ledger; ordinary completion is a pure
    // in-memory no-op and must never acquire a SQLite writer.
    private readonly HashSet<string> _promotedTasks = new(StringComparer.Ordinal);
    // Short control-plane reservation, not a second work queue. A waiting
    // recipe cannot start while its durable cancellation is being committed
    // outside the scheduler state lock.
    private readonly HashSet<string> _cancelingDurableKeys = new(StringComparer.Ordinal);
    // The owner of external source intents listens and reorders its
    // EXISTING scan cursor. No parallel queue or cloned scan work.
    public event Action? TaskOrderChanged;
    // A committed durable intent must be visible before factory creation,
    // P0 eligibility checks, or the first filesystem operation.
    public event Action? TaskAccepted;

    // One notification channel for the read-only task projection. Owners of
    // queued automatic scan intents also notify this scheduler; only the
    // scheduler publishes the change to task manager consumers.
    public event Action? TaskViewChanged;

    public void NotifyTaskViewChanged()
    {
        try { TaskViewChanged?.Invoke(); }
        catch (Exception ex) { PCasaDiagnostics.Write("Scheduler.TaskViewChanged", ex); }
    }

    private void NotifyTaskAccepted()
    {
        try { TaskAccepted?.Invoke(); }
        catch (Exception ex) { PCasaDiagnostics.Write("Scheduler.TaskAccepted", ex); }
        NotifyTaskViewChanged();
    }
    private readonly HashSet<Task> _durableCompletions = new();
    // In-flight durable owners, keyed by the SAME existing package identity.
    // A pause awaits the journal continuation, not just a worker's callback.
    private readonly Dictionary<string, Task> _durableActiveTasks =
        new(StringComparer.Ordinal);
    private bool _restoringDurablePackages;
    private HashSet<string> _startupDurableKeys = new(StringComparer.Ordinal);
    // The controller owns deferred activation. A passive probe only reports
    // source readiness; it never starts, ranks, or resumes a package.
    private Task<(HashSet<string> Ready, HashSet<string> Reconnected)>? _deferredProbe;
    private long _nextDeferredProbeTick;
    private bool _deferredRecoveryReady;
    private Action<string, Task>? _durableRestoreObserver;
    private readonly Dictionary<string, Func<string, string, SchedulerTaskPackage>> _packageFactories = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pausedExternalTasks =
        new(StringComparer.Ordinal);
    private readonly HashSet<string> _releasedStartupExternalTasks =
        new(StringComparer.Ordinal);
    private readonly List<WorkItem> _pending = new();
    // All admitted executions participate in idle admission, including reads.
    private readonly HashSet<WorkItem> _runningWork = new();
    // Nested operations inherit their owning package across await/Dispatcher
    // continuations. A package must never await a child that the queue puts
    // behind another waiting package (dependency deadlock).
    private readonly AsyncLocal<WorkItem?> _currentPackage = new();
    private readonly List<SchedulerJobSnapshot> _history = new();
    // The controller admits work directly to the thread pool. These tasks
    // are tracked only to await shutdown, not to decide order or eligibility.
    private readonly List<Task> _executions = new();
    private static readonly int[] ExecutorCapacity = [0, 2, 2, 2, 2, 1, 1, 2, 1];
    private readonly SemaphoreSlim _controllerWake = new(0, 1);
    private readonly Task _controller;
    private readonly CancellationTokenSource _shutdown = new();
    private volatile bool _gracefulShutdownRequested;
    public bool GracefulShutdownRequested => _gracefulShutdownRequested;

    // Accepted session writes share the ordinary scheduler rank and owner.
    // These nonpersistent operations may be explicitly abandoned at exit;
    // durable recipes always retain their confirmed checkpoint.
    public bool HasSessionWrites
    {
        get { lock (_gate) return _pending.Concat(_runningWork).Any(item => item.SessionWrite); }
    }

    // Interactive, nonpersistent writes use the same short acceptance
    // chain as durable jobs. Their execution/lifetime semantics are unchanged.
    public Task<Task> AdmitSessionWriteAsync(string key,Func<CancellationToken,Task> operation,
        string? title=null,string? path=null,int total=0,bool resumable=false,bool localFaceDecision=false)
        =>AdmitDurableAsync(()=>AcceptSessionWrite(key,operation,title,path,total,resumable,
            localFaceDecision ? SchedulerWorkKind.LocalFaceDecision : SchedulerWorkKind.Catalog));

    // An online backup owns the existing exclusive catalog executor.
    // It is a non-resumable session operation, never a durable replay recipe.
    public Task<Task> AdmitDatabaseBackupAsync(string key, string destination,
        Func<CancellationToken,Task> operation)
        => AdmitDurableAsync(() => AcceptSessionWrite(key, operation,
            "Datenbanksicherung", destination, 0, false, SchedulerWorkKind.DatabaseBackup));

    public async Task<T> RunSessionWriteAsync<T>(string key,Func<CancellationToken,T> operation,
        string? title=null,string? path=null,int total=0)
    {
        T result=default!;
        var completion=await AdmitSessionWriteAsync(key,token=>
        {
            result=operation(token);
            return Task.CompletedTask;
        },title,path,total).ConfigureAwait(false);
        await completion.ConfigureAwait(false);
        return result;
    }

    public Task EnqueueSessionWriteAsync(string key, Func<CancellationToken, Task> operation,
        string? title = null, string? path = null, int total = 0, bool resumable = false,
        bool localFaceDecision = false)
        => AdmitSessionWriteAsync(key,operation,title,path,total,resumable,localFaceDecision).GetAwaiter().GetResult();

    private Task AcceptSessionWrite(string key, Func<CancellationToken,Task> operation,
        string? title,string? path,int total,bool resumable,SchedulerWorkKind workKind)
    {
        // Share the acceptance sequence with durable jobs and first imports.
        // A session write is not intrinsically ahead of every durable recipe:
        // a newly accepted manual job wins, regardless of recipe lifetime.
        long? order = null;
        if (_sessionAcceptanceDatabase is { } database)
        {
            // Reserve manual write priority BEFORE SQLite BEGIN, even
            // while this job is not yet visible to the scheduler controller.
            using var admission=database.EnterCatalogWrite(manual:true,token:_shutdown.Token);
            using var connection = database.OpenConnection();
            using var tx = connection.BeginTransaction();
            order = -LocalDatabase.NextSchedulerAcceptanceSequence(connection, tx);
            tx.Commit();
        }
        return EnqueueAsync(key, SchedulerPriority.ManualAction, operation,
            workKind: workKind, queueOrder: order,
            sessionWrite: true, sessionTitle: title, sessionPath: path, sessionTotal: total,
            resumableSession: resumable);
    }

    // Freeze new dispatch before waiting for already-running file mutations.
    // Never cancel an original-file writer while its atomic write is in flight.
    public void BeginGracefulShutdown()
    {
        CloseAdmission();
        lock (_gate)
        {
            _gracefulShutdownRequested = true;
            // A running owner may be awaiting a dependent catalog read.
            // Cancel queued dependencies rather than freeze them behind a
            // queue that will never dispatch again.
            foreach (var item in _pending.Where(HasRunningParent).ToArray())
            {
                _pending.Remove(item);
                SetStateUnsafe(item, SchedulerJobState.Canceled);
                item.Completion.TrySetCanceled();
            }
            SignalController();
        }
    }

    public async Task PrepareGracefulShutdownAsync()
    {
        BeginGracefulShutdown();
        await DrainAdmissionsAsync().ConfigureAwait(false);
        // Lifetime is defined by admission: every durable recipe survives exit.
        // Only the active catalog mutation needs a safe file boundary.
        Task[] writing;
        WorkItem[] sessionWrites;
        lock (_gate)
        {
            foreach (var item in _pending.Where(item => item.SessionWrite).ToArray())
            {
                _pending.Remove(item);
                SetStateUnsafe(item, SchedulerJobState.Canceled);
                item.Completion.TrySetCanceled();
            }
            // Catalog is an execution class, not proof of a file mutation.
            // Only accepted session writes and durable catalog mutations
            // must drain before disposal cancels ordinary background work.
            var active = _runningWork.Where(item => item.SessionWrite ||
                item.DurableJob && item.Kind == SchedulerWorkKind.Catalog)
                .ToArray();
            sessionWrites = active.Where(item => item.SessionWrite).ToArray();
            writing = active.Select(item =>
                _durableActiveTasks.GetValueOrDefault(item.Key, item.Completion.Task))
                .ToArray();
        }
        foreach (var item in sessionWrites)
            await item.UserCancellation.CancelAsync().ConfigureAwait(false);
        try { await Task.WhenAll(writing).ConfigureAwait(false); }
        catch (OperationCanceledException) { /* written checkpoint is durable */ }
        catch (Exception ex) { PCasaDiagnostics.Write("Scheduler.GracefulDrain", ex); }
        NotifyTaskViewChanged();
    }
    private long _nextId;
    private bool _disposed;
    // An OLE FileDrop is an immediate foreground gesture. Keep lower-priority
    // source/scanning work suspended only for its synchronous drag lifetime.
    // This lease belongs to the ONE scheduler; no second job/queue is built.
    private int _nativeDragInteractionCount;
    private int _externalEditInteractionCount;
    private int _maintenancePauseCount;

    private sealed class MaintenanceLease(PCasaScheduler owner) : IDisposable
    {
        private PCasaScheduler? _owner = owner;
        public void Dispose() =>
            Interlocked.Exchange(ref _owner, null)?.EndMaintenancePause();
    }

    // Maintenance is not a job: freeze new catalog mutation dispatch and
    // wait asynchronously for any existing owner to reach a safe boundary.
    // Local gallery/thumbnail reads remain independent.
    public async Task<IDisposable> AcquireMaintenancePauseAsync(
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_maintenancePauseCount != 0)
                throw new InvalidOperationException("Maintenance already active.");
            _maintenancePauseCount++;
            SignalController();
        }
        var lease = new MaintenanceLease(this);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (!_runningWork.Any(item => IsCatalogMutation(item) ||
                        item.Kind == SchedulerWorkKind.ExternalStaging))
                        return lease;
                }
                await Task.Delay(25, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private void EndMaintenancePause()
    {
        lock (_gate)
        {
            if (_maintenancePauseCount > 0) _maintenancePauseCount--;
            if (!_disposed)
            {
                DispatchIndependentWorkUnsafe();
                SignalController();
            }
        }
    }

    private static bool IsCatalogMutation(WorkItem item) => IsCatalogMutationKind(item.Kind);
    private static bool IsCatalogMutationKind(SchedulerWorkKind kind) =>
        kind is SchedulerWorkKind.Catalog or SchedulerWorkKind.CatalogScan or
            SchedulerWorkKind.InitialImport or SchedulerWorkKind.DatabaseBackup or SchedulerWorkKind.LocalFaceDecision;

    private sealed class NativeDragLease(PCasaScheduler owner) : IDisposable
    {
        private PCasaScheduler? _owner = owner;
        public void Dispose() =>
            Interlocked.Exchange(ref _owner, null)?.EndNativeDragInteraction();
    }

    // A PCasa-owned external edit is one deliberate foreground interaction.
    // Reuse the same scheduler admission/yield gate as native drag: suspend
    // P2-P4 source/import lanes while leaving viewer/gallery read lanes alive.
    // The lease lives until PCasa commits Cancel, Save Copy or Save.
    private sealed class ExternalEditLease(PCasaScheduler owner) : IDisposable
    {
        private PCasaScheduler? _owner = owner;
        public void Dispose() =>
            Interlocked.Exchange(ref _owner, null)?.EndExternalEditInteraction();
    }

    public IDisposable BeginExternalEditInteraction()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _externalEditInteractionCount++;
            SignalController();
        }
        return new ExternalEditLease(this);
    }

    private void EndExternalEditInteraction()
    {
        lock (_gate)
        {
            if (_externalEditInteractionCount == 0) return;
            if (--_externalEditInteractionCount != 0) return;
            DispatchIndependentWorkUnsafe();
            SignalController();
        }
    }

    public IDisposable BeginNativeDragInteraction()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _nativeDragInteractionCount++;
            SignalController();
        }
        return new NativeDragLease(this);
    }

    private void EndNativeDragInteraction()
    {
        lock (_gate)
        {
            if (_nativeDragInteractionCount == 0) return;
            if (--_nativeDragInteractionCount != 0) return;
            DispatchIndependentWorkUnsafe();
            SignalController();
        }
    }

    public PCasaScheduler(SourceAvailabilityGate? sourceAvailability = null)
    {
        SourceAvailability = sourceAvailability ?? new SourceAvailabilityGate();
        _controller = Task.Run(ControlLoopAsync);
    }

    // Shared by all source-related operations and the existing background
    // monitor. This is a cached readiness decision, never a parallel job lane.
    public SourceAvailabilityGate SourceAvailability { get; }

    public void EnableDurablePackages(LocalDatabase database)
    {
        if (_durableJournal is not null)
            throw new InvalidOperationException("Paketjournal bereits aktiviert.");
        _durableJournal = new DurablePackageJournal(database);
        _sessionAcceptanceDatabase = database;
        _durableJournal.NormalizeLegacyJobPriorities();
        _durableJournal.ReleaseStartupPauses();
        _durableJournal.RetireLegacyFailedImageSaves();
        // Capture identities before the first UI interaction. Recovery may
        // run after the initial asynchronous gallery frame; jobs accepted
        // meanwhile already have a live scheduler owner, not a restart recipe.
        _taskOrderStore = new SchedulerTaskOrderStore(database);
        _taskOrderStore.NormalizeLegacyJobPriorities();
        _durableJournal.ConsolidateDuplicateManualScans();
        _startupDurableKeys = _durableJournal.Pending().Select(p=>p.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var key in _taskOrderStore.ReleaseStartupPauses())
            _releasedStartupExternalTasks.Add(key);
        foreach (var key in _taskOrderStore.ReadPaused())
            _pausedExternalTasks.Add(key);
        _promotedTasks.UnionWith(_taskOrderStore.ReadPromoted());
        foreach (var (key, placement) in _taskOrderStore.ReadAll())
        {
            if (placement.Order != long.MaxValue)
                _userDispatchOrder[key] = placement.Order;
            if (placement.PriorityOverride is SchedulerPriority chosen)
                _userPriorityOverrides[key] = chosen;
        }
    }

    // Priority inheritance for an ephemeral catalog write on which a
    // foreground operation is waiting. No duplicate job, no persistent
    // Taskmanager override, and no parallel catalog writer.
    public bool ExpediteQueuedCatalogWork(string key)
    {
        lock (_gate)
        {
            var item = _pending.FirstOrDefault(x => x.Key == key &&
                x.Kind == SchedulerWorkKind.Catalog && !x.DurableJob &&
                !x.Paused && !x.CancellationToken.IsCancellationRequested);
            if (item is null) return false;
            if (item.Priority == SchedulerPriority.ManualAction) return true;
            item.Priority = SchedulerPriority.ManualAction;
            item.QueueOrder = (long.MinValue / 2) - ++_nextId;
            SetStateUnsafe(item, SchedulerJobState.Queued);
            SignalController();
        }
        NotifyTaskViewChanged();
        return true;
    }

    public bool PromoteTaskNow(string key)=>PromoteTaskNowCore(key,false);

    public bool PromoteLiveTaskNow(string key)=>PromoteTaskNowCore(key,false,requireLive:true);

    private bool PromoteTaskNowCore(string key,bool requirePendingDurable,long? requirePendingInitial=null,bool requireLive=false)
    {
        var store = _taskOrderStore ??
            throw new InvalidOperationException("Taskmanager-Reihenfolge nicht aktiviert.");
        List<WorkItem> changed = [];
        // The catalog admission gate serializes durable order mutations.
        // Never hold the scheduler state lock while waiting for SQLite.
        using (var admission = _sessionAcceptanceDatabase!.EnterCatalogWrite(manual:true))
        {
        if(requirePendingDurable&&!_durableJournal!.Pending().Any(row=>row.Key==key))return false;
        if(requirePendingInitial is long rootId&&
            !new FolderRepository(_sessionAcceptanceDatabase!).GetPendingFirstImportQueue().Any(row=>row.FolderId==rootId))
            return false;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_pausedExternalTasks.Contains(key)) return false;
            if(requireLive&&!_pending.Concat(_runningWork).Any(item=>item.Key==key&&IsLiveAdmission(item)))return false;
            // Even a running scan may already have a newer P0 waiting to
            // preempt it. Renew rank without canceling its existing worker.
            // Publish the in-flight promotion before the durable commit.
            // A simultaneous completion must wait for this same admission
            // rather than miss the one-shot placement being installed.
            _promotedTasks.Add(key);
        }
        store.PromoteNowUnderAdmission(key);
        var savedOrder = store.ReadAll();
        lock (_gate)
        {
            _promotedTasks.Add(key);
            foreach (var (identity, placement) in savedOrder)
            {
                if (placement.Order != long.MaxValue)
                    _userDispatchOrder[identity] = placement.Order;
                if (placement.PriorityOverride is SchedulerPriority rank)
                    _userPriorityOverrides[identity] = rank;
                else
                    _userPriorityOverrides.Remove(identity);
            }
            foreach (var item in _pending.Concat(_runningWork))
            {
                var identity = item.Key;
                if (!_userDispatchOrder.TryGetValue(identity, out var order))
                    continue;
                var effective = _userPriorityOverrides.GetValueOrDefault(
                    identity, item.Priority);
                if (item.Priority == effective && item.QueueOrder == order)
                    continue;
                item.Priority = effective;
                item.QueueOrder = order;
                SetStateUnsafe(item, item.YieldRequested
                    ? SchedulerJobState.YieldRequested :
                    _runningWork.Contains(item) ? SchedulerJobState.Running :
                    SchedulerJobState.Queued);
                changed.Add(item);
            }
            WakePendingWorkersUnsafe();
        }
        }
        foreach (var item in changed) PublishState(item);
        NotifyTaskViewChanged();
        return true;
    }

    // Revert a one-shot Start Now after successful completion. Repeated
    // future P4 scans must fall back to idle priority, never remain P0.
    private bool HasTaskPromotion(string key)
    {
        lock (_gate) return _promotedTasks.Contains(key);
    }

    public Task CompleteTaskPromotionAsync(string key)
        => HasTaskPromotion(key) ? Task.Run(() => CompleteTaskPromotion(key)) : Task.CompletedTask;

    public void CompleteTaskPromotion(string key)
    {
        var store = _taskOrderStore;
        if (store is null || !HasTaskPromotion(key)) return;
        using (var admission = _sessionAcceptanceDatabase!.EnterCatalogWrite())
        {
            if (!HasTaskPromotion(key)) return;
            // SQLite can wait behind a face/catalog writer. Keep both that
            // wait and the transaction outside the scheduler state lock.
            var cleared = store.ClearPromotionUnderAdmission(key);
            var saved = store.ReadAll();
            lock (_gate)
            {
                _promotedTasks.Remove(key);
                if (saved.TryGetValue(key, out var placement) &&
                    placement.Order != long.MaxValue)
                    _userDispatchOrder[key] = placement.Order;
                else
                    _userDispatchOrder.Remove(key);
                if (saved.TryGetValue(key, out placement) &&
                    placement.PriorityOverride is SchedulerPriority priority)
                    _userPriorityOverrides[key] = priority;
                else
                    _userPriorityOverrides.Remove(key);
                WakePendingWorkersUnsafe();
            }
            if (!cleared)
                PCasaDiagnostics.WriteMessage("Scheduler.Promotion", "Already retired: "+key);
        }
        NotifyTaskViewChanged();
    }

    // The automatic owner has committed both the receipt deletion and
    // the corresponding durable placements. Publish the in-memory change
    // once, without SQLite I/O under the scheduler lock or on Dispatcher.
    internal void ForgetDiscardedExternalTasks(IReadOnlyCollection<string> keys)
    {
        lock(_gate)
        {
            foreach(var key in keys)
            {
                _releasedStartupExternalTasks.Remove(key);
                _pausedExternalTasks.Remove(key);
                _userDispatchOrder.Remove(key);
                _userPriorityOverrides.Remove(key);
                _promotedTasks.Remove(key);
            }
            WakePendingWorkersUnsafe();
            SignalController();
        }
        NotifyTaskViewChanged();
    }

    // Folder path rebasing commits the existing automatic placement ledger
    // inside the same catalog transaction. Refresh its live representation
    // before allowing lower-priority source work to resume.
    internal void RefreshRebasedAutomaticPlacements(string source, string target)
    {
        var store = _taskOrderStore;
        if (store is null) return;
        static bool Automatic(string key) => key.StartsWith("automatic:", StringComparison.Ordinal);
        using (var admission = _sessionAcceptanceDatabase!.EnterCatalogWrite(manual:true))
        {
            var placements = store.ReadAll();
            var paused = store.ReadPaused();
            var promoted = store.ReadPromoted();
            lock (_gate)
            {
                foreach (var key in _userDispatchOrder.Keys.Where(Automatic).ToArray())
                    _userDispatchOrder.Remove(key);
                foreach (var key in _userPriorityOverrides.Keys.Where(Automatic).ToArray())
                    _userPriorityOverrides.Remove(key);
                _pausedExternalTasks.RemoveWhere(Automatic);
                _promotedTasks.RemoveWhere(Automatic);
                foreach (var (key, placement) in placements)
                {
                    if (!Automatic(key)) continue;
                    if (placement.Order != long.MaxValue) _userDispatchOrder[key] = placement.Order;
                    if (placement.PriorityOverride is SchedulerPriority priority)
                        _userPriorityOverrides[key] = priority;
                }
                _pausedExternalTasks.UnionWith(paused.Where(Automatic));
                _promotedTasks.UnionWith(promoted.Where(Automatic));
                if (!string.Equals(source,target,StringComparison.OrdinalIgnoreCase))
                    _releasedStartupExternalTasks.RemoveWhere(key =>
                    {
                        var parts=key.Split(':',4);
                        return Automatic(key)&&parts.Length==4&&
                            FolderExclusionRules.IsAtOrBelow(parts[3],source);
                    });
                WakePendingWorkersUnsafe();
                SignalController();
            }
        }
        NotifyTaskViewChanged();
    }

    public bool IsExternalTaskPaused(string key)
    {
        lock (_gate) return _pausedExternalTasks.Contains(key);
    }

    public IReadOnlyList<string> PausedExternalTaskKeys()
    {
        lock (_gate) return _pausedExternalTasks.ToArray();
    }

    public IReadOnlyList<string> RecoverableExternalTaskKeys()
    {
        lock (_gate)
            return _pausedExternalTasks.Concat(_releasedStartupExternalTasks)
                .Distinct(StringComparer.Ordinal).ToArray();
    }

    public void AcknowledgeRecoveredExternalTask(string key)
    {
        lock (_gate) _releasedStartupExternalTasks.Remove(key);
    }

    public bool SetExternalTaskPaused(string key, bool paused)
    {
        var store = _taskOrderStore ??
            throw new InvalidOperationException("Taskmanager-Reihenfolge nicht aktiviert.");
        bool changed;
        using (var admission = _sessionAcceptanceDatabase!.EnterCatalogWrite(manual:true))
        {
            lock (_gate)
                if (!paused && !_pausedExternalTasks.Contains(key)) return false;
            changed = store.SetPausedUnderAdmission(key, paused);
            lock (_gate)
            {
                if (paused) _pausedExternalTasks.Add(key);
                else _pausedExternalTasks.Remove(key);
                if (changed) SignalController();
            }
        }
        if (changed) NotifyTaskViewChanged();
        return changed;
    }

    // The Taskmanager observes the scheduler's ONE user-defined order.
    // Default priority/queue order is used until the user first rearranges
    // an active item. A newly created manual P0 job therefore still starts
    // ahead of untouched automatic P4 requests.
    public (SchedulerPriority Priority, long QueueOrder) EffectiveTaskPlacement(
        string key, SchedulerPriority defaultPriority, long defaultOrder)
    {
        lock (_gate)
        {
            return _userDispatchOrder.TryGetValue(key, out var order)
                ? (_userPriorityOverrides.GetValueOrDefault(key, defaultPriority),
                    order)
                : (defaultPriority, defaultOrder);
        }
    }

    // A presenter supplies ONLY descriptive metadata supplied by task
    // owners. The scheduler is the sole authority for effective priority,
    // persisted user order and the global dispatch sequence. This avoids
    // an independent Taskmanager sort algorithm drifting away from the
    // worker queue. Hidden status-filter rows still contribute to moves.
    public IReadOnlyList<T> OrderTaskView<T>(
        IEnumerable<T> source,
        Func<T,string> key,
        Func<T,SchedulerPriority> defaultPriority,
        Func<T,long> defaultOrder,
        Func<T,bool> completed,
        Func<T,SchedulerPriority,long,T> withPlacement,
        Func<T,bool>? running = null)
    {
        lock (_gate)
        {
            return source.Select(item =>
            {
                var identity = key(item);
                var priority = defaultPriority(item);
                var order = defaultOrder(item);
                if (_userDispatchOrder.TryGetValue(identity, out var customOrder))
                {
                    order = customOrder;
                    if (_userPriorityOverrides.TryGetValue(identity,
                        out var customPriority))
                        priority = customPriority;
                }
                return (Value: withPlacement(item, priority, order),
                    Completed: completed(item),
                    Running: running?.Invoke(item) == true,
                    Priority: priority, Order: order, Key: identity);
            // Execution is shown above the waiting queue; within each
            // group the one scheduler-defined priority/order remains intact.
            // This is a VIEW only. Dispatch and persisted ranks are unchanged.
            }).OrderBy(item => item.Completed ? 2 : item.Running ? 0 : 1)
                .ThenBy(item => item.Priority)
                .ThenBy(item => item.Order)
                .ThenBy(item => item.Key, StringComparer.Ordinal)
                .Select(item => item.Value)
                .ToArray();
        }
    }

    // No job-type, original-priority or lane restriction. The list must
    // contain all ACTIVE accepted tasks, including ones hidden by filters.
    // The store is the only durable place for user-selected dispatch order.
    public bool MoveTaskGlobally(string key, string targetKey,
        IReadOnlyList<SchedulerTaskOrderItem> acceptedTaskKeys)
    {
        return MoveTasksGlobally(new[]{key},targetKey,acceptedTaskKeys);
    }

    public bool MoveTasksGlobally(IReadOnlyCollection<string> keys,string targetKey,
        IReadOnlyList<SchedulerTaskOrderItem> acceptedTaskKeys)
    {
        if(keys.Contains(ContinuousReviewKey)||targetKey==ContinuousReviewKey)
            return false;
        acceptedTaskKeys = acceptedTaskKeys.Where(item =>
            item.Key != ContinuousReviewKey).ToArray();
        var store = _taskOrderStore ??
            throw new InvalidOperationException("Taskmanager-Reihenfolge nicht aktiviert.");
        List<WorkItem> changed = [];
        using (var admission = _sessionAcceptanceDatabase!.EnterCatalogWrite(manual:true))
        {
        lock (_gate) ObjectDisposedException.ThrowIf(_disposed, this);
        var order = store.ReorderGroupUnderAdmission(acceptedTaskKeys, keys, targetKey);
        if (order is null) return false;
        lock (_gate)
        {
            foreach (var (id, placement) in order)
            {
                _userDispatchOrder[id] = placement.Order;
                if (placement.PriorityOverride is SchedulerPriority chosen)
                    _userPriorityOverrides[id] = chosen;
                else
                    _userPriorityOverrides.Remove(id);
            }
            foreach (var work in _pending)
            {
                if (!_userDispatchOrder.TryGetValue(
                    work.Key, out var position))
                    continue;
                if (_userPriorityOverrides.TryGetValue(
                        work.Key, out var chosen))
                    work.Priority = chosen;
                work.QueueOrder = position;
                SetStateUnsafe(work, SchedulerJobState.Queued);
                changed.Add(work);
            }
            // Keep the exact rank on live workers as well. A yielded file
            // must reenter the same global position after its safe checkpoint.
            foreach (var active in _runningWork)
            {
                if (!_userDispatchOrder.TryGetValue(active.Key,
                        out var position)) continue;
                if (_userPriorityOverrides.TryGetValue(
                        active.Key, out var chosen))
                    active.Priority = chosen;
                active.QueueOrder = position;
                SetStateUnsafe(active, active.YieldRequested
                    ? SchedulerJobState.YieldRequested : SchedulerJobState.Running);
                changed.Add(active);
            }
            WakePendingWorkersUnsafe();
        }
        }
        foreach (var work in changed) PublishState(work);
        try { TaskOrderChanged?.Invoke(); }
        catch (Exception ex) { PCasaDiagnostics.Write("Scheduler.TaskOrderChanged", ex); }
        NotifyTaskViewChanged();
        return true;
    }

    // Control-plane changes must not wait in the WORK queue that they are
    // changing. The scheduler serializes the mutation under its existing
    // gate; SQLite persists the actual owner intent in the same operation.
    // Call from Task.Run when invoked by WPF so disk contention never
    // stalls the click handler. No second execution queue is created.
    public T ChangeTaskIntent<T>(Func<T> mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return mutation();
        }
    }

    public bool HasActiveDurablePackageType(string type)
        => _durableJournal?.Pending().Any(p => p.Type == type) == true;

    public bool HasActiveDurablePackage(string type, string payload)
        => _durableJournal?.Pending().Any(p =>
            p.Type == type && p.Payload == payload) == true;

    internal bool HasRegisteredDurablePackageType(string type)
        =>_durableJournal is not null&&_packageFactories.ContainsKey(type);

    // The local face transaction already inserted this immutable recipe.
    // The live executor adopts the SAME key and persisted acceptance rank.
    // Serialize its activation with ordinary durable admissions.
    internal Task<Task> ActivateCommittedDurableRecipeAsync(string key,string type,string payload)
        =>AdmitDurableAsync(()=>
        {
            lock(_gate)
                if(_durableActiveTasks.TryGetValue(key,out var existing))return existing;
            var record=_durableJournal?.Pending().FirstOrDefault(row=>row.Key==key);
            if(record is null||record.Type!=type||record.Payload!=payload||
                record.State is not ("queued" or "running"))return Task.CompletedTask;
            var completion=AcceptDurableRecipe(key,type,payload,record.Priority,record.WorkKind,default);
            try{_durableRestoreObserver?.Invoke(key,completion);}
            catch(Exception ex){PCasaDiagnostics.Write("Scheduler.CommittedRecipePresentation",ex);}
            return completion;
        });

    public void RegisterDurablePackageType(string type,
        Func<string, string, SchedulerTaskPackage> factory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        _packageFactories.Add(type, factory);
    }

    // Replay ONLY registered types. Unknown versions stay durable and visible;
    // never silently discard them or pretend their source steps ran.
    public IReadOnlyList<DurablePackageRecord> RecoverDurablePackages(
        Action<string, Task>? onRestored = null)
    {
        var journal = _durableJournal ??
            throw new InvalidOperationException("Paketjournal nicht aktiviert.");
        var unresolved = new List<DurablePackageRecord>();
        _durableRestoreObserver = onRestored;
        HashSet<string> startupKeys;
        lock (_gate)
        {
            startupKeys = _startupDurableKeys;
            _startupDurableKeys = new HashSet<string>(StringComparer.Ordinal);
        }
        var pendingAtStartup = journal.Pending()
            .Where(p => startupKeys.Contains(p.Key)).ToArray();
        if (pendingAtStartup.Length > 0)
        {
            var overview = string.Join("; ", pendingAtStartup
                .GroupBy(p => (p.Type, p.State))
                .Select(g => g.Key.Type + "/" + g.Key.State + "=" + g.Count()));
            PCasaDiagnostics.WriteMessage("Scheduler.Recovery",
                $"Restoring {pendingAtStartup.Length} durable packages: {overview}");
        }
        // The manual executor must NOT start the oldest recovered package
        // while newer durable P0 packages are still being reconstructed.
        lock (_gate) _restoringDurablePackages = true;
        try
        {
            foreach (var record in pendingAtStartup)
            {
                // A deferred package is durable, but not currently executable.
                // The central retry coordinator owns its next activation.
                if (record.State is "deferred" or "paused") continue;
                lock (_gate)
                    if (_durableActiveTasks.ContainsKey(record.Key) ||
                        _pending.Any(item => item.Key == record.Key) ||
                        _runningWork.Any(item => item.Key == record.Key)) continue;
                // A previously persisted identity may have been explicitly
                // replayed and completed while the first view was loading.
                if (!journal.Pending().Any(p => p.Key == record.Key &&
                    p.State is "queued" or "running")) continue;
                if (!_packageFactories.TryGetValue(record.Type, out var factory))
                {
                    journal.Defer(record.Key, record.CompletedSteps,
                        "Wiederherstellungsfabrik fehlt: " + record.Type, manualOnly: true);
                    unresolved.Add(record);
                    continue;
                }
                try
                {
                    var package = factory(record.Key, record.Payload);
                    package.RestoreCursor(record.CompletedSteps);
                    var completion = TrackDurableCompletion(
                        QueueDurableExisting(package, record), record.Key);
                    // Observe the SAME scheduler lifetime, not a second
                    // presentation queue. Subscribers may render progress or
                    // clear the view when the original task completes.
                    try { onRestored?.Invoke(record.Key, completion); }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
                }
                catch (Exception ex)
                {
                    SettleDurableFailure(record,record.CompletedSteps,ex,manualOnly:true);
                    if(_durableJournal!.Pending().Any(row=>row.Key==record.Key))unresolved.Add(record);
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                _restoringDurablePackages = false;
                SignalController();
            }
        }
        // Enable the already-running controller to reconcile the journal.
        // There is no independently scheduled retry/activation coordinator.
        lock (_gate)
        {
            _deferredRecoveryReady = true;
            Volatile.Write(ref _nextDeferredProbeTick, 0);
            SignalController();
        }
        return unresolved;
    }

    // The SINGLE continuously active decision maker. Worker threads do not
    // pick, rank, preempt or interpret the durable task journal.
    private async Task ControlLoopAsync()
    {
        try
        {
            while (!_shutdown.IsCancellationRequested)
            {
                // Immediate wake on any mutation, PLUS a regular independent
                // reconciliation: neither progress callbacks nor UI events
                // are required to notice a different durable queue state.
                await _controllerWake.WaitAsync(TimeSpan.FromMilliseconds(150),
                    _shutdown.Token);
                if (_gracefulShutdownRequested)
                {
                    // Exit never starts a waiting file operation. The active
                    // original-file step reaches its safe boundary; queued
                    // session tasks are retired by PrepareGracefulShutdownAsync.
                    continue;
                }
                if (_deferredRecoveryReady)
                {
                    // Completed source probes are DATA, not execution decisions.
                    // Only this controller activates a journal record.
                    if (_deferredProbe is { IsCompleted: true } finishedProbe)
                    {
                        _deferredProbe = null;
                        try { ActivateDeferredPackages(finishedProbe.GetAwaiter().GetResult()); }
                        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            PCasaDiagnostics.Write("Scheduler.DeferredReconcile", ex);
                        }
                    }
                    if (Environment.TickCount64 >= Volatile.Read(ref _nextDeferredProbeTick))
                    {
                        Volatile.Write(ref _nextDeferredProbeTick, Environment.TickCount64 + 2000);
                        // Due retries are a local journal decision. A blocked
                        // reconnect probe for an unrelated source must not
                        // indefinitely prevent their activation.
                        try
                        {
                            if (_durableJournal is { } retryJournal)
                                ActivateDeferredPackages((
                                    retryJournal.DueDeferredKeys().ToHashSet(StringComparer.Ordinal),
                                    new HashSet<string>(StringComparer.Ordinal)));
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            PCasaDiagnostics.Write("Scheduler.DueRetry", ex);
                        }
                        if (_deferredProbe is null)
                            _deferredProbe = Task.Run(ProbeDeferredPackages);
                    }
                }
                var durable = _durableJournal;
                IReadOnlyList<(string Key, SchedulerPriority Priority, long Order)> accepted = [];
                bool journalUnavailable = false;
                try
                {
                    if (durable is not null)
                    {
                        accepted = durable.RunnablePlacements();
                    }
                }
                catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
                {
                    PCasaDiagnostics.Write("Scheduler.ControlRead", ex);
                    // Never admit P4 on an unverified journal snapshot.
                    journalUnavailable = true;
                }
                var cancel = new List<CancellationTokenSource>();
                var scanYieldDetails = new List<string>();
                var viewChanged = false;
                lock (_gate)
                {
                    if (_disposed) break;
                    viewChanged |= RetireCanceledPendingUnsafe();
                    // Include accepted recipes even if their factory has not
                    // yet constructed the executable work item. Ignore journal
                    // rows already represented by a live owner.
                    var represented = _pending.Concat(_runningWork)
                        .Select(item => RankOwner(item).Key).ToHashSet(StringComparer.Ordinal);
                    var preparing = accepted.Where(row => !represented.Contains(row.Key) &&
                        !_cancelingDurableKeys.Contains(row.Key) &&
                        _durableActiveTasks.TryGetValue(row.Key,out var task) && !task.IsCompleted).ToArray();
                    // An orphan journal row is not an executing or preparing
                    // owner. It must never reserve the lane indefinitely.
                    var runnableOwners = _pending.Where(IsQueuedRunnableUnsafe).Concat(_runningWork)
                        .Where(item=>!IsIndependentWorkItem(item))
                        .Select(item=>RankOwner(item).Key).ToHashSet(StringComparer.Ordinal);
                    var durableNonIdleBlock = journalUnavailable ? "Paketjournal nicht verfügbar" :
                        accepted.FirstOrDefault(row=>row.Priority < SchedulerPriority.Idle &&
                            (runnableOwners.Contains(row.Key)||preparing.Any(p=>p.Key==row.Key))).Key;
                    var nonIdleWaiting = durableNonIdleBlock is not null;
                    var waitReasons = new Dictionary<long,string>();
                    // Global rank, not per-lane callbacks, decides preemption.
                    var highest = _pending.Where(IsQueuedRunnableUnsafe)
                        .OrderBy(p => RankOwner(p).Priority)
                        .ThenBy(p => RankOwner(p).QueueOrder)
                        .ThenBy(p => RankOwner(p).Id).FirstOrDefault();
                    foreach (var running in _runningWork)
                    {
                        if (running.YieldSource is not { } yield || running.YieldRequested ||
                            running.CancellationToken.IsCancellationRequested ||
                            running.UserCancellation.IsCancellationRequested) continue;
                        // The owning job requests yield. Its dependent steps
                        // must be allowed to finish the current safe boundary.
                        if (HasRunningParent(running)) continue;
                        var reason = GetYieldReasonUnsafe(running, highest, preparing, nonIdleWaiting);
                        if (reason is null) continue;
                        if (running.Kind is SchedulerWorkKind.CatalogScan or SchedulerWorkKind.InitialImport)
                            scanYieldDetails.Add($"Key={running.Key}; Priority={running.Priority}; Order={running.QueueOrder}; Reason={reason}");
                        running.YieldRequested = true;
                        SetStateUnsafe(running, SchedulerJobState.YieldRequested);
                        viewChanged = true;
                        cancel.Add(yield);
                    }
                    // Keep filling available bounded capacity in global rank
                    // order. SelectNextJobUnsafe is the sole eligibility check.
                    var available = true;
                    while (available && !_gracefulShutdownRequested)
                    {
                        available = false;
                        for (var executor = 0; executor <= ExecutorExternalStaging; executor++)
                        {
                            // Presentation I/O is admitted independently of
                            // the journal probe and logical job arbitration.
                            if (executor is ExecutorGalleryRead or ExecutorThumbnail or
                                ExecutorViewer or ExecutorCatalogRead or ExecutorExternalStaging)
                                continue;
                            if (executor != ExecutorCatalog &&
                                _runningWork.Count(work => work.ExecutionClass == executor) >=
                                    ExecutorCapacity[executor])
                            {
                                var owner=_runningWork.First(work=>work.ExecutionClass==executor);
                                foreach(var queued in _pending.Where(p=>!IsIndependentWorkItem(p)&&ExecutorFor(p.Priority,p.Kind)==executor))
                                    waitReasons[queued.Id]="Ausführungskapazität: "+owner.Key;
                                continue;
                            }
                            var item = SelectNextJobUnsafe(executor,
                                preparing, durableNonIdleBlock, waitReasons);
                            if (item is null) continue;
                            StartExecutionUnsafe(item, executor);
                            viewChanged = true;
                            available = true;
                        }
                    }
                    // Report the reasons produced by the actual eligibility
                    // check, not a second approximation in the task manager.
                    for(int i=0;i<_history.Count;i++)
                    {
                        var queued=_history[i];
                        if(queued.State!=SchedulerJobState.Queued||
                           !waitReasons.TryGetValue(queued.Id,out var reason)||queued.WaitReason==reason)continue;
                        _history[i]=queued with {WaitReason=reason};
                        viewChanged=true;
                        if(queued.Priority==SchedulerPriority.Idle||queued.Key==FaceRegrouping.FollowUpKey||queued.Key==ContinuousReviewKey)
                            scanYieldDetails.Add($"Wait: Key={queued.Key}; Reason={reason}");
                    }
                }
                // Publish real dispatch/yield and wait-reason changes, outside the lock.
                if (viewChanged) NotifyTaskViewChanged();
                foreach (var detail in scanYieldDetails)
                    PCasaDiagnostics.WriteMessage(detail.StartsWith("Wait:",StringComparison.Ordinal)?"Scheduler.Wait":"Scheduler.ScanYield", detail);
                // Never execute cancellation callbacks under scheduler lock.
                foreach (var yield in cancel)
                {
                    try { _ = yield.CancelAsync(); }
                    catch (ObjectDisposedException) { }
                }
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
    }

    // Called only under _gate. Read executors share lifetime/cancellation
    // bookkeeping with the coordinator, but admission is driven by read
    // capacity, not by logical job rank or the SQLite journal probe.
    // General SourceProbe is deliberately excluded: some existing callers
    // perform filesystem mutations. Only MonitorProbe (availability/watcher
    // attachment, no inventory) can use independent admission on the same
    // bounded source executor, while retaining foreground interaction holds.
    // ExternalStaging reads originals under the existing source-file locks
    // and writes only the private exchange workspace. Its one execution slot
    // must not be reserved by a blocked tag/GPS catalog owner.
    private void DispatchIndependentWorkUnsafe()
    {
        if (_disposed || _gracefulShutdownRequested || _shutdown.IsCancellationRequested)
            return;
        foreach (var executor in new[] { ExecutorGalleryRead, ExecutorThumbnail,
                     ExecutorViewer, ExecutorCatalogRead, ExecutorInteractiveSourceProbe, ExecutorSourceProbe,
                     ExecutorExternalStaging })
        {
            while (_runningWork.Count(work => work.ExecutionClass == executor) <
                   ExecutorCapacity[executor])
            {
                var next = _pending.Where(item =>
                        IsIndependentWorkItem(item) &&
                        !_cancelingDurableKeys.Contains(item.Key) &&
                        ExecutorFor(item.Priority, item.Kind) == executor &&
                        (item.Kind != SchedulerWorkKind.MonitorProbe ||
                            (!item.Paused && !IsBlockedByInteraction(item))) &&
                        (item.Kind != SchedulerWorkKind.ExternalStaging ||
                            (!item.Paused && _maintenancePauseCount == 0)))
                    .OrderByDescending(HasRunningParent)
                    .ThenBy(item => item.Priority)
                    .ThenBy(item => item.QueueOrder)
                    .ThenBy(item => item.Id)
                    .FirstOrDefault();
                if (next is null) break;
                StartExecutionUnsafe(next, executor);
            }
        }
    }

    private void StartExecutionUnsafe(WorkItem item, int executor)
    {
        _pending.Remove(item);
        item.YieldRequested = false;
        item.ExecutionClass = executor;
        var yieldRequest = IsCatalogMutation(item) && (!item.SessionWrite || item.ResumableSession)
            ? new CancellationTokenSource() : null;
        item.YieldSource = yieldRequest;
        _runningWork.Add(item);
        SetStateUnsafe(item, SchedulerJobState.Running);
        _executions.RemoveAll(task => task.IsCompletedSuccessfully);
        _executions.Add(Task.Run(() => ExecuteAsync(item, yieldRequest)));
    }

    // Passive I/O probe, with no mutation of queue or journal state.
    // An offline SMB path may block; controller arbitration continues.
    private (HashSet<string> Ready, HashSet<string> Reconnected) ProbeDeferredPackages()
    {
        var ready = new HashSet<string>(StringComparer.Ordinal);
        var reconnected = new HashSet<string>(StringComparer.Ordinal);
        var journal = _durableJournal;
        if (journal is null || _shutdown.IsCancellationRequested)
            return (ready, reconnected);
        foreach (var pending in journal.Pending())
        {
            _shutdown.Token.ThrowIfCancellationRequested();
            if (pending.State != "deferred" ||
                pending.Type != "manual-folder-scan-v1" ||
                pending.Error?.StartsWith(
                    "Quelle vorübergehend offline", StringComparison.Ordinal) != true)
                continue;
            try
            {
                using var recipe = JsonDocument.Parse(pending.Payload);
                if (!recipe.RootElement.TryGetProperty("Directory", out var directory) ||
                    directory.ValueKind != JsonValueKind.String)
                    continue;
                var source = directory.GetString();
                if (string.IsNullOrWhiteSpace(source) ||
                    !SourceAvailability.CanAccess(source, _shutdown.Token))
                    continue;
                ready.Add(pending.Key);
                reconnected.Add(pending.Key);
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException
                                        or IOException or UnauthorizedAccessException)
            {
                PCasaDiagnostics.Write("Scheduler.SourceReconnectProbe", ex);
            }
        }
        return (ready, reconnected);
    }

    // Called ONLY on the controller loop. A probe never decides which package
    // may resume; SQLite CAS preserves the existing identity and step cursor.
    private void ActivateDeferredPackages(
        (HashSet<string> Ready, HashSet<string> Reconnected) probe)
    {
        var journal = _durableJournal;
        if (journal is null) return;
        foreach (var key in probe.Ready)
        {
            _shutdown.Token.ThrowIfCancellationRequested();
            var record = journal.Pending().FirstOrDefault(p => p.Key == key);
            if (record is null || record.State != "deferred") continue;
            if (!_packageFactories.TryGetValue(record.Type, out var factory))
            {
                journal.Defer(key, record.CompletedSteps,
                    "Wiederherstellungsfabrik fehlt: " + record.Type, manualOnly: true);
                continue;
            }
            SchedulerTaskPackage package;
            try
            {
                package = factory(record.Key, record.Payload);
                package.RestoreCursor(record.CompletedSteps);
            }
            catch (Exception ex)
            {
                SettleDurableFailure(record,record.CompletedSteps,ex,manualOnly:true);
                continue;
            }
            var activated = probe.Reconnected.Contains(key)
                ? journal.RestartDeferred(key)
                : journal.ActivateDueDeferred(key);
            if (activated is null) continue;
            var completion = TrackDurableCompletion(
                QueueDurableExisting(package, activated), key);
            try { _durableRestoreObserver?.Invoke(key, completion); }
            catch (Exception ex)
            {
                PCasaDiagnostics.Write("Scheduler.RetryObserver", ex);
            }
            PCasaDiagnostics.WriteMessage(
                probe.Reconnected.Contains(key) ? "Scheduler.SourceReconnected" : "Scheduler.Retry",
                $"Key={key}; Type={record.Type}; Step={record.CompletedSteps}");
        }
    }

    public Task EnqueueDurablePackageAsync(SchedulerTaskPackage package,
        string type, string payload, SchedulerPriority priority,
        SchedulerWorkKind workKind = SchedulerWorkKind.Catalog,
        CancellationToken cancellationToken = default)
        => AdmitDurablePackageAsync(package,type,payload,priority,workKind,cancellationToken).GetAwaiter().GetResult();

    private static void RequireDeletionApproval(string key,string type,string payload,
        ConfirmedDeletion? approval)
    {
        if(!ConfirmedDeletion.RequiresConfirmation(type))return;
        if(approval?.Consume(key,type,payload)==true)return;
        PCasaDiagnostics.WriteMessage("Deletion.AdmissionRejected",$"Key={key}; Type={type}");
        throw new InvalidOperationException("Deletion recipe requires its own confirmed dialog.");
    }

    private static void LogDeletionAdmission(string key,string type)
    {
        if(ConfirmedDeletion.RequiresConfirmation(type))
            PCasaDiagnostics.WriteMessage("Deletion.Admitted",$"Key={key}; Type={type}");
    }

    private Task AcceptDurablePackage(SchedulerTaskPackage package,
        string type, string payload, SchedulerPriority priority,
        SchedulerWorkKind workKind,CancellationToken cancellationToken,
        ConfirmedDeletion? approval=null)
    {
        RequireDeletionApproval(package.Key,type,payload,approval);
        var journal = _durableJournal ??
            throw new InvalidOperationException("Paketjournal nicht aktiviert.");
        if (!_packageFactories.ContainsKey(type))
            throw new InvalidOperationException("Pakettyp ohne Wiederherstellungsfabrik: " + type);
        var record = journal.Put(package.Key, type, payload, priority, workKind);
        LogDeletionAdmission(package.Key,type);
        if (record.State is "completed" or "failed" or "canceled" or "paused")
            throw new InvalidOperationException("Paketidentität bereits abgeschlossen.");
        // Explicit replay of the SAME immutable recipe after an offline
        // source comes back must first reactivate its durable journal row.
        // Otherwise the executor's isCurrent guard rejects "deferred" and
        // silently cancels this legitimate resume before its first step.
        if (record.State == "deferred")
            record = journal.RestartDeferred(package.Key) ??
                throw new InvalidOperationException("Zurückgestelltes Paket konnte nicht aktiviert werden.");
        NotifyTaskAccepted();
        package.RestoreCursor(record.CompletedSteps);
        return TrackDurableCompletion(QueueDurableExisting(package, record, cancellationToken), record.Key);
    }

    // Two distinct milestones: acceptance is complete only after the journal
    // transaction commits; the returned inner task observes the actual job.
    // WPF can await admission without blocking its dispatcher. Keep the
    // existing journal, queue order and recovery path; never enqueue twice.
    private readonly object _durableAdmissionGate=new();
    private Task _durableAdmissionTail=Task.CompletedTask;
    private bool _durableAdmissionClosed;

    // Serialize only the short journal admission, never execution. This
    // preserves the arrival order of asynchronous admissions even while
    // SQLite is busy. No scheduler state lock is held during admission.
    private Task<Task> AdmitDurableAsync(Func<Task> accept)
    {
        lock(_durableAdmissionGate)
        {
            if(_durableAdmissionClosed)return Task.FromCanceled<Task>(new CancellationToken(true));
            var admission=_durableAdmissionTail.ContinueWith(previous=>
            {
                _=previous.Exception;
                return accept();
            },CancellationToken.None,TaskContinuationOptions.None,TaskScheduler.Default);
            _durableAdmissionTail=admission;
            return admission;
        }
    }

    public Task<Task> AdmitDurableRecipeAsync(string key, string type,
        string payload, SchedulerPriority priority,
        SchedulerWorkKind workKind = SchedulerWorkKind.Catalog,
        CancellationToken cancellationToken = default)
        => AdmitDurableAsync(()=>AcceptDurableRecipe(key,type,payload,priority,workKind,cancellationToken));

    public Task<Task> AdmitDurablePackageAsync(SchedulerTaskPackage package,string type,
        string payload,SchedulerPriority priority,
        SchedulerWorkKind workKind=SchedulerWorkKind.Catalog,CancellationToken cancellationToken=default)
        => AdmitDurableAsync(()=>AcceptDurablePackage(package,type,payload,priority,workKind,cancellationToken));

    internal Task<Task> AdmitConfirmedDeletionAsync(SchedulerTaskPackage package,string type,
        string payload,ConfirmedDeletion approval)
        => AdmitDurableAsync(()=>AcceptDurablePackage(package,type,payload,
            SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog,default,approval));

    internal Task<Task> AdmitConfirmedDeletionAsync(string key,string type,string payload,
        ConfirmedDeletion approval)
        => AdmitDurableAsync(()=>AcceptDurableRecipe(key,type,payload,
            SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog,default,approval));

    public sealed record ManualScanAdmission(bool Created,string Key,Task Completion);

    // Semantic scope lookup and durable acceptance share the existing
    // serialized boundary. No second package, cursor or completion owner.
    public async Task<ManualScanAdmission> AdmitOrPromoteManualScanAsync(
        SchedulerTaskPackage package,string payload,CancellationToken cancellationToken=default)
    {
        var scope=ManualFolderScanScope.Read(payload)??throw new InvalidDataException("Invalid manual scan scope.");
        string key=package.Key;
        bool created=false;
        var completion=await AdmitDurableAsync(()=>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var journal=_durableJournal??throw new InvalidOperationException("No durable journal.");
            var existing=journal.FindPendingManualFolderScan(scope);
            if(existing is not null&&PromoteTaskNowCore(existing.Key,true))
            {
                key=existing.Key;
                PCasaDiagnostics.WriteMessage("Scheduler.ManualScanReused",$"Key={key}; State={existing.State}; Scope={scope.Directory}");
                return ReactivatePromotedScanAsync(key);
            }
            // A pending first-import worker owns the entire recursive root,
            // not just the current directory shown in Taskmanager. Promote
            // that obligation for a covered child instead of preempting it
            // with another scan. Exact whole-root requests also reuse a
            // not-yet-dispatched first import.
            var folders=new FolderRepository(_sessionAcceptanceDatabase!);
            var first=folders.GetPendingFirstImportQueue().FirstOrDefault(row=>
                row.FolderId==scope.RootId&&FolderExclusionRules.IsAtOrBelow(scope.Directory,row.Directory));
            if(first is not null)
            {
                var initialKey=$"initial:{first.FolderId}";
                bool alreadyScheduled;
                lock(_gate)alreadyScheduled=_pending.Concat(_runningWork).Any(item=>item.Key==initialKey);
                var wholeRoot=scope.AcknowledgeTargetedPending&&string.Equals(
                    FolderExclusionRules.Normalize(first.Directory),scope.Directory,StringComparison.OrdinalIgnoreCase);
                if((wholeRoot||alreadyScheduled&&!first.Paused)&&PromoteTaskNowCore(initialKey,false,first.FolderId))
                {
                    key=initialKey;
                    if(first.Paused)folders.SetPendingFirstImportPaused(first.FolderId,false);
                    NotifyTaskAccepted();
                    return Task.CompletedTask;
                }
            }
            created=true;
            return AcceptDurablePackage(package,ManualFolderScanScope.RecipeType,payload,
                SchedulerPriority.ManualAction,SchedulerWorkKind.CatalogScan,cancellationToken);
        }).ConfigureAwait(false);
        return new(created,key,completion);
    }

    // The parent worker has completed the whole recursive scope. Only
    // older covered scan requests can now be retired; a failed/aborted
    // parent leaves the original child obligations and receipts intact.
    public async Task RetireCoveredManualScansAsync(string parentKey,long rootId,string directory,bool acknowledge)
    {
        if(_durableJournal is not { } journal)return;
        foreach(var key in journal.EarlierCoveredManualScans(parentKey,rootId,directory,acknowledge))
        {
            // The parent owns the catalog executor, so no child scan may
            // be executing concurrently. Do not start a parallel cancel.
            lock(_gate)if(_runningWork.Any(item=>item.Key==key))continue;
            try
            {
                if(await DeleteDurableTaskAsync(key).ConfigureAwait(false))
                    PCasaDiagnostics.WriteMessage("Scheduler.ManualScanCovered",$"Key={key}; Parent={parentKey}");
            }
            catch(Exception ex){PCasaDiagnostics.Write("Scheduler.ManualScanCoverage",ex);}
        }
    }

    private async Task ReactivatePromotedScanAsync(string key)
    {
        var journal=_durableJournal!;
        var record=journal.Pending().FirstOrDefault(row=>row.Key==key);
        if(record?.State is not ("paused" or "deferred"))return;
        Task? previous;
        lock(_gate)_durableActiveTasks.TryGetValue(key,out previous);
        if(previous is not null)
        {
            try{await previous.ConfigureAwait(false);}
            catch(OperationCanceledException){}
            catch(Exception ex){PCasaDiagnostics.Write("Scheduler.ManualScanResumeSettlement",ex);}
        }
        if(_shutdown.IsCancellationRequested||_gracefulShutdownRequested)return;
        record=journal.Pending().FirstOrDefault(row=>row.Key==key);
        if(record?.State=="paused")ResumeDurableTask(key);
        else if(record?.State=="deferred")RetryDurableTask(key);
        NotifyTaskViewChanged();
    }

    internal sealed record PreparedDurableRecipe(string Key,string Type,string Payload,
        SchedulerPriority Priority,SchedulerWorkKind WorkKind);

    // Preparation, duplicate check and journal admission share one ordered
    // boundary. Presentation callbacks and execution are outside it.
    internal async Task EnqueuePreparedDurableRecipeAsync(Func<PreparedDurableRecipe?> prepare,
        Action<string,Task>? accepted,CancellationToken cancellationToken=default)
    {
        string? key=null;
        var completion=await AdmitDurableAsync(()=>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request=prepare();
            if(request is null)return Task.CompletedTask;
            var task=AcceptDurableRecipe(request.Key,request.Type,request.Payload,
                request.Priority,request.WorkKind,cancellationToken);
            key=request.Key;
            return task;
        }).ConfigureAwait(false);
        if(key is not null)accepted?.Invoke(key,completion);
        await completion.ConfigureAwait(false);
    }

    // Register immutable intent synchronously. Building thousands of GPS
    // file steps happens AFTER the journal commit, off the WPF click thread.
    // A crash in between is handled by the normal durable recovery factory.
    // This only prepares a recipe: the ONE scheduler still dispatches and
    // executes every file step through its existing lanes and checkpoints.
    public Task EnqueueDurableRecipeAsync(string key, string type,
        string payload, SchedulerPriority priority,
        SchedulerWorkKind workKind = SchedulerWorkKind.Catalog,
        CancellationToken cancellationToken = default)
        => AdmitDurableRecipeAsync(key,type,payload,priority,workKind,cancellationToken).GetAwaiter().GetResult();

    private Task AcceptDurableRecipe(string key, string type,
        string payload, SchedulerPriority priority,
        SchedulerWorkKind workKind,CancellationToken cancellationToken,
        ConfirmedDeletion? approval=null)
    {
        RequireDeletionApproval(key,type,payload,approval);
        var journal = _durableJournal ??
            throw new InvalidOperationException("Paketjournal nicht aktiviert.");
        if (!_packageFactories.TryGetValue(type, out var factory))
            throw new InvalidOperationException(
                "Pakettyp ohne Wiederherstellungsfabrik: " + type);
        var record = journal.Put(key, type, payload, priority, workKind);
        LogDeletionAdmission(key,type);
        if (record.State is "completed" or "failed" or "canceled")
            throw new InvalidOperationException("Paketidentität bereits abgeschlossen.");
        NotifyTaskAccepted();
        var completion = Task.Run(async () =>
        {
            SchedulerTaskPackage package;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                package = factory(record.Key, record.Payload);
                package.RestoreCursor(record.CompletedSteps);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The executor records execution failures and their cursor.
                // This boundary owns only recipe construction errors.
                SettleDurableFailure(record,record.CompletedSteps,ex,manualOnly:true);
                NotifyTaskViewChanged();
                throw;
            }
            await QueueDurableExisting(package, record, cancellationToken)
                .ConfigureAwait(false);
        }, CancellationToken.None);
        return TrackDurableCompletion(completion, key);
    }

    // Durable ledger commits are part of scheduler shutdown, not detached
    // fire-and-forget continuations that outlive the database owner.
    private Task TrackDurableCompletion(Task completion, string key)
    {
        lock (_gate)
        {
            _durableCompletions.Add(completion);
            _durableActiveTasks[key] = completion;
        }
        _ = completion.ContinueWith(task =>
        {
            // Observe exceptions, but retain the original Task for callers.
            _ = task.Exception;
            lock (_gate)
            {
                _durableCompletions.Remove(task);
                if (_durableActiveTasks.TryGetValue(key, out var current) &&
                    ReferenceEquals(current, task))
                    _durableActiveTasks.Remove(key);
                WakePendingWorkersUnsafe();
            }
            NotifyTaskViewChanged();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return completion;
    }

    private async Task QueueDurableExisting(SchedulerTaskPackage package,
        DurablePackageRecord record, CancellationToken cancellationToken = default)
    {
        var journal = _durableJournal!;
        package.OnStepCompleted = step =>
        {
            journal.SetState(record.Key, "running", step);
            // Change rank only AFTER the local intent and cursor are durable.
            // Yield the SAME owner at this exact boundary.
            var rank = DurablePackageRecord.PriorityAt(record.Type, record.Priority, step);
            var kind = DurablePackageRecord.WorkKindAt(record.Type, record.WorkKind, step);
            if ((rank != DurablePackageRecord.PriorityAt(record.Type, record.Priority, step - 1) ||
                 kind != DurablePackageRecord.WorkKindAt(record.Type, record.WorkKind, step - 1)) &&
                ChangePhaseAtCheckpoint(record.Key, rank, kind))
                throw new OperationCanceledException("Scheduler phase checkpoint");
        };
        package.ShouldYieldAfterStep = () => _gracefulShutdownRequested;
        try
        {
            // A user may pause immediately after the durable INSERT, before
            // the asynchronous recipe factory has finished constructing.
            // Never admit that paused identity as fresh runnable work.
            if (journal.Pending().Any(p => p.Key == record.Key && p.State == "paused"))
                return;
            // Durable identity/priority come only from the journal; never
            // substitute a default background priority on restart.
            await EnqueuePackageAsync(package, record.ExecutionPriority,
                cancellationToken, workKind: record.ExecutionWorkKind,
                queueOrder: record.QueueOrder,
                isCurrent: () => journal.Pending().Any(item =>
                    item.Key == record.Key &&
                    item.State is "queued" or "running"),
                durableJob: true).ConfigureAwait(false);
            // Recovery may originate from the WPF dispatcher. Journal state
            // must be committed by the scheduler continuation even if the
            // UI thread is blocked or the process is beginning to close.
            journal.SetState(record.Key, "completed", package.CompletedSteps);
            CompleteTaskPromotion(record.Key);
        }
        catch (OperationCanceledException)
        {
            // Shutdown is a yield, user cancellation is final. Never
            // resurrect a deliberately canceled destructive operation.
            var endingSession = _shutdown.IsCancellationRequested || _gracefulShutdownRequested;
            journal.SetState(record.Key,
                endingSession
                    ? "queued"
                    : (record.Type is "folder-move-v1" or "folder-copy-v2")||journal.Pending().Any(p => p.Key == record.Key && p.State == "paused")
                        ? "paused" : "canceled",
                package.CompletedSteps);
            if(endingSession)
                PCasaDiagnostics.WriteMessage("Scheduler.ShutdownCheckpoint",
                    $"Key={record.Key}; Type={record.Type}; Step={package.CompletedSteps}");
            throw;
        }
        catch (DurablePackageRetryException ex)
        {
            PCasaDiagnostics.WriteMessage("Scheduler.Deferred",
                $"Key={record.Key}; Type={record.Type}; Step={package.CompletedSteps}; {ex.Message}");
            // The original priority and cursor survive. An offline source
            // cannot block every subsequent scheduler job until app restart.
            journal.Defer(record.Key, package.CompletedSteps, ex.Message);
            throw;
        }
        catch (Exception ex) when (!IsSessionImageSave(record.Type)&&SourceAvailabilityGate.IsTemporaryFileLock(ex))
        {
            // Preserve the same identity and cursor. The existing timer
            // reactivates the task; the executor is free for other work.
            journal.Defer(record.Key,package.CompletedSteps,ex.Message);
            PCasaDiagnostics.Write("Scheduler.FileLockDeferred:"+record.Key,ex);
            throw new DurablePackageRetryException(ex.Message,ex);
        }
        catch (Exception ex)
        {
            SettleDurableFailure(record,package.CompletedSteps,ex,
                manualOnly:!SourceAvailabilityGate.IsTransientNetworkError(ex));
            throw;
        }
        finally
        {
            // A background worker may have consumed its wakeup while the
            // P0 journal record was still "running". Recheck its durable
            // state after the final checkpoint, without any second queue.
            if (!_shutdown.IsCancellationRequested)
                WakeDeferredAutomaticWork();
            // The worker already announced its final state, but the durable
            // journal commits completion/defer only in this continuation.
            // Notify after that commit so the task view never stays stale.
            NotifyTaskViewChanged();
        }
    }

    private static bool IsSessionImageSave(string type)=>type is "image-edit-v1" or "image-edit-v2";

    private void SettleDurableFailure(DurablePackageRecord record,int completed,Exception error,bool manualOnly)
    {
        var journal=_durableJournal!;
        // A failed manual pixel save ends in the journal before the UI
        // receives the exception. Both generations use the same policy.
        // Explicit dependency waits and post-publication recovery arrive
        // through DurablePackageRetryException, not this terminal boundary.
        var current=journal.Pending().FirstOrDefault(row=>row.Key==record.Key)??record;
        if(manualOnly&&DurablePackageJournal.CanRetireImageFailure(current,completed))
        {
            journal.SetState(record.Key,"failed",completed,error.Message);
            PCasaDiagnostics.Write("Scheduler.ImageEditFailed:"+record.Key,error);
            CompleteTaskPromotion(record.Key);
        }
        else
        {
            PCasaDiagnostics.Write("Scheduler.PackageDeferred:"+record.Key,error);
            journal.Defer(record.Key,completed,error.Message,manualOnly:manualOnly);
        }
    }

    private bool ChangePhaseAtCheckpoint(string key, SchedulerPriority rank, SchedulerWorkKind kind)
    {
        lock (_gate)
        {
            var item = _runningWork.FirstOrDefault(work => work.Key == key);
            if (item is null || item.UserCancellation.IsCancellationRequested)
                return false;
            var nextRank=_userPriorityOverrides.GetValueOrDefault(key,rank);
            if(item.Priority==nextRank&&item.Kind==kind)return false;
            item.Priority = nextRank;
            item.Kind = kind;
            item.YieldRequested = true;
            SetStateUnsafe(item, SchedulerJobState.YieldRequested);
            SignalController();
            return true;
        }
    }

    private void WakeDeferredAutomaticWork()
    {
        lock (_gate)
        {
            if (!_disposed) WakePendingWorkersUnsafe();
        }
    }

    private static int ExecutorFor(SchedulerPriority priority, SchedulerWorkKind kind)
        => kind switch
        {
            SchedulerWorkKind.ViewerRead => ExecutorViewer,
            SchedulerWorkKind.ExternalStaging => ExecutorExternalStaging,
            SchedulerWorkKind.BrowseRead => ExecutorGalleryRead,
            SchedulerWorkKind.CatalogRead => ExecutorCatalogRead,
            SchedulerWorkKind.FacePreviewRead => ExecutorInteractiveSourceProbe,
            SchedulerWorkKind.MonitorProbe => ExecutorSourceProbe,
            SchedulerWorkKind.ThumbnailRead => ExecutorThumbnail,
            SchedulerWorkKind.SourceProbe => priority switch
            {
                SchedulerPriority.ManualAction => ExecutorManualSourceProbe,
                SchedulerPriority.Interactive => ExecutorInteractiveSourceProbe,
                _ => ExecutorSourceProbe
            },
            _ => ExecutorCatalog
        };

    // Preserve existing interaction semantics without letting an execution
    // class determine priority or whether a catalog owner may run.
    private static bool IsBulkWork(WorkItem item) =>
        item.Kind == SchedulerWorkKind.InitialImport ||
        (item.Kind is SchedulerWorkKind.Catalog or SchedulerWorkKind.CatalogScan &&
         item.Priority >= SchedulerPriority.UserAction);

    private bool IsBlockedByInteraction(WorkItem item)
    {
        var bulk = IsBulkWork(item) ||
            (item.Kind == SchedulerWorkKind.SourceProbe &&
             item.Priority >= SchedulerPriority.UserAction) ||
            item.Kind == SchedulerWorkKind.MonitorProbe;
        return (_nativeDragInteractionCount > 0 && bulk) ||
               (_externalEditInteractionCount > 0 && bulk);
    }

    private static bool WaitsForRestoredOrder(WorkItem item) =>
        item.Kind == SchedulerWorkKind.DatabaseBackup ||
        (item.Priority == SchedulerPriority.ManualAction &&
         item.Kind is SchedulerWorkKind.Catalog or SchedulerWorkKind.CatalogScan
             or SchedulerWorkKind.InitialImport or SchedulerWorkKind.SourceProbe or SchedulerWorkKind.LocalFaceDecision);

    private bool HasManualSourceProbeUnsafe()
        => _runningWork.Any(item => item.ExecutionClass == ExecutorManualSourceProbe) ||
            _pending.Any(item => item.Kind == SchedulerWorkKind.SourceProbe &&
                item.Priority == SchedulerPriority.ManualAction &&
                !item.CancellationToken.IsCancellationRequested && !item.UserCancellation.IsCancellationRequested);

    // A package is an open-ended sequence of reusable steps. It keeps its
    // cursor when a newer manual package interrupts it, and preserves the
    // SAME scheduler identity and priority through indexing and publication.
    public Task EnqueuePackageAsync(SchedulerTaskPackage package,
        SchedulerPriority priority, CancellationToken cancellationToken = default,
        SchedulerWorkKind workKind = SchedulerWorkKind.Catalog,
        long? queueOrder = null, Func<bool>? isCurrent = null,
        bool durableJob = false)
    {
        ArgumentNullException.ThrowIfNull(package);
        return EnqueueAsync(package.Key, priority, package.ExecuteAsync,
            isCurrent: isCurrent, cancellationToken: cancellationToken,
            workKind: workKind, queueOrder: queueOrder, durableJob: durableJob,
            fixedLocalScope: package.FixedLocalScope);
    }

    // A dismissed read-only projection must leave no queued scheduler work.
    // The owner cancels its token first; a worker already blocked in native
    // filesystem I/O cannot be forcibly aborted and finishes at its next
    // cancellation boundary. Queued work, however, is retired immediately.
    public void CancelPending(string key, SchedulerWorkKind kind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        lock (_gate)
        {
            for (var index = _pending.Count - 1; index >= 0; index--)
            {
                var item = _pending[index];
                if (item.Kind != kind ||
                    !string.Equals(item.Key, key, StringComparison.Ordinal))
                    continue;
                _pending.RemoveAt(index);
                SetStateUnsafe(item, SchedulerJobState.Canceled);
                item.Completion.TrySetCanceled();
                WakePendingWorkersUnsafe();
            }
        }
    }

    // One-click cancellation for a session-only file operation. An already
    // executing original-file mutation is allowed to finish its atomic
    // boundary before the caller removes it from the exit review.
    public async Task<bool> CancelActiveTaskAsync(string key)
    {
        WorkItem? affected = null;
        Task? completion = null;
        Task? cancellation = null;
        bool dismissedFailure = false;
        lock (_gate)
        {
            var waiting = _pending.FirstOrDefault(item => item.Key == key);
            if (waiting is not null)
            {
                affected = waiting;
                _pending.Remove(waiting);
                SetStateUnsafe(waiting, SchedulerJobState.Canceled);
                waiting.Completion.TrySetCanceled();
                WakePendingWorkersUnsafe();
            }
            else if (_runningWork.FirstOrDefault(item => item.Key == key) is { } executing)
            {
                affected = executing;
                completion = executing.Completion.Task;
                // Mark cancellation before a yielded worker can requeue.
                cancellation = executing.UserCancellation.CancelAsync();
            }
            else
            {
                var index = _history.FindLastIndex(job => job.Key == key &&
                    job.State == SchedulerJobState.Failed);
                if (index >= 0)
                {
                    _history.RemoveAt(index);
                    dismissedFailure = true;
                }
            }
        }
        if (dismissedFailure) { NotifyTaskViewChanged(); return true; }
        if (affected is null) return false;
        if (completion is null) PublishState(affected);
        else
        {
            await cancellation!;
            try { await completion; }
            catch (OperationCanceledException) { }
            catch (Exception ex) { PCasaDiagnostics.Write("Taskmanager.CancelSettled", ex); }
        }
        NotifyTaskViewChanged();
        return true;
    }

    public bool IsSessionTask(string key)
    {
        lock (_gate) return _pending.Concat(_runningWork).Any(item =>
            item.Key == key && item.SessionWrite) ||
            _history.Any(job => job.Key == key && job.SessionWrite && job.State == SchedulerJobState.Failed);
    }

    public bool CanPauseSessionTask(string key)
    {
        lock (_gate) return _pending.Any(x => x.Key == key && x.SessionWrite) ||
            _runningWork.Any(x => x.Key == key && x.SessionWrite && x.ResumableSession);
    }

    public bool SetSessionTaskPaused(string key, bool paused)
    {
        WorkItem? item;
        lock (_gate)
        {
            item = _pending.Concat(_runningWork).FirstOrDefault(x => x.Key == key && x.SessionWrite);
            if (item is null || (paused && _runningWork.Contains(item) && !item.ResumableSession))
                return false;
            item.Paused = paused;
            SetStateUnsafe(item, _runningWork.Contains(item)
                ? item.YieldRequested ? SchedulerJobState.YieldRequested : SchedulerJobState.Running
                : SchedulerJobState.Queued);
            SignalController();
        }
        PublishState(item);
        return true;
    }

    // A deferred durable record can remain queued in SQLite after its
    // last in-memory executor has failed. Only the scheduler may determine
    // whether a live execution for that identity still exists.
    public bool HasLiveExecution(string key)
    {
        lock (_gate)
            return _pending.Any(item => item.Key == key) ||
                _runningWork.Any(item => item.Key == key);
    }

    // The currently executing parent is available only inside its async
    // execution scope. It does not create another scheduler task.
    public string? CurrentPackageKey => _currentPackage.Value?.Key;

    // A shared asynchronous operation can have been queued by an earlier
    // caller before a higher-priority package begins awaiting it. Inherit
    // the waiting package's rank for its existing technical steps, too.
    // This only updates parentage in the ONE scheduler list; no new job,
    // cancellation or parallel queue is created.
    public void AttachDependentWorkToPackage(string packageKey,
        params string[] technicalKeyPrefixes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageKey);
        lock (_gate)
        {
            var parent = _runningWork.FirstOrDefault(item =>
                string.Equals(item.Key, packageKey, StringComparison.Ordinal));
            if (parent is null)
                throw new InvalidOperationException(
                    "Dependent work has no running owning package: " + packageKey);
            foreach (var item in _pending.Concat(_runningWork))
            {
                if (ReferenceEquals(item, parent) ||
                    !technicalKeyPrefixes.Any(prefix =>
                        item.Key.StartsWith(prefix, StringComparison.Ordinal)))
                    continue;
                item.Parent = parent;
            }
            SignalController();
        }
    }

    // Restores a durable package's execution context across UI Dispatcher
    // boundaries. The nested work remains a STEP of the running package,
    // never an independently ranked P1 task. The scope flows across await.
    public async Task ExecuteDependentStepAsync(string packageKey, Func<Task> operation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageKey);
        ArgumentNullException.ThrowIfNull(operation);
        WorkItem? parent;
        lock (_gate)
            parent = _runningWork.FirstOrDefault(item =>
                string.Equals(item.Key, packageKey, StringComparison.Ordinal));
        if (parent is null)
            throw new InvalidOperationException(
                "Dependent scheduler step has no running owning package: " + packageKey);
        var previous = _currentPackage.Value;
        _currentPackage.Value = parent;
        try { await operation().ConfigureAwait(true); }
        finally { _currentPackage.Value = previous; }
    }

    // Typed scheduler results use exactly the same queue, priority,
    // cancellation and lifetime bookkeeping as catalog mutations.
    public async Task<TResult> RunAsync<TResult>(
        string key, SchedulerPriority priority,
        Func<CancellationToken, TResult> operation,
        Func<bool>? isCurrent = null,
        CancellationToken cancellationToken = default,
        SchedulerWorkKind workKind = SchedulerWorkKind.CatalogRead,
        string? parentKey = null)
    {
        TResult? result = default;
        await EnqueueAsync(key, priority,
            token =>
            {
                token.ThrowIfCancellationRequested();
                result = operation(token);
                return Task.CompletedTask;
            }, isCurrent, cancellationToken, workKind, parentKey: parentKey);
        return result!;
    }

    // No new retry queue: activate the same durable recipe through the
    // scheduler's existing factory and completion observer.
    public bool RetryDurableTask(string key)
    {
        var journal = _durableJournal ?? throw new InvalidOperationException("Kein Paketjournal.");
        var record = journal.Pending().FirstOrDefault(item => item.Key == key);
        if (record is null || record.State != "deferred") return false;
        if (!_packageFactories.TryGetValue(record.Type, out var factory))
            throw new InvalidOperationException("Wiederherstellungsrezept fehlt.");
        var package = factory(record.Key, record.Payload);
        package.RestoreCursor(record.CompletedSteps);
        var activated = journal.RestartDeferred(key);
        if (activated is null) return false;
        var task = TrackDurableCompletion(QueueDurableExisting(package, activated), key);
        try { _durableRestoreObserver?.Invoke(key, task); }
        catch (Exception ex) { PCasaDiagnostics.Write("Taskmanager.RetryObserver", ex); }
        return true;
    }

    // The controller commits PAUSED before requesting cooperative worker
    // cancellation. The journal preserves the original cursor and priority.
    public async Task<bool> PauseDurableTaskAsync(string key, bool waitForSettlement = true)
    {
        var journal = _durableJournal ??
            throw new InvalidOperationException("Kein Paketjournal.");
        // Persist the hold without waiting for SQLite on Dispatcher or
        // inside _gate. A newly dispatched worker rechecks the journal;
        // capture and cancel any owner that did start in the meantime.
        if (!await Task.Run(()=>journal.Pause(key)).ConfigureAwait(false))return false;
        WorkItem? executing;
        Task? lifetime;
        lock (_gate)
        {
            var waiting = _pending.FirstOrDefault(item => item.Key == key);
            if (waiting is not null)
            {
                _pending.Remove(waiting);
                SetStateUnsafe(waiting, SchedulerJobState.Canceled);
                waiting.Completion.TrySetCanceled();
                WakePendingWorkersUnsafe();
            }
            executing = _runningWork.FirstOrDefault(item => item.Key == key);
            _durableActiveTasks.TryGetValue(key, out lifetime);
        }
        if (executing is not null)
        {
            // Atomic original-file writes finish at their existing safe
            // cancellation boundary, never midway through an EXIF update.
            try
            {
                var cancellation = executing.UserCancellation.CancelAsync();
                if (waitForSettlement) await cancellation.ConfigureAwait(false);
                else _ = cancellation.ContinueWith(task =>
                    PCasaDiagnostics.Write("Taskmanager.PauseRequest", task.Exception!),
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
            }
            catch (ObjectDisposedException) { }
        }
        if (waitForSettlement && lifetime is not null)
        {
            try { await lifetime.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                // A concurrent IO failure may have been reported, but the
                // explicit PAUSED journal marker still owns this task.
                PCasaDiagnostics.Write("Taskmanager.PauseSettled", ex);
            }
        }
        NotifyTaskViewChanged();
        return true;
    }

    // Resume reconstructs the SAME recipe using the persisted step cursor.
    // It cannot run alongside a still-active worker. A requested hold is
    // visible immediately; resume only becomes eligible after settlement.
    public bool IsDurableTaskSettling(string key)
    {
        lock (_gate)
            return _durableActiveTasks.TryGetValue(key, out var task) && !task.IsCompleted;
    }

    public bool ResumeDurableTask(string key)
    {
        var journal = _durableJournal ??
            throw new InvalidOperationException("Kein Paketjournal.");
        lock (_gate)
        {
            if (_cancelingDurableKeys.Contains(key)) return false;
            if (_durableActiveTasks.TryGetValue(key, out var previous))
            {
                if (!previous.IsCompleted)
                    return false; // previous worker still settling
                _durableActiveTasks.Remove(key);
            }
        }
        var record = journal.Pending().FirstOrDefault(row =>
            row.Key == key && row.State == "paused");
        if (record is null) return false;
        if (!_packageFactories.TryGetValue(record.Type, out var factory))
            throw new InvalidOperationException("Wiederherstellungsrezept fehlt.");
        var package = factory(record.Key, record.Payload);
        package.RestoreCursor(record.CompletedSteps);
        var resumed = journal.ResumePaused(key);
        if (resumed is null) return false;
        var task = TrackDurableCompletion(QueueDurableExisting(package, resumed), key);
        try { _durableRestoreObserver?.Invoke(key, task); }
        catch (Exception ex) { PCasaDiagnostics.Write("Taskmanager.ResumeObserver", ex); }
        NotifyTaskViewChanged();
        return true;
    }

    private static bool ProgressiveCopyStarted(DurablePackageRecord record)
    {
        if(record.CompletedSteps>0)return true;
        using var payload=JsonDocument.Parse(record.Payload);
        return payload.RootElement.TryGetProperty("Started",out var started)&&started.ValueKind==JsonValueKind.True;
    }

    // Called after an explicit filesystem deletion. The job being deleted
    // must target that subtree, not merely read from it. Never touch files
    // here; discard only a manifest whose target and staging root are gone.
    public async Task RetireRemovedFolderCopiesAsync(string removed)
    {
        if(_durableJournal is not { } journal)return;
        foreach(var row in journal.Pending().Where(item=>item.Type=="folder-copy-v2"))
        {
            try
            {
                using var payload=JsonDocument.Parse(row.Payload);
                if(!payload.RootElement.TryGetProperty("Target",out var field)||
                    field.GetString() is not string target||
                    !FolderExclusionRules.IsAtOrBelow(target,removed)||
                    !FolderTreeCopyService.ProgressiveTargetRemoved(target,row.Key))continue;
                if(await DeleteDurableTaskAsync(row.Key).ConfigureAwait(false))
                    PCasaDiagnostics.WriteMessage("Folder.CopyRetired",$"Key={row.Key}; Target={target}; Reason=ExplicitDeletion");
            }
            catch(Exception ex)
            {
                // A competing/ambiguous transfer retains its original
                // receipt; its worker will fail safely rather than recreate.
                PCasaDiagnostics.Write("Folder.CopyRetirement",ex);
            }
        }
    }

    private async Task<bool> CancelFolderTransferAsync(string key,DurablePackageJournal journal)
    {
        lock(_gate) if(!_cancelingDurableKeys.Add(key))return false;
        try
        {
            var current=journal.Pending().FirstOrDefault(row=>row.Key==key);
            if(current is null)return false;
            if(current.State!="paused")
                await PauseDurableTaskAsync(key).ConfigureAwait(false);
            else
            {
                Task? settling;
                lock(_gate) _durableActiveTasks.TryGetValue(key,out settling);
                if(settling is not null)
                    try{await settling.ConfigureAwait(false);}catch(Exception ex)
                    {PCasaDiagnostics.Write("Folder.CopyCancelSettled",ex);}
            }
            current=journal.Pending().FirstOrDefault(row=>row.Key==key);
            if(current is null)return false;
            if(current.State!="paused")return false;
            if(current.Type=="folder-move-v1")
            {
                var reconcile=ReconcileCanceledFolderMove??throw new InvalidOperationException("Folder move cancellation is unavailable.");
                if(!await Task.Run(()=>{reconcile(current);return journal.CancelFolderMove(key);}).ConfigureAwait(false))
                    return false;
                CompleteTaskPromotion(key);
                return true;
            }
            if(!await Task.Run(()=>journal.Cancel(key)).ConfigureAwait(false))return false;
            // A completed copy remains in place. Only its owned root marker
            // may be retired; an offline share does not revive the job.
            if(ProgressiveCopyStarted(current))
            {
                try
                {
                    using var payload=JsonDocument.Parse(current.Payload);
                    if(payload.RootElement.TryGetProperty("Target",out var field)&&
                        field.GetString() is string target&&!FolderTreeCopyService.ProgressiveTargetRemoved(target,key))
                        await Task.Run(()=>FolderTreeCopyService.FinishProgressiveTarget(target,key)).ConfigureAwait(false);
                }
                catch(Exception ex){PCasaDiagnostics.Write("Folder.CopyCancelMarker",ex);}
            }
            CompleteTaskPromotion(key);
            return true;
        }
        finally
        {
            lock(_gate){_cancelingDurableKeys.Remove(key);WakePendingWorkersUnsafe();}
            NotifyTaskViewChanged();
        }
    }

    public async Task<bool> DeleteDurableTaskAsync(string key)
    {
        var journal = _durableJournal ?? throw new InvalidOperationException("Kein Paketjournal.");
        var record = journal.Pending().FirstOrDefault(item => item.Key == key);
        if (record is null) return false;
         if (record.Type == "tag-edit-v2")
        {
            // Stop all catalog owners at a safe boundary before removing
            // these revisions. Another tag job can coalesce pending edits
            // for the same image; it must not race this transaction.
            using var hold = await AcquireMaintenancePauseAsync().ConfigureAwait(false);
            var current = journal.Pending().FirstOrDefault(item => item.Key == key);
            if (current is null) return false;
            if (current.State != "paused" &&
                !await PauseDurableTaskAsync(key).ConfigureAwait(false))
                return false;
            var canceled = await Task.Run(() => journal.CancelOwnedTagEdits(key))
                .ConfigureAwait(false);
            if (canceled) CompleteTaskPromotion(key);
            NotifyTaskViewChanged();
            return canceled;
        }
        // Legacy and recovery recipes have no exclusive tag ownership.
        // Tag intents are already mirrored into the displayed catalog.
        // Silently canceling them after the first SQLite step would leave
        // pending_tag_edits and wrong keywords. The existing error/discard
        // path must first reconcile those originals, including offline NAS.
        if (record.Type == FaceDecisionCommitter.TagWriteRecipeType ||
            record.Type.StartsWith("tag-", StringComparison.Ordinal) &&
            (record.CompletedSteps > 0 || record.State == "running" ||
             record.Type.StartsWith("tag-recovery-", StringComparison.Ordinal)))
            throw new InvalidOperationException(
                "Dieser Tag-Auftrag enthält bereits vorgemerkte Änderungen. " +
                "Er darf erst nach deren sicherem Abgleich oder Verwerfen gelöscht werden.");
        if(record.Type is "folder-copy-v2" or "folder-move-v1")
            return await CancelFolderTransferAsync(key,journal).ConfigureAwait(false);
        WorkItem? running;
        Task? completion;
        lock (_gate)
        {
            // The first tag step can be staging SQLite intents while its
            // durable cursor still reads zero. Do not cancel in that gap.
            running = _runningWork.FirstOrDefault(item => item.Key == key);
            if (record.Type.StartsWith("tag-", StringComparison.Ordinal) &&
                running is not null && IsCatalogMutation(running))
                throw new InvalidOperationException(
                    "Ein laufender Tag-Schreibauftrag kann erst nach sicherem " +
                    "Abgleich der vorgemerkten Änderungen entfernt werden.");
            completion = running?.Completion.Task;
            if(running is null&&!_cancelingDurableKeys.Add(key))return false;
        }
        if(running is null)
        {
            // No executor can start this key until the durable decision is
            // settled. Re-read the cursor and protected relocation intent,
            // not the old snapshot, after reserving that dispatch identity.
            try
            {
                var canceled=await Task.Run(()=>
                {
                    var current=journal.Pending().FirstOrDefault(row=>row.Key==key);
                    if(current is null)return false;
                    if(current.Type.StartsWith("tag-",StringComparison.Ordinal)&&
                       (current.CompletedSteps>0||current.State=="running"||
                        current.Type.StartsWith("tag-recovery-",StringComparison.Ordinal)))
                        throw new InvalidOperationException(
                            "Dieser Tag-Auftrag enthält bereits vorgemerkte Änderungen.");
                    return journal.Cancel(key);
                }).ConfigureAwait(false);
                if(canceled)
                {
                    lock(_gate)
                    {
                        foreach(var waiting in _pending.Where(item=>item.Key==key).ToArray())
                        {
                            _pending.Remove(waiting);
                            SetStateUnsafe(waiting,SchedulerJobState.Canceled);
                            waiting.Completion.TrySetCanceled();
                        }
                    }
                    CompleteTaskPromotion(key);
                }
                return canceled;
            }
            finally
            {
                lock(_gate)
                {
                    _cancelingDurableKeys.Remove(key);
                    WakePendingWorkersUnsafe();
                }
                NotifyTaskViewChanged();
            }
        }
        // Cooperative cancellation respects a file's atomic write/commit
        // boundary. Only once the worker exits may the journal record cancel.
        var settlement=ActiveDurableCompletion(key);
        await running.UserCancellation.CancelAsync();
        try { await completion!; }
        catch (OperationCanceledException) { }
        catch (Exception ex) { PCasaDiagnostics.Write("Scheduler.DeleteFailedWorker",ex); }
        if(settlement is not null)
        {
            try{await settlement.ConfigureAwait(false);}
            catch(OperationCanceledException){}
            catch(Exception ex){PCasaDiagnostics.Write("Scheduler.DeleteFailedSettlement",ex);}
        }
        // Completion is signaled just before the worker's finally removes
        // its ownership. Do not race the failure's journal continuation or
        // silently leave a newly deferred error behind in the task manager.
        while(true)
        {
            lock(_gate)if(!_runningWork.Contains(running))break;
            await Task.Delay(10).ConfigureAwait(false);
        }
        return !journal.Pending().Any(row=>row.Key==key)||
            await DeleteDurableTaskAsync(key).ConfigureAwait(false);
    }

    // Presentation may attach to a restored request without enqueuing it.
    public Task? ActiveDurableCompletion(string key)
    {
        lock(_gate)return _durableActiveTasks.GetValueOrDefault(key);
    }

    public IReadOnlyList<SchedulerJobSnapshot> Snapshot()
    {
        lock (_gate) return _history.ToArray();
    }

    // Progress is part of the SAME scheduler snapshot as priority/status.
    // Presenters observe this event; they never create a second task state.
    public event Action<SchedulerJobSnapshot>? ProgressChanged;

    public void ReportProgress(string key, string phase, int processed,
        int total, string? currentPath = null, GalleryTransferOutcome? transferOutcome = null)
    {
        SchedulerJobSnapshot? snapshot;
        var publish = false;
        lock (_gate)
        {
            var index = _history.FindLastIndex(x =>
                x.Key == key && x.State is SchedulerJobState.Running or
                    SchedulerJobState.YieldRequested);
            if (index < 0) return;
            var previous = _history[index];
            snapshot = previous with
            {
                Phase = phase,
                Processed = Math.Max(0, processed),
                Total = Math.Max(0, total),
                CurrentPath = currentPath,
                TransferOutcome = transferOutcome ?? previous.TransferOutcome
            };
            _history[index] = snapshot;

            var work = _runningWork.FirstOrDefault(item => item.Key == key);
            var now = Environment.TickCount64;
            // Every file updates the authoritative snapshot, but only phase
            // transitions / final counts / <=10Hz publish to WPF. A batch
            // of many thousands of files cannot flood the dispatcher.
            publish = work is null ||
                !string.Equals(previous.Phase, phase, StringComparison.Ordinal) ||
                (previous.CurrentPath is null && currentPath is { Length: > 0 }) ||
                (total>0&&processed>=total) ||
                now - work.LastProgressNoticeTick >= 100;
            if (publish && work is not null)
                work.LastProgressNoticeTick = now;
        }
        if (publish)
        {
            // Observers (including WPF) run outside _gate.
            try { ProgressChanged?.Invoke(snapshot); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
            NotifyTaskViewChanged();
        }
    }

    // A cooperative boundary in an idle maintenance job. Retain the same
    // WorkItem, completion and progress; only rotate its idle rank when a
    // runnable peer is waiting. The existing yield settlement requeues it.
    public void YieldToIdlePeer(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var item = _currentPackage.Value;
            if (item is null || item.Parent is not null || item.Priority != SchedulerPriority.Idle ||
                item.DurableJob || item.YieldSource is null || !_runningWork.Contains(item)) return;
            var peers = _pending.Where(p => p.Parent is null && p.Priority == SchedulerPriority.Idle &&
                IsCatalogMutation(p) && IsQueuedRunnableUnsafe(p)).ToArray();
            if (peers.Length == 0) return;
            var last = peers.Max(p => p.QueueOrder);
            // Ordinary idle jobs use monotonically increasing rank. Do not
            // change manual ranks or persisted durable queue assignments.
            item.QueueOrder = Math.Max(item.QueueOrder, last == long.MaxValue ? last : last + 1);
            item.YieldRequested = true;
            SetStateUnsafe(item, SchedulerJobState.YieldRequested);
        }
        throw new OperationCanceledException(token);
    }

    public Task EnqueueAsync(string key, SchedulerPriority priority,
        Func<CancellationToken, Task> operation,
        Func<bool>? isCurrent = null,
        CancellationToken cancellationToken = default,
        SchedulerWorkKind workKind = SchedulerWorkKind.Catalog,
        long? queueOrder = null, string? parentKey = null,
        bool durableJob = false, bool sessionWrite = false,
        string? sessionTitle = null, string? sessionPath = null, int sessionTotal = 0,
        bool resumableSession = false, string? fixedLocalScope = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(operation);
        // Classification is local OS metadata, not a filesystem enumeration.
        // Do not infer independence from a job name or displayed progress.
        var fixedLocal = fixedLocalScope is not null &&
            SourceAvailabilityGate.IsFixedLocalPath(fixedLocalScope);
        Task completion;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // A recipe factory may finish constructing after shutdown
            // froze dispatch. Never leave it waiting on a frozen queue.
            if (_gracefulShutdownRequested)
                return Task.FromCanceled(new CancellationToken(true));
            var identity = key;
            if (_userPriorityOverrides.TryGetValue(identity, out var selectedPriority))
                priority = selectedPriority;
            // Resolve ownership before looking for duplicates. A dependent
            // step cannot accidentally join the parent task it is awaited by.
            var requestedParent = !string.IsNullOrWhiteSpace(parentKey)
                ? _runningWork.FirstOrDefault(work => work.Key == parentKey)
                : _currentPackage.Value is { } parent && _runningWork.Contains(parent) ? parent : null;
            // Logical mutations keep one identity even through a phase/kind
            // change. Independent projections retain their existing pending-only
            // coalescing and may be superseded by a new presentation request.
            bool logicalMutation = IsCatalogMutationKind(workKind);
            var existing = _pending.Concat(logicalMutation
                    ? _runningWork : Enumerable.Empty<WorkItem>()).FirstOrDefault(x =>
                x.Key == key && ReferenceEquals(x.Parent, requestedParent) && IsLiveAdmission(x) &&
                (x.Kind == workKind || logicalMutation && IsCatalogMutation(x)));
            if (existing is not null)
            {
                if (priority < existing.Priority && _pending.Contains(existing))
                {
                    existing.Priority = priority;
                    SetStateUnsafe(existing, SchedulerJobState.Queued);
                    SignalController();
                }
                completion = existing.Completion.Task;
            }
            else
            {
                var item = new WorkItem(++_nextId, key, priority, workKind,
                    operation, isCurrent, cancellationToken)
                {
                    DurableJob = durableJob,
                    SessionWrite = sessionWrite,
                    ResumableSession = resumableSession,
                    FixedLocalOnly = fixedLocal,
                    // Ephemeral manual preflight (e.g. GPS eligibility)
                    // must never be buried behind the old durable ledger's
                    // large historical sequence values. Durable ranks remain
                    // authoritative relative to each other.
                    QueueOrder = _userDispatchOrder.TryGetValue(identity, out var acceptedRank)
                        ? acceptedRank
                        : queueOrder ?? (priority == SchedulerPriority.ManualAction
                            ? (long.MinValue / 2) - _nextId : _nextId)
                };
                // Technical catalog reads started by an executing package
                // are dependent STEPS, not independent competitors for rank.
                // Explicit owner identity survives WPF Dispatcher hops;
                // AsyncLocal alone cannot cover that asynchronous boundary.
                item.Parent = requestedParent;
                _pending.Add(item);
                _history.Add(new SchedulerJobSnapshot(item.Id, key, priority,
                    SchedulerJobState.Queued, DateTimeOffset.UtcNow, null)
                { WorkKind = workKind, SessionWrite = sessionWrite, QueueOrder = item.QueueOrder,
                    Phase = sessionTitle, CurrentPath = sessionPath, Total = sessionTotal });
                TrimHistoryUnsafe();
                SignalController();
                completion = item.Completion.Task;
            }

            if (IsIndependentWork(workKind))
                DispatchIndependentWorkUnsafe();
            else
                SignalController();
        }
        NotifyTaskViewChanged();
        return completion;
    }

    // A technical catalog read, thumbnail read or publication started by a
    // package inherits its owner's GLOBAL rank. The lane only determines
    // which bounded executor performs the step; it never creates a new task
    // competing with the package awaiting that step.
    private static WorkItem RankOwner(WorkItem item)
    {
        while (item.Parent is { } parent)
            item = parent;
        return item;
    }

    // One global ordering rule for Taskmanager moves, default priorities,
    // manual LIFO and cross-lane admission. QueueOrder is assigned once at
    // registration and updated by user reorder or cooperative idle rotation.
    private static bool Precedes(WorkItem first, WorkItem second)
    {
        var a = RankOwner(first);
        var b = RankOwner(second);
        var rank = CompareRank(a.Priority, a.QueueOrder, b.Priority, b.QueueOrder);
        return rank < 0 || (rank == 0 && a.Id < b.Id);
    }

    // Keep ownership of a protected remote original while allowing a
    // strictly independent local operation to finish. No second job identity,
    // no new queue, no abort/retry of the in-flight native mutation.
    public IDisposable? EnterRemoteOriginalStep(string path, CancellationToken token)
    {
        if (!SourceAvailabilityGate.IsNetworkPath(path)) return null;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            var owner = _currentPackage.Value;
            if (owner is null || !owner.DurableJob || !_runningWork.Contains(owner))
                return null;
            if (owner.YieldRequested || owner.UserCancellation.IsCancellationRequested)
                throw new OperationCanceledException();
            if (owner.RemoteOriginalStep)
                throw new InvalidOperationException("Nested remote original step.");
            owner.RemoteOriginalStep = true;
            owner.RemoteStepStarted = Environment.TickCount64;
            SignalController();
            return new RemoteOriginalLease(this, owner);
        }
    }

    private sealed class RemoteOriginalLease(PCasaScheduler scheduler, WorkItem owner) : IDisposable
    {
        public void Dispose()
        {
            lock (scheduler._gate)
            {
                owner.RemoteOriginalStep = false;
                scheduler.SignalController();
            }
        }
    }

    // A single isolated remote owner, and at most one independent local
    // catalog owner. The old owner must be yielding or explicitly paused.
    private static bool IsIsolatedRemoteOwner(WorkItem active) =>
        active.RemoteOriginalStep &&
        (active.UserCancellation.IsCancellationRequested ||
         active.YieldRequested && active.YieldSource?.IsCancellationRequested == true);

    private bool CanOverlapIsolatedOriginal(WorkItem candidate, WorkItem active) =>
        candidate.FixedLocalOnly && IsIsolatedRemoteOwner(active) &&
        !_runningWork.Any(other => !ReferenceEquals(other, active) &&
            IsCatalogMutation(other) && !ReferenceEquals(RankOwner(other), RankOwner(candidate)));

    private static bool IsIndependentWork(SchedulerWorkKind kind) =>
        kind is SchedulerWorkKind.BrowseRead or SchedulerWorkKind.ThumbnailRead or
            SchedulerWorkKind.ViewerRead or SchedulerWorkKind.CatalogRead or SchedulerWorkKind.FacePreviewRead or
            SchedulerWorkKind.MonitorProbe or SchedulerWorkKind.ExternalStaging;

    private static bool IsIndependentWorkItem(WorkItem item) =>
        IsIndependentWork(item.Kind);

    private static bool IsLiveAdmission(WorkItem item) =>
        !item.Completion.Task.IsCompleted && !item.CancellationToken.IsCancellationRequested &&
        !item.UserCancellation.IsCancellationRequested;

    private string? GetYieldReasonUnsafe(WorkItem running, WorkItem? highest,
        IReadOnlyList<(string Key, SchedulerPriority Priority, long Order)> preparing,
        bool nonIdleWaiting)
    {
        if (running.Paused) return "Paused";
        if (_maintenancePauseCount > 0 && IsCatalogMutation(running)) return "Maintenance";
        var owner = RankOwner(running);
        if (owner.Priority == SchedulerPriority.Idle &&
            (nonIdleWaiting || _pending.Any(p => IsQueuedRunnableUnsafe(p) &&
                RankOwner(p).Priority < SchedulerPriority.Idle)))
            return "NonIdleWork";
        if (IsBlockedByInteraction(running)) return "ForegroundInteraction";
        if (IsCatalogMutation(running))
        {
            var reserved = preparing.FirstOrDefault(row => AcceptedPrecedes(row, running));
            if (reserved.Key is not null)
                return $"Accepted:{reserved.Key}; Priority={reserved.Priority}; Order={reserved.Order}";
        }
        if (highest is not null && IsLiveAdmission(highest) && Precedes(highest, running) &&
            !(highest.Kind == SchedulerWorkKind.LocalFaceDecision &&
              running.Kind == SchedulerWorkKind.CatalogScan &&
              owner.Key.StartsWith(FaceAnalysisScheduler.KeyPrefix, StringComparison.Ordinal)))
        {
            var next = RankOwner(highest);
            return $"Rank:{next.Key}; Priority={next.Priority}; Order={next.QueueOrder}";
        }
        // A protected remote mutation may yield to independent local work
        // without aborting that native mutation mid-write.
        if (running.RemoteOriginalStep &&
            Environment.TickCount64 - running.RemoteStepStarted >= 2000 &&
            _pending.Any(p => IsLiveAdmission(p) && p.FixedLocalOnly && !p.Paused &&
                !IsBlockedByInteraction(p)))
            return "IndependentLocalWork";
        return null;
    }

    private bool RetireCanceledPendingUnsafe()
    {
        bool changed = false;
        for (int i = _pending.Count - 1; i >= 0; i--)
        {
            var item = _pending[i];
            if (!item.CancellationToken.IsCancellationRequested && !item.UserCancellation.IsCancellationRequested)
                continue;
            _pending.RemoveAt(i);
            SetStateUnsafe(item, SchedulerJobState.Canceled);
            item.Completion.TrySetCanceled();
            changed = true;
        }
        return changed;
    }

    // Some persistent producers expose one executable at a time (the
    // remaining roots/receipts are already accepted in their durable ledger).
    // Only the scheduler can authorize changing that producer's active
    // admission. An equal/lower rank, or the same identity, can never cancel it.
    // The producer retains its durable cursor and rebuilds its admission list.
    internal bool TryRequestProducerHandoff(string currentKey,
        IEnumerable<(string Key, SchedulerPriority Priority, long Order)> candidates,
        CancellationTokenSource cancellation)
    {
        if (cancellation.IsCancellationRequested) return false;
        string detail;
        lock (_gate)
        {
            var current = _runningWork.Concat(_pending).FirstOrDefault(item =>
                item.Key == currentKey && IsLiveAdmission(item) &&
                item.CancellationToken == cancellation.Token);
            if (current is null || cancellation.IsCancellationRequested) return false;
            var owner = RankOwner(current);
            var next = candidates.Where(candidate => candidate.Key != owner.Key &&
                    !_pausedExternalTasks.Contains(candidate.Key))
                .Select(candidate => (candidate.Key,
                    Priority: _userPriorityOverrides.GetValueOrDefault(candidate.Key, candidate.Priority),
                    Order: _userDispatchOrder.GetValueOrDefault(candidate.Key, candidate.Order)))
                .Where(candidate => AcceptedPrecedes(candidate, owner))
                .OrderBy(candidate => candidate.Priority).ThenBy(candidate => candidate.Order)
                .ThenBy(candidate => candidate.Key, StringComparer.Ordinal).FirstOrDefault();
            if (next.Key is null) return false;
            // CancelAsync marks the token synchronously, but invokes callbacks asynchronously.
            // No other producer may change the same admission in the meantime.
            try
            {
                _ = cancellation.CancelAsync().ContinueWith(task =>
                {
                    if (task.Exception is not null) PCasaDiagnostics.Write("Scheduler.ProducerHandoff", task.Exception);
                }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            }
            catch (ObjectDisposedException) { return false; }
            detail = $"From={owner.Key}; Priority={owner.Priority}; Order={owner.QueueOrder}; To={next.Key}; Priority={next.Priority}; Order={next.Order}";
            SignalController();
        }
        PCasaDiagnostics.WriteMessage("Scheduler.ProducerHandoff", detail);
        return true;
    }

    // Durable mutation packages and catalog inventories are logical jobs.
    // A worker lane is not permission to overlap a second logical job.
    // Owned dependent steps are part of the same job, never a second owner.
    private bool HasRunningParent(WorkItem item) =>
        item.Parent is { } parent && _runningWork.Contains(parent);

    // Called under _gate. A new P0 requests a yield from the older owner;
    // admission follows only after that owner reaches a safe boundary.
    // Source probes and view presentation are technical operations.
    private static int CompareRank(SchedulerPriority left, long leftOrder,
        SchedulerPriority right, long rightOrder)
    {
        int priority = left.CompareTo(right);
        return priority != 0 ? priority : leftOrder.CompareTo(rightOrder);
    }

    private static bool AcceptedPrecedes(
        (string Key, SchedulerPriority Priority, long Order) accepted, WorkItem item)
    {
        var owner = RankOwner(item);
        return accepted.Key != owner.Key &&
            CompareRank(accepted.Priority, accepted.Order, owner.Priority, owner.QueueOrder) < 0;
    }

    private bool IsQueuedRunnableUnsafe(WorkItem item)=>
        IsLiveAdmission(item)&&!_cancelingDurableKeys.Contains(item.Key)&&
        !IsIndependentWorkItem(item)&&!item.Paused&&(HasRunningParent(item)||!IsBlockedByInteraction(item));

    private WorkItem? SelectNextJobUnsafe(int executor,
        IReadOnlyList<(string Key, SchedulerPriority Priority, long Order)> preparing,
        string? durableNonIdleBlock,Dictionary<long,string> waitReasons)
    {
        var candidates = _pending.Where(x=>!IsIndependentWorkItem(x)&&ExecutorFor(x.Priority,x.Kind)==executor)
            .Where(x=>
            {
                if(IsQueuedRunnableUnsafe(x))return true;
                waitReasons[x.Id]=x.Paused?"Angehalten":_cancelingDurableKeys.Contains(x.Key)?"Auftrag wird gelöscht":
                    IsBlockedByInteraction(x)?"Vordergrundaktion (Drag & Drop / externe Bearbeitung)":"Auftrag wird beendet";
                return false;
            });
        if (executor == ExecutorCatalog)
        {
            // A face decision is an explicitly local SQLite mutation with
            // revision-checked tag intents, no original-file I/O and no
            // second logical queue. Admit one such short transaction while
            // the older owner is blocked on file I/O. SQLite serializes
            // actual writes. Backup/maintenance and other face decisions
            // remain exclusive; ordinary catalog owners never overlap.
            candidates = candidates.Where(candidate =>
            {
                var blockingOwner=_runningWork.FirstOrDefault(active => IsCatalogMutation(active) &&
                    !ReferenceEquals(RankOwner(active), RankOwner(candidate)) &&
                    !CanOverlapIsolatedOriginal(candidate, active) &&
                    !(candidate.Kind == SchedulerWorkKind.LocalFaceDecision &&
                      active.Kind is SchedulerWorkKind.Catalog or SchedulerWorkKind.CatalogScan or SchedulerWorkKind.InitialImport));
                if(blockingOwner is null)return true;
                waitReasons[candidate.Id]="Laufender Katalogauftrag: "+RankOwner(blockingOwner).Key;
                return false;
            });
        }
        var ranked = candidates
            .OrderByDescending(HasRunningParent)
            .ThenBy(x => RankOwner(x).Priority)
            .ThenBy(x => RankOwner(x).QueueOrder)
            .ThenBy(x => RankOwner(x).Id).ToArray();
        var candidate=ranked.FirstOrDefault();
        if (candidate is null) return null;
        foreach(var waiting in ranked.Skip(1))
            waitReasons[waiting.Id]="Vorrangiger Auftrag: "+RankOwner(candidate).Key;
        WorkItem? Block(string reason){waitReasons[candidate.Id]=reason;return null;}

        var independentLocal = candidate.FixedLocalOnly &&
            _runningWork.Any(active => CanOverlapIsolatedOriginal(candidate, active));
        var childOfRunningPackage = HasRunningParent(candidate);
        var ownedCatalogStep = childOfRunningPackage &&
            _runningWork.Any(active => IsCatalogMutation(active) &&
                ReferenceEquals(RankOwner(active), RankOwner(candidate)));
        if (_maintenancePauseCount > 0 && IsCatalogMutation(candidate) &&
            !ownedCatalogStep)
            return Block("Datenbankwartung");

        // Dependent work must reach its owner's safe boundary, even when
        // a higher-ranked task or a maintenance/interaction hold is waiting.
        if (ownedCatalogStep || (childOfRunningPackage &&
                                 !IsCatalogMutation(candidate)))
            return candidate;

        if (_restoringDurablePackages && WaitsForRestoredOrder(candidate))
            return Block("Wiederherstellung gespeicherter Aufträge");
        if (IsBlockedByInteraction(candidate))
            return Block("Vordergrundaktion (Drag & Drop / externe Bearbeitung)");

        // Do not wait for a queued file owner to reach its network boundary
        // before acknowledging a local decision. All other rank rules remain.
        if(candidate.Kind==SchedulerWorkKind.LocalFaceDecision)return candidate;

        // Idle verification yields to runnable requests. Deferred or paused
        // journal entries remain visible but do not reserve the worker.
        if (RankOwner(candidate).Priority == SchedulerPriority.Idle)
        {
            var blocker=_pending.FirstOrDefault(other=>!ReferenceEquals(other,candidate)&&
                IsQueuedRunnableUnsafe(other)&&RankOwner(other).Priority<SchedulerPriority.Idle)
                ??_runningWork.FirstOrDefault(other=>!IsIndependentWorkItem(other)&&
                    RankOwner(other).Priority<SchedulerPriority.Idle);
            if(blocker is not null)return Block("Vorrangiger Auftrag: "+RankOwner(blocker).Key);
            if(durableNonIdleBlock is not null)return Block("Gespeicherter Auftrag / Journal: "+durableNonIdleBlock);
        }

        // One package owns its dependent operations. They must never wait
        // behind an unrelated queued P0 while the owner awaits them.
        if (!childOfRunningPackage &&
            _pending.FirstOrDefault(other => !ReferenceEquals(other, candidate) && IsQueuedRunnableUnsafe(other) &&
                // A higher-ranked remote job cannot start while its protected
                // owner settles. It must not reserve the independent local slot.
                !(independentLocal && IsCatalogMutation(other) && !other.FixedLocalOnly) &&
                  Precedes(other, candidate)) is { } queuedBlocker)
            return Block("Vorrangiger Auftrag: "+RankOwner(queuedBlocker).Key);
        // Manual P0 packages form an actual LIFO interruption stack.
        // P1-P3 may run on independent read/executor capacity while an
        // older higher-priority operation is already in flight. P4 is
        // explicitly stricter and was checked above against ALL running jobs.
        if (!childOfRunningPackage &&
            RankOwner(candidate).Priority == SchedulerPriority.ManualAction &&
            _runningWork.FirstOrDefault(active =>
                !IsIndependentWorkItem(active) &&
                RankOwner(active).Priority == SchedulerPriority.ManualAction &&
                !CanOverlapIsolatedOriginal(candidate, active) &&
                Precedes(active, candidate)) is { } manualBlocker)
            return Block("Laufender manueller Auftrag: "+RankOwner(manualBlocker).Key);

        // Accepted-but-not-yet-constructed packages reserve their real
        // rank, not merely a broad P0-versus-background flag. A newer
        // accepted P0 may therefore overtake an older runnable P0.
        if (!childOfRunningPackage && IsCatalogMutation(candidate) &&
            !independentLocal && preparing.FirstOrDefault(row => AcceptedPrecedes(row, candidate)) is var reserved && reserved.Key is not null)
            return Block("Auftrag wird vorbereitet: "+reserved.Key);

        // Source preflight retains its existing protection while it is
        // running or queued. Catalog-owner exclusion above replaces the
        // redundant foreground/background mutation counters.
        if (!childOfRunningPackage &&
            IsBulkWork(candidate) && HasManualSourceProbeUnsafe())
            return Block("Manuelle Quellprüfung");
        return candidate;
    }

    // A scheduler state change never depends on which worker happened to
    // finish. Reconsider ALL pending jobs against the same global order.
    // Calling under _gate avoids lost wakeups between eligibility and sleep.
    private void SignalController()
    {
        if (_shutdown.IsCancellationRequested) return;
        try { _controllerWake.Release(); }
        catch (SemaphoreFullException) { }
    }

    private void WakePendingWorkersUnsafe() => SignalController();

    private async Task ExecuteAsync(WorkItem item, CancellationTokenSource? yieldRequest)
    {
        // The presenter must learn that the worker actually started,
        // even if the first SQLite/SMB/ExifTool call is still blocked
        // and has not yet reached its first ReportProgress boundary.
        PublishState(item);
        bool interrupted = false, resume = false;
        using (yieldRequest)
        using (var linked = yieldRequest is null
            ? CancellationTokenSource.CreateLinkedTokenSource(
                _shutdown.Token, item.CancellationToken,
                item.UserCancellation.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(
                _shutdown.Token, item.CancellationToken,
                item.UserCancellation.Token, yieldRequest.Token))
        {
            try
            {
                if (_gracefulShutdownRequested && !item.SessionWrite)
                    throw new OperationCanceledException(
                        "Application exit: preserve pending durable work.");
                linked.Token.ThrowIfCancellationRequested();
                if (item.IsCurrent is not null && !item.IsCurrent())
                    throw new OperationCanceledException();
                var previousPackage = _currentPackage.Value;
                _currentPackage.Value = item;
                try { await item.Operation(linked.Token); }
                finally { _currentPackage.Value = previousPackage; }
                // A backup that returned successfully has already atomically
                // published its verified archive. A late cancellation must not
                // report it as aborted or delete an earlier valid backup.
                if (item.Kind != SchedulerWorkKind.DatabaseBackup)
                    linked.Token.ThrowIfCancellationRequested();
                if (item.IsCurrent is not null && !item.IsCurrent())
                    throw new OperationCanceledException();
                SetState(item, SchedulerJobState.Completed);
                item.Completion.TrySetResult();
            }
            catch (OperationCanceledException ex)
            {
                interrupted = true;
                // A stale generation/checkpoint can abort without a token.
                // Keep that distinct from normal controller-owned yield.
                if (item.Kind is SchedulerWorkKind.CatalogScan or SchedulerWorkKind.InitialImport &&
                    (!item.YieldRequested || item.CancellationToken.IsCancellationRequested))
                    PCasaDiagnostics.WriteMessage("Scheduler.ScanInterrupted",
                        $"Key={item.Key}; Priority={item.Priority}; Order={item.QueueOrder}; " +
                        $"Yield={item.YieldRequested}; CallerCanceled={item.CancellationToken.IsCancellationRequested}; " +
                        $"UserCanceled={item.UserCancellation.IsCancellationRequested}; Shutdown={_gracefulShutdownRequested}; Detail={ex.Message}");
                if (item.YieldRequested && !_gracefulShutdownRequested &&
                    !_shutdown.IsCancellationRequested &&
                    !item.CancellationToken.IsCancellationRequested &&
                    !item.UserCancellation.IsCancellationRequested)
                {
                    try { resume = item.IsCurrent is null || item.IsCurrent(); }
                    catch { /* Startup/monitor reconciliation can retry. */ }
                }
            }
            catch (Exception ex)
            {
                SetState(item, SchedulerJobState.Failed, ex.Message);
                item.Completion.TrySetException(ex);
            }
            finally
            {
                lock (_gate)
                {
                    var executorWasInteractiveProbe=item.ExecutionClass==ExecutorInteractiveSourceProbe;
                    var executorWasSourceProbe=item.ExecutionClass==ExecutorSourceProbe;
                    _runningWork.Remove(item);
                    item.YieldSource = null;
                    item.ExecutionClass = -1;
                    // Remove the old assignment and requeue under the
                    // same lock. A priority change can select a different
                    // executor; it must never see the same item both
                    // pending and running or lose its new assignment.
                    if (interrupted)
                    {
                        if (resume && !_disposed && !_gracefulShutdownRequested &&
                            !_shutdown.IsCancellationRequested &&
                            !item.CancellationToken.IsCancellationRequested &&
                            !item.UserCancellation.IsCancellationRequested)
                        {
                            item.YieldRequested = false;
                            _pending.Add(item);
                            SetStateUnsafe(item, SchedulerJobState.Queued);
                        }
                        else
                        {
                            SetStateUnsafe(item, SchedulerJobState.Canceled);
                            item.Completion.TrySetCanceled();
                        }
                    }
                    if (IsIndependentWorkItem(item)||executorWasInteractiveProbe||executorWasSourceProbe)
                        DispatchIndependentWorkUnsafe();
                    if (!IsIndependentWorkItem(item)||executorWasInteractiveProbe||executorWasSourceProbe)
                        WakePendingWorkersUnsafe();
                }
                if (interrupted) PublishState(item);
            }
        }
    }

    private void SetState(WorkItem item, SchedulerJobState state, string? error = null)
    {
        lock (_gate) SetStateUnsafe(item, state, error);
        PublishState(item);
    }

    // A scheduler lifecycle transition is progress too. Invoke observers
    // OUTSIDE _gate, just as ReportProgress does; no UI queue or shadow state.
    private void PublishState(WorkItem item)
    {
        SchedulerJobSnapshot? snapshot;
        lock (_gate) snapshot = _history.LastOrDefault(x => x.Id == item.Id);
        if (snapshot is null) return;
        if (snapshot.Priority == SchedulerPriority.ManualAction)
            PCasaDiagnostics.WriteMessage("Scheduler.P0State",
                $"Key={snapshot.Key}; Kind={item.Kind}; State={snapshot.State}; " +
                $"Progress={snapshot.Processed}/{snapshot.Total}; " +
                $"Path={snapshot.CurrentPath ?? "(none)"}");
        try { ProgressChanged?.Invoke(snapshot); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        NotifyTaskViewChanged();
    }

    private void SetStateUnsafe(WorkItem item, SchedulerJobState state, string? error = null)
    {
        var index = _history.FindIndex(x => x.Id == item.Id);
        if (index < 0) return;
        var now = DateTimeOffset.UtcNow;
        _history[index] = _history[index] with
        {
            State = state, Priority = item.Priority, WorkKind = item.Kind, Error = error, QueueOrder = item.QueueOrder,
            Paused = item.Paused,
            WaitReason = state==SchedulerJobState.Queued?_history[index].WaitReason:null,
            StartedAt = state == SchedulerJobState.Running
                ? _history[index].StartedAt ?? now : _history[index].StartedAt,
            FinishedAt = state is SchedulerJobState.Completed or
                SchedulerJobState.Failed or SchedulerJobState.Canceled ? now : null,
            // A yielded package must not claim that it is STILL writing the
            // last file when it re-enters the queue or starts a new attempt.
            CurrentPath = !item.SessionWrite && state is (SchedulerJobState.Queued or SchedulerJobState.Running)
                ? null : _history[index].CurrentPath,
            Phase = !item.SessionWrite && state is (SchedulerJobState.Queued or SchedulerJobState.Running)
                ? null : _history[index].Phase
        };
        TrimHistoryUnsafe();
    }

    private void TrimHistoryUnsafe()
    {
        while (_history.Count > MaximumHistory)
        {
            var index = _history.FindIndex(x =>
                x.State is SchedulerJobState.Completed or SchedulerJobState.Canceled
                    or SchedulerJobState.Failed);
            if (index < 0) break;
            _history.RemoveAt(index);
        }
    }

    private Task CloseAdmission()
    {
        lock(_durableAdmissionGate)
        {
            _durableAdmissionClosed=true;
            return _durableAdmissionTail;
        }
    }

    private async Task DrainAdmissionsAsync()
    {
        // Every submission reaches its journal commit/error boundary before
        // shutdown can detach background readers or dispose the scheduler.
        try { await CloseAdmission().ConfigureAwait(false); }
        catch(Exception ex){PCasaDiagnostics.Write("Scheduler.AdmissionDrain",ex);}
    }

    public async ValueTask DisposeAsync()
    {
        await DrainAdmissionsAsync().ConfigureAwait(false);
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _shutdown.Cancel();
        await _controller;
        if (_deferredProbe is not null)
        {
            try { await _deferredProbe; }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        }
        Task[] executing;
        lock (_gate)
        {
            foreach (var item in _pending)
            {
                SetStateUnsafe(item, SchedulerJobState.Canceled);
                item.Completion.TrySetCanceled();
            }
            _pending.Clear();
            executing = _executions.ToArray();
        }
        await Task.WhenAll(executing);
        // Worker completion can unblock the journal continuation AFTER the
        // worker exits. Do not close the app while a checkpoint is in flight.
        Task[] durable;
        lock (_gate) durable = _durableCompletions.ToArray();
        try { await Task.WhenAll(durable); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        _shutdown.Dispose();
        _controllerWake.Dispose();
    }

    private sealed class WorkItem(
        long id, string key, SchedulerPriority priority, SchedulerWorkKind kind,
        Func<CancellationToken, Task> operation,
        Func<bool>? isCurrent, CancellationToken cancellationToken)
    {
        public long Id { get; } = id;
        public string Key { get; } = key;
        public long QueueOrder { get; set; }
        public WorkItem? Parent { get; set; }
        public bool DurableJob { get; init; }
        public bool SessionWrite { get; init; }
        public bool ResumableSession { get; init; }
        public bool FixedLocalOnly { get; init; }
        // A remote original step owns its file and receipt until it really
        // settles. Only this explicitly registered scope can be isolated.
        public bool RemoteOriginalStep { get; set; }
        public long RemoteStepStarted { get; set; }
        public bool Paused { get; set; }
        public CancellationTokenSource UserCancellation { get; } = new();
        public SchedulerPriority Priority { get; set; } = priority;
        public SchedulerWorkKind Kind { get; set; } = kind;
        // Assignment metadata belongs to this running item, not a second
        // lane-indexed registry of logical jobs. Access under _gate.
        public int ExecutionClass { get; set; } = -1;
        public CancellationTokenSource? YieldSource { get; set; }
        public bool YieldRequested { get; set; }
        public long LastProgressNoticeTick { get; set; }
        public Func<CancellationToken, Task> Operation { get; } = operation;
        public Func<bool>? IsCurrent { get; } = isCurrent;
        public CancellationToken CancellationToken { get; } = cancellationToken;
        public TaskCompletionSource Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

