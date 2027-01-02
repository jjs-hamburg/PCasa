using System.IO;
using System.Windows;
using System.Windows.Controls;
using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow : Window
{
    private readonly PCasaScheduler _scheduler;
    private readonly GalleryCatalogReader _galleryCatalogReader;
    private readonly ForegroundReadService _foregroundReadService;
    private readonly LocalDatabase _database;
    private readonly FolderRepository _folderRepository;
    private readonly ImageCatalogRepository _imageCatalog;
    private readonly OriginalWriteFailureRepository _originalWriteFailures;
    private readonly FolderScanner _folderScanner;
    private readonly HashSet<long> _selectedImageIds = new();
    private readonly Dictionary<long, TreeViewItem> _folderTreeItems = new();
    // Only collapsed branches own deferred children. The logical nodes
    // remain authoritative for ordering even before any WPF row exists.
    private readonly Dictionary<TreeViewItem, FolderTreeNode[]> _deferredFolderChildren = new();
    private readonly Dictionary<long, string> _deferredFolderIds = new();
    private HashSet<string> _deferredExpansionPaths = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object DeferredFolderSentinelTag = new();

    private bool HasCatalogTreeFolder(long id)
        => _folderTreeItems.ContainsKey(id) || _deferredFolderIds.ContainsKey(id);

    private TreeViewItem? GetCatalogTreeFolder(long id)
        => _folderTreeItems.GetValueOrDefault(id) ??
           (_deferredFolderIds.TryGetValue(id, out var path)
               ? FindFolderTreeItemByPath(FoldersTree, path) : null);
    private readonly FolderTreeDisplaySettings _folderTreeSettings =
        FolderTreeDisplaySettings.Load();

    private IReadOnlyList<PhotoFolderSummary> _photoFolders = Array.Empty<PhotoFolderSummary>();
    private CancellationTokenSource? _activeScanCancellation;
    private long? _activeScanFolderId;
    private long? _activePhotoFolderId;
    private int _lastCatalogImageCount;
    private bool _syncingFolderSelection;
    private bool _folderTreeInitialized;
    private bool _isScanning;

    public MainWindow() : this(null) { }

    private MainWindow(MainWindow? host)
    {
        _workspaceHost = host ?? this;
        _scheduler = host?._scheduler ?? new();
        _galleryCatalogReader = host?._galleryCatalogReader ?? new();
        _filterCatalogReader = host?._filterCatalogReader ?? new();
        _contactSyncGate = host?._contactSyncGate ?? new(1,1);
        _foregroundReadService = host?._foregroundReadService ?? new();
        _viewerSettings = host?._viewerSettings ?? PhotoViewerSettings.Load();
        if (host is null) ExifToolProcessRegistry.BeginSession();
        InitializeComponent();
        // Direct interaction always overrides any wheel inertia. The
        // scrollbar owns the animation, never the navigation or selection.
        PreviewMouseDown += (_, _) => PicasaGalleryScrollBar.StopWheelMotion();
        AddHandler(System.Windows.Input.Keyboard.PreviewKeyDownEvent,
            new System.Windows.Input.KeyEventHandler((_, _) => PicasaGalleryScrollBar.StopWheelMotion()), true);
        PreviewTouchDown += (_, _) => PicasaGalleryScrollBar.StopWheelMotion();
        Deactivated += (_, _) => PicasaGalleryScrollBar.StopWheelMotion();
        BrowseScrollViewer.IsVisibleChanged += (_, _) =>
        {
            if (!BrowseScrollViewer.IsVisible) PicasaGalleryScrollBar.StopMotion();
        };
        Closing += (_, _) => PicasaGalleryScrollBar.StopMotion();
        BrowseSurface.SetDerivationIconOptions(_rawOutputOptions.ShowDeveloped,_rawOutputOptions.ShowPanoramaSources);
        InitializeGpsClipboard();
        // Handle the tunneling gesture before ListBoxItem consumes it.
        // The list-level hit test ignores group headers and scrollbars.
        ManualFaceReviewList.AddHandler(System.Windows.Input.Mouse.PreviewMouseDownEvent,
            new System.Windows.Input.MouseButtonEventHandler(ManualFaceTile_PreviewMouseLeftButtonDown),true);
        ManualFaceReviewList.GroupDragRequested=BeginManualGroupDrag;
        BrowseSurface.FileDragAllowed = () => !FaceFileOperationsBlocked || CanCopyManualReviewPhotos;
        BrowseSurface.FaceReviewClick=SelectFaceFromGalleryFrame;
        Closing += MainWindow_Closing;

        if (host is not null)
        {
            _database = host._database;
            _folderRepository = host._folderRepository;
            _imageCatalog = host._imageCatalog;
            _originalWriteFailures = host._originalWriteFailures;
            _durableGalleryTransfers = host._durableGalleryTransfers;
            _faceCatalog = host._faceCatalog;
            _faceTensors = host._faceTensors;
            _faceJobs = host._faceJobs;
            _faceRuntimeAvailable = host._faceRuntimeAvailable;
            _folderScanner = host._folderScanner;
            SubscribeWorkspaceFaceEvents();
            ReloadFavorites();
            InitializeAppearance();
            RegisterWorkspaceWindow();
            _ = WarmExternalEditorIconsAsync();
            return;
        }
        try{InitializeNewProfileDefaults(System.IO.Path.GetDirectoryName(_appearanceFile)!,PcasaDataPaths.SharedDataRoot);}
        catch(Exception ex){PCasaDiagnostics.Write("Appearance.NewProfile",ex);}
        _database = new LocalDatabase();
        _database.Initialize();
        ReloadFavorites();
        _=Task.Run(()=>{try{ExpireFavoriteExports();}catch(Exception ex){PCasaDiagnostics.Write("Favorite.ExportCleanup",ex);}});
        LogStartupStage("database-initialized");
        // Directory.Move and SQLite cannot commit atomically. Reconcile any
        // interrupted rename BEFORE durable jobs, the first gallery projection
        // or the background monitor can read stale directory paths.
        var renameService = new CatalogRenameService(_database);
        var renameRecovery = renameService.RecoverPendingRenames();
        try { new FolderManagerSelectionService(_database).ConsolidateExistingRoots(); }
        catch (Exception ex) when (ex is DurablePackageRetryException or System.IO.InvalidDataException)
        {
            // An unfinished filesystem move still owns its endpoints.
            // Keep the legacy roots until the protected transition can run.
            PCasaDiagnostics.Write("Folders.ConsolidationDeferred",ex);
        }
        // Prepare the shared write-error ledger and migrate older GPS errors
        // before scheduler recovery can start any original-file write.
        _originalWriteFailures = new OriginalWriteFailureRepository(_database);
        _durableGalleryTransfers = new DurableGalleryTransferJournal(_database);
        // Fence legacy transfers before scheduler startup can replay them.
        new DurablePackageJournal(_database).HoldLegacyGalleryTransfersOnce();
        _scheduler.EnableDurablePackages(_database);
        _durableGalleryTransfers.PruneCompleted();
        _scheduler.RegisterDurablePackageType("tag-recovery-v1", BuildTagRecoveryPackage);
        _scheduler.RegisterDurablePackageType("tag-recovery-v2", BuildTagRecoveryPackageV2);
        _scheduler.RegisterDurablePackageType(FaceDecisionCommitter.TagWriteRecipeType,BuildManualFaceTagWritePackage);
        _scheduler.RegisterDurablePackageType(FaceRegionJournal.RecipeType,BuildFaceRegionWritePackage);
        _scheduler.RegisterDurablePackageType("tag-edit-v1", BuildTagEditPackage);
        _scheduler.RegisterDurablePackageType("tag-edit-v2", BuildTagEditPackage);
        _scheduler.RegisterDurablePackageType("gps-edit-v1", BuildGpsEditPackage);
        _scheduler.RegisterDurablePackageType("gps-edit-v2", BuildGpsEditPackageV2);
        _scheduler.RegisterDurablePackageType("capture-date-from-name-v1", BuildCaptureDatePackage);
        _scheduler.RegisterDurablePackageType("explicit-exif-dates-v1", BuildExplicitExifDatePackage);
        _scheduler.RegisterDurablePackageType("info-batch-edit-v1",BuildInfoBatchEditPackage);
        _scheduler.RegisterDurablePackageType(RotationRecipeType, BuildGalleryRotationPackage);
        _scheduler.RegisterDurablePackageType("gpx-write-v1", BuildGpxWritePackage);
        _scheduler.RegisterDurablePackageType("undo-restore-v1", BuildUndoRestorePackage);
        _scheduler.RegisterDurablePackageType("undo-restore-v2", BuildUndoRestorePackage);
        _scheduler.RegisterDurablePackageType("image-crop-v1", BuildCropPackage);
        _scheduler.RegisterDurablePackageType("image-edit-v1", BuildEditPackage);
        _scheduler.RegisterDurablePackageType("image-edit-v2", BuildEditPackage);
        _scheduler.RegisterDurablePackageType("image-rename-v1", BuildImageRenamePackage);
        _scheduler.RegisterDurablePackageType("folder-rename-v1", BuildFolderRenamePackage);
        _scheduler.RegisterDurablePackageType("folder-copy-v1",BuildFolderCopyPackage);
        _scheduler.RegisterDurablePackageType(FavoriteSyncRecipeType,BuildFavoriteSyncPackage);
        _scheduler.RegisterDurablePackageType(VirtualExportRecipeType,BuildVirtualExportPackage);
        _scheduler.RegisterDurablePackageType("folder-copy-v2",BuildProgressiveFolderCopyPackage);
        _scheduler.RegisterDurablePackageType("folder-move-v1",BuildFolderMovePackage);
        _scheduler.ReconcileCanceledFolderMove=ReconcileCanceledFolderMove;
        _scheduler.RegisterDurablePackageType("folder-filesystem-delete-v1", BuildFolderDeletePackage);
        _scheduler.RegisterDurablePackageType(DevelopmentLinkRecipeType,BuildDevelopmentLinkPackage);
        _scheduler.RegisterDurablePackageType(ExternalCommitType, BuildExternalCommitPackage);
        _scheduler.RegisterDurablePackageType(ExternalBatchCommitType, BuildExternalBatchCommitPackage);
        _scheduler.RegisterDurablePackageType("manual-folder-scan-v1", BuildManualFolderScanPackage);
        _scheduler.RegisterDurablePackageType("import-error-retry-v1", BuildImportErrorRetryPackage);
        _scheduler.RegisterDurablePackageType("manual-scan-all-v1", BuildScanAllPackage);
        _scheduler.RegisterDurablePackageType("gallery-transfer-v1", BuildDurableGalleryTransferPackage);
        _scheduler.RegisterDurablePackageType("gallery-delete-v1", BuildDurableDeletePackage);
        _scheduler.RegisterDurablePackageType("create-gallery-folder-v1", BuildCreateGalleryFolderPackage);
        _folderRepository = new FolderRepository(_database);
        _folderRepository.ReleaseStartupImportPauses();
        _imageCatalog = new ImageCatalogRepository(_database);
        var thumbnailMedia = new ThumbnailCache();
        _faceCatalog = new FaceCatalogRepository(_database);
        _faceCatalog.SwitchToSelectedAnalysis();
        int discardedFaces=_faceCatalog.ClearUnassignedOnce();
        if(discardedFaces>0)
            PCasaDiagnostics.WriteMessage("Face.UpgradeCleanup",$"Removed {discardedFaces} unassigned observations; retained photos, analysis receipts and confirmed/ignored faces.");
        SubscribeWorkspaceFaceEvents();
        var modelDirectory = Path.Combine(AppContext.BaseDirectory, "face-models");
        var runtimeDirectory = Path.Combine(AppContext.BaseDirectory, "face-runtime");
        _faceRuntimeAvailable = WindowsFaceRuntime.IsPresent(runtimeDirectory) &&
            Directory.Exists(modelDirectory);
        _faceTensors = new LazyFaceTensors(modelDirectory,runtimeDirectory);
        var facePipeline = new IntelFacePipeline(_faceTensors);
        // Keep recovery registered even if the payload is absent.
        _faceJobs = new FaceAnalysisScheduler(_scheduler, _faceCatalog,
            new PCasaFaceRuntimeInference(_faceRuntimeAvailable,
                new VipsFaceInference(facePipeline, thumbnailMedia)),PrepareFacePreviews,selectedOnly:true,finishSelected:FinishExplicitFaceWork);
        _faceJobs.RetireDirectoryRecipes(_database);
        _folderScanner = new FolderScanner(_imageCatalog, thumbnailMedia, _folderRepository,
            pixelFingerprint:DuplicateGallery.TryPixelFingerprint);
        InitializeAppearance();
        // CardDAV is independent of the local first gallery frame.
        // Start it after that frame, not during the initial SQLite projection.
        foreach (var recovered in renameRecovery.Applied)
        {
            try
            {
                RebaseRenamedTreePreferences(recovered.Source, recovered.Target,
                    recovered.CanonicalSource, recovered.CanonicalTarget);
                new UndoHistoryService(UndoOptions.Load())
                    .RebaseSourcePaths(recovered.Source, recovered.Target,
                        subtree: true);
                if (!new DurablePackageJournal(_database).Pending().Any(row =>
                    row.Key == recovered.Id && row.Type == "folder-rename-v1"))
                    renameService.CompleteDirectoryRename(recovered.Id);
                PCasaDiagnostics.WriteMessage("Rename.FolderRecovered",
                    $"Completed interrupted folder rename {recovered.Source} -> {recovered.Target}");
            }
            catch (Exception ex)
            {
                // Retain the durable receipt, so recovery remains retryable.
                PCasaDiagnostics.Write("Rename.FolderRecoveryFollowup", ex);
            }
        }
        foreach (var unresolved in renameRecovery.Unresolved)
            PCasaDiagnostics.WriteMessage("Rename.FolderNeedsReview",
                $"Rename from {unresolved.Source} to {unresolved.Target} " +
                "could not be verified. The durable receipt is retained.");
        // Alpha.47: only the CURRENT process may own an external edit.
        // Abandoned files from a crash are discarded, never resurrected as
        // a task that would suspend the startup/background scanner.
        // Accepted external results belong to durable jobs. Only abandoned,
        // unconfirmed editor sessions may be retired on startup.
        if (!HasPendingExternalWrites())
        {
            try { ExternalEditTransaction.RetirePreviousProcessSession(); }
            catch (Exception ex) { PCasaDiagnostics.Write("ExternalEdit.StartupCleanup", ex); }
            RecoverExternalEditSchedulerLease();
        }
        _ = WarmExternalEditorIconsAsync();
        RegisterWorkspaceWindow();
        LogStartupStage("window-constructed");
    }

    private void SubscribeWorkspaceFaceEvents()
    {
        _database.FaceMembershipCommitted += OnFaceMembershipCommitted;
        _database.FaceAnalysisResultCommitted += OnFaceAnalysisResultCommitted;
        Closed += (_,_) =>
        {
            _database.FaceMembershipCommitted -= OnFaceMembershipCommitted;
            _database.FaceAnalysisResultCommitted -= OnFaceAnalysisResultCommitted;
        };
    }

    private bool _folderRemovalPending;
    private string? _pendingFolderRemovalPath;

    // Pure UI projection fence while an optimistic manual removal is in
    // flight. It never decides the persisted catalog outcome.
    private bool IsPendingFolderRemovalHidden(string path)
        => _folderRemovalPending &&
            _pendingFolderRemovalPath is string subtree &&
            FolderExclusionRules.IsAtOrBelow(path, subtree);

    private async Task PrepareFolderRemovalAsync(long folderId, string? subtreePath = null,
        bool dropQueuedRequests = true)
    {
        if (_folderRemovalPending)
            throw new InvalidOperationException("Eine Ordnerentfernung läuft bereits.");

        // Invalidate ongoing work immediately, without waiting for unrelated
        // slow SMB enumeration or decoding. Commit fences prevent obsolete
        // scanner results from becoming visible after the removal decision.
        _folderRemovalPending = true;
        _pendingFolderRemovalPath = subtreePath;
        _backgroundDebounceTimer?.Stop();
        try
        {
            // Removing one source must not permanently cancel an entire
            // older Scan All / manual package. The scheduler yields its worker;
            // source-generation and exclusion guards invalidate only the
            // affected scan step. Other root steps resume afterward.
            _browseCacheCancellation?.Cancel();
            _cacheMaintenanceCancellation?.Cancel();

            // Do not wait here: a cancelled SMB call is not guaranteed to
            // return promptly. The interactive scheduler lane performs the
            // actual catalog mutation and the source-generation fence protects
            // against still-running obsolete background work.

            if (dropQueuedRequests)
            {
                foreach (var key in _backgroundPending.Keys.ToArray())
                {
                    var request = _backgroundPending[key];
                    if (request.MonitoredFolderId == folderId &&
                        (subtreePath is null ||
                         FolderExclusionRules.IsAtOrBelow(request.Path, subtreePath)))
                        _backgroundPending.Remove(key);
                }
            }
        }
        catch
        {
            CompleteFolderRemoval();
            throw;
        }
    }

    private void CompleteFolderRemoval()
    {
        _pendingFolderRemovalPath = null;
        _folderRemovalPending = false;
        if (_backgroundPending.Count > 0 && _backgroundScanSettings?.Enabled == true)
            _backgroundDebounceTimer?.Start();
    }

    private void FolderTreeToggle_Click(object sender, RoutedEventArgs e)
    {
        // Only a presentation flag on the existing trees. The native
        // controls keep their identities, children, expansion and scroll.
        _folderTreeSettings.Compressed = !_folderTreeSettings.Compressed;
        ApplyFolderPathDisplay();
        // Persist the small local preference after the next render, without
        // serializing or modifying the existing expansion snapshot.
        if(!_folderPathSaveQueued)
        {
            _folderPathSaveQueued=true;
            _=Dispatcher.BeginInvoke(new Action(()=>
            {
                _folderPathSaveQueued=false;
                _folderTreeSettings.Save();
            }),System.Windows.Threading.DispatcherPriority.Background);
        }
    }

    private bool _folderPathSaveQueued;
    private void ApplyFolderPathDisplay()
    {
        bool full=!_folderTreeSettings.Compressed;
        FolderPathDisplay.SetShowFullPaths(FoldersTree,full);
        FolderPathDisplay.SetShowFullPaths(FlatFoldersTree,full);
        FolderTreeToggleButton.Tag=full?"Active":null;
        FolderTreeToggleButton.ToolTip=full?"Pfadstufen bis zur überwachten Wurzel zusammenfassen":"Vollständige Pfade zeigen";
    }

    // The tree's read-only drop eligibility projection. SQLite remains the
    // sole authority; it is rechecked in each scheduled mutation.
    private IReadOnlyList<(MonitoredFolder Folder, IReadOnlyList<string> ExcludedPaths,
        IReadOnlyList<string> IncludedPaths)> _dropTargetProjection =
        Array.Empty<(MonitoredFolder, IReadOnlyList<string>, IReadOnlyList<string>)>();


    // ONE immutable view of monitored roots and exclusions, read by a
    // background catalog reader. Folder-tree layout, context menus and the
    // folder-manager dialog consume this projection without UI-thread SQLite I/O.
    private IReadOnlyList<(MonitoredFolder Folder, IReadOnlyList<string> ExcludedPaths,
        IReadOnlyList<string> IncludedPaths)> ReadFolderTreeConfigurationSnapshot()
    {
        var roots = _folderRepository.GetAll();
        return roots
            .Select(root => (
                Folder: root,
                ExcludedPaths: (IReadOnlyList<string>)_folderRepository
                    .GetExcludedPaths(root.Id).ToArray(),
                IncludedPaths: (IReadOnlyList<string>)_folderRepository
                    .GetIncludedPaths(root.Id).ToArray()))
            .ToArray();
    }

    private readonly HashSet<string> _createdEmptyFolderPaths =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _rebuildingFolderTree;

    private sealed record FolderTreeModel(
        MonitoredFolder[] MonitoredFolders,
        Dictionary<string, FolderTreeNode> Roots,
        Dictionary<string, FolderTreeNode> NodesByPath,
        HashSet<string> DefaultExpandedPaths,
        Dictionary<string, int> CountTotals);

    private static FolderTreeModel BuildFolderTreeModel(
        IReadOnlyList<(MonitoredFolder Folder, IReadOnlyList<string> ExcludedPaths,
            IReadOnlyList<string> IncludedPaths)> configuration,
        IReadOnlyCollection<PhotoFolderSummary> committedFolders,
        IReadOnlyCollection<string> createdEmptyPaths,
        Func<string, bool>? isHidden = null)
    {
        var hidden = isHidden ?? (_ => false);
        // Pure catalog projection: no WPF object, SQLite call, or filesystem access.
        var rootsWithExclusions = configuration
            .Where(root => !hidden(root.Folder.LocalPath) &&
                !FolderExclusionRules.IsExcluded(
                    root.Folder.LocalPath, root.ExcludedPaths, root.IncludedPaths))
            .ToArray();
        var monitoredFolders = rootsWithExclusions
            .Select(root => root.Folder).ToArray();
        var ownersById = rootsWithExclusions.ToDictionary(root => root.Folder.Id);
        var roots = new Dictionary<string, FolderTreeNode>(StringComparer.OrdinalIgnoreCase);
        var nodesByPath = new Dictionary<string, FolderTreeNode>(StringComparer.OrdinalIgnoreCase);
        var defaultExpandedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var folder in monitoredFolders)
        {
            AddFolderTreePath(
                roots,
                nodesByPath,
                folder.LocalPath,
                folder.CanonicalPath,
                photoFolderId: null,
                imageCount: 0);

            foreach (var part in GetFolderPathHierarchy(folder.LocalPath))
            {
                defaultExpandedPaths.Add(part.FullPath);
            }
        }

        var countTotals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in committedFolders)
        {
            var hierarchy = GetFolderPathHierarchy(folder.LocalPath);
            foreach (var part in hierarchy)
                countTotals[part.FullPath] = countTotals.GetValueOrDefault(part.FullPath) + folder.ImageCount;
            if (!ownersById.TryGetValue(folder.MonitoredFolderId, out var owner) || hidden(folder.LocalPath))
                continue;
            if (
                FolderExclusionRules.IsExcluded(
                    folder.LocalPath, owner.ExcludedPaths, owner.IncludedPaths))
                continue;
            AddFolderTreePath(
                roots, nodesByPath, folder.LocalPath, folder.CanonicalPath,
                folder.Id, folder.ImageCount,
                path => !FolderExclusionRules.IsExcluded(
                    path, owner.ExcludedPaths, owner.IncludedPaths), hierarchy);
        }

        // Targets created through the context menu stay in the folder tree
        // while empty. Scan work still owns their eventual photo catalog.
        foreach (var empty in createdEmptyPaths
            .Where(path => !hidden(path)))
        {
            var owner = rootsWithExclusions
                .Where(root => FolderExclusionRules.IsAtOrBelow(
                    empty, root.Folder.LocalPath))
                .OrderByDescending(root => root.Folder.LocalPath.Length)
                .FirstOrDefault();
            if (owner.Folder is null ||
                FolderExclusionRules.IsExcluded(
                    empty, owner.ExcludedPaths, owner.IncludedPaths))
                continue;
            AddFolderTreePath(roots, nodesByPath, empty, empty, null, 0,
                path => !FolderExclusionRules.IsExcluded(
                    path, owner.ExcludedPaths, owner.IncludedPaths));
        }

        foreach (var root in roots.Values)
        {
            CalculateFolderTreeTotal(root);
        }

        return new FolderTreeModel(monitoredFolders, roots, nodesByPath,
            defaultExpandedPaths, countTotals);
    }

    private void RefreshFolderTree(bool preserveGalleryAnchor = true)
        => RefreshFolderTreeCore(preserveGalleryAnchor, null);

    private void RefreshFolderTreeCore(bool preserveGalleryAnchor, FolderTreeModel? preparedModel)
    {
        if (_rebuildingFolderTree) return;
        _rebuildingFolderTree = true;
        var startupTreeClock = !_folderTreeInitialized
            ? System.Diagnostics.Stopwatch.StartNew() : null;
        RefreshRawFolderMarkers();
        UpdateFolderImageTotal();
        // Catalog-driven refreshes may happen while the tree is hidden.
        // Keep its independent scroll position, including if a path mode
        // button rebuilds its nodes in the background.
        var treeOffset = _folderTreeInitialized
            ? FindTreeScrollViewer(FoldersTree)?.VerticalOffset : null;
        try
        {
        // The physical catalog tree stays alive even while the independent
        // flat list is displayed. Never capture flat rows as tree state.
        var expandedPaths = CaptureExpandedFolderPaths();
        if (_appearance.FolderExpansionsSaved)
        {
            // Compressed paths omit intermediate ancestors. Retain only
            // those previously saved paths that are absent from this
            // rendered tree; visible nodes always win.
            var rendered = CaptureRenderedFolderPaths();
            expandedPaths.UnionWith((_appearance.ExpandedTreePaths ?? [])
                .Where(path => !rendered.Contains(path)));
        }
        // An explicit tree selection can be a parent with no photo-folder ID.
        // Reconstruct that selection by path instead of forcing the active
        // scroll folder whenever a scan rebuilds the tree.
        var selectedPath=ExplorerPermanentSelectionPath()??_appearance.SelectedTreePath;
        var useDefaultExpansion = !_folderTreeInitialized || FoldersTree.Items.Count == 0;
        if (useDefaultExpansion && _appearance.FolderExpansionsSaved)
            expandedPaths = new HashSet<string>(_appearance.ExpandedTreePaths ?? [], StringComparer.OrdinalIgnoreCase);

        _explorerInsertedPaths.Clear(); // Old temporary paths cannot classify rebuilt catalog nodes.
        FoldersTree.Items.Clear();
        _folderTreeItems.Clear();
        _deferredFolderChildren.Clear();
        _deferredFolderIds.Clear();

        var committedFolders = _photoFolders.ToDictionary(folder => folder.Id);
        foreach (var (id, latest) in _liveFolderCountSummaries)
        {
            if (latest is null) committedFolders.Remove(id);
            else committedFolders[id] = latest;
        }
        var model = preparedModel ?? BuildFolderTreeModel(_dropTargetProjection,
            committedFolders.Values, _createdEmptyFolderPaths, IsPendingFolderRemovalHidden);
        var monitoredFolders = model.MonitoredFolders;
        var roots = model.Roots;
        var nodesByPath = model.NodesByPath;
        var defaultExpandedPaths = model.DefaultExpandedPaths;

        var pathsToExpand = useDefaultExpansion && !_appearance.FolderExpansionsSaved
            ? defaultExpandedPaths
            : expandedPaths;

        // Both path-label modes use the same compact logical topology.
        // No path-display flag may be interpreted as expansion intent.
        _deferredExpansionPaths = new HashSet<string>(pathsToExpand, StringComparer.OrdinalIgnoreCase);
        ApplyFolderPathDisplay();

        if (startupTreeClock is not null)
            LogStartupStage($"folder-tree-model: {startupTreeClock.ElapsedMilliseconds} ms");
        foreach (var root in roots.Values.OrderBy(node=>IsConvertedVirtualFolderRoot(node.FullPath)?0:1)
                     .ThenBy(node=>node.DisplayName,StringComparer.CurrentCultureIgnoreCase))
        {
            if(IsConvertedVirtualFolderRoot(root.FullPath))
            {
                if(root.Children.Count>0)
                {
                    var converted=CreateFolderTreeItem(root,pathsToExpand);
                    if(useDefaultExpansion&&!_appearance.FolderExpansionsSaved)converted.IsExpanded=true;
                    AddFolderWithFavorite(FoldersTree,converted);
                }
                continue;
            }
            // Each monitored root under this drive/share is visible, together
            // with ALL its children and siblings. Only unnecessary ancestors
            // (such as Users/user in C:\Users\user\Pictures) disappear.
            var monitoredUnderDrive = monitoredFolders
                .Where(folder => FolderExclusionRules.IsAtOrBelow(
                    folder.LocalPath, root.FullPath))
                .Select(folder => FolderExclusionRules.Normalize(folder.LocalPath))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path.Length)
                .ThenBy(path => path, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();

            var directMonitoredRoots = monitoredUnderDrive
                .Where(path => !monitoredUnderDrive.Any(other =>
                    !string.Equals(path, other, StringComparison.OrdinalIgnoreCase) &&
                    FolderExclusionRules.IsAtOrBelow(path, other)))
                .ToArray();

            if (directMonitoredRoots.Any(path =>
                    string.Equals(path,
                        FolderExclusionRules.Normalize(root.FullPath),
                        StringComparison.OrdinalIgnoreCase)))
            {
                // A drive/share root itself is monitored: display its entire
                // subtree, not a duplicate root nested inside itself.
                AddFolderWithFavorite(FoldersTree,CreateFolderTreeItem(root, pathsToExpand));
                continue;
            }

            var driveItem = CreateFolderTreeItem(
                root, pathsToExpand, includeChildren: false);

            foreach (var monitoredPath in directMonitoredRoots
                         .OrderBy(path => path, StringComparer.CurrentCultureIgnoreCase))
            {
                if (!nodesByPath.TryGetValue(monitoredPath, out var monitoredNode))
                    continue;

                // E.g. C: > Pictures > _a, _Christina, Himmel ...
                // The monitored node stays expanded so its siblings are visible.
                var monitoredItem = CreateFolderTreeItem(monitoredNode, pathsToExpand);
                // First launch opens monitored roots for discoverability.
                // Once the user has saved tree state, never force-open the
                // root after a scan rebuild or PCasa restart.
                if (useDefaultExpansion && !_appearance.FolderExpansionsSaved)
                    monitoredItem.IsExpanded = true;
                AddFolderWithFavorite(driveItem,monitoredItem);
            }

            // Same policy for the drive/share node. An explicitly collapsed
            // drive stays collapsed on every subsequent launch.
            if (useDefaultExpansion && !_appearance.FolderExpansionsSaved)
                driveItem.IsExpanded = true;
            AddFolderWithFavorite(FoldersTree,driveItem);
        }


        AppendCustomVirtualFavorites(FoldersTree,false);
        PlaceVirtualRoot(FoldersTree);
        if(_virtualFolderCounts.Count==0)_=RefreshVirtualCountsAsync();
        if (startupTreeClock is not null)
            LogStartupStage($"folder-tree-items: {startupTreeClock.ElapsedMilliseconds} ms cumulative");
        // Flat rows have a different visual owner: rebuilding them never
        // clears, selects or scrolls the real catalog tree.
        UpdateFlatCollapsedPathsFromTree();
        if (_appearance.FlatFolderView)
            RefreshFlatFolderList();

        _folderTreeInitialized = true;
        SyncFolderViewModeButtons();
        ApplyFolderViewVisibility();

        var selectedItem = selectedPath is string path
            ? FindVisibleFolderTreeItemByPath(FoldersTree, path) : null;
        if(_virtualFolderId is string collectionId)
            selectedItem=FindVirtualFolderNode(FoldersTree,collectionId)??selectedItem;
        if(_virtualFavoriteFolder is long virtualId)
            selectedItem=FindVirtualFavoriteNode(FoldersTree,virtualId)??selectedItem;
        if (selectedItem is null && _activePhotoFolderId is long activeId&&
            _photoFolders.FirstOrDefault(folder=>folder.Id==activeId) is { } activeFolder)
            selectedItem=FindVisibleFolderTreeItemByPath(FoldersTree,activeFolder.LocalPath);
        if (selectedItem is null)
            selectedItem = FirstPhotoFolderTreeItem(FoldersTree)
                ?? FoldersTree.Items.OfType<TreeViewItem>().FirstOrDefault();
        if (selectedItem?.Tag is VirtualFolderTag or VirtualFavoriteTag&&VirtualCollectionActive)
            FolderTreeNavigation.ExpandAncestors(FoldersTree,selectedItem);
        else if (selectedItem is not null)
            selectedItem=FolderTreeNavigation.VisibleAncestor(FoldersTree,selectedItem);
        if (selectedItem is not null)
        {
            _syncingFolderSelection = true;
            try { selectedItem.IsSelected = true; }
            finally { _syncingFolderSelection = false; }
        }

        ApplyFolderAvailabilityToTree();
        UpdateGalleryFolderVisibility(preserveGalleryAnchor);
        ExplorerCatalogTreeRebuilt();
        // Rebuild counter identities only when the *tree* is rebuilt.
        // The live scan path below patches affected ancestors instead of
        // re-walking every NAS folder for each 200-ms count notification.
        RefreshVisibleFolderCountsCore(model.CountTotals);
        if (treeOffset is double savedOffset && FindTreeScrollViewer(FoldersTree) is { } scroll)
        {
            // Apply the previous physical viewport to the NEW measured tree.
            // Do not leave a deferred zero/old offset racing startup reveal
            // or the user's next folder navigation.
            FoldersTree.UpdateLayout();
            scroll.ScrollToVerticalOffset(savedOffset);
            scroll.UpdateLayout();
        }
        }
        finally
        {
            _rebuildingFolderTree = false;
        }
    }

    // An initial catalog projection or explicit tree rebuild can calculate
    // all counters once. Continuous scanner progress is intentionally NOT
    // allowed to run this O(all folders + all tree nodes) routine every 200ms.
    private readonly Dictionary<string, int> _folderCountTotals =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TreeViewItem> _folderCountItems =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _folderCountLabels =
        new(StringComparer.OrdinalIgnoreCase);

    private void UpdateFolderImageTotal()
    {
        if (FolderImageTotalText is not null)
            FolderImageTotalText.Text =
                $"({(_liveCatalogImageCount ?? _lastCatalogImageCount):N0})";
        LayoutFolderHeader();
    }

    private void RefreshVisibleFolderCounts() => RefreshVisibleFolderCountsCore(null);

    private void RefreshVisibleFolderCountsCore(IReadOnlyDictionary<string, int>? preparedTotals)
    {
        UpdateFolderImageTotal();
        if (_appearance.FlatFolderView)
            RefreshFlatFolderCounts();
        _folderCountTotals.Clear();
        if (preparedTotals is not null)
        {
            foreach (var (path, count) in preparedTotals)
                _folderCountTotals[path] = count;
        }
        else
        {
            var folderCounts = _photoFolders.ToDictionary(folder => folder.Id);
            foreach (var (id, latest) in _liveFolderCountSummaries)
            {
                if (latest is null) folderCounts.Remove(id);
                else folderCounts[id] = latest;
            }
    
            foreach (var folder in folderCounts.Values)
                foreach (var part in GetFolderPathHierarchy(folder.LocalPath))
                {
                    _folderCountTotals.TryGetValue(part.FullPath, out var count);
                    _folderCountTotals[part.FullPath] = count + folder.ImageCount;
                }
        }

        _folderCountItems.Clear();
        _folderCountLabels.Clear();
        IndexNodes(FoldersTree);
        ApplyMatchingFolderProjection();
        void IndexNodes(ItemsControl container)
        {
            foreach (var item in container.Items.OfType<TreeViewItem>())
            {
                if (item.Tag is FolderTreeTag tag)
                {
                    var name = GetFolderPathHierarchy(tag.FullPath)[^1].DisplayName;
                    _folderCountItems[tag.FullPath] = item;
                    _folderCountLabels[tag.FullPath] = name;
                    _folderCountTotals.TryGetValue(tag.FullPath, out var count);
                    var expected = count > 0 ? $"{name} ({count:N0})" : name;
                    if (!string.Equals(item.Header as string, expected,
                        StringComparison.Ordinal))
                        item.Header = expected;
                }
                IndexNodes(item);
            }
        }
    }

    // A scanner commit changes only ONE photo-folder identity. The entire
    // folder tree may contain thousands of nested NAS folders: update that
    // photo-folder's ancestors instead of re-enumerating every other folder
    // and rebuilding all WPF labels in response to a single image.
    private void ApplyLiveFolderCounts(
        IReadOnlyDictionary<long, PhotoFolderSummary?> changes, int imageCount)
    {
        if (_folderCountItems.Count == 0 && FoldersTree.Items.Count > 0)
            RefreshVisibleFolderCounts();

        var affected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var published = _photoFolders.ToDictionary(folder => folder.Id);
        foreach (var (id, latest) in changes)
        {
            var previous = _liveFolderCountSummaries.TryGetValue(id, out var older)
                ? older : published.GetValueOrDefault(id);
            if (previous is not null)
                Accumulate(previous, -previous.ImageCount);
            if (latest is not null)
                Accumulate(latest, latest.ImageCount);

            _liveFolderCountSummaries[id] = latest;
            if (latest is not null && !HasCatalogTreeFolder(id))
                ShowScannedPhotoFolder(new ScanProgress(0, 0, 0, 0, null,
                    DiscoveredPhotoFolderId: id,
                    DiscoveredPhotoFolderPath: latest.LocalPath));
        }

        RefreshRawFolderMarkers();
        _liveCatalogImageCount = imageCount;
        _liveFolderCountSerial++;
        if (changes.Any(change => change.Value is not null &&
            !HasCatalogTreeFolder(change.Key)))
        {
            RefreshFolderTree(preserveGalleryAnchor: true);
            return;
        }
        UpdateFolderImageTotal();
        if (_appearance.FlatFolderView)
        {
            // Count changes must not recreate the entire flat list every
            // 200 ms and unexpectedly scroll away from the selected folder.
            var flatIds = FlatFolderRows()
                .Select(item => (item.Tag as FolderTreeTag)?.PhotoFolderId)
                .Where(id => id.HasValue).Select(id => id!.Value).ToHashSet();
            var membershipChanged = changes.Any(change =>
                (change.Value?.ImageCount > 0) != flatIds.Contains(change.Key));
            if (membershipChanged) RefreshFlatFolderList();
            else RefreshFlatFolderCounts();
        }
        foreach (var path in affected)
        {
            if (!_folderCountItems.TryGetValue(path, out var item))
            {
                // Count updates never instantiate a collapsed subtree.
                item = FindMaterializedFolderTreeItem(FoldersTree, path);
                if (item is null) continue;
                _folderCountItems[path] = item;
            }
            if (!_folderCountLabels.TryGetValue(path, out var label))
            {
                label = GetFolderPathHierarchy(path)[^1].DisplayName;
                _folderCountLabels[path] = label;
            }

            _folderCountTotals.TryGetValue(path, out var count);
            if(_matchingPathCounts is not null)count=_matchingPathCounts.GetValueOrDefault(path);
            var expected = count > 0 ? $"{label} ({count:N0})" : label;
            if (!string.Equals(item.Header as string, expected,
                StringComparison.Ordinal))
                item.Header = expected;
        }

        void Accumulate(PhotoFolderSummary folder, int delta)
        {
            if (delta == 0) return;
            foreach (var part in GetFolderPathHierarchy(folder.LocalPath))
            {
                _folderCountTotals.TryGetValue(part.FullPath, out var earlier);
                _folderCountTotals[part.FullPath] = Math.Max(0, earlier + delta);
                affected.Add(part.FullPath);
            }
        }
    }

    private TreeViewItem? FirstPhotoFolderTreeItem(ItemsControl parent)
    {
        foreach (var item in parent.Items.OfType<TreeViewItem>())
        {
            if (item.Tag is FolderTreeTag { PhotoFolderId: not null }) return item;
            if (_deferredFolderChildren.TryGetValue(item, out var deferred))
            {
                var first = EnumerateLogicalNodes(deferred).FirstOrDefault(node => node.PhotoFolderId.HasValue);
                if (first is not null) return FindFolderTreeItemByPath(item, first.FullPath);
                continue;
            }
            if (FirstPhotoFolderTreeItem(item) is { } nested) return nested;
        }
        return null;
    }

    private void SaveFolderTreeState()
    {
        // Do not replace a valid previous snapshot with an empty startup
        // tree before the catalog projection has been initialized.
        if (_rebuildingFolderTree || !_folderTreeInitialized ||
            FoldersTree.Items.Count == 0) return;

        var expanded = CaptureExpandedFolderPaths();
        // In compact tree mode some parents are omitted from the UI, not
        // intentionally collapsed. Keep their last saved expansion value.
        var renderedPaths = CaptureRenderedFolderPaths();
        expanded.UnionWith((_appearance.ExpandedTreePaths ?? [])
            .Where(path => !renderedPaths.Contains(path)));
        // Explorer-only rows are not persistent catalog expansion state.
        expanded.ExceptWith(_explorerInsertedPaths);

        _appearance.FolderExpansionsSaved = true;
        _appearance.ExpandedTreePaths = expanded
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        SaveAppearance();
    }

    private static void AddFolderTreePath(
        IDictionary<string, FolderTreeNode> roots,
        IDictionary<string, FolderTreeNode> nodesByPath,
        string localPath,
        string canonicalPath,
        long? photoFolderId,
        int imageCount,
        Func<string, bool>? includeAncestor = null,
        IReadOnlyList<(string DisplayName, string FullPath)>? hierarchy = null)
    {
        FolderTreeNode? parent = null;
        var skipped = new List<string>();
        foreach (var part in hierarchy ?? GetFolderPathHierarchy(localPath))
        {
            if (includeAncestor is not null && !includeAncestor(part.FullPath))
            {
                skipped.Add(part.DisplayName);
                continue;
            }
            if (!nodesByPath.TryGetValue(part.FullPath, out var node))
            {
                // A re-included descendant must be reachable without a
                // visible tree node for its excluded ancestor.
                var label = skipped.Count == 0 ? part.DisplayName :
                    string.Join("\\", skipped.Append(part.DisplayName));
                node = new FolderTreeNode(label, part.FullPath);
                nodesByPath.Add(part.FullPath, node);

                if (parent is null)
                {
                    roots[part.FullPath] = node;
                }
                else
                {
                    parent.Children.Add(node);
                }
            }

            parent = node;
            skipped.Clear();
        }

        if (parent is null)
        {
            return;
        }

        parent.CanonicalPath = canonicalPath;
        if (photoFolderId is long id)
        {
            parent.PhotoFolderId = id;
            parent.DirectImageCount = imageCount;
        }
    }

    private static IReadOnlyList<(string DisplayName, string FullPath)> GetFolderPathHierarchy(
        string path)
    {
        var normalized = Path.GetFullPath(path).Replace('/', '\\');
        var rootPath = Path.GetPathRoot(normalized)?.Replace('/', '\\');
        // The conversion destination is an ordinary physical catalog path,
        // presented once under its own top-level group instead of under C:.
        if(IsConvertedVirtualFolder(normalized)||IsConvertedVirtualFolderRoot(normalized))
        {
            var converted=FolderExclusionRules.Normalize(ConvertedVirtualFolderRoot);
            var projection=new List<(string DisplayName,string FullPath)>
                {(UiLanguage.T("Konvertierte virtuelle Ordner"),converted)};
            var current=converted;
            foreach(var segment in Path.GetRelativePath(converted,normalized).Split(Path.DirectorySeparatorChar,StringSplitOptions.RemoveEmptyEntries))
            {
                if(segment==".")continue;
                current=Path.Combine(current,segment);
                projection.Add((segment,current));
            }
            return projection;
        }
        var result = new List<(string DisplayName, string FullPath)>();

        if (string.IsNullOrEmpty(rootPath))
        {
            var segments = normalized.Split(
                '\\',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var current = string.Empty;
            foreach (var segment in segments)
            {
                current = string.IsNullOrEmpty(current)
                    ? segment
                    : Path.Combine(current, segment);
                result.Add((segment, current));
            }

            return result;
        }

        var rootDisplayName = rootPath.TrimEnd('\\');
        if (string.IsNullOrWhiteSpace(rootDisplayName))
        {
            rootDisplayName = rootPath;
        }

        result.Add((rootDisplayName, rootPath));

        var remainder = normalized[rootPath.Length..].Trim('\\');
        if (remainder.Length == 0)
        {
            return result;
        }

        var currentPath = rootPath;
        foreach (var segment in remainder.Split(
                     '\\',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            currentPath = Path.Combine(currentPath, segment).Replace('/', '\\');
            result.Add((segment, currentPath));
        }

        return result;
    }

    private static int CalculateFolderTreeTotal(FolderTreeNode node)
    {
        var total = node.DirectImageCount;
        foreach (var child in node.Children)
        {
            total += CalculateFolderTreeTotal(child);
        }

        node.TotalImageCount = total;
        return total;
    }

    private TreeViewItem CreateFolderTreeItem(
        FolderTreeNode node,
        IReadOnlySet<string> expandedPaths,
        bool includeChildren = true)
    {
        var count = !_rebuildingFolderTree && _folderCountTotals.TryGetValue(node.FullPath, out var liveCount)
            ? liveCount : node.TotalImageCount;
        var header = count > 0 ? $"{node.DisplayName} ({count:N0})" : node.DisplayName;

        var item = new TreeViewItem
        {
            // Keep the header a string: the global TreeViewItem DataTemplate
            // already owns icons, folder names, status and clipping.
            Header = header,
            Tag = CreateFolderTreeTag(node.FullPath, node.PhotoFolderId),
            AllowDrop = true,
            IsExpanded = expandedPaths.Contains(node.FullPath)
        };

        ToolTipService.SetIsEnabled(item, false);
        if(_matchingPathCounts is not null)ApplyMatchingTreeItem(item,node.FullPath,node.DisplayName);

        if (node.PhotoFolderId is long photoFolderId)
        {
            _folderTreeItems[photoFolderId] = item;
            _deferredFolderIds.Remove(photoFolderId);
        }

        if (includeChildren)
        {
            var children = OrderedLogicalChildren(node).ToArray();
            if (item.IsExpanded)
                foreach (var child in children)
                    AddFolderWithFavorite(item,CreateFolderTreeItem(child, expandedPaths));
            else if (children.Length > 0)
            {
                _deferredFolderChildren[item] = children;
                foreach (var child in EnumerateLogicalNodes(children))
                    if (child.PhotoFolderId is long id)
                        _deferredFolderIds[id] = child.FullPath;
                item.Items.Add(new TreeViewItem
                {
                    Tag = DeferredFolderSentinelTag,
                    Visibility = Visibility.Collapsed, IsEnabled = false
                });
            }
        }
        // A local handler runs before the tree's routed expansion event,
        // including during programmatic/Explorer/bulk expansion.
        item.Expanded += (_, args) =>
        {
            if (ReferenceEquals(args.OriginalSource, item)) MaterializeFolderChildren(item);
        };
        return item;
    }

    private static IEnumerable<FolderTreeNode> OrderedLogicalChildren(FolderTreeNode node)
        => node.Children.OrderBy(child => child.DisplayName, StringComparer.CurrentCultureIgnoreCase);

    private static IEnumerable<FolderTreeNode> EnumerateLogicalNodes(IEnumerable<FolderTreeNode> nodes)
    {
        foreach (var node in nodes)
        {
            yield return node;
            foreach (var child in EnumerateLogicalNodes(OrderedLogicalChildren(node)))
                yield return child;
        }
    }

    private void MaterializeFolderChildren(TreeViewItem item)
    {
        if (!_deferredFolderChildren.Remove(item, out var children)) return;
        foreach (var sentinel in item.Items.OfType<TreeViewItem>()
            .Where(child => ReferenceEquals(child.Tag, DeferredFolderSentinelTag)).ToArray())
            item.Items.Remove(sentinel);
        foreach (var child in children)
        {
            var row = CreateFolderTreeItem(child, _deferredExpansionPaths);
            AddFolderWithFavorite(item,row);
            SetFolderTreeAvailability(row,
                item.Tag is FolderTreeTag parent && IsPathKnownOffline(parent.FullPath));
            RegisterMaterializedFolderCounts(row);
            if (_explorerModeActive)
                AddExplorerExpanders(row);
        }
    }

    private void RegisterMaterializedFolderCounts(TreeViewItem item)
    {
        if (item.Tag is not FolderTreeTag tag) return;
        var label = GetFolderPathHierarchy(tag.FullPath)[^1].DisplayName;
        _folderCountItems[tag.FullPath] = item;
        _folderCountLabels[tag.FullPath] = label;
        if (!_rebuildingFolderTree && _folderCountTotals.TryGetValue(tag.FullPath, out var count))
            item.Header = count > 0 ? $"{label} ({count:N0})" : label;
        ApplyMatchingTreeItem(item,tag.FullPath,label);
        foreach (var child in item.Items.OfType<TreeViewItem>())
            RegisterMaterializedFolderCounts(child);
    }

    private static TreeViewItem? FindMaterializedFolderTreeItem(ItemsControl parent, string path)
    {
        foreach (var item in parent.Items.OfType<TreeViewItem>())
        {
            if (item.Tag is not FolderTreeTag tag) continue;
            if (string.Equals(tag.FullPath, path, StringComparison.OrdinalIgnoreCase)) return item;
            if (FolderExclusionRules.IsAtOrBelow(path, tag.FullPath) &&
                FindMaterializedFolderTreeItem(item, path) is { } descendant) return descendant;
        }
        return null;
    }

    private HashSet<string> CaptureRenderedFolderPaths()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Visit(FoldersTree);
        return result;
        void Visit(ItemsControl parent)
        {
            foreach (var child in parent.Items.OfType<TreeViewItem>())
            {
                if(child.Tag is FolderTreeTag tag)
                {
                    if(_explorerInsertedPaths.Contains(tag.FullPath))continue;
                    result.Add(tag.FullPath);
                }
                if (_deferredFolderChildren.TryGetValue(child, out var deferred))
                    foreach (var node in EnumerateLogicalNodes(deferred)) result.Add(node.FullPath);
                Visit(child);
            }
        }
    }

    private HashSet<string> CaptureExpandedFolderPaths()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in FoldersTree.Items.OfType<TreeViewItem>())
        {
            CaptureExpandedFolderPaths(item, result);
        }

        return result;
    }

    private void CaptureExpandedFolderPaths(
        TreeViewItem item,
        ISet<string> result)
    {
        RememberVirtualFavoriteContainer(item);
        if(item.Tag is FolderTreeTag tag)
        {
            if(_explorerInsertedPaths.Contains(tag.FullPath))return;
            if(item.IsExpanded)result.Add(tag.FullPath);
        }

        if (_deferredFolderChildren.TryGetValue(item, out var deferred))
            foreach (var node in EnumerateLogicalNodes(deferred))
                if (_deferredExpansionPaths.Contains(node.FullPath)) result.Add(node.FullPath);
        foreach (var child in item.Items.OfType<TreeViewItem>())
        {
            CaptureExpandedFolderPaths(child, result);
        }
    }

    // Resolve only the materialized visible path. A closed branch is a
    // valid highlight; passive navigation must not instantiate its subtree.
    private TreeViewItem? FindVisibleFolderTreeItemByPath(ItemsControl parent,string path)
    {
        foreach(var item in parent.Items.OfType<TreeViewItem>())
        {
            if(item.Tag is not FolderTreeTag tag)continue;
            if(string.Equals(tag.FullPath,path,StringComparison.OrdinalIgnoreCase))return item;
            if(!FolderExclusionRules.IsAtOrBelow(path,tag.FullPath))continue;
            return item.IsExpanded?FindVisibleFolderTreeItemByPath(item,path)??item:item;
        }
        return null;
    }

    private TreeViewItem? FindFolderTreeItemByPath(ItemsControl parent, string path)
    {
        if (parent is TreeViewItem branch && _deferredFolderChildren.TryGetValue(branch, out var deferred) &&
            deferred.Any(node => FolderExclusionRules.IsAtOrBelow(path, node.FullPath)))
            MaterializeFolderChildren(branch);
        foreach (var item in parent.Items.OfType<TreeViewItem>())
        {
            if (item.Tag is not FolderTreeTag tag) continue;
            if (string.Equals(tag.FullPath, path, StringComparison.OrdinalIgnoreCase))
                return item;
            if (FolderExclusionRules.IsAtOrBelow(path, tag.FullPath) &&
                FindFolderTreeItemByPath(item, path) is { } descendant)
                return descendant;
        }
        return null;
    }

    // The physical order of nodes in the visible tree is the one source of
    // truth for gallery sections. Traverse even collapsed children so a
    // later expansion cannot change an unrelated folder's sort position.
    private IReadOnlyDictionary<long, int> CaptureGalleryFolderOrder()
    {
        var positions = new Dictionary<long, int>();
        foreach (var root in FoldersTree.Items.OfType<TreeViewItem>())
            CaptureGalleryFolderOrder(root, positions);
        return positions;
    }

    private void CaptureGalleryFolderOrder(TreeViewItem item,
        IDictionary<long, int> positions)
    {
        if (item.Tag is FolderTreeTag { PhotoFolderId: long id } &&
            !positions.ContainsKey(id))
            positions.Add(id, positions.Count);
        if (_deferredFolderChildren.TryGetValue(item, out var deferred))
            foreach (var node in EnumerateLogicalNodes(deferred))
                if (node.PhotoFolderId is long logicalId && !positions.ContainsKey(logicalId))
                    positions.Add(logicalId, positions.Count);
        foreach (var child in item.Items.OfType<TreeViewItem>())
            CaptureGalleryFolderOrder(child, positions);
    }

    private void UpdateActiveFolderDisplay(long photoFolderId, bool updateTreeSelection)
    {
        var folder = _photoFolders.FirstOrDefault(candidate => candidate.Id == photoFolderId);
        if (folder is null)
        {
            return;
        }

        // Active folder is highlighted in the folder tree itself.
        // No duplicate "Galerie / Sortierung" header occupies image space.

        if (VirtualCollectionActive || _appearance.FlatFolderView || !updateTreeSelection ||
            FindVisibleFolderTreeItemByPath(FoldersTree,folder.LocalPath) is not { } treeItem)
        {
            return;
        }

        if(treeItem.IsSelected)return;
        var visible=treeItem;
        _syncingFolderSelection = true;
        try
        {
            visible.IsSelected = true;
            visible.BringIntoView();
        }
        finally
        {
            _syncingFolderSelection = false;
        }
    }


}


