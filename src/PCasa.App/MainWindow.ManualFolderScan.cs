using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PCasa.App.Models;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private bool _manualScanRunning;

    private void FoldersTree_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        _folderDragSource=null;
        _folderDragRight=false;
        ResetFolderRenameGesture();
        if (e.OriginalSource is DependencyObject source &&
            FindInlineRenameAncestor<TextBox>(source) is not null) return;
        if (_inlineFolderRename is not null) EndFolderInlineRename(focusItem: false);
        if (FindInlineRenameAncestor<TreeViewItem>(e.OriginalSource as DependencyObject) is { } item)
        {
            item.IsSelected = true;
            item.Focus();
            if (ReferenceEquals(sender,FoldersTree) && item.Tag is FolderTreeTag tag &&
                !FaceFileOperationsBlocked && FolderTransferSourceAllowed(tag.FullPath) &&
                FindInlineRenameAncestor<System.Windows.Controls.Primitives.ToggleButton>(
                    e.OriginalSource as DependencyObject) is null)
            {
                _folderDragRight=true;
                _folderDragSource=tag.FullPath;
                _folderDragStart=e.GetPosition(FoldersTree);
            }
        }
    }

    private bool _manualContextScanActive;
    private int _manualContextScanCount;
    private CancellationTokenSource? _manualContextCancellation;

    private sealed record ExplorerRegisteredScan(string Directory,
        long RootId, bool CreatedRoot, bool AcknowledgeTargetedPending);

    private async void BrowseAddFolder_Click(object sender, RoutedEventArgs e)
    {
        if (FoldersTree.SelectedItem is not TreeViewItem { Tag: FolderTreeTag tag })
            return;
        var directory = Path.GetFullPath(tag.FullPath).Replace('/', '\\');
        try
        {
            var registration = await _scheduler.RunSessionWriteAsync(
                "folder-manager:explorer-add:" + Guid.NewGuid().ToString("N"),
                token =>
                {
                    var result = new FolderManagerSelectionService(_database)
                        .EnsureMonitoredFolder(directory, token);
                    var snapshot = ReadFolderTreeConfigurationSnapshot();
                    var root = FolderExclusionRules.FindOwner(directory,
                        snapshot.Select(candidate => candidate.Folder))
                        ?? throw new InvalidOperationException(
                            "Hinzugefügter Ordner ist nicht registriert.");
                    return (result.Changed, result.CreatedRoot,
                        result.AcknowledgeTargetedPending, RootId: root.Id,
                        Snapshot: snapshot);
                });
            if (registration.Changed)
            {
                _dropTargetProjection = registration.Snapshot;
                _backgroundExcludedPaths.Clear();
                _backgroundIncludedPaths.Clear();
                foreach (var rule in registration.Snapshot)
                {
                    _backgroundExcludedPaths[rule.Folder.Id] = rule.ExcludedPaths;
                    _backgroundIncludedPaths[rule.Folder.Id] = rule.IncludedPaths;
                }
                _dragTargetValidity.Clear();
                PromoteExplorerMonitoredPath(directory);
            }
            // A newly registered root already owns a durable initial:<id>
            // request. Use its shared admission rank, not a second manual
            // scan identity that competes with the very same import.
            if (registration.CreatedRoot)
            {
                ReconsiderInitialImportOrder();
                return;
            }
            BrowseScanCurrentFolder_Click(new ExplorerRegisteredScan(directory,
                registration.RootId, registration.CreatedRoot,
                registration.AcknowledgeTargetedPending), e);
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Explorer.AddToPCasa", ex);
            System.Diagnostics.Trace.WriteLine("Explorer.AddToPCasa failed: " + ex);
            Console.Error.WriteLine("Explorer.AddToPCasa failed: " + ex);
            PcasaDialog.Show(this, ex.Message, "PCasa",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void BrowseScanCurrentFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_folderRemovalPending)
        {
            StatusText.Text = "Ordner wird gerade entfernt – Scan nicht gestartet.";
            return;
        }

        if (FoldersTree.SelectedItem is not TreeViewItem item ||
            item.Tag is not FolderTreeTag tag)
        {
            StatusText.Text = "Bitte zuerst den einzulesenden Ordner auswählen.";
            return;
        }

        // No existence probe, source-generation update or scan is performed
        // outside the scheduler. Even an unreachable SMB path is checked by
        // the priority worker, not by the UI event handler.
        var directory = Path.GetFullPath(tag.FullPath).Replace('/', '\\');
        var explicitAdd = sender is ExplorerRegisteredScan accepted &&
            string.Equals(FolderExclusionRules.Normalize(accepted.Directory),
                FolderExclusionRules.Normalize(directory),
                StringComparison.OrdinalIgnoreCase) ? accepted : null;
        var targets = FolderExclusionRules.ManualScanTargets(directory, _dropTargetProjection);
        if (targets.Length == 0)
        {
            StatusText.Text = UiLanguage.T("Diesen Ordner zuerst zu PCasa hinzufügen.");
            return;
        }

        // Every target uses the existing durable admission/promotion path.
        // Capture the complete scope before the first await: a changed tree
        // selection cannot redirect later requests within this action.
        await Task.WhenAll(targets.Reverse().Select(target =>
            RunManualFolderScanAsync(target,
                string.Equals(FolderExclusionRules.Normalize(directory), target,
                    StringComparison.OrdinalIgnoreCase) ? explicitAdd : null,
                _explorerModeActive && _explorerInsertedPaths.Contains(target))));
    }

    private async Task RunManualFolderScanAsync(string directory,
        ExplorerRegisteredScan? explicitAdd, bool validateExplorer)
    {
        // Manual requests form a LIFO stack. Do NOT cancel the predecessor:
        // its scanner cursor and progress remain valid for later resumption.
        _manualContextScanCount++;
        _manualContextScanActive = true;
        _manualScanRunning = true;
        _manualFolderScanWaiting = true;
        // Manual work preempts through the scheduler yield token. Do not
        // permanently cancel and dispose the background scanner's cursor.
        _cacheMaintenanceCancellation?.Cancel();
        _browseCacheCancellation?.Cancel();
        _isScanning = true;
        UpdateManualScanControls();

        using var cancellation = new CancellationTokenSource();
        // A repeated request must not replace the original scan's
        // cancellation token or mark its already-running folder as pending.

        var operationKey = $"catalog:complete-scan:{Guid.NewGuid():N}:{directory}";
        StatusText.Text = $"Manueller Scan angefordert (höchste Priorität): {directory}";
        var scanActive = false;
        var progress = new Progress<ScanProgress>(scan =>
        {
            if (cancellation.IsCancellationRequested || !scanActive) return;
            if (scan.VerifiedDirectoryPath is { Length: > 0 } verifiedDirectory)
            {
                TrackFolderActivity(verifiedDirectory, "Ready");
                RefreshFolderStatusVisuals();
            }
            if (_folderScanStatuses.Get(directory)?.Code != "Working")
            {
                TrackFolderActivity(directory, "Working", recursive: true);
                RefreshFolderStatusVisuals();
            }
            StatusText.Text =
                $"Ordner aktualisieren: {scan.Updated:N0} eingelesen · " +
                $"{scan.Added:N0} neu · {scan.Changed:N0} geändert · " +
                $"{scan.CacheRepaired:N0} Cache · {scan.Failed:N0} Fehler";
        });

        try
        {
            // Explorer scanning may only use a root registered by the
            // Folder Manager. The explicit "Add to PCasa" action is the
            // sole registration path for an Explorer-selected directory.
            bool newRoot = explicitAdd?.CreatedRoot == true;
            bool acknowledgeTargetedPending =
                explicitAdd?.AcknowledgeTargetedPending == true;
            long? expectedRootId = explicitAdd?.RootId;
            if (explicitAdd is not null || validateExplorer)
            {
                var persisted = await _scheduler.RunAsync(
                    "folder-manager:explorer-validate:" + Guid.NewGuid().ToString("N"),
                    SchedulerPriority.ManualAction,
                    token =>
                    {
                        token.ThrowIfCancellationRequested();
                        var snapshot = ReadFolderTreeConfigurationSnapshot();
                        var root = FolderExclusionRules.FindOwner(directory,
                            snapshot.Select(candidate => candidate.Folder))
                            ?? throw new InvalidOperationException(
                                "Dieser Ordner ist nicht in PCasa registriert.");
                        if (FolderExclusionRules.IsExcluded(directory,
                            snapshot.First(x => x.Folder.Id == root.Id).ExcludedPaths,
                             snapshot.First(x => x.Folder.Id == root.Id).IncludedPaths))
                            throw new InvalidOperationException(
                                "Dieser Ordner ist im Ordnermanager deaktiviert.");
                        return root;
                    }, cancellationToken: cancellation.Token,
                    workKind: SchedulerWorkKind.Catalog);
                expectedRootId = persisted.Id;
                acknowledgeTargetedPending |= string.Equals(
                    FolderExclusionRules.Normalize(directory),
                    FolderExclusionRules.Normalize(persisted.LocalPath),
                    StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                var owner = DisplayedMonitoredRoot(directory);
                if (owner is null ||
                    FolderExclusionRules.IsExcluded(directory,
                        DisplayedExcludedPaths(owner.Id), DisplayedIncludedPaths(owner.Id)))
                    throw new InvalidOperationException(
                        "Dieser Ordner muss zuerst im Ordnermanager ausgewählt werden.");

                // Register the durable P0 package NOW, before any queued
                // source or catalog read. The scanner's first step checks
                // source generation and folder identity on its own worker.
                // An older P0 network read must never delay Taskmanager's
                // visibility of a newly accepted user request.
                expectedRootId = owner.Id;
                // Completion uses the existing generation/epoch CAS and is
                // harmless when this whole root already finished importing.
                // Child-only scans never acknowledge a root import.
                acknowledgeTargetedPending = string.Equals(
                    FolderExclusionRules.Normalize(directory),
                    FolderExclusionRules.Normalize(owner.LocalPath),
                    StringComparison.OrdinalIgnoreCase);
            }

            scanActive = true;
            var result = await ScheduleCompleteFolderScanAsync(
                directory, SchedulerPriority.ManualAction, progress, cancellation.Token,
                expectedMonitoredFolderId: expectedRootId,
                requirePendingInitialImport: newRoot,
                operationKey: operationKey,
                acknowledgeTargetedPending: acknowledgeTargetedPending,
                onAccepted: ()=>
                {
                    _manualContextCancellation=cancellation;
                    _activeScanCancellation=cancellation;
                    _activeScanFolderId=null;
                    if(_folderScanStatuses.Get(directory)?.Code!="Working")
                    {
                        TrackFolderActivity(directory,"Pending",recursive:true);
                        RefreshFolderStatusVisuals();
                    }
                });
            scanActive = false;
            if(result is null)return; // Existing scheduler owner presents completion.
            await RefreshCreatedFolderProjectionAsync();
            TrackFolderActivity(directory,
                result.Failed > 0 ? "Failed" : "Ready", recursive: true);
            RefreshFolderStatusVisuals();
            await RefreshBrowseGalleryAsync(forceIndexReload: true,
                warmViewport: true, fromScanner: true);
            // Explorer must not rebuild its one existing TreeView, even after
            // a newly registered folder commits images to the catalog.
            if (!_explorerModeActive)
                await RefreshFolderTreeAfterMutationAsync();
            else
            {
                RefreshExplorerIndexedFolders();
                if (FoldersTree.SelectedItem is TreeViewItem
                    { Tag: FolderTreeTag selected } &&
                    string.Equals(selected.FullPath, directory,
                        StringComparison.OrdinalIgnoreCase) &&
                    selected.PhotoFolderId is long newFolderId)
                    await NavigateToPhotoFolderAsync(
                        (TreeViewItem)FoldersTree.SelectedItem, newFolderId);
            }
            StatusText.Text = result.Failed == 0
                ? $"Scan abgeschlossen: {result.Updated:N0} aktualisiert · " +
                  $"{result.Removed:N0} verwaiste Einträge entfernt"
                : $"Scan unvollständig: {result.Failed:N0} Fehler; " +
                  "verwaiste Einträge wurden aus Sicherheitsgründen nicht gelöscht.";
        }
        catch (OperationCanceledException)
        {
            scanActive = false;
            TrackFolderActivity(directory, "Pending", recursive: true);
            RefreshFolderStatusVisuals();
            StatusText.Text = $"Manueller Scan abgebrochen: {directory}";
        }
        catch (DurablePackageRetryException ex)
        {
            scanActive = false;
            TrackFolderActivity(directory, "Pending", recursive: true);
            RefreshFolderStatusVisuals();
            PCasaDiagnostics.Write("Catalog.ManualFolderDeferred", ex);
        }
        catch (Exception ex)
        {
            scanActive = false;
            TrackFolderActivity(directory, "Failed", recursive: true);
            RefreshFolderStatusVisuals();
            PCasaDiagnostics.Write("Catalog.ManualFolderScan", ex);
            PcasaDialog.Show(this, $"Der Ordner konnte nicht eingelesen werden.\n\n{ex.Message}",
                "PCasa", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndVisibleManualOperation(operationKey);
            if (ReferenceEquals(_activeScanCancellation, cancellation))
            {
                _activeScanCancellation = null;
                _activeScanFolderId = null;
            }
            // Only the last outstanding context scan may clear the busy
            // flags. A newer scan may finish while this older scan is paused.
            _manualContextScanCount--;
            if (ReferenceEquals(_manualContextCancellation, cancellation))
                _manualContextCancellation = null;
            _manualContextScanActive = _manualContextScanCount > 0;
            _manualScanRunning = _manualContextScanActive ||
                _initialScanActive || _manualScanAllActive;
            _manualFolderScanWaiting = _manualScanRunning;
            _isScanning = _backgroundWorkerRunning || _manualScanRunning;
            UpdateManualScanControls();
            QueuePendingInitialScans();
        }
    }

    private sealed record ManualScanRecipe(string Directory,
        long? MonitoredRootId, bool RequirePendingInitialImport = false,
        bool AcknowledgeTargetedPending = false);

    private SchedulerTaskPackage BuildManualFolderScanPackage(string key, string payload)
    {
        var recipe = System.Text.Json.JsonSerializer.Deserialize<ManualScanRecipe>(payload)
            ?? throw new InvalidDataException("Ungültiger manueller Scan-Auftrag.");
        var step = new CompleteFolderScanStep(this, recipe.Directory,
            new ScanJobProgress(_scheduler, key, null, recipe.RequirePendingInitialImport), recipe.MonitoredRootId,
            recipe.RequirePendingInitialImport,
            recipe.AcknowledgeTargetedPending, key);
        var package = new SchedulerTaskPackage(key);
        package.AddStep(async token =>
        {
            try { await step.ExecuteAsync(token); }
            catch (OperationCanceledException) { throw; }
            finally
            {
                // Do not discard the in-memory scan enumerator on a yield.
                if (!token.IsCancellationRequested) step.Dispose();
            }
        });
        return package;
    }

    // One shared entrance for every complete user-initiated directory scan.
    // The scheduler owns validation, generation advancement, scan, thumbnail
    // indexing and reconciliation; the entry points only present UI progress.
    private async Task<ScanResult?> ScheduleCompleteFolderScanAsync(
        string directory, SchedulerPriority priority,
        IProgress<ScanProgress>? progress, CancellationToken cancellationToken,
        long? expectedMonitoredFolderId = null,
        bool requirePendingInitialImport = false,
        string? operationKey = null,
        bool acknowledgeTargetedPending = false,
        long? queueOrder = null, Action? onAccepted=null)
    {
        var key = operationKey ?? $"catalog:complete-scan:{Guid.NewGuid():N}:{directory}";
        var schedulerProgress = new ScanJobProgress(_scheduler, key, progress, requirePendingInitialImport);
        using var step = new CompleteFolderScanStep(this, directory,
            schedulerProgress, expectedMonitoredFolderId, requirePendingInitialImport,
            acknowledgeTargetedPending, key);
        if (priority == SchedulerPriority.ManualAction && !requirePendingInitialImport)
        {
            var package = new SchedulerTaskPackage(key);
            package.AddStep(step.ExecuteAsync);
            var payload = System.Text.Json.JsonSerializer.Serialize(
                new ManualScanRecipe(directory, expectedMonitoredFolderId,
                    requirePendingInitialImport, acknowledgeTargetedPending));
            var accepted=await _scheduler.AdmitOrPromoteManualScanAsync(package,payload,cancellationToken);
            _taskManagerWindow?.RequestRefresh();
            if(!accepted.Created)
            {
                await accepted.Completion;
                if(TryInitialTaskId(accepted.Key,out var initialId))
                {
                    _initialScanAttempted.Remove(initialId);
                    if(_initialScanTaskKey==accepted.Key)QueuePendingInitialScans();
                    else ReconsiderInitialImportOrder();
                }
                return null;
            }
            onAccepted?.Invoke();
            BeginVisibleManualOperationForDirectory(key,"Ordner aktualisieren",0,directory);
            await accepted.Completion;
        }
        else
        {
            var execution = _scheduler.EnqueueAsync(key, priority, step.ExecuteAsync,
                cancellationToken: cancellationToken,
                workKind: requirePendingInitialImport
                    ? SchedulerWorkKind.InitialImport
                    : SchedulerWorkKind.CatalogScan,
                queueOrder: queueOrder);
            if (requirePendingInitialImport && _initialScanActive && _initialScanTaskKey == key)
                QueuePendingInitialScans();
            await execution;
        }
        return step.Result ?? throw new OperationCanceledException();
    }

    // All complete scans use this ONE scanner step: explicit one-folder,
    // Scan All, and first import. Its iterator and generation checkpoint
    // belong to the step for the entire lifetime of its parent package.
    private sealed class CompleteFolderScanStep(
        MainWindow owner, string directory, IProgress<ScanProgress>? progress,
        long? expectedMonitoredFolderId = null,
        bool requirePendingInitialImport = false,
        bool acknowledgeTargetedPending = false,
        string? durableScanKey = null) : IDisposable
    {
        private readonly FolderScanner.ScanResumeState _resume = new();
        private bool _manualGenerationStarted;
        private long? _manualScanEpoch;
        private long? _initialSourceGeneration;
        private string? _sourceCanonicalPath;

        public ScanResult? Result { get; private set; }
        public bool SourceChanged => _initialSourceGeneration is long earlier &&
            _sourceCanonicalPath is string path &&
            !owner._folderRepository.IsCurrentSourceGeneration(path, earlier, true);

        public Task ExecuteAsync(CancellationToken token)
        {
            var packageClock = Stopwatch.StartNew();
            token.ThrowIfCancellationRequested();
            var folder = owner.ResolveMonitoredFolder(directory)
                ?? throw new InvalidOperationException(
                    "Dieser Ordner liegt außerhalb der PCasa-Überwachung.");
            if (expectedMonitoredFolderId is long expected && folder.Id != expected)
                throw new OperationCanceledException(
                    "Ein inzwischen ersetzter Überwachungsordner darf nicht gescannt werden.");
            var currentSource = owner._folderRepository.GetSourceState(folder.CanonicalPath);
            if (currentSource is not { DesiredPresent: true } ||
                (_initialSourceGeneration is long previous &&
                 previous != currentSource.Value.Generation))
                throw new OperationCanceledException(
                    "Die Ordnerauswahl wurde geändert; alte Bestandsaufnahme verworfen.");
            _initialSourceGeneration ??= currentSource.Value.Generation;
            _sourceCanonicalPath ??= folder.CanonicalPath;
            if (requirePendingInitialImport &&
                !owner._folderRepository.GetPendingFirstImportQueue().Any(candidate =>
                    candidate.FolderId == folder.Id && !candidate.Paused))
                throw new OperationCanceledException(
                    "Der Erstimport wurde bereits durch einen neueren Scan erledigt.");
            if (FolderExclusionRules.IsExcluded(directory,
                owner._folderRepository.GetExcludedPaths(folder.Id),
                 owner._folderRepository.GetIncludedPaths(folder.Id)))
                throw new InvalidOperationException(
                    "Dieser Ordner ist im Ordnermanager ausgeschlossen.");
            token.ThrowIfCancellationRequested();
            if (!owner._scheduler.SourceAvailability.CanAccess(directory, token))
                throw new DurablePackageRetryException(
                    "Quelle vorübergehend offline; später erneut prüfen: " +
                    SourceAvailabilityGate.RootOf(directory));
            if (!Directory.Exists(directory))
            {
                // A manual refresh of a confirmed absent child reconciles
                // catalog rows and created-directory receipts, not exclusion
                // choices. A missing monitored root or uncertain NAS is
                // never interpreted as an empty inventory.
                if(!requirePendingInitialImport&&
                    durableScanKey?.StartsWith("catalog:complete-scan:",StringComparison.Ordinal)==true&&
                    !string.Equals(FolderExclusionRules.Normalize(directory),
                        FolderExclusionRules.Normalize(folder.LocalPath),StringComparison.OrdinalIgnoreCase)&&
                    SourceFilePresence.ProbeWithinRoot(directory,folder.LocalPath)==FilePresence.ConfirmedMissing)
                {
                    if(CatalogRenameService.HasUncommittedMove(owner._database,directory))
                        throw new DurablePackageRetryException("Pending folder transfer protects catalog identities.");
                    var removed=new CatalogRemovalService(owner._database).RemoveMissing(folder.Id,directory,
                        new HashSet<string>(StringComparer.OrdinalIgnoreCase),recursive:true,
                        cancellationToken:token,sourceCanonicalPath:folder.CanonicalPath,
                        expectedGeneration:currentSource.Value.Generation);
                    owner._folderRepository.PruneMissingCreatedDirectories(folder.Id,folder.LocalPath,token,
                        restrictToSubtree:directory);
                    Result=new ScanResult(0,0,0,0,Removed:removed);
                    PCasaDiagnostics.WriteMessage("Folder.ConfirmedAbsentReconciled",$"Path={directory}; Removed={removed}");
                    return Task.CompletedTask;
                }
                if (!owner._scheduler.SourceAvailability.CheckAfterSourceError(directory, token))
                    throw new DurablePackageRetryException("Quelle vorübergehend offline: " + SourceAvailabilityGate.RootOf(directory));
                throw new DirectoryNotFoundException(
                    $"Der Ordner ist nicht erreichbar: {directory}");
            }
            if (!_manualGenerationStarted)
            {
                // An automatic first import must retain its durable scan epoch
                // after restart; explicit manual rescans still supersede it.
                if (!requirePendingInitialImport)
                {
                    if (string.IsNullOrWhiteSpace(durableScanKey))
                        throw new InvalidOperationException("Scan package identity missing.");
                    // Same identity through scheduler yields and process
                    // restart: a recovered package must NOT begin a new
                    // epoch or replay an already confirmed file.
                    var checkpoint =
                        owner._folderRepository.BeginOrResumeRegularScan(
                            durableScanKey, folder.Id,
                            Path.GetFullPath(directory).Replace('/', '\\'),
                            folder.CanonicalPath, beginManualEpoch: true,
                            loadLegacyProgress: false, verifiedDirectoryReceipts: true);
                    _manualScanEpoch = checkpoint.Epoch;
                    // The receipt preserves identity and the source fence,
                    // not the amount of imported catalog data.
                }
                _manualGenerationStarted = true;
            }

            // No duplicate import or cleanup path. The scanner owns all EXIF,
            // cache, catalog, and safe reconciliation transitions.
            // This callback is emitted only after the scheduler has entered
            // the running scan step and validated the source. Even when NAS
            // enumeration takes a long time to return its first file, the
            // single progress presenter must already show the active scan.
            progress?.Report(new ScanProgress(
                _resume.ImageFilesSeen, _resume.Updated, _resume.Unchanged,
                _resume.Failed, directory, _resume.Added, _resume.Changed,
                _resume.CacheRepaired, CatalogIndexed: new ImageCatalogRepository(owner._database)
                    .CountIndexedImages(folder.Id, directory, true)));
            try
            {
                // Both first import and manual reread reconcile the current
                // filesystem against the catalog, not an old filename cursor.
                // The job chooses only the traversal scope and start position.
                // Manual updates always reconcile the entire selected scope.
                if (!requirePendingInitialImport)
                    PCasaDiagnostics.WriteMessage("Scan.PackagePreparationTiming",
                        $"Root={directory}; PreparationMs={packageClock.ElapsedMilliseconds}");
                Result = owner._folderScanner.ScanDirectory(
                    folder, directory, recursive: true, progress, token, _resume,
                    durableInitialImport: requirePendingInitialImport,
                    durableScanKey: requirePendingInitialImport ? null : durableScanKey,
                    preferFirstPass: requirePendingInitialImport,
                    catalogOwnedProgress: true,
                    retryFailedFiles: false,
                    prioritizeImportFrontier: !requirePendingInitialImport,
                    shouldYieldAtCheckpoint: ()=>owner._scheduler.GracefulShutdownRequested);
                owner._scheduler.SourceAvailability.ConfirmAvailable(directory);
            }
            catch (IOException ex)
            {
                if (SourceAvailabilityGate.IsTransientNetworkError(ex) ||
                    !owner._scheduler.SourceAvailability.CheckAfterSourceError(directory, token))
                    throw new DurablePackageRetryException("Quelle vorübergehend offline: " + SourceAvailabilityGate.RootOf(directory));
                throw;
            }
            if (Result.Failed == 0 && acknowledgeTargetedPending &&
                _initialSourceGeneration is long expectedGeneration &&
                _manualScanEpoch is long scanEpoch)
            {
                token.ThrowIfCancellationRequested();
                // Only the pending obligation created by reactivating this
                // child can be acknowledged. Generation and epoch CAS keep
                // older packets from erasing a newer root's pending work.
                owner._folderRepository.CompleteInitialScan(
                    folder.Id, expectedGeneration, scanEpoch);
            }
            if (!requirePendingInitialImport)
                PCasaDiagnostics.WriteMessage("Scan.PackageTiming",
                    $"Root={directory}; TotalMs={packageClock.ElapsedMilliseconds}");
            if(!requirePendingInitialImport&&Result.Failed==0&&durableScanKey is { } completedKey)
                return owner._scheduler.RetireCoveredManualScansAsync(completedKey,folder.Id,directory,
                    acknowledgeTargetedPending||string.Equals(FolderExclusionRules.Normalize(directory),
                        FolderExclusionRules.Normalize(folder.LocalPath),StringComparison.OrdinalIgnoreCase));
            return Task.CompletedTask;
        }

        public void Dispose() => _resume.Dispose();
    }

    // A synchronous progress relay: scheduler state is committed on the
    // worker before posting any optional UI presentation callback.
    private sealed class ScanJobProgress(
        PCasaScheduler scheduler, string key, IProgress<ScanProgress>? display, bool firstImport)
        : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value)
        {
            scheduler.ReportProgress(key, firstImport ? "Bilder einlesen" : "Ordner aktualisieren",
                firstImport ? value.CatalogIndexed ?? value.ImageFilesSeen : value.Updated + value.Failed,
                0, value.CurrentFile);
            display?.Report(value);
        }
    }

    private void UpdateManualScanControls()
    {
        // Scan-all remains a recovery package; Alpha.40 no longer exposes
        // the redundant top-level menu item.
    }

    private MonitoredFolder? ResolveMonitoredFolder(string path)
    {
        var normalized = Path.GetFullPath(path)
            .Replace('/', '\\')
            .TrimEnd('\\');

        return FolderExclusionRules.FindOwner(
            normalized, _folderRepository.GetAll());
    }

    private static bool IsInside(string normalizedPath, string rootPath)
    {
        var root = Path.GetFullPath(rootPath)
            .Replace('/', '\\')
            .TrimEnd('\\');

        return string.Equals(normalizedPath, root, StringComparison.OrdinalIgnoreCase) ||
               normalizedPath.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
    }
}

