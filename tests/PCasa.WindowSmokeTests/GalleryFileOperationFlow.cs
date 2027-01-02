using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PCasa.App.Controls;
using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;

internal static class GalleryFileOperationFlow
{
    public static int Run()
    {
        // SourceFileLocks intentionally uses a bounded stripe table.
        // Pick a fixture where the deliberately locked source does not
        // share a stripe with either path of the independent first move.
        // Otherwise the test itself can block both moves by construction.
        string root;
        do
        {
            root=Path.Combine(Path.GetTempPath(),
                "PCasa-Explorer-Gallery-"+Guid.NewGuid().ToString("N"));
            var blocked=SourceFileLocks.ForPath(Path.Combine(root,"Batch","test-Kopie.jpg"));
            var independentSource=SourceFileLocks.ForPath(Path.Combine(root,"Batch","renamed-manually.jpg"));
            var independentTarget=SourceFileLocks.ForPath(Path.Combine(root,"MidFlight","renamed-manually.jpg"));
            var quietBlocked=SourceFileLocks.ForPath(Path.Combine(root,"MidFlight","test-Kopie.jpg"));
            var priorityBlock=SourceFileLocks.ForPath(Path.Combine(root,"Source","priority-scan-photo.jpg"));
            if(!ReferenceEquals(blocked,independentSource)&&
               !ReferenceEquals(blocked,independentTarget)&&
               !ReferenceEquals(quietBlocked,independentTarget)&&
               !ReferenceEquals(quietBlocked,SourceFileLocks.ForPath(Path.Combine(root,"QuietTransfer","renamed-manually.jpg")))&&
               !ReferenceEquals(priorityBlock,SourceFileLocks.ForPath(Path.Combine(root,"Source","priority-move-photo.jpg")))&&
               !ReferenceEquals(priorityBlock,SourceFileLocks.ForPath(Path.Combine(root,"Destination","priority-move-photo.jpg"))))
                break;
        }while(true);
        var first = Path.Combine(root, "Source");
        var second = Path.Combine(root, "Destination");
        var third = Path.Combine(root, "Moved");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        Directory.CreateDirectory(third);
        var original = Path.Combine(first, "test.jpg");
        var copied = Path.Combine(second, "test.jpg");
        var moved = Path.Combine(third, "test.jpg");
        var duplicate = Path.Combine(first, "test-Kopie.jpg");
        WriteJpeg(original);
        PCasa.App.MainWindow? window = null;
        try
        {
            new BackgroundScanSettings { Enabled = false }.Save();
            var db = new LocalDatabase();
            db.Initialize();
            var folderRepo = new FolderRepository(db);
            folderRepo.Add(root);
            // Establish a known, completed catalog before exercising file
            // transfers. Startup scanning has its own separate real-WPF test.
            var sourceRoot = folderRepo.GetAll().Single(item =>
                string.Equals(item.LocalPath, root,
                    StringComparison.OrdinalIgnoreCase));
            Console.WriteLine("START: Seed catalog for WPF gallery transfers.");
            var initial = new FolderScanner(new ImageCatalogRepository(db),
                new ThumbnailCache(), folderRepo).Scan(sourceRoot);
            if (initial.Failed != 0 || CountInRoot(db, root) != 1)
                throw new Exception("Synthetic JPEG catalog seed unexpected: " +
                    $"Seen={initial.ImageFilesSeen}, Updated={initial.Updated}, " +
                    $"Unchanged={initial.Unchanged}, Failed={initial.Failed}, " +
                    $"Removed={initial.Removed}, CountAll={new ImageCatalogRepository(db).CountAll()}, " +
                    $"Pending={folderRepo.GetPendingInitialScans().Count}, " +
                    $"Root={root}, Files={string.Join(",", Directory.GetFiles(root, "*", SearchOption.AllDirectories))}");
            var app = new PCasa.App.App();
            app.InitializeComponent();
            VerifyRowDrawingReuse();
            Console.WriteLine("START: Construct WPF gallery window.");
            window = new PCasa.App.MainWindow { Width = 1100, Height = 700 };
            window.Show();
            Until(window, () => CountInRoot(db, root) == 1 &&
                folderRepo.GetPendingInitialScans().Count == 0,
                "Initial source image was not indexed.");

            var transferBar=(ProgressBar)window.FindName("StatusTransferProgress");
            var updateTransferBar=typeof(PCasa.App.MainWindow).GetMethod("UpdateStatusTransferProgress",
                BindingFlags.NonPublic|BindingFlags.Instance)!;
            const string sampleTransferKey="folder:copy:progress-test";
            updateTransferBar.Invoke(window,new object?[]{sampleTransferKey,null});
            if(transferBar.Visibility!=Visibility.Visible||!transferBar.IsIndeterminate)
                throw new Exception("Transfer preparation progress is not visible.");
            var sample=new SchedulerJobSnapshot(1,sampleTransferKey,SchedulerPriority.ManualAction,
                SchedulerJobState.Running,DateTimeOffset.UtcNow,null){Processed=4,Total=10};
            updateTransferBar.Invoke(window,new object?[]{sampleTransferKey,sample});
            if(transferBar.IsIndeterminate||Math.Abs(transferBar.Value-40)>0.01)
                throw new Exception("Status progress does not match the scheduler.");
            updateTransferBar.Invoke(window,new object?[]{null,null});
            if(transferBar.Visibility!=Visibility.Collapsed)
                throw new Exception("Finished transfer left a progress bar.");
            Console.WriteLine("PASS: Transfer status bar projects scheduler progress and clears.");

            // Keep a background catalog worker occupied. The copy must
            // START and finish in the dedicated manual lane without waiting.
            var scheduler = (PCasaScheduler?)typeof(PCasa.App.MainWindow)
                .GetField("_scheduler", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(window) ?? throw new Exception("Shared scheduler missing.");
            var entered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var background = scheduler.EnqueueAsync(
                "test:background-blocker", SchedulerPriority.Background,
                async token =>
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(token);
                });
            Exception? transferFailure = null;
            try
            {
                Until(window, () => entered.Task.IsCompleted,
                    "Background scheduler worker never started.");
                Transfer(window, [original], second, move: false);
                var copyJobs = scheduler.Snapshot().Where(item =>
                    item.Key.StartsWith("gallery:file-transfer:", StringComparison.Ordinal)).ToArray();
                if (copyJobs.Length != 1 ||
                    copyJobs[0].SessionWrite ||
                    !new DurablePackageJournal(db).RecentCompleted().Any(row =>
                        row.Key == copyJobs[0].Key && row.Type == "gallery-transfer-v1") ||
                    copyJobs[0].Priority != SchedulerPriority.ManualAction ||
                    copyJobs[0].State != SchedulerJobState.Completed ||
                    new DurablePackageJournal(db).Pending().Any(item =>
                        item.Type == "gallery-transfer-v1") ||
                    background.IsCompleted)
                    throw new Exception(
                        "Single manual copy must complete as one durable scheduler job without waiting for background work.");
            }
            catch (Exception ex)
            {
                transferFailure = ex;
                Console.Error.WriteLine("Manual transfer failed before background cleanup: " + ex);
                Console.Error.WriteLine("Scheduler jobs: " +
                    string.Join(" | ", scheduler.Snapshot().TakeLast(30)
                        .Select(job => $"{job.Key}: {job.Priority}/{job.State}")));
                Console.Error.WriteLine("Durable packages: " +
                    string.Join(" | ", new DurablePackageJournal(db).Pending()
                        .Take(30).Select(item =>
                            $"{item.Key}: {item.Priority}/{item.State} step={item.CompletedSteps}")));
                throw;
            }
            finally
            {
                release.TrySetResult();
                if (transferFailure is null)
                {
                try
                {
                    Until(window, () => background.IsCompleted,
                        "Background worker did not recover after manual copy.");
                }
                catch (TimeoutException ex)
                {
                    var states = string.Join(" | ", scheduler.Snapshot()
                        .Where(job => job.State is SchedulerJobState.Queued or
                            SchedulerJobState.Running or SchedulerJobState.YieldRequested)
                        .Take(30).Select(job =>
                            $"{job.Key}: {job.Priority}/{job.State}"));
                    var pending = string.Join(" | ", new DurablePackageJournal(db)
                        .Pending().Take(30).Select(item =>
                            $"{item.Key}: {item.Priority}/{item.State} step={item.CompletedSteps}"));
                    throw new TimeoutException(
                        $"{ex.Message}; background={background.Status}; "+
                        $"active jobs=[{states}]; durable=[{pending}]", ex);
                }
                background.GetAwaiter().GetResult();
                }
            }
            Console.WriteLine("PASS: Manual file transfer preempts occupied background scheduler.");
            Until(window, () => File.Exists(copied) &&
                CountInRoot(db, root) == 2,
                "Copy did not materialize/index destination.");
            if (!File.Exists(original))
                throw new Exception("Copy deleted original source.");
            Console.WriteLine("PASS: Copy preserved original and indexed second photo.");

            // A move must not re-import or re-encode an already indexed photo.
            // Preserve identity, EXIF, tags, all cache offsets and the cached
            // thumbnail path; the WPF gallery must show the target immediately.
            var preservedId = CatalogIdAt(db, copied);
            var beforeCache = ThumbnailIdentities(db, preservedId);
            if (beforeCache.Length == 0)
                throw new Exception("Cannot test move: no prepared thumbnail tiers.");
            var previousMetadata = MetadataIdentity(db, preservedId);
            if (!ImageExifReader.IsSameSourcePath(previousMetadata.SourceFile, copied))
                throw new Exception("Move fixture has no verified EXIF source identity.");
            var originalIndexCount = new BrowseCacheRepository(db).CountEntries();

            // A transfer takes BOTH source and destination locks so it cannot
            // race with a concurrent scanner reading the target. Never hold a
            // destination lock on the WPF test thread while waiting for the
            // transfer itself: that would deadlock the test, not the app.
            Transfer(window, [copied], third, move: true);
            if (!File.Exists(moved) || File.Exists(copied))
                throw new Exception("Physical move failed.");
            if (CatalogIdAt(db, moved) != preservedId)
                throw new Exception("Move replaced the original image ID.");
            if (!beforeCache.SequenceEqual(ThumbnailIdentities(db, preservedId)))
                throw new Exception("Move re-created or discarded thumbnail cache tiers.");
            var movedMetadata = MetadataIdentity(db, preservedId);
            if (!ImageExifReader.IsSameSourcePath(movedMetadata.SourceFile, moved))
                throw new Exception("Move did not rebase verified EXIF source identity.");
            if ((movedMetadata with { SourceFile = previousMetadata.SourceFile }) != previousMetadata)
                throw new Exception("Move changed EXIF data other than SourceFile, tags or cache references.");
            if (new BrowseCacheRepository(db).CountEntries() != originalIndexCount)
                throw new Exception("Move scheduled a duplicate thumbnail import.");
            var cachedTarget = new BrowseCacheRepository(db).GetIndex(384)
                .FirstOrDefault(entry => entry.ImageId == preservedId);
            if (cachedTarget is null ||
                !string.Equals(cachedTarget.FileName, "test.jpg",
                    StringComparison.OrdinalIgnoreCase))
                throw new Exception("Immediate browse index still shows old location.");
            Until(window, () => !File.Exists(copied) && File.Exists(moved) &&
                CountInRoot(db, root) == 2,
                "Move did not commit target catalog location.");
            Console.WriteLine("PASS: Cached move preserves image ID, EXIF, tags and thumb tiers with no destination scan.");

            Transfer(window, [original], first, move: false);
            Until(window, () => File.Exists(duplicate) &&
                CountInRoot(db, root) == 3,
                "Same-directory copy did not automatically create distinct name.");
            Console.WriteLine("PASS: Same-folder copy never silently overwrites source.");

            // Two monitored source folders contain 'test.jpg'. Moving both
            // into one empty destination must keep BOTH photos. The second
            // planned name must not offer to overwrite the first planned file.
            var batch = Path.Combine(root, "Batch");
            Directory.CreateDirectory(batch);
            Transfer(window, [original, moved], batch, move: true);
            Until(window, () =>
                !File.Exists(original) && !File.Exists(moved) &&
                File.Exists(Path.Combine(batch, "test.jpg")) &&
                File.Exists(Path.Combine(batch, "test-Kopie.jpg")) &&
                CountInRoot(db, root) == 3,
                "Two same-name sources did not survive a single batch move.");
            Console.WriteLine("PASS: Batch move preserves both same-name source photos.");

            var probe = typeof(PCasa.App.MainWindow).GetMethod(
                "ConfirmedMissingExternalMove",
                BindingFlags.NonPublic | BindingFlags.Static)
                ?? throw new Exception("External move reachability guard is missing.");
            bool Missing(string path) => (bool)(probe.Invoke(null, [path])
                ?? throw new Exception("Missing-file probe returned no result."));
            if (Missing(Path.Combine(batch, "test.jpg")) ||
                !Missing(Path.Combine(batch, "missing.jpg")) ||
                Missing(Path.Combine(root, "UnreachableParent", "missing.jpg")))
                throw new Exception("External move treats unavailable parents as deleted photos.");
            Console.WriteLine("PASS: External move reconciles only confirmed missing files.");

            // Verify that an ordinary empty-gallery click clears Ctrl+A's
            // selection through the actual MainWindow selection handler.
            var surface = (PCasa.App.Controls.BrowseGallerySurface)window.FindName("BrowseSurface");
            var selectedField = typeof(PCasa.App.MainWindow).GetField(
                "_selectedImageIds", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new Exception("Gallery selection state missing.");
            var selectedIds = (HashSet<long>)selectedField.GetValue(window)!;
            selectedIds.Add(987654321L);
            var clear = typeof(PCasa.App.MainWindow).GetMethod(
                "BrowseSurface_EmptyAreaClicked", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new Exception("Empty gallery click handler missing.");
            clear.Invoke(window, [surface, EventArgs.Empty]);
            if (selectedIds.Count != 0)
                throw new Exception("Clicking empty gallery failed to clear selection.");
            Console.WriteLine("PASS: Clicking gallery background clears multi-selection.");

            // F2 opens the same nonmodal editor used by the filename gesture.
            var displayed=(IReadOnlyList<BrowseThumbnailIndexEntry>)typeof(PCasa.App.MainWindow)
                .GetField("_displayedBrowseIndex",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(window)!;
            // The original test.jpg was already moved into Batch. Resolve the
            // displayed image against the three surviving fixture files by ID.
            var renameEntry=displayed.First(entry=>!string.IsNullOrEmpty(entry.FileName));
            var remainingPaths=new[]{duplicate,Path.Combine(batch,"test.jpg"),Path.Combine(batch,"test-Kopie.jpg")};
            var renameSource=remainingPaths.Single(path=>CatalogIdAt(db,path)==renameEntry.ImageId);
            var renameSourceBytes=File.ReadAllBytes(renameSource);
            var renameCommand=typeof(PCasa.App.MainWindow).GetMethod("RenameImageAsync",BindingFlags.NonPublic|BindingFlags.Instance)!;
            var renamePopupField=typeof(PCasa.App.MainWindow).GetField("_inlineImageRenamePopup",BindingFlags.NonPublic|BindingFlags.Instance)!;
            ((Task)renameCommand.Invoke(window,[renameEntry.ImageId])!).GetAwaiter().GetResult();
            if(renamePopupField.GetValue(window) is not System.Windows.Controls.Primitives.Popup
                {IsOpen:true,Child:TextBox renameText} inlinePopup ||
                !ReferenceEquals(inlinePopup.PlacementTarget,surface) ||
                renameText.Text!=Path.GetFileNameWithoutExtension(renameEntry.FileName))
                throw new Exception("F2 did not open the gallery filename editor.");
            inlinePopup.IsOpen=false;
            if(!File.Exists(renameSource)||
                !File.ReadAllBytes(renameSource).SequenceEqual(renameSourceBytes)||
                CatalogIdAt(db,renameSource)!=renameEntry.ImageId||
                remainingPaths.Any(path=>!File.Exists(path))||
                CountInRoot(db,root)!=3)
                throw new Exception("Opening or cancelling inline rename changed a source file.");
            Console.WriteLine("PASS: F2 uses the existing in-place filename editor without writing until confirmed.");


            // The actual tree has nested WPF TreeViewItem containers. An
            // eligible folder must resolve as the destination itself, not as
            // its top-level drive or monitoring ancestor.
            var tree = (TreeView)window.FindName("FoldersTree");
            var getDropTarget = typeof(PCasa.App.MainWindow).GetMethod(
                "TreeDropTargetFromElement", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new Exception("Folder-tree hit-test resolver missing.");
            var nested = FindFolderItems(tree)
                .FirstOrDefault(item => string.Equals(
                    getDropTarget.Invoke(window, [item]) as string,
                    first, StringComparison.OrdinalIgnoreCase));
            if (nested is null)
                throw new Exception("Nested folder is not an eligible drop target.");
            if (!nested.AllowDrop)
                throw new Exception("Nested folder does not accept WPF drops.");
            if (tree.SelectedItem is not TreeViewItem)
                throw new Exception("Initial gallery has no selected folder tree item.");
            // A drop target is highlighted independently from the tree's
            // selected source item, then cleared without changing selection.
            if (nested.Header is not string folderName ||
                folderName.Contains("System.Windows.Controls", StringComparison.Ordinal))
                throw new Exception("Tree item header must remain a real folder name.");
            var oldSelection = tree.SelectedItem;
            var highlight = typeof(PCasa.App.MainWindow).GetMethod(
                "HighlightDropFolder", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new Exception("Tree target highlighter not installed.");
            nested.ApplyTemplate();
            var templateBorder = nested.Template.FindName("HeaderBorder", nested) as Border
                ?? throw new Exception("Existing tree template is missing its header border.");
            highlight.Invoke(window, [nested]);
            window.UpdateLayout();
            if (templateBorder.BorderBrush is not SolidColorBrush activeOutline ||
                activeOutline.Color.B == 0 || templateBorder.BorderThickness.Left < 0.5)
                throw new Exception("The actual WPF drop target outline was not displayed.");
            highlight.Invoke(window, [null]);
            window.UpdateLayout();
            if (templateBorder.BorderThickness.Left > 0 ||
                !ReferenceEquals(oldSelection, tree.SelectedItem))
                throw new Exception("Target outline changed folder selection or survived drag.");
            Console.WriteLine("PASS: Tree target highlights during drop without losing source selection.");
            // F2 goes through the same inline rename editor as the slow click.
            var shortcut=typeof(PCasa.App.MainWindow).GetMethod("TryFolderRenameShortcut",
                BindingFlags.NonPublic|BindingFlags.Instance)!;
            var inlineRenameField=typeof(PCasa.App.MainWindow).GetField("_inlineFolderRename",
                BindingFlags.NonPublic|BindingFlags.Instance)!;
            var endRename=typeof(PCasa.App.MainWindow).GetMethod("EndFolderInlineRename",
                BindingFlags.NonPublic|BindingFlags.Instance)!;
            nested.IsSelected=true;
            nested.BringIntoView();
            window.UpdateLayout();
            try
            {
                if(!(bool)shortcut.Invoke(window,[Key.F2,ModifierKeys.None,false,nested])! ||
                    inlineRenameField.GetValue(window) is null)
                    throw new Exception("F2 did not open the selected folder name for editing.");
            }
            finally
            {
                endRename.Invoke(window,[false]);
                if(oldSelection is TreeViewItem previous) previous.IsSelected=true;
            }
            Console.WriteLine("PASS: F2 opens the existing inline folder rename editor.");

            // An explicit user scan must work even if a prior background or
            // startup import has marked the global scanning state as busy.
            var old = Path.Combine(batch, "test.jpg");
            var renamed = Path.Combine(batch, "renamed-manually.jpg");
            File.Move(old, renamed);
            var batchNode = FindFolderItems(tree).FirstOrDefault(item =>
                item.Tag?.GetType().GetProperty("FullPath")?.GetValue(item.Tag) is string path &&
                string.Equals(path, batch, StringComparison.OrdinalIgnoreCase))
                ?? throw new Exception("Renamed photo's folder missing in WPF tree.");
            FolderTreeNavigation.ExpandAncestors(batchNode);
            batchNode.BringIntoView();
            window.UpdateLayout();
            batchNode.IsSelected = true;
            if (!ReferenceEquals(tree.SelectedItem, batchNode))
                throw new Exception("WPF tree did not select the requested Batch folder.");
            var scanningFlag = typeof(PCasa.App.MainWindow).GetField("_isScanning",
                BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new Exception("Scan state field missing.");
            scanningFlag.SetValue(window, true);
            var manual = typeof(PCasa.App.MainWindow).GetMethod(
                "BrowseScanCurrentFolder_Click",
                BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new Exception("Manual scan context menu handler is missing.");
            manual.Invoke(window, [tree, new RoutedEventArgs()]);
            try
            {
                Until(window, () => !CatalogContains(db, old) && CatalogContains(db, renamed),
                    "Manual user scan did not replace renamed catalog row.");
                Until(window, () => CountInRoot(db, root) == 3 &&
                    new BrowseCacheRepository(db).GetIndex(384).Any(entry =>
                        string.Equals(entry.FileName, "renamed-manually.jpg", StringComparison.OrdinalIgnoreCase)),
                    "Manual scan did not reload renamed image in thumbnail index.");
            }
            catch (Exception ex)
            {
                var status = (window.FindName("StatusText") as TextBlock)?.Text;
                var state = typeof(PCasa.App.MainWindow).GetField("_scheduler",
                    BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(window)
                    as PCasaScheduler;
                var jobs = state?.Snapshot()
                    .Where(job => job.Key.Contains("complete-scan", StringComparison.Ordinal))
                    .Select(job => $"{job.State}/{job.Error}").ToArray();
                throw new Exception($"Manual scan diagnostic: selected={(tree.SelectedItem is TreeViewItem selected ? selected.Header : null)}; status={status}; catalogOld={CatalogContains(db, old)}; catalogNew={CatalogContains(db, renamed)}; index={new BrowseCacheRepository(db).GetIndex(384).Count}; jobs={string.Join(", ", jobs ?? [])}", ex);
            }
            Console.WriteLine("PASS: Context-menu manual scan bypasses busy background state, reconciles renamed file and reloads browse index.");

            // A thumbnail tier is allowed to be missing: its path fallback
            // must use the shared catalog-read worker, not block the UI.
            var getSelectedPaths = typeof(PCasa.App.MainWindow).GetMethod(
                "SelectedGalleryPathsAsync", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new Exception("Scheduled selected-image path reader is missing.");
            var heldReaders = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseReaders = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var readers = Enumerable.Range(0, 2).Select(i => scheduler.EnqueueAsync(
                $"test:held-catalog-read:{i}", SchedulerPriority.Interactive,
                async token =>
                {
                    heldReaders.TrySetResult();
                    await releaseReaders.Task.WaitAsync(token);
                }, workKind: SchedulerWorkKind.CatalogRead)).ToArray();
            try
            {
                Until(window, () => scheduler.Snapshot().Count(job =>
                    job.Key.StartsWith("test:held-catalog-read:") &&
                    job.State == SchedulerJobState.Running) == 2,
                    "Catalog-read worker lanes were not occupied.");
                var fetchPaths = (Task<string[]>)getSelectedPaths.Invoke(
                    window, [new long[] { CatalogIdAt(db, Path.Combine(batch,
                        "renamed-manually.jpg")), long.MaxValue }])!;
                if (fetchPaths.IsCompleted)
                    throw new Exception("Uncached selected paths bypassed catalog scheduler.");
                var dispatcherStillResponsive = false;
                window.Dispatcher.BeginInvoke(() => dispatcherStillResponsive = true);
                Until(window, () => dispatcherStillResponsive,
                    "Uncached selected-path read blocked WPF dispatcher.");
                releaseReaders.TrySetResult();
                Until(window, () => fetchPaths.IsCompleted,
                    "Uncached selected-path read did not resume.");
                var resolved = fetchPaths.GetAwaiter().GetResult();
                if (!resolved.Contains(Path.Combine(batch, "renamed-manually.jpg"),
                        StringComparer.OrdinalIgnoreCase))
                    throw new Exception("Scheduled fallback lost a catalogued selection.");
            }
            finally
            {
                releaseReaders.TrySetResult();
                Until(window, () => readers.All(job => job.IsCompleted),
                    "Held catalog readers did not finish.");
            }
            Console.WriteLine("PASS: Uncached selected paths never query SQLite on the WPF dispatcher.");

            // Regression for a REAL native mouse gesture: async void returns
            // from MouseMove while the held button may be released; later
            // DoDragDrop then cannot deliver a physical move.
            var beginDrag = typeof(PCasa.App.MainWindow).GetMethod(
                "BrowseSurface_ImagesDragRequested",
                BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new Exception("Native gallery drag callback is missing.");
            if (beginDrag.GetCustomAttributes(
                    typeof(System.Runtime.CompilerServices.AsyncStateMachineAttribute),
                    inherit: false).Length != 0)
                throw new Exception(
                    "Native mouse drag crosses an async state-machine boundary.");
            var prepareDrag = typeof(PCasa.App.MainWindow).GetMethod(
                "PreparedDragFilesOrQueueLookup",
                BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new Exception("Synchronous drag-file preparation is missing.");

            // A visible, indexed thumbnail must start an Explorer FileDrop
            // immediately, with NO catalog job or full-index search on
            // MouseMove. The read-only ID lookup is already published.
            var preparedIndexField = typeof(PCasa.App.MainWindow).GetField(
                "_dragPublishedImages", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var knownImages = (System.Collections.IDictionary)
                preparedIndexField.GetValue(window)!;
            if (knownImages.Count == 0)
                throw new Exception("Drag lookup index was not published with gallery.");
            var knownImageId = (long)knownImages.Keys.Cast<object>().First();
            // Reflection does not supply optional C# parameters automatically.
            var immediateDrag = (string[]?)prepareDrag.Invoke(window,
                [new long[] { knownImageId }, null]);
            if (immediateDrag is not { Length: 1 } ||
                !Path.IsPathFullyQualified(immediateDrag[0]))
                throw new Exception("Indexed gallery image could not start native FileDrop synchronously.");
            Console.WriteLine("PASS: Indexed Explorer FileDrop path is prepared synchronously.");

            // The same scheduler owns a bounded native-drag lease. While
            // active, background source probes must remain queued; on
            // release they resume normally without a second task manager.
            var backgroundProbeStarted = 0;
            var nativeDragLease = scheduler.BeginNativeDragInteraction();
            Task[] backgroundProbes;
            try
            {
                backgroundProbes = Enumerable.Range(0, 4)
                    .Select(i => scheduler.EnqueueAsync(
                        "test:drag-probe-hold:" + i + ":" +
                            Guid.NewGuid().ToString("N"),
                        SchedulerPriority.Background,
                        token =>
                        {
                            Interlocked.Increment(ref backgroundProbeStarted);
                            return Task.CompletedTask;
                        }, workKind: SchedulerWorkKind.SourceProbe))
                    .ToArray();
                Thread.Sleep(120);
                if (Volatile.Read(ref backgroundProbeStarted) != 0 ||
                    backgroundProbes.Any(task => task.IsCompleted))
                    throw new Exception("Background source I/O started during native Explorer drag.");
            }
            finally { nativeDragLease.Dispose(); }
            Until(window, () => backgroundProbes.All(job => job.IsCompleted),
                "Multiple background source probes stranded after native drag.");
            Task.WhenAll(backgroundProbes).GetAwaiter().GetResult();
            if (Volatile.Read(ref backgroundProbeStarted) != 4)
                throw new Exception("Native drag lease lost or starved background source jobs.");
            Console.WriteLine("PASS: Native Explorer drag preempts background source work and resumes it on release.");

            // With catalog read lanes held, the mouse gesture MUST return
            // without blocking and without attempting a late native drag.
            var dragReadersRelease = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var dragReaders = Enumerable.Range(0, 2).Select(i =>
                scheduler.EnqueueAsync(
                    $"test:drag-held-catalog-read:{i}",
                    SchedulerPriority.Interactive,
                    async token => await dragReadersRelease.Task.WaitAsync(token),
                    workKind: SchedulerWorkKind.CatalogRead)).ToArray();
            var dragFallbackId = CatalogIdAt(db, Path.Combine(batch,
                "renamed-manually.jpg"));
            try
            {
                Until(window, () => scheduler.Snapshot().Count(job =>
                    job.Key.StartsWith("test:drag-held-catalog-read:") &&
                    job.State == SchedulerJobState.Running) == 2,
                    "Drag path lookup lanes did not block.");
                var prepared = (string[]?)prepareDrag.Invoke(window,
                    [new long[] { dragFallbackId, long.MaxValue }, null]);
                if (prepared is not null)
                    throw new Exception("Uncached native drag tried to start before path lookup.");
                var status = (TextBlock)window.FindName("StatusText");
                if (!status.Text.Contains("vorbereitet", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Deferred drag was not reported to the user.");
            }
            finally
            {
                dragReadersRelease.TrySetResult();
                Until(window, () => dragReaders.All(task => task.IsCompleted),
                    "Deferred drag catalog readers remained blocked.");
            }
            Console.WriteLine("PASS: Mouse gesture never awaits a catalog read; missing drag paths are prepared explicitly.");

            // In-app dragging means MOVE even between different drive roots,
            // unless Ctrl requests COPY. Explorer-origin drags still use
            // Windows same-/cross-volume behavior.
            var preferredEffect = typeof(PCasa.App.MainWindow).GetMethod(
                "PreferredDropEffect", BindingFlags.NonPublic | BindingFlags.Static)
                ?? throw new Exception("Shared drag effect rule missing.");
            static DragDropEffects Effect(System.Reflection.MethodInfo method,
                bool own, bool ctrl, bool shift, bool sameRoot)
                => (DragDropEffects)method.Invoke(null,
                    [own, ctrl, shift, sameRoot,
                     DragDropEffects.Copy | DragDropEffects.Move])!;
            if (Effect(preferredEffect, true, false, false, false) != DragDropEffects.Move ||
                Effect(preferredEffect, true, true, false, true) != DragDropEffects.Copy ||
                Effect(preferredEffect, false, false, false, false) != DragDropEffects.Copy ||
                Effect(preferredEffect, false, false, false, true) != DragDropEffects.Move)
                throw new Exception("Internal move and Explorer drag intent diverged.");
            Console.WriteLine("PASS: Internal drag MOVE and Ctrl COPY respect Explorer external conventions.");

            // Right CLICK and right DRAG are different gestures. The menu
            // can only be requested after moving beyond Windows' native drag
            // distance; the drag-origin data explicitly tags the right mouse
            // button rather than guessing from keyboard modifiers.
            var threshold = typeof(BrowseGallerySurface).GetMethod(
                "PassedDragThreshold", BindingFlags.NonPublic | BindingFlags.Static)
                ?? throw new Exception("Missing right-click versus right-drag threshold.");
            bool IsDrag(Point from, Point to) =>
                (bool)threshold.Invoke(null, [from, to])!;
            var dx = Math.Max(20,SystemParameters.MinimumHorizontalDragDistance);
            var dy = Math.Max(20,SystemParameters.MinimumVerticalDragDistance);
            if (IsDrag(new Point(0, 0),new Point(4,4)) ||
                IsDrag(new Point(0, 0), new Point(dx / 2, dy / 2)) ||
                !IsDrag(new Point(0, 0), new Point(dx, 0)) ||
                !IsDrag(new Point(0, 0), new Point(0, dy)))
                throw new Exception("Right-button gesture cannot distinguish menu click from drag.");
            var eligibleDropFiles=typeof(PCasa.App.MainWindow).GetMethod(
                "FilesOutsideDropDestination",BindingFlags.NonPublic|BindingFlags.Static)!;
            var sourceFolder=Path.GetDirectoryName(original)!;
            var otherFile=Path.Combine(sourceFolder,"other","test.jpg");
            string[] Eligible(string[] files,string target)=>
                (string[])eligibleDropFiles.Invoke(null,new object[]{files,target})!;
            if(Eligible(new[]{original},sourceFolder+Path.DirectorySeparatorChar).Length!=0||
               !Eligible(new[]{original,otherFile},sourceFolder).SequenceEqual(new[]{otherFile})||
               !Eligible(new[]{original},Path.GetDirectoryName(otherFile)!).SequenceEqual(new[]{original}))
                throw new Exception("Same-folder drag may duplicate or mixed-folder drag lost valid inputs.");
            var choice = typeof(PCasa.App.MainWindow).GetMethod(
                "RightDragNeedsChoice", BindingFlags.NonPublic | BindingFlags.Static)
                ?? throw new Exception("Right-drop choice decision is missing.");
            var ownRightDrag = new DataObject(DataFormats.FileDrop, new[] { original });
            ownRightDrag.SetData("PCasa.InternalGalleryDrag", true);
            ownRightDrag.SetData("PCasa.InternalGalleryRightDrag", true);
            bool WantsChoice(DataObject data, bool accepted) =>
                (bool)choice.Invoke(null, [data, accepted])!;
            if (!WantsChoice(ownRightDrag, true) ||
                WantsChoice(ownRightDrag, false) ||
                WantsChoice(new DataObject(DataFormats.FileDrop, new[] { original }), true))
                throw new Exception("The right-drop menu can appear on a left/external drag.");
            var leftOrigin = new BrowseImageClickedEventArgs(1, ModifierKeys.None);
            var rightOrigin = new BrowseImageClickedEventArgs(1, ModifierKeys.None,
                System.Windows.Input.MouseButton.Right);
            if (leftOrigin.DragButton != System.Windows.Input.MouseButton.Left ||
                rightOrigin.DragButton != System.Windows.Input.MouseButton.Right)
                throw new Exception("Mouse-button origin was lost in gallery drag event.");
            Console.WriteLine("PASS: Right-click threshold and right-drop ownership are independent of left/native drag.");

            // The footer design is an actual hairline slider, not the old
            // rectangular 11x16 capsule visually scaled down.
            var thumbTemplate = window.FindResource(
                "PcasaCompactSliderThumbTemplate") as ControlTemplate
                ?? throw new Exception("Footer grip template unavailable.");
            var gripRoot = thumbTemplate.LoadContent() as Grid;
            var grip = gripRoot?.Children.OfType<
                System.Windows.Shapes.Ellipse>().SingleOrDefault();
            var sizeSlider = (Slider)window.FindName("ThumbnailSizeSlider");
            var spacingSlider = (Slider)window.FindName("ThumbnailSpacingSlider");
            sizeSlider.ApplyTemplate();
            spacingSlider.ApplyTemplate();
            foreach (var slider in new[] { sizeSlider, spacingSlider })
            {
                var track = slider.Template.FindName("PART_Track", slider)
                    as System.Windows.Controls.Primitives.Track;
                if (track?.Thumb is not { Width: 20, Height: 24 } ||
                    slider.Template.LoadContent() is not Grid sliderRoot ||
                    !sliderRoot.Children.OfType<Border>().Any(rail =>
                        rail.Height == 2))
                    throw new Exception("Footer sliders reverted to the oversized WPF design.");
            }
            if (grip is null || grip.Width != 12 || grip.Height != 12)
                throw new Exception("Footer still uses a bulky rectangular slider knob.");
            Console.WriteLine("PASS: Fine hairline footer sliders have 12px flat grips with accessible drag targets.");

            // A completed in-app MOVE already owns its catalog mutation.
            // The native OLE Move result must NOT enqueue a second manual
            // external-reconciliation job and preempt its own transfer.
            var needsExternal = typeof(PCasa.App.MainWindow).GetMethod(
                "NeedsExternalMoveReconciliation",
                BindingFlags.NonPublic | BindingFlags.Static)
                ?? throw new Exception("Missing internal/external drop ownership distinction.");
            static bool NeedsExternal(System.Reflection.MethodInfo method,
                DragDropEffects result, bool acceptedInternal)
                => (bool)method.Invoke(null, [result, acceptedInternal])!;
            if (NeedsExternal(needsExternal, DragDropEffects.Move, acceptedInternal: true) ||
                !NeedsExternal(needsExternal, DragDropEffects.Move, acceptedInternal: false) ||
                NeedsExternal(needsExternal, DragDropEffects.Copy, acceptedInternal: false))
                throw new Exception(
                    "Accepted in-app gallery drop still schedules external MOVE reconciliation.");
            Console.WriteLine("PASS: Internal MOVE does not self-preempt via external reconciliation.");


            // A partly completed multi-photo move may temporarily change
            // the catalog's source/target identities. It must NEVER publish
            // a filtered/torn gallery containing only those two folders.
            // Keep the second source locked while its first sibling moves.
            var midFlightTarget = Path.Combine(root, "MidFlight");
            Directory.CreateDirectory(midFlightTarget);
            var firstMidFlight = renamed;
            var secondMidFlight = Path.Combine(batch, "test-Kopie.jpg");
            var firstMovingImageId = CatalogIdAt(db, firstMidFlight);
            var sourceMovingFolderId = new ImageCatalogRepository(db)
                .GetPhotoFolders().Single(folder =>
                    string.Equals(folder.LocalPath, batch,
                        StringComparison.OrdinalIgnoreCase)).Id;
            var unrelatedId = CatalogIdAt(db, duplicate);
            var indexField = typeof(PCasa.App.MainWindow).GetField(
                "_displayedBrowseIndex",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            IReadOnlyList<PCasa.App.Models.BrowseThumbnailIndexEntry> Displayed()
                => (IReadOnlyList<PCasa.App.Models.BrowseThumbnailIndexEntry>)
                    indexField.GetValue(window)!;
            Until(window, () => Displayed().Any(image => image.ImageId == unrelatedId),
                "Unrelated folder was already absent before starting manual transfer.");
            // Test the live publication while the source is actually focused.
            var activeFolderField=typeof(PCasa.App.MainWindow).GetField("_activePhotoFolderId",
                BindingFlags.Instance|BindingFlags.NonPublic)!;
            void FocusFolder(string path,long id)
            {
                var node=FindFolderItems(tree).First(item=>
                    item.Tag?.GetType().GetProperty("FullPath")?.GetValue(item.Tag) is string value &&
                    string.Equals(value,path,StringComparison.OrdinalIgnoreCase));
                FolderTreeNavigation.ExpandAncestors(node);
                node.BringIntoView();
                window.UpdateLayout();
                if(node.IsSelected)node.IsSelected=false;
                node.IsSelected=true;
                var pendingField=typeof(PCasa.App.MainWindow).GetField("_explicitGalleryFolderNavigationPending",
                    BindingFlags.Instance|BindingFlags.NonPublic)!;
                Until(window,()=>Equals(activeFolderField.GetValue(window),id)&&
                    Equals(pendingField.GetValue(window),false),
                    "Requested folder did not receive gallery focus.");
                var settled=DateTime.UtcNow.AddMilliseconds(500);
                Until(window,()=>DateTime.UtcNow>=settled,"Folder navigation did not settle.");
            }
            FocusFolder(batch,sourceMovingFolderId);
            Task midFlightTransfer;
            lock (SourceFileLocks.ForPath(secondMidFlight))
            {
                midFlightTransfer = StartTransfer(window,
                    [firstMidFlight, secondMidFlight], midFlightTarget, move: true);
                Until(window, () =>
                    File.Exists(Path.Combine(midFlightTarget,
                        Path.GetFileName(firstMidFlight))) &&
                    File.Exists(secondMidFlight) && !midFlightTransfer.IsCompleted,
                    "First image did not move independently before the second locked source.");

                // A completed file step must publish its two affected folders
                // immediately, without waiting for the next blocked step or
                // running a wholesale NAS/gallery catalog refresh.
                Until(window, () =>
                {
                    var targetFolder = new ImageCatalogRepository(db)
                        .GetPhotoFolders().FirstOrDefault(folder =>
                            string.Equals(folder.LocalPath, midFlightTarget,
                                StringComparison.OrdinalIgnoreCase));
                    return targetFolder is not null &&
                        Displayed().Any(image =>
                            image.ImageId == firstMovingImageId &&
                            image.PhotoFolderId == targetFolder.Id) &&
                        !Displayed().Any(image =>
                            image.ImageId == firstMovingImageId &&
                            image.PhotoFolderId == sourceMovingFolderId) &&
                        surface.GetFolderOffset(targetFolder.Id) is not null;
                }, "Source and target remained frozen until manual package completion.");
                Console.WriteLine(
                    "PASS: Source loses and destination gains each committed image while move remains active.");

                // Pump WPF beyond the publication-debounce interval while the
                // manual package remains incomplete and source image B blocked.
                var observeUntil = DateTime.UtcNow.AddMilliseconds(1400);
                Until(window, () => DateTime.UtcNow >= observeUntil,
                    "WPF dispatcher stopped responding during mid-flight move.");
                if (!Displayed().Any(image => image.ImageId == unrelatedId))
                    throw new Exception(
                        "A partial move temporarily emptied an unrelated gallery folder.");
            }
            try
            {
                Until(window, () => midFlightTransfer.IsCompleted,
                    "Partially completed manual package did not resume after lock release.");
                midFlightTransfer.GetAwaiter().GetResult();
            }
            catch(Exception ex)
            {
                var jobs=string.Join(" | ",scheduler.Snapshot().TakeLast(20)
                    .Select(j=>$"{j.Key}: {j.State}/{j.Phase}/{j.Processed}/{j.Total}; {j.Error}"));
                var pending=string.Join(" | ",DurablePackageJournal.OpenExisting(db).Pending()
                    .Select(j=>$"{j.Key}: {j.State}/{j.CompletedSteps}"));
                Console.Error.WriteLine($"Mid-flight move diagnostic: Task={midFlightTransfer.Status}; "+
                    $"Source={File.Exists(secondMidFlight)}; Destination={File.Exists(Path.Combine(midFlightTarget,Path.GetFileName(secondMidFlight)))}; "+
                    $"Jobs={jobs}; Pending={pending}; {ex}");
                throw;
            }
            if(File.Exists(secondMidFlight)||
                !CatalogContains(db,Path.Combine(midFlightTarget,Path.GetFileName(secondMidFlight))))
                throw new Exception("Second move did not physically and durably finish.");
            if (!Displayed().Any(image => image.ImageId == unrelatedId))
                throw new Exception(
                    "Completed manual move lost the unaffected gallery projection.");
            Console.WriteLine(
                "PASS: Unrelated gallery stays populated throughout an interrupted 2-image move.");

            // The same partial transfer with an unrelated folder focused
            // must NOT publish a gallery projection or move its viewport.
            var quietTarget=Directory.CreateDirectory(Path.Combine(root,"QuietTransfer")).FullName;
            var quietFirst=Path.Combine(midFlightTarget,Path.GetFileName(firstMidFlight));
            var quietSecond=Path.Combine(midFlightTarget,Path.GetFileName(secondMidFlight));
            var unrelatedFolder=Displayed().Single(image=>image.ImageId==unrelatedId).PhotoFolderId;
            FocusFolder(first,unrelatedFolder);
            var galleryScroll=(ScrollViewer)window.FindName("BrowseScrollViewer");
            Task quietTransfer;
            lock(SourceFileLocks.ForPath(quietSecond))
            {
                var snapshot=Displayed();
                var offset=galleryScroll.VerticalOffset;
                quietTransfer=StartTransfer(window,[quietFirst,quietSecond],quietTarget,move:true);
                Until(window,()=>CatalogContains(db,Path.Combine(quietTarget,Path.GetFileName(quietFirst)))&&
                    !quietTransfer.IsCompleted,"Unrelated-focus transfer did not commit its first image.");
                var deadline=DateTime.UtcNow.AddMilliseconds(1400);
                Until(window,()=>DateTime.UtcNow>=deadline,"Unrelated gallery dispatcher stalled.");
                if(!ReferenceEquals(snapshot,Displayed())||Math.Abs(galleryScroll.VerticalOffset-offset)>0.5)
                    throw new Exception("Unrelated gallery was republished or scrolled during a partial transfer.");
            }
            Until(window,()=>quietTransfer.IsCompleted,"Unrelated-focus transfer did not resume.");
            quietTransfer.GetAwaiter().GetResult();
            if(!CatalogContains(db,Path.Combine(quietTarget,Path.GetFileName(quietSecond)))||
                !Displayed().Any(image=>image.ImageId==unrelatedId))
                throw new Exception("Quiet transfer lost the unaffected gallery or failed to complete.");
            Console.WriteLine("PASS: Off-focus transfer leaves gallery projection and scroll position unchanged.");

            // The previous priority test only occupied a worker with Task.
            // Hold the actual FolderScanner in a source-image lock to prove
            // a MANUAL file move starts before the in-flight image scan ends.
            var blockingPhoto = Path.Combine(first, "priority-scan-photo.jpg");
            var prioritySource = Path.Combine(first, "priority-move-photo.jpg");
            var priorityTarget = Path.Combine(second, "priority-move-photo.jpg");
            WriteJpeg(blockingPhoto);
            WriteJpeg(prioritySource);
            Task actualBackgroundScan;
            lock (SourceFileLocks.ForPath(blockingPhoto))
            {
                actualBackgroundScan = scheduler.EnqueueAsync(
                    "test:running-image-scanner", SchedulerPriority.Background,
                    token =>
                    {
                        new FolderScanner(new ImageCatalogRepository(db),
                            new ThumbnailCache(), folderRepo).ScanFile(
                                sourceRoot, blockingPhoto, cancellationToken: token);
                        return Task.CompletedTask;
                    });
                Until(window, () => scheduler.Snapshot().Any(job =>
                        job.Key == "test:running-image-scanner" &&
                        job.State == SchedulerJobState.Running),
                    "Real image scanner did not start.");

                Transfer(window, [prioritySource], second, move: true);
                if (!File.Exists(priorityTarget) || File.Exists(prioritySource) ||
                    actualBackgroundScan.IsCompleted)
                    throw new Exception(
                        "Manual move waited for a running real image scanner.");
            }
            Until(window, () => actualBackgroundScan.IsCompleted,
                "Real image scanner did not recover after yielding manual priority.");
            actualBackgroundScan.GetAwaiter().GetResult();
            Console.WriteLine("PASS: Manual move completes ahead of real in-flight image scanning.");

            // Unknown destinations require import AFTER physical relocation,
            // but neither step may race a decoder holding the destination lock.
            // Verify that the transfer yields at the shared source gate and
            // completes ingestion under the SAME manual package once released.
            var uncachedSource = Path.Combine(first, "physical-first.jpg");
            var uncachedDestination = Path.Combine(third, "physical-first.jpg");
            WriteJpeg(uncachedSource);
            SchedulerJobSnapshot? DurableTransferProgress() =>
                scheduler.Snapshot().LastOrDefault(job => !job.SessionWrite &&
                    job.Key.StartsWith("gallery:file-transfer:", StringComparison.Ordinal) &&
                    job.State == SchedulerJobState.Running);
            Task deferredIndexing;
            lock (SourceFileLocks.ForPath(uncachedDestination))
            {
                deferredIndexing = StartTransfer(window, [uncachedSource], third, move: true);
                Until(window, () => DurableTransferProgress() is { State: SchedulerJobState.Running } job &&
                        string.Equals(job.CurrentPath, uncachedSource,
                            StringComparison.OrdinalIgnoreCase),
                    "Uncatalogued move never reached destination lock.");
                // A scanner cannot read a partially moved/replaced destination.
                if (deferredIndexing.IsCompleted ||
                    !File.Exists(uncachedSource) || File.Exists(uncachedDestination))
                    throw new Exception(
                        "Transfer ignored the destination-image lock.");
            }
            Until(window, () => deferredIndexing.IsCompleted,
                "Deferred physical move and image indexing did not complete.");
            deferredIndexing.GetAwaiter().GetResult();
            if (File.Exists(uncachedSource) || !File.Exists(uncachedDestination) ||
                !CatalogContains(db, uncachedDestination))
                throw new Exception("Package finished without physical move and indexed destination image.");
            Console.WriteLine("PASS: Uncatalogued move honors destination lock and finishes same-package EXIF, cache and catalog import.");

            // An earlier manual file move may be stuck in a source lock.
            // The user's next manual drop must become a QUEUED scheduler job,
            // not vanish behind a separate _galleryFileOperationRunning gate.
            var firstQueuedSource = Path.Combine(first, "two-transfers-a.jpg");
            var secondQueuedSource = Path.Combine(first, "two-transfers-b.jpg");
            var firstQueuedTarget = Path.Combine(third, "two-transfers-a.jpg");
            var secondQueuedTarget = Path.Combine(third, "two-transfers-b.jpg");
            WriteJpeg(firstQueuedSource);
            WriteJpeg(secondQueuedSource);
            var firstBatchSibling = Path.Combine(first, "two-transfers-a-sibling.jpg");
            var secondBatchSibling = Path.Combine(first, "two-transfers-b-sibling.jpg");
            WriteJpeg(firstBatchSibling);
            WriteJpeg(secondBatchSibling);
            Task firstQueuedTransfer;
            Task secondQueuedTransfer;
            lock (SourceFileLocks.ForPath(firstQueuedSource))
            {
                firstQueuedTransfer = StartTransfer(window,
                    [firstQueuedSource, firstBatchSibling], third, move: true);
                Until(window, () => scheduler.Snapshot().Any(job =>
                        job.Key.StartsWith("gallery:file-transfer:") &&
                        job.State == SchedulerJobState.Running &&
                        string.Equals(job.CurrentPath, firstQueuedSource,
                            StringComparison.OrdinalIgnoreCase)),
                    "The first manual move never reached its blocked source.");
                // Capture the first package's identity before submitting B.
                // A valid LIFO controller can start B immediately; requiring
                // an observable Queued snapshot would reject that correct
                // behavior when the first package yields quickly.
                var existingTransferIds = scheduler.Snapshot()
                    .Where(job => job.Key.StartsWith("gallery:file-transfer:",
                        StringComparison.Ordinal))
                    .Select(job => job.Id).ToHashSet();
                secondQueuedTransfer = StartTransfer(window,
                    [secondQueuedSource, secondBatchSibling], third, move: true);
                Until(window, () => scheduler.Snapshot().Any(job =>
                        job.Key.StartsWith("gallery:file-transfer:",
                            StringComparison.Ordinal) &&
                        !existingTransferIds.Contains(job.Id)),
                    "The second manual move was never accepted by the scheduler.");
            }
            try
            {
                Until(window, () => firstQueuedTransfer.IsCompleted &&
                    secondQueuedTransfer.IsCompleted,
                    "Two manual moves did not drain the scheduler queue.");
            }
            catch (TimeoutException ex)
            {
                var outstanding = string.Join(" | ", scheduler.Snapshot()
                    .Where(job => job.Key.StartsWith("gallery:file-transfer:",
                        StringComparison.Ordinal))
                    .TakeLast(6)
                    .Select(job => $"{job.Key}: {job.State} / {job.Phase} / " +
                        $"{job.Error} / {job.Processed}/{job.Total}"));
                var heldGate = SourceFileLocks.ForPath(firstQueuedSource);
                var sourceGateAvailable = Monitor.TryEnter(heldGate);
                if (sourceGateAvailable) Monitor.Exit(heldGate);
                var schedulerBlockers = string.Join(" | ", scheduler.Snapshot()
                    .Where(job => job.State is SchedulerJobState.Queued or
                        SchedulerJobState.Running or SchedulerJobState.YieldRequested)
                    .TakeLast(35)
                    .Select(job => $"{job.Key}: {job.State}, P{(int)job.Priority}, " +
                        $"{job.WorkKind}, {job.Phase}, {job.CurrentPath}"));
                throw new TimeoutException("Manual LIFO stalled. " +
                    $"BlockingJobs=[{schedulerBlockers}]; " +
                    $"SourceGateAvailable={sourceGateAvailable}, " +
                    $"First={firstQueuedTransfer.Status}, " +
                    $"Second={secondQueuedTransfer.Status}; " +
                    $"A={File.Exists(firstQueuedSource)}->{File.Exists(firstQueuedTarget)}, " +
                    $"B={File.Exists(secondQueuedSource)}->{File.Exists(secondQueuedTarget)}; " +
                    outstanding, ex);
            }
            firstQueuedTransfer.GetAwaiter().GetResult();
            secondQueuedTransfer.GetAwaiter().GetResult();
            if (File.Exists(firstQueuedSource) || File.Exists(secondQueuedSource) ||
                !File.Exists(firstQueuedTarget) || !File.Exists(secondQueuedTarget) ||
                File.Exists(firstBatchSibling) || File.Exists(secondBatchSibling) ||
                !File.Exists(Path.Combine(third, Path.GetFileName(firstBatchSibling))) ||
                !File.Exists(Path.Combine(third, Path.GetFileName(secondBatchSibling))))
                throw new Exception(
                    "Queued manual moves did not physically relocate both source files. " +
                    $"A source={File.Exists(firstQueuedSource)}, target={File.Exists(firstQueuedTarget)}; " +
                    $"B source={File.Exists(secondQueuedSource)}, target={File.Exists(secondQueuedTarget)}; " +
                    $"Task A={firstQueuedTransfer.Status}, B={secondQueuedTransfer.Status}; " +
                    $"UI={(window.FindName("StatusText") as TextBlock)?.Text}; " +
                    "A-locations=" + string.Join(",", Directory.GetFiles(root,
                        "*two-transfers-a*", SearchOption.AllDirectories)) + "; " +
                    "B-locations=" + string.Join(",", Directory.GetFiles(root,
                        "*two-transfers-b*", SearchOption.AllDirectories)) + "; " +
                    "Jobs=" + string.Join(" | ", scheduler.Snapshot()
                        .Where(job => job.Key.StartsWith("gallery:file-transfer:",
                            StringComparison.Ordinal)).TakeLast(5)
                        .Select(job => $"{job.Key}:{job.State}/{job.Phase}/{job.Error}")));
            Console.WriteLine(
                "PASS: Overlapping manual drops are queued, executed and visible without losing files.");

            // The same-volume path, including replacement, must use a
            // native rename; it must never stage a full image over the VPN.
            var fastSource = Path.Combine(first, "fast-rename-photo.jpg");
            var fastTarget = Path.Combine(third, "fast-rename-photo.jpg");
            var fastOriginal = new byte[96 * 1024];
            Random.Shared.NextBytes(fastOriginal);
            File.WriteAllBytes(fastSource, fastOriginal);
            var fastMode = ServerSideFileMover.Move(fastSource, fastTarget);
            if (fastMode != ServerSideFileMover.MoveMethod.Rename ||
                File.Exists(fastSource) ||
                !File.ReadAllBytes(fastTarget).SequenceEqual(fastOriginal))
                throw new Exception("Same-volume rename copied data or lost image content.");

            var replaceSource = Path.Combine(first, "fast-replace.jpg");
            var replaceTarget = Path.Combine(third, "fast-replace.jpg");
            File.WriteAllBytes(replaceSource, fastOriginal);
            File.WriteAllText(replaceTarget, "old-data");
            var replaceMode = ServerSideFileMover.Move(
                replaceSource, replaceTarget, replace: true);
            if (replaceMode != ServerSideFileMover.MoveMethod.Rename ||
                File.Exists(replaceSource) ||
                !File.ReadAllBytes(replaceTarget).SequenceEqual(fastOriginal))
                throw new Exception("Replace move was not a server-side rename.");
            // A newly created destination may still have a Windows reader
            // without FILE_SHARE_DELETE when a real monitored scan opens it.
            // Hold that reader explicitly: MoveFileEx reports 5/32, must retry
            // the same native rename, and may not remove the source early.
            var lockedMoveSource = Path.Combine(first, "locked-native-source.jpg");
            var lockedMoveTarget = Path.Combine(third, "locked-native-target.jpg");
            File.WriteAllBytes(lockedMoveSource, fastOriginal);
            File.WriteAllText(lockedMoveTarget, "old-target");
            var lockedReader = new FileStream(lockedMoveTarget, FileMode.Open,
                FileAccess.Read, FileShare.Read);
            ServerSideFileMover.MoveMethod lockedMoveResult;
            try
            {
                var lockedMove = Task.Run(() => ServerSideFileMover.Move(
                    lockedMoveSource, lockedMoveTarget, replace: true));
                Thread.Sleep(330);
                if (lockedMove.IsCompleted || !File.Exists(lockedMoveSource))
                    throw new Exception(
                        "Native rename modified an original while its target was still locked.");
                lockedReader.Dispose();
                lockedMoveResult = lockedMove.GetAwaiter().GetResult();
            }
            finally { lockedReader.Dispose(); }
            if (lockedMoveResult != ServerSideFileMover.MoveMethod.Rename ||
                File.Exists(lockedMoveSource) ||
                !File.ReadAllBytes(lockedMoveTarget).SequenceEqual(fastOriginal))
                throw new Exception(
                    "Native retry lost the replacement or fell back to a byte copy.");
            Console.WriteLine(
                "PASS: Same-volume rename and overwrite retain native metadata moves; transient Windows target lock retries safely.");

            // Progress is read from the scheduler's live operation, not a
            // second UI timer. Block one file lock to observe Running before
            // the job finishes, and verify the shared progress window.
            var progressSource = Path.Combine(first, "progress-operation.jpg");
            WriteJpeg(progressSource);
            Task progressTask;
            lock (SourceFileLocks.ForPath(progressSource))
            {
                progressTask = StartTransfer(window, [progressSource], third, move: true);
                Until(window, () => DurableTransferProgress() is { State: SchedulerJobState.Running,
                    Phase: "Bilder verschieben" },
                    "Manual move was not visible as a running durable scheduler action.");
                var presenter = typeof(PCasa.App.MainWindow).GetField(
                    "_visibleManualWindow",
                    BindingFlags.NonPublic | BindingFlags.Instance)!
                    .GetValue(window) as PCasa.App.BrowseCacheProgressWindow;
                if (presenter is null || !presenter.IsVisible)
                    throw new Exception("Manual move has no visible progress presenter.");
                var title = (TextBlock?)presenter.FindName("PhaseText");
                if (title is null || !title.Text.Contains("verschieben",
                        StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Progress window does not show manual move.");
                Until(window, () =>
                    (presenter.FindName("CurrentFileText") as TextBlock)?.Text ==
                        Path.GetFileName(progressSource),
                    "First file was not presented before waiting on the source lock.");
                presenter.UpdateScan(new ScanProgress(3, 1, 2, 0, progressSource));
                if (!title.Text.Contains("verschieben",
                        StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Background scanner overwrote manual progress.");
            }
            Until(window, () => progressTask.IsCompleted,
                "Foreground operation did not finish.");
            progressTask.GetAwaiter().GetResult();
            if (DurableTransferProgress() is not null || File.Exists(progressSource) ||
                !CatalogContains(db, Path.Combine(third, Path.GetFileName(progressSource))))
                throw new Exception("Durable move finished before catalog publication.");
            Console.WriteLine("PASS: Single move progress and completion belong to the same scheduler job.");

            // Simulate a crash AFTER File.Move and BEFORE SQLite relocation.
            // Startup recovery must retain image identity, cache and metadata
            // without a second decoder, and clear the durable intent.
            var recoveryFrom = Path.Combine(first, "recovery-test.jpg");
            var recoveryTo = Path.Combine(second, "recovery-test.jpg");
            WriteJpeg(recoveryFrom);
            new FolderScanner(new ImageCatalogRepository(db), new ThumbnailCache(),
                folderRepo).ScanFile(sourceRoot, recoveryFrom);
            var recoveryId = CatalogIdAt(db, recoveryFrom);
            var recoveryCache = ThumbnailIdentities(db, recoveryId);
            var recoveryIntent = Guid.NewGuid().ToString("N");
            var repository = new ImageCatalogRepository(db);
            repository.BeginRelocationIntent(recoveryIntent, recoveryId,
                recoveryFrom, recoveryTo, sourceRoot.Id);
            File.Move(recoveryFrom, recoveryTo);
            var recovered = repository.RecoverRelocations(folderRepo.GetAll());
            if (recovered.Recovered != 1 || recovered.Unresolved != 0 ||
                CatalogIdAt(db, recoveryTo) != recoveryId ||
                !recoveryCache.SequenceEqual(ThumbnailIdentities(db, recoveryId)))
                throw new Exception("Interrupted move was not safely recovered.");
            using (var connection = db.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT COUNT(*) FROM file_transfer_intents;";
                if (Convert.ToInt32(command.ExecuteScalar()) != 0)
                    throw new Exception("Completed recovery left an uncommitted intent.");
            }
            Console.WriteLine("PASS: Crash after physical move is recovered without thumbnail rebuild.");

            // Reconstruct an ACTUAL durable gallery package at the exact
            // power-loss boundary: physical rename done, per-file receipt
            // still says 'executing', and the scheduler cursor is at step A.
            // This exercises the real registered factory and catalog identity,
            // not only the legacy standalone relocation-intent reconciler.
            var durableSource = Path.Combine(first, "durable-restart.jpg");
            var durableTarget = Path.Combine(second, "durable-restart.jpg");
            WriteJpeg(durableSource);
            new FolderScanner(new ImageCatalogRepository(db), new ThumbnailCache(),
                folderRepo).ScanFile(sourceRoot, durableSource);
            var durableImageId = CatalogIdAt(db, durableSource);
            var durableImageCache = ThumbnailIdentities(db, durableImageId);
            var durableKey = "gallery:file-transfer:" + Guid.NewGuid().ToString("N");
            var durablePayload = System.Text.Json.JsonSerializer.Serialize(new
            {
                Sources = new[] { durableSource },
                Destination = second,
                Move = true
            });
            var durableLedger = new DurablePackageJournal(db);
            durableLedger.Put(durableKey, "gallery-transfer-v1", durablePayload,
                SchedulerPriority.ManualAction, SchedulerWorkKind.Catalog);
            durableLedger.SetState(durableKey, "running", 1);
            var fileReceipts = new DurableGalleryTransferJournal(db);
            var durableReceipt = new GalleryTransferReceipt(
                durableSource, durableTarget, true, false, sourceRoot.Id,
                durableImageId, null, "gallery-transfer:" + durableKey + ":0",
                "planned");
            fileReceipts.Prepare(durableKey, 0, durableReceipt);
            fileReceipts.EnsureRelocationIntent(durableReceipt);
            fileReceipts.Advance(durableKey, 0, "planned", "executing");
            File.Move(durableSource, durableTarget);

            var packageFactory = typeof(PCasa.App.MainWindow)
                .GetMethods(BindingFlags.NonPublic | BindingFlags.Instance)
                .Single(method => method.Name == "BuildDurableGalleryTransferPackage" &&
                    method.GetParameters().Length == 2);
            var reconstructed = (SchedulerTaskPackage?)packageFactory.Invoke(
                window, [durableKey, durablePayload])
                ?? throw new Exception("Durable gallery package factory missing.");
            var replay = scheduler.EnqueueDurablePackageAsync(reconstructed,
                "gallery-transfer-v1", durablePayload, SchedulerPriority.ManualAction);
            Until(window, () => replay.IsCompleted,
                "Restarted durable package did not complete.");
            replay.GetAwaiter().GetResult();
            if (File.Exists(durableSource) || !File.Exists(durableTarget) ||
                CatalogIdAt(db, durableTarget) != durableImageId ||
                !durableImageCache.SequenceEqual(ThumbnailIdentities(db, durableImageId)) ||
                new DurablePackageJournal(db).Pending().Any(item =>
                    item.Key == durableKey))
                throw new Exception(
                    "Restarted durable gallery package duplicated a move or lost image identity.");
            Console.WriteLine(
                "PASS: Restarted gallery package reconciles physical move exactly once.");

            // A staged COPY can similarly have reached its final name before
            // the scheduler committed step A. Replaying it must NOT overwrite
            // or create a second copy; source stays present and target is indexed.
            var copySource = Path.Combine(first, "durable-copy-restart.jpg");
            var copyTarget = Path.Combine(second, "durable-copy-restart.jpg");
            WriteJpeg(copySource);
            var copyKey = "gallery:file-transfer:" + Guid.NewGuid().ToString("N");
            var copyPayload = System.Text.Json.JsonSerializer.Serialize(new
            {
                Sources = new[] { copySource },
                Destination = second,
                Move = false
            });
            durableLedger.Put(copyKey, "gallery-transfer-v1", copyPayload,
                SchedulerPriority.ManualAction, SchedulerWorkKind.Catalog);
            durableLedger.SetState(copyKey, "running", 1);
            var copyReceipt = new GalleryTransferReceipt(
                copySource, copyTarget, false, false, sourceRoot.Id,
                null, null, null, "planned");
            fileReceipts.Prepare(copyKey, 0, copyReceipt);
            fileReceipts.Advance(copyKey, 0, "planned", "executing");
            File.Copy(copySource, copyTarget);
            var reconstructedCopy = (SchedulerTaskPackage?)packageFactory.Invoke(
                window, [copyKey, copyPayload])
                ?? throw new Exception("Durable copy factory missing.");
            var copyReplay = scheduler.EnqueueDurablePackageAsync(reconstructedCopy,
                "gallery-transfer-v1", copyPayload, SchedulerPriority.ManualAction);
            Until(window, () => copyReplay.IsCompleted,
                "Restarted durable copy never completed.");
            copyReplay.GetAwaiter().GetResult();
            if (!File.Exists(copySource) || !File.Exists(copyTarget) ||
                !File.ReadAllBytes(copySource).SequenceEqual(File.ReadAllBytes(copyTarget)) ||
                !CatalogContains(db, copyTarget) ||
                new DurablePackageJournal(db).Pending().Any(item =>
                    item.Key == copyKey))
                throw new Exception("Restarted gallery copy was duplicated or not catalogued.");
            Console.WriteLine(
                "PASS: Restarted gallery copy recognizes its already committed bytes.");



            // A zero-byte file is a confirmed physical copy but cannot be
            // decoded. Start at the exact catalog-recovery boundary, then
            // skip an existing conflict and copy a later valid image.
            var brokenSource=Path.Combine(first,"durable-empty-restart.jpg");
            var brokenTarget=Path.Combine(second,"durable-empty-restart.jpg");
            var skippedSource=Path.Combine(first,"durable-skip-restart.jpg");
            var skippedTarget=Path.Combine(second,"durable-skip-restart.jpg");
            var afterSource=Path.Combine(first,"durable-after-empty.jpg");
            var afterTarget=Path.Combine(second,"durable-after-empty.jpg");
            File.WriteAllBytes(brokenSource,Array.Empty<byte>());
            File.Copy(brokenSource,brokenTarget);
            WriteJpeg(skippedSource);WriteJpeg(skippedTarget);WriteJpeg(afterSource);
            var failureKey="gallery:file-transfer:"+Guid.NewGuid().ToString("N");
            var failurePayload=System.Text.Json.JsonSerializer.Serialize(new
            {
                Sources=new[]{brokenSource,skippedSource,afterSource},Destination=second,Move=false,
                ConflictPolicy=2 // persisted Skip decision
            });
            durableLedger.Put(failureKey,"gallery-transfer-v1",failurePayload,
                SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
            durableLedger.SetState(failureKey,"running",2);
            fileReceipts.Prepare(failureKey,0,new GalleryTransferReceipt(
                brokenSource,brokenTarget,false,false,sourceRoot.Id,null,null,null,"materialized"));
            var recoveredFailure=(SchedulerTaskPackage?)packageFactory.Invoke(window,[failureKey,failurePayload])
                ??throw new Exception("Recovery factory missing.");
            var failureReplay=scheduler.EnqueueDurablePackageAsync(recoveredFailure,
                "gallery-transfer-v1",failurePayload,SchedulerPriority.ManualAction);
            Until(window,()=>failureReplay.IsCompleted,"Decode failure blocked the remainder of the transfer.");
            failureReplay.GetAwaiter().GetResult();
            if(new FileInfo(brokenTarget).Length!=0||!File.Exists(brokenSource)||
                !CatalogContains(db,afterTarget)||!File.Exists(skippedTarget))
                throw new Exception("Recovered transfer did not preserve the source or continue.");
            fileReceipts.PruneCompleted();
            var completedFailure=new DurablePackageJournal(db).CompletedPayload(failureKey)
                ??throw new Exception("Missing durable transfer result.");
            using(var result=System.Text.Json.JsonDocument.Parse(completedFailure))
            {
                var outcome=result.RootElement.GetProperty("Outcome");
                if(outcome.GetProperty("Succeeded").GetInt32()!=1||
                    outcome.GetProperty("Skipped").GetInt32()!=1||
                    outcome.GetProperty("Failed").GetInt32()!=1||
                    result.RootElement.GetProperty("CatalogFailures")[0].GetInt32()!=0)
                    throw new Exception("Transfer outcome did not survive receipt pruning.");
            }
            Console.WriteLine("PASS: Empty file recovery continues, persists exact disjoint transfer counts.");

            // The progress window follows PCasa's right edge on resize.
            var progressWorkArea = SystemParameters.WorkArea;
            var progressBounds = window.RestoreBounds;
            var progressState = window.WindowState;
            window.WindowState = WindowState.Normal;
            window.Width = Math.Max(window.MinWidth, Math.Min(1000, progressWorkArea.Width - 135));
            window.Left = progressWorkArea.Right - window.Width - 130;
            var progressWindow = new PCasa.App.BrowseCacheProgressWindow { Owner = window };
            progressWindow.Show();
            try
            {
                double ExpectedLeft() => ProgressPlacementContract.ExpectedLeft(window, progressWindow);
                Until(window, () => Math.Abs(progressWindow.Left - ExpectedLeft()) < 3,
                    "Progress window did not align clear of the scrollbar.");
                ProgressPlacementContract.Check(window, progressWindow);
                var originalProgressLeft = progressWindow.Left;
                window.Width += 110;
                Until(window, () => Math.Abs(progressWindow.Left - ExpectedLeft()) < 3 &&
                    Math.Abs(progressWindow.Left - originalProgressLeft) > 5,
                    "Progress window did not follow the resized owner.");
                ProgressPlacementContract.Check(window, progressWindow);
            }
            finally
            {
                progressWindow.Finish();
                window.Left = progressBounds.Left;
                window.Top = progressBounds.Top;
                window.Width = progressBounds.Width;
                window.Height = progressBounds.Height;
                window.WindowState = progressState;
            }
            Console.WriteLine("PASS: Progress dialog follows PCasa's right edge when resized.");

            // Two user operations may overlap in separate scheduler lanes.
            // Finishing an older operation must not close the current
            // foreground presentation or replace its status.
            var beginManual = typeof(PCasa.App.MainWindow).GetMethod(
                "BeginVisibleManualOperation",
                BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new Exception("Shared manual scheduler presenter missing.");
            var endManual = typeof(PCasa.App.MainWindow).GetMethod(
                "EndVisibleManualOperation",
                BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new Exception("Shared manual presenter end missing.");
            beginManual.Invoke(window, ["test:older-manual", "Älterer Auftrag", 1]);
            beginManual.Invoke(window, ["test:newer-manual", "Neuerer Auftrag", 1]);
            endManual.Invoke(window, ["test:older-manual"]);
            var currentProgress = Application.Current.Windows
                .OfType<PCasa.App.BrowseCacheProgressWindow>()
                .FirstOrDefault(p => p.IsVisible);
            if (currentProgress is null ||
                (currentProgress.FindName("PhaseText") as TextBlock)?.Text
                    is not string currentPhase ||
                !currentPhase.Contains("Neuerer Auftrag", StringComparison.Ordinal))
                throw new Exception(
                    "Older manual completion replaced or closed a newer progress presenter.");
            endManual.Invoke(window, ["test:newer-manual"]);
            Console.WriteLine(
                "PASS: Older manual completion cannot hide newer scheduler progress.");

            if (typeof(PCasa.App.MainWindow).GetMethod("SHObjectProperties",
                    BindingFlags.NonPublic | BindingFlags.Static) is null)
                throw new Exception("Native Windows properties invocation is missing.");
            Console.WriteLine("PASS: File properties use native Windows shell API.");

            // Alpha.26: Save as copy must import with P0 and become the
            // CURRENT viewer photo, rather than restoring its source.
            // Use a real JPEG and the same catalog/gallery/viewer pipeline
            // as the UI. The original bytes must remain untouched.
            var editSource = Path.Combine(first, "alpha26-edit.jpg");
            WriteJpeg(editSource);
            var originalEditBytes = File.ReadAllBytes(editSource);
            var scanForEditor = new FolderScanner(new ImageCatalogRepository(db),
                new ThumbnailCache(), folderRepo);
            if (scanForEditor.ScanFile(sourceRoot, editSource).Failed != 0)
                throw new Exception("Cannot index Save-as-copy test source.");
            var editorImageId = CatalogIdAt(db, editSource);
            var refreshGallery = typeof(PCasa.App.MainWindow).GetMethod(
                "RefreshBrowseGalleryAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var refreshed = (Task)refreshGallery.Invoke(window,
                new object[] { true, false, false })!;
            Until(window, () => refreshed.IsCompleted,
                "Manual gallery refresh for editor source did not finish.");
            refreshed.GetAwaiter().GetResult();
            var viewerOpenMethod = typeof(PCasa.App.MainWindow).GetMethod(
                "BrowseSurface_ImageOpened",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            viewerOpenMethod.Invoke(window,
                [null, new BrowseImageClickedEventArgs(editorImageId,
                    ModifierKeys.None)]);
            var viewerInfoField = typeof(PCasa.App.MainWindow).GetField(
                "_viewerImageInfo", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var viewerImage = (Image)window.FindName("PhotoViewerImage")!;
            Until(window, () =>
                viewerInfoField.GetValue(window) is PhotoViewerImageInfo loaded &&
                loaded.Id == editorImageId &&
                viewerImage.Source is BitmapSource,
                "Save-as-copy test source did not open in real viewer.");
            var nav=(FrameworkElement)window.FindName("ViewerNavigationToolbar")!;
            var toolbar=(FrameworkElement)window.FindName("ViewerToolbar")!;
            var photoPanel=(FrameworkElement)window.FindName("PhotoViewerPanel")!;
            var back=(FrameworkElement)window.FindName("ViewerBackButton")!;
            var zoom=(FrameworkElement)window.FindName("PhotoZoomToolbar")!;
            Until(window, () =>
            {
                var center=photoPanel.TranslatePoint(new Point(photoPanel.ActualWidth/2,0),toolbar).X;
                var actual=nav.TranslatePoint(new Point(nav.ActualWidth/2,0),toolbar).X;
                var left=back.ActualWidth+back.Margin.Left+back.Margin.Right+nav.ActualWidth/2;
                var comparison=(FrameworkElement)window.FindName("ViewerEditComparisonToolbar")!;
                var right=Math.Max(left,toolbar.ActualWidth-zoom.ActualWidth-comparison.ActualWidth-nav.ActualWidth/2);
                return nav.ActualWidth>0 && Math.Abs(actual-Math.Clamp(center,left,right))<2;
            }, "Viewer navigation is not centered over the photo workspace within available space.");
            var compareBar=(FrameworkElement)window.FindName("ViewerEditComparisonToolbar")!;
            var compareButtons=new[]{"EditCompareSingleButton","EditCompareSideButton","EditCompareSplitButton"}
                .Select(name=>(Button)window.FindName(name)!).ToArray();
            var compareVisibility=compareButtons.Select(btn=>btn.Visibility).ToArray();
            try
            {
                foreach(var btn in compareButtons) btn.Visibility=Visibility.Visible;
                Until(window,()=>
                {
                    var zoomLeft=zoom.TranslatePoint(new Point(0,0),toolbar).X;
                    var zoomRight=zoom.TranslatePoint(new Point(zoom.ActualWidth,0),toolbar).X;
                    var compareRight=compareBar.TranslatePoint(new Point(compareBar.ActualWidth,0),toolbar).X;
                    var navRight=nav.TranslatePoint(new Point(nav.ActualWidth,0),toolbar).X;
                    var imageRight=photoPanel.TranslatePoint(new Point(photoPanel.ActualWidth,0),toolbar).X;
                    var earliest=Math.Min(zoomLeft,navRight+compareBar.ActualWidth);
                    return compareBar.ActualWidth>0 && Math.Abs(zoomRight-toolbar.ActualWidth)<2 &&
                        Math.Abs(compareRight-Math.Clamp(imageRight,earliest,Math.Max(earliest,zoomLeft-10)))<2;
                },"Edit comparison must be left of fixed zoom controls and align to the photo if space permits.");
            }
            finally
            {
                for(int i=0;i<compareButtons.Length;i++) compareButtons[i].Visibility=compareVisibility[i];
            }
            var editSessionField = typeof(PCasa.App.MainWindow).GetField(
                "_photoEditSession", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var editSession = new PhotoEditSession(editorImageId,
                (BitmapSource)viewerImage.Source);
            editSession.Apply(new PhotoEditStep("crop", .1, .1, .65, .65));
            editSessionField.SetValue(window, editSession);
            var saveAsCopy = typeof(PCasa.App.MainWindow).GetMethod(
                "SaveEdits", BindingFlags.Instance | BindingFlags.NonPublic)!;
            saveAsCopy.Invoke(window, [true]);
            var expectedEditCopy = Path.Combine(first, "alpha26-edit-Kopie.jpg");
            Until(window, () =>
                File.Exists(expectedEditCopy) &&
                CatalogContains(db, expectedEditCopy) &&
                viewerInfoField.GetValue(window) is PhotoViewerImageInfo loaded &&
                loaded.Id == CatalogIdAt(db, expectedEditCopy) &&
                (bool)typeof(PCasa.App.MainWindow).GetField("_viewerHasOriginal", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!,
                "Save as copy did not import and select the new JPEG in the viewer.");
            if (!File.ReadAllBytes(editSource).SequenceEqual(originalEditBytes) ||
                ((PhotoViewerImageInfo)viewerInfoField.GetValue(window)!).Id ==
                    editorImageId)
                throw new Exception("Save as copy modified source or returned to original.");
            Console.WriteLine(
                "PASS: Save as copy preserves source and selects newly cataloged JPEG in viewer.");

            // Real external recipe and real viewer: hold the executor
            // AFTER durable acceptance, so the click cannot be satisfied by
            // merely finishing the save quickly.
            var mainType=typeof(PCasa.App.MainWindow);
            const BindingFlags privateInstance=BindingFlags.Instance|BindingFlags.NonPublic;
            var currentExternalSource=expectedEditCopy;
            foreach(var leaveViewer in new[]{false,true})
            {
                var externalOriginal=currentExternalSource;
                var externalOriginalBytes=File.ReadAllBytes(externalOriginal);
                var occupiedCopy=ExternalCopyNames.Candidate(externalOriginal,1);
                WriteJpeg(occupiedCopy);
                var occupiedCopyBytes=File.ReadAllBytes(occupiedCopy);
                var externalId=CatalogIdAt(db,externalOriginal);
                var externalSnapshot=ExternalEditTransaction.Begin(externalOriginal);
                var externalResult=Path.Combine(externalSnapshot.DirectoryPath,"regression-export.jpg");
                var reviewType=mainType.GetNestedType("ExternalEditReview",BindingFlags.NonPublic)!;
                var review=Activator.CreateInstance(reviewType,BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic,
                    null,new object[]{externalSnapshot,externalId,"Regression",false},null)!;
                void SetReview(string name,object value)=>reviewType.GetProperty(name)!.SetValue(review,value);
                SetReview("Ready",true);
                var reviewField=mainType.GetField("_externalEditReview",privateInstance)!;
                reviewField.SetValue(window,review);
                var viewerOpenField=mainType.GetField("_viewerOpen",privateInstance)!;
                mainType.GetMethod("ClosePhotoViewer",privateInstance)!.Invoke(window,null);
                mainType.GetMethod("ViewerNavigate",privateInstance)!.Invoke(window,[1]);
                var protectionEnd=DateTime.UtcNow.AddMilliseconds(350);
                Until(window,()=>DateTime.UtcNow>=protectionEnd,"Check that an unchanged external exchange is not cancelled on viewer click.");
                if(!(bool)viewerOpenField.GetValue(window)!||!ReferenceEquals(reviewField.GetValue(window),review)||
                    ExternalEditTransaction.FindPending(externalOriginal)?.Id!=externalSnapshot.Id)
                    throw new Exception("A viewer click/navigation discarded the active external session.");
                WriteJpeg(externalResult);
                var resultInfo=new FileInfo(externalResult);
                SetReview("PreviewReady",true);
                SetReview("ResultPath",externalResult);SetReview("ResultSize",resultInfo.Length);
                SetReview("ResultWriteUtc",resultInfo.LastWriteTimeUtc);
                var resultPreview=EditableImageFormats.DecodeForEdit(externalResult);
                mainType.GetMethod("SetViewerBitmap",privateInstance)!.Invoke(window,[resultPreview]);
                using(var releaseExternal=new ManualResetEventSlim(false))
                using(var enteredExternal=new ManualResetEventSlim(false))
                {
                    void BlockExternal(SchedulerJobSnapshot snapshot)
                    {
                        if(!snapshot.Key.StartsWith("external:commit:",StringComparison.Ordinal)||snapshot.Total!=100||snapshot.Processed!=0)return;
                        enteredExternal.Set();
                        releaseExternal.Wait(TimeSpan.FromSeconds(35));
                    }
                    scheduler.ProgressChanged+=BlockExternal;
                    Task<bool>? save=null;
                    // The save conflict must offer exactly the three standard
                    // choices. First exercise cancellation, then keep both.
                    string? unexpectedDialog=null;
                    int conflictDialogs=0;
                    bool cancelConflict=!leaveViewer;
                    var dialogDriver=new DispatcherTimer(DispatcherPriority.Input,window.Dispatcher)
                    {Interval=TimeSpan.FromMilliseconds(50)};
                    void DriveDialog(object? sender,EventArgs args)
                    {
                        if(!System.Windows.Interop.ComponentDispatcher.IsThreadModal)return;
                        var dialog=Application.Current.Windows.OfType<Window>().FirstOrDefault(w=>
                            !ReferenceEquals(w,window)&&w.IsVisible&&w.IsActive&&
                            w is not PCasa.App.BrowseCacheProgressWindow);
                        if(dialog is null)return;
                        if(dialog.Title==UiLanguage.T("Datei bereits vorhanden")&&dialog.Content is StackPanel panel)
                        {
                            var choices=panel.Children.OfType<WrapPanel>().SelectMany(p=>p.Children.OfType<Button>()).ToArray();
                            if(choices.Select(b=>b.Content?.ToString()).SequenceEqual(new[]{
                                UiLanguage.T("Abbrechen"),UiLanguage.T("Beide behalten"),UiLanguage.T("Überschreiben")})&&
                                choices.All(b=>b.IsEnabled)&&conflictDialogs<(leaveViewer?1:2))
                            {
                                conflictDialogs++;
                                choices[cancelConflict?0:1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                                return;
                            }
                        }
                        unexpectedDialog=dialog.Title;
                        Console.Error.WriteLine("FAIL: Unexpected modal dialog in external save: "+dialog.Title);
                        dialog.Close();
                        releaseExternal.Set();
                    }
                    dialogDriver.Tick+=DriveDialog;
                    dialogDriver.Start();
                    try
                    {
                        if(cancelConflict)
                        {
                            var cancelled=(Task<bool>)mainType.GetMethod("CompleteExternalReviewAsync",privateInstance)!
                                .Invoke(window,new object[]{ExternalEditDecision.SaveCopy,false})!;
                            Until(window,()=>cancelled.IsCompleted||unexpectedDialog is not null,
                                "External save conflict cancel did not return.");
                            if(unexpectedDialog is not null||cancelled.GetAwaiter().GetResult()||enteredExternal.IsSet||
                                !ReferenceEquals(reviewField.GetValue(window),review)||!ReferenceEquals(viewerImage.Source,resultPreview)||
                                !File.ReadAllBytes(occupiedCopy).SequenceEqual(occupiedCopyBytes))
                                throw new Exception("Cancelling the file conflict discarded the pending result or overwrote a file.");
                            cancelConflict=false;
                        }
                        save=(Task<bool>)mainType.GetMethod("CompleteExternalReviewAsync",privateInstance)!
                            .Invoke(window,new object[]{ExternalEditDecision.SaveCopy,false})!;
                        Until(window,()=>unexpectedDialog is not null||save.IsCompleted||
                            enteredExternal.IsSet&&(bool)reviewType.GetProperty("SaveAccepted")!.GetValue(review)!,
                            "External save did not reach its durable acceptance boundary.");
                        if(unexpectedDialog is not null||save.IsCompleted||conflictDialogs!=(leaveViewer?1:2)||
                            !enteredExternal.IsSet||!(bool)reviewType.GetProperty("SaveAccepted")!.GetValue(review)!)
                            throw new Exception("External save copy did not reach acceptance after the single conflict decision: "+unexpectedDialog);
                        if(leaveViewer)
                        {
                            mainType.GetMethod("ClosePhotoViewer",privateInstance)!.Invoke(window,null);
                            if((bool)viewerOpenField.GetValue(window)!||save.IsCompleted)
                                throw new Exception("External save prevented deliberate gallery return while executor was blocked.");
                        }
                        else if(!(bool)viewerOpenField.GetValue(window)!||!ReferenceEquals(viewerImage.Source,resultPreview)||
                            !ReferenceEquals(reviewField.GetValue(window),review))
                            throw new Exception("External save copy replaced its edited preview before publication.");
                        releaseExternal.Set();
                        Until(window,()=>save.IsCompleted,"External copy save never completed.");
                        var externalCopy=ExternalCopyNames.Candidate(externalOriginal,2);
                        if(unexpectedDialog is not null||!save.GetAwaiter().GetResult()||
                            !File.Exists(externalCopy)||!CatalogContains(db,externalCopy)||
                            !File.ReadAllBytes(externalOriginal).SequenceEqual(externalOriginalBytes)||
                            !File.ReadAllBytes(occupiedCopy).SequenceEqual(occupiedCopyBytes))
                            throw new Exception("External save lost the copy or changed an existing file.");
                        if(leaveViewer)
                        {
                            if((bool)viewerOpenField.GetValue(window)!)
                                throw new Exception("Detached copy reopened the viewer.");
                        }
                        else
                        {
                            Until(window,()=>viewerInfoField.GetValue(window) is PhotoViewerImageInfo info&&
                                info.Id==CatalogIdAt(db,externalCopy)&&(bool)mainType.GetField("_viewerHasOriginal",privateInstance)!.GetValue(window)!,"External save copy did not activate its new catalog identity.");
                            currentExternalSource=externalCopy;
                        }
                    }
                    finally
                    {
                        dialogDriver.Stop();dialogDriver.Tick-=DriveDialog;
                        releaseExternal.Set();scheduler.ProgressChanged-=BlockExternal;
                    }
                }
            }
            Console.WriteLine("PASS: External copy retains preview, selects new identity, and still allows deliberate gallery return after acceptance.");

            // Simulate two paid AI results already reviewed and confirmed.
            // Hold the first real durable executor while both admissions
            // finish; gallery interaction cannot depend on disk publication.
            mainType.GetMethod("ClosePhotoViewer",privateInstance)!.Invoke(window,null);
            var aiTemp=Path.Combine(Path.GetTempPath(),"pcasa-series-save-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(aiTemp);
            using(var releaseAi=new ManualResetEventSlim(false))
            using(var enteredAi=new ManualResetEventSlim(false))
            {
                var recipeType=mainType.GetNestedType("ExternalCommitRecipe",BindingFlags.NonPublic)!;
                var admitAi=mainType.GetMethod("AdmitGalleryAiSaveAsync",privateInstance)!;
                var firstKey="external:commit:"+Guid.NewGuid().ToString("N");
                var secondKey="external:commit:"+Guid.NewGuid().ToString("N");
                var firstTarget=Path.Combine(Path.GetDirectoryName(expectedEditCopy)!,"series-background-1.jpg");
                var secondTarget=Path.Combine(Path.GetDirectoryName(expectedEditCopy)!,"series-background-2.jpg");
                Task Admit(string key,string target,int ordinal)
                {
                    var resultDirectory=Path.Combine(aiTemp,ordinal.ToString());
                    Directory.CreateDirectory(resultDirectory);
                    var result=Path.Combine(resultDirectory,"result.jpg");
                    WriteJpeg(result);
                    var stamp=new FileInfo(result);
                    var snapshot=new ExternalEditSnapshot(Guid.NewGuid(),expectedEditCopy,result,"",0,
                        DateTime.UtcNow,DateTime.UtcNow,[]){GeneratedImage=true};
                    var recipe=System.Text.Json.JsonSerializer.Deserialize(System.Text.Json.JsonSerializer.Serialize(new
                    {
                        ImageId=CatalogIdAt(db,expectedEditCopy),Snapshot=snapshot,Decision=ExternalEditDecision.SaveCopy,
                        ResultPath=result,ResultSize=stamp.Length,ResultWriteUtc=stamp.LastWriteTimeUtc,
                        InternalSteps=Array.Empty<PhotoEditStep>(),StagedPath=result,ChosenTarget=target,AiModel="test",AiPrompt="test"
                    }),recipeType)!;
                    return (Task)admitAi.Invoke(window,[recipe,key,false,null])!;
                }
                void BlockAi(SchedulerJobSnapshot state)
                {
                    if(state.Key!=firstKey||state.Total!=100||state.Processed!=0)return;
                    enteredAi.Set();releaseAi.Wait(TimeSpan.FromSeconds(35));
                }
                scheduler.ProgressChanged+=BlockAi;
                try
                {
                    var firstAiAdmission=Admit(firstKey,firstTarget,1);
                    Until(window,()=>firstAiAdmission.IsCompleted&&enteredAi.IsSet,"AI copy admission waited for disk publication.");
                    firstAiAdmission.GetAwaiter().GetResult();
                    var secondAiAdmission=Admit(secondKey,secondTarget,2);
                    Until(window,()=>secondAiAdmission.IsCompleted,"Second AI copy admission waited for the first disk write.");
                    secondAiAdmission.GetAwaiter().GetResult();
                    if(!window.IsEnabled||File.Exists(firstTarget)||File.Exists(secondTarget)||
                        !DurablePackageJournal.OpenExisting(db).Pending().Any(row=>row.Key==secondKey))
                        throw new Exception("AI series save did not leave gallery interactive and both writes journaled.");
                    releaseAi.Set();
                    Until(window,()=>CatalogContains(db,firstTarget)&&CatalogContains(db,secondTarget),"AI series copies were not catalogued.");
                }
                finally
                {
                    releaseAi.Set();scheduler.ProgressChanged-=BlockAi;
                    if(Directory.Exists(aiTemp))Directory.Delete(aiTemp,true);
                }
            }
            Console.WriteLine("PASS: AI series admissions return while the background executor is blocked.");

            // A real directory outside the monitored root must be a valid
            // copy destination without being added to the catalog.
            var outside=root+"-outside";
            try
            {
                Directory.CreateDirectory(outside);
                var physicalSource=Path.Combine(root,"physical-copy-test");
                Directory.CreateDirectory(physicalSource);
                WriteJpeg(Path.Combine(physicalSource,"physical.jpg"));
                var allowed=typeof(PCasa.App.MainWindow).GetMethod(
                    "FolderTransferTargetAllowed",BindingFlags.NonPublic|BindingFlags.Instance)!;
                if(!(bool)allowed.Invoke(window,[physicalSource,outside,false])!||
                    !(bool)allowed.Invoke(window,[physicalSource,outside,true])!||
                    (bool)allowed.Invoke(window,[physicalSource,physicalSource,false])!||
                    !FolderTreeCopyService.CanCopyToParent(physicalSource,Path.GetPathRoot(outside)!))
                    throw new Exception("Folder-copy destination policy is still tied to monitored roots.");
                var copyMethod=typeof(PCasa.App.MainWindow).GetMethod(
                    "TransferFolderAsync",BindingFlags.NonPublic|BindingFlags.Instance)!;
                var core=typeof(PCasa.App.MainWindow).GetMethod(
                    "TransferFolderCoreAsync",BindingFlags.NonPublic|BindingFlags.Instance)!;
                // Exercise an explicitly physical-only source-view decision.
                var copy=(Task<bool>)core.Invoke(window,[physicalSource,outside,false,false])!;
                Until(window,()=>copy.IsCompleted,"Unmonitored folder copy never completed.");
                var destination=Path.Combine(outside,"physical-copy-test","physical.jpg");
                if(!copy.GetAwaiter().GetResult()||!File.Exists(destination)||
                    !File.ReadAllBytes(destination).SequenceEqual(File.ReadAllBytes(Path.Combine(physicalSource,"physical.jpg")))||
                    CountInRoot(db,outside)!=0||
                    folderRepo.GetAll().Any(item=>FolderExclusionRules.IsAtOrBelow(item.LocalPath,outside)))
                    throw new Exception("Unmonitored folder copy did not preserve bytes or changed the catalog.");
                Console.WriteLine("PASS: Physical-only folder copy outside monitored roots.");

                // Real durable delete worker: an unmonitored directory
                // with non-image contents requires no catalog registration.
                var physicalDelete=Path.Combine(outside,"physical-delete-test");
                Directory.CreateDirectory(Path.Combine(physicalDelete,"child"));
                File.WriteAllText(Path.Combine(physicalDelete,"child","note.txt"),"fixture");
                var deleteKey="folder:filesystem-delete:"+Guid.NewGuid().ToString("N");
                var deletePayload=System.Text.Json.JsonSerializer.Serialize(new
                    {FolderId=0L,Path=physicalDelete,RemoveRoot=false});
                // This worker integration fixture explicitly authorizes its own
                // deletion. The real WPF confirmation is exercised separately
                // by VerifyDeletionApproval; never bypass scheduler admission.
                const string deleteType="folder-filesystem-delete-v1";
                var deleteApproval=ConfirmedDeletion.Request(deleteKey,deleteType,deletePayload,
                    "PhysicalDirectoryDeletionTest",()=>true)
                    ??throw new Exception("Fixture deletion approval was not issued.");
                var deleteAdmission=scheduler.AdmitConfirmedDeletionAsync(deleteKey,
                    deleteType,deletePayload,deleteApproval);
                Until(window,()=>deleteAdmission.IsCompleted,"Physical delete admission did not finish.");
                var deleteCompletion=deleteAdmission.GetAwaiter().GetResult();
                Until(window,()=>deleteCompletion.IsCompleted,"Physical delete did not finish.");
                deleteCompletion.GetAwaiter().GetResult();
                if(Directory.Exists(physicalDelete)||CountInRoot(db,outside)!=0||
                    DurablePackageJournal.OpenExisting(db).CompletedPayload(deleteKey) is null)
                    throw new Exception("Unmonitored physical deletion did not complete independently of the catalog.");
                Console.WriteLine("PASS: Durable physical-only directory deletion.");
                // The same move recipe handles an entirely physical source
                // and destination; no registration is requested.
                var physicalMove=Path.Combine(outside,"physical-move-source");
                var moveParent=Path.Combine(outside,"physical-move-parent");
                Directory.CreateDirectory(physicalMove);
                Directory.CreateDirectory(moveParent);
                File.WriteAllText(Path.Combine(physicalMove,"note.txt"),"move fixture");
                var moving=(Task<bool>)core.Invoke(window,[physicalMove,moveParent,true,false])!;
                Until(window,()=>moving.IsCompleted,"Physical folder move never completed.");
                var physicalMoved=Path.Combine(moveParent,"physical-move-source");
                if(!moving.GetAwaiter().GetResult()||Directory.Exists(physicalMove)||
                    File.ReadAllText(Path.Combine(physicalMoved,"note.txt"))!="move fixture"||CountInRoot(db,outside)!=0)
                    throw new Exception("Unmonitored folder move did not retain bytes or changed the catalog.");
                Console.WriteLine("PASS: Physical-only folder move.");

                // Creating and renaming an empty physical directory use
                // real scheduler recipes, not mocked filesystem calls.
                var physicalCreated=Path.Combine(outside,"physical-create-test");
                var createKey="folder:create:"+Guid.NewGuid().ToString("N");
                var createAdmission=scheduler.AdmitDurableRecipeAsync(createKey,"create-gallery-folder-v1",
                    System.Text.Json.JsonSerializer.Serialize(physicalCreated),SchedulerPriority.ManualAction);
                Until(window,()=>createAdmission.IsCompleted,"Physical folder create admission never completed.");
                var createCompletion=createAdmission.GetAwaiter().GetResult();
                Until(window,()=>createCompletion.IsCompleted,"Physical folder creation never completed.");
                createCompletion.GetAwaiter().GetResult();
                var physicalRenamed=Path.Combine(outside,"physical-renamed-test");
                var renamePhysical=mainType.GetMethod("MoveCatalogFolderAsync",privateInstance)!;
                var renaming=(Task<bool>)renamePhysical.Invoke(window,[physicalCreated,physicalRenamed,false])!;
                Until(window,()=>renaming.IsCompleted,"Physical folder rename never completed.");
                if(!renaming.GetAwaiter().GetResult()||Directory.Exists(physicalCreated)||
                    !Directory.Exists(physicalRenamed)||CountInRoot(db,outside)!=0)
                    throw new Exception("Physical create/rename changed the catalog or failed.");
                Console.WriteLine("PASS: Physical-only folder creation and rename.");

                // Native Explorer imports into an unmonitored destination
                // must register and recursively index the new folder as part
                // of the existing transfer recipe (copy and move).
                var explorerAdmission=mainType.GetMethod("AdmitExplorerTreeDropAsync",privateInstance)!;
                foreach(bool move in new[]{false,true})
                {
                    var source=Path.Combine(outside,move?"external-move-import":"external-copy-import");
                    var parent=Path.Combine(outside,"external-import-parent");
                    Directory.CreateDirectory(Path.Combine(source,"nested"));
                    Directory.CreateDirectory(parent);
                    WriteJpeg(Path.Combine(source,"root.jpg"));WriteJpeg(Path.Combine(source,"nested","child.jpg"));
                    var target=Path.Combine(parent,Path.GetFileName(source));
                    var effect=move?DragDropEffects.Move:DragDropEffects.Copy;
                    try
                    {
                        var importing=(Task)explorerAdmission.Invoke(window,new object[]{new[]{source},parent,effect,effect,false,new TreeViewItem()})!;
                        Until(window,()=>importing.IsCompleted,"Explorer folder import did not complete.");
                        importing.GetAwaiter().GetResult();
                        if(!CatalogContains(db,Path.Combine(target,"root.jpg"))||
                            !CatalogContains(db,Path.Combine(target,"nested","child.jpg"))||Directory.Exists(source)==move)
                            throw new Exception("Explorer drop failed to import the complete destination subtree.");
                    }
                    finally
                    {
                        foreach(var registered in folderRepo.GetAll().Where(item=>string.Equals(item.LocalPath,target,StringComparison.OrdinalIgnoreCase)).ToArray())
                            folderRepo.Remove(registered.Id);
                    }
                }
                Console.WriteLine("PASS: Native Explorer copy and move immediately import nested photos.");

                var sourceAlbum=Path.Combine(root,"registered-move-test");
                Directory.CreateDirectory(sourceAlbum);
                var sourceAlbumFile=Path.Combine(sourceAlbum,"preserve.jpg");
                WriteJpeg(sourceAlbumFile);
                var sourceOwner=FolderExclusionRules.FindOwner(sourceAlbum,folderRepo.GetAll())!;
                var sourceResult=new FolderScanner(new ImageCatalogRepository(db),new ThumbnailCache(),
                    folderRepo,new BrowseThumbnailProfileRepository(db)).ScanFile(sourceOwner,sourceAlbumFile);
                if(sourceResult.Failed>0)throw new Exception("Monitored move fixture could not be indexed.");
                var sourceAlbumId=CatalogIdAt(db,sourceAlbumFile);
                // Exercise the real inline editor and existing durable rename
                // against an indexed folder, then move that same identity.
                var slow=mainType.GetMethod("IsSlowFolderRenameClick",BindingFlags.Static|BindingFlags.NonPublic)!;
                bool Slow(double elapsed,int count)=>(bool)slow.Invoke(null,[elapsed,500u,count])!;
                if(Slow(200,2)||Slow(500,1)||!Slow(800,1)||!Slow(2200,1)||!Slow(3500,1)||Slow(3501,1))
                    throw new Exception("Slow rename gesture did not honor the expanded deliberate-click window.");
                var tag=mainType.GetMethod("CreateFolderTreeTag",privateInstance)!.Invoke(window,[sourceAlbum,null]);
                var label=new TextBlock { Name="FolderNameText",Text=Path.GetFileName(sourceAlbum) };
                var inlineGrid=new Grid();
                inlineGrid.Children.Add(label);
                var inlineItem=new TreeViewItem { Tag=tag,Header=inlineGrid };
                var beginInline=mainType.GetMethod("BeginFolderInlineRename",privateInstance)!;
                var commitInline=mainType.GetMethod("CommitFolderInlineRenameAsync",privateInstance)!;
                beginInline.Invoke(window,[inlineItem,label]);
                var editor=inlineGrid.Children.OfType<TextBox>().Single();
                if(editor.Text!=Path.GetFileName(sourceAlbum)||editor.SelectionLength!=editor.Text.Length||
                    label.Visibility!=Visibility.Hidden||editor.ContextMenu?.Items.Count!=4)
                    throw new Exception("Inline folder editor did not select the original name or expose text commands.");
                Task CommitInline()=>(Task)commitInline.Invoke(window,null)!;
                editor.Text="";
                CommitInline().GetAwaiter().GetResult();
                if(!Directory.Exists(sourceAlbum)||!inlineGrid.Children.Contains(editor))
                    throw new Exception("Empty folder name was accepted.");
                var inlineDuplicatePath=Directory.CreateDirectory(Path.Combine(root,"inline-duplicate")).FullName;
                editor.Text=Path.GetFileName(inlineDuplicatePath);
                var duplicateCommit=CommitInline();
                Until(window,()=>duplicateCommit.IsCompleted,"Inline duplicate validation never completed.");
                duplicateCommit.GetAwaiter().GetResult();
                if(!Directory.Exists(sourceAlbum)||!Directory.Exists(inlineDuplicatePath)||!inlineGrid.Children.Contains(editor))
                    throw new Exception("Existing target was accepted by inline rename.");
                Directory.Delete(inlineDuplicatePath);
                editor.Text="registered-inline-renamed";
                var inlineCommit=CommitInline();
                Until(window,()=>!inlineGrid.Children.Contains(editor)||inlineCommit.IsCompleted,"Inline rename editor did not close after validation.");
                if(inlineGrid.Children.Contains(editor))throw new Exception("Valid Return must close the editor without waiting for another click.");
                Until(window,()=>inlineCommit.IsCompleted,"Inline folder rename never completed.");
                inlineCommit.GetAwaiter().GetResult();
                var renamedAlbum=Path.Combine(root,"registered-inline-renamed");
                if(Directory.Exists(sourceAlbum)||CatalogIdAt(db,Path.Combine(renamedAlbum,"preserve.jpg"))!=sourceAlbumId||
                    inlineGrid.Children.Contains(editor)||label.Visibility!=Visibility.Visible)
                    throw new Exception("Inline rename lost its catalog identity or did not close the editor.");
                sourceAlbum=renamedAlbum;
                Console.WriteLine("PASS: Inline folder rename preserves the original catalog identity and rejects invalid targets.");
                var targetAlbum=Path.Combine(outside,"registered-inline-renamed");
                var projectionAtCompletion = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var publishedFolders=mainType.GetField("_photoFolders",privateInstance)!;
                void ObserveMoveCompletion(SchedulerJobSnapshot state)
                {
                    if(!state.Key.StartsWith("folder:move:",StringComparison.Ordinal)||
                       state.State!=SchedulerJobState.Completed) return;
                    var folders=(IReadOnlyList<PCasa.App.Models.PhotoFolderSummary>)publishedFolders.GetValue(window)!;
                    projectionAtCompletion.TrySetResult(
                        state.Priority==SchedulerPriority.ManualAction&&
                        folders.Any(f=>string.Equals(f.LocalPath,targetAlbum,StringComparison.OrdinalIgnoreCase))&&
                        !folders.Any(f=>string.Equals(f.LocalPath,sourceAlbum,StringComparison.OrdinalIgnoreCase)));
                }
                scheduler.ProgressChanged+=ObserveMoveCompletion;
                try
                {
                    var albumMove=(Task<bool>)core.Invoke(window,[sourceAlbum,outside,true,true])!;
                    Until(window,()=>albumMove.IsCompleted&&projectionAtCompletion.Task.IsCompleted,
                        "Monitored move or its publication never completed.");
                    if(!projectionAtCompletion.Task.GetAwaiter().GetResult())
                        throw new Exception("Folder move ended P0 before publishing its new folder projection.");
                    var targetAlbumFile=Path.Combine(targetAlbum,"preserve.jpg");
                    if(!albumMove.GetAwaiter().GetResult()||Directory.Exists(sourceAlbum)||
                        CatalogIdAt(db,targetAlbumFile)!=sourceAlbumId||
                        FolderExclusionRules.FindOwner(targetAlbum,folderRepo.GetAll()) is null)
                        throw new Exception("Monitored move did not retain the original catalog identity.");
                }
                finally
                {
                    scheduler.ProgressChanged-=ObserveMoveCompletion;
                    foreach(var monitored in folderRepo.GetAll().Where(item=>
                        string.Equals(item.LocalPath,targetAlbum,StringComparison.OrdinalIgnoreCase)).ToArray())
                        folderRepo.Remove(monitored.Id);
                }
                Console.WriteLine("PASS: Monitored folder move retains original image identity.");
                // A monitored source remains monitored even in Explorer mode.
                // Inspect the actual source-view policy without starting an
                // unrelated Explorer enumeration in this test fixture.
                var explorer=mainType.GetField("_explorerModeActive",privateInstance)!;
                var policy=mainType.GetMethod("FolderCopyMonitoringRequested",privateInstance)!;
                var previousMode=(bool)explorer.GetValue(window)!;
                try
                {
                    explorer.SetValue(window,true);
                    if(!(bool)policy.Invoke(window,[physicalSource])!||
                        (bool)policy.Invoke(window,[outside])!)
                        throw new Exception("Explorer source monitoring decision is incorrect.");
                }
                finally{explorer.SetValue(window,previousMode);}
                var monitoredSource=Path.Combine(root,"monitored-copy-test");
                Directory.CreateDirectory(monitoredSource);
                WriteJpeg(Path.Combine(monitoredSource,"monitored.jpg"));
                var monitoredTarget=Path.Combine(outside,"monitored-copy-test");
                try
                {
                    var monitoredCopy=(Task<bool>)copyMethod.Invoke(window,[monitoredSource,outside,false])!;
                    Until(window,()=>monitoredCopy.IsCompleted,"Monitored folder copy never completed.");
                    var owner=FolderExclusionRules.FindOwner(monitoredTarget,folderRepo.GetAll());
                    if(!monitoredCopy.GetAwaiter().GetResult()||owner is null||
                        !CatalogContains(db,Path.Combine(monitoredTarget,"monitored.jpg"))||
                        !File.ReadAllBytes(Path.Combine(monitoredSource,"monitored.jpg")).SequenceEqual(
                            File.ReadAllBytes(Path.Combine(monitoredTarget,"monitored.jpg"))))
                        throw new Exception("Monitored folder copy did not register or preserve the target.");
                    var status=(System.Windows.Controls.TextBlock)mainType.GetField("StatusText",
                        BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public)!.GetValue(window)!;
                    if(!status.Text.Contains(monitoredTarget,StringComparison.OrdinalIgnoreCase)||
                        !status.Text.Contains(UiLanguage.T("Ordner kopiert: "),StringComparison.Ordinal))
                        throw new Exception("Folder copy did not publish its completed target: "+status.Text);
                    // A concurrent watcher/gallery update must not erase the
                    // confirmed copy result before the user can read it.
                    var passiveStatus=mainType.GetMethod("PublishPassiveStatus",privateInstance)!;
                    passiveStatus.Invoke(window,["123 Bilder"]);
                    if(!status.Text.Contains(monitoredTarget,StringComparison.OrdinalIgnoreCase))
                        throw new Exception("Passive status erased the verified transfer completion.");
                }
                finally
                {
                    foreach(var monitored in folderRepo.GetAll().Where(item=>
                        string.Equals(item.LocalPath,monitoredTarget,StringComparison.OrdinalIgnoreCase)).ToArray())
                        folderRepo.Remove(monitored.Id);
                }
                Console.WriteLine("PASS: Monitored folder copy registration and success status.");

                // SUBST gives an actual Windows drive root backed only by
                // the test sandbox; no elevated permission or production
                // drive contents are required.
                var used=DriveInfo.GetDrives().Select(d=>d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var drive=Enumerable.Range((int)'R',9).Reverse().Select(c=>$"{(char)c}:")
                    .FirstOrDefault(d=>!used.Contains(d+"\\"))
                    ??throw new Exception("No free fixture drive letter.");
                void Subst(bool remove)
                {
                    var start=new System.Diagnostics.ProcessStartInfo("subst.exe"){UseShellExecute=false,CreateNoWindow=true};
                    start.ArgumentList.Add(drive);
                    start.ArgumentList.Add(remove?"/D":outside);
                    using var proc=System.Diagnostics.Process.Start(start)??throw new Exception("Cannot start subst.");
                    if(!proc.WaitForExit(10000)||proc.ExitCode!=0)
                        throw new Exception("Cannot map/unmap root fixture: "+drive);
                }
                Subst(false);
                try
                {
                    var driveRoot=drive+"\\";
                    var rootSource=Path.Combine(root,"physical-root-test");
                    Directory.CreateDirectory(rootSource);
                    var rootFile=Path.Combine(rootSource,"root.jpg");
                    WriteJpeg(rootFile);
                    var rootCopy=(Task<bool>)core.Invoke(window,new object[]{rootSource,driveRoot,false,false})!;
                    Until(window,()=>rootCopy.IsCompleted,"Actual drive-root copy never completed.");
                    if(!rootCopy.GetAwaiter().GetResult()||
                        !File.ReadAllBytes(Path.Combine(outside,"physical-root-test","root.jpg")).SequenceEqual(File.ReadAllBytes(rootFile))||
                        CountInRoot(db,driveRoot)!=0)
                        throw new Exception("Physical drive-root copy or catalog separation failed.");

                    var crossSource=Path.Combine(outside,"cross-move-source");
                    Directory.CreateDirectory(crossSource);
                    File.WriteAllText(Path.Combine(crossSource,"data.txt"),"cross-volume fixture");
                    // The destination is inside the mapped alias, but outside
                    // the source subtree. Use a distinct physical parent.
                    var crossParent=Path.Combine(driveRoot,"cross-move-parent");
                    Directory.CreateDirectory(crossParent);
                    var crossMove=(Task<bool>)core.Invoke(window,new object[]{crossSource,crossParent,true,false})!;
                    Until(window,()=>crossMove.IsCompleted,"Cross-drive folder move never completed.");
                    if(!crossMove.GetAwaiter().GetResult()||Directory.Exists(crossSource)||
                        File.ReadAllText(Path.Combine(crossParent,"cross-move-source","data.txt"))!="cross-volume fixture")
                        throw new Exception("Shared progressive move path did not preserve data.");
                    Console.WriteLine("PASS: Cross-drive move uses the shared progressive copy.");

                    // Construct the real first package step and persist its
                    // prepared checkpoint, exactly as if it yielded before
                    // the next file. Then explicitly register its target.
                    // Recovery must preserve the original receipt OwnerId=0.
                    var changingSource=Path.Combine(root,"copy-monitor-change");
                    Directory.CreateDirectory(changingSource);
                    WriteJpeg(Path.Combine(changingSource,"first.jpg"));
                    WriteJpeg(Path.Combine(changingSource,"second.jpg"));
                    var changingTarget=Path.Combine(driveRoot,"copy-monitor-change");
                    var key="folder:copy:"+Guid.NewGuid().ToString("N");
                    var payload=System.Text.Json.JsonSerializer.Serialize(new{Source=changingSource,Target=changingTarget});
                    var journal=DurablePackageJournal.OpenExisting(db);
                    journal.Put(key,"folder-copy-v2",payload,SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
                    journal.Pause(key);
                    var builder=mainType.GetMethod("BuildProgressiveFolderCopyPackage",privateInstance)!;
                    var firstStep=(SchedulerTaskPackage)builder.Invoke(window,new object[]{key,payload})!;
                    firstStep.OnStepCompleted=step=>journal.SetState(key,"running",step);
                    // This fixture targets the completed preparation step,
                    // not the new in-step file/manifest shutdown checkpoints.
                    firstStep.ShouldYieldAfterStep=()=>firstStep.CompletedSteps>=1;
                    var checkpoint=Task.Run(async()=>
                    {
                        try{await firstStep.ExecuteAsync(CancellationToken.None);}
                        catch(OperationCanceledException) when(firstStep.CompletedSteps==1){}
                    });
                    Until(window,()=>checkpoint.IsCompleted,"Owned root checkpoint did not finish.");
                    checkpoint.GetAwaiter().GetResult();
                    if(firstStep.CompletedSteps!=1||!Directory.Exists(changingTarget))
                        throw new Exception("Fixture did not leave an owned partial copy.");
                    new FolderManagerSelectionService(db).EnsureMonitoredFolder(changingTarget,CancellationToken.None);
                    if(!scheduler.ResumeDurableTask(key))throw new Exception("Cannot resume registered copy target.");
                    Until(window,()=>!journal.Pending().Any(row=>row.Key==key),
                        "Copy failed to finish after target was registered.");
                    var receipts=new DurableGalleryTransferJournal(db);
                    if(!CatalogContains(db,Path.Combine(changingTarget,"first.jpg"))||
                        !CatalogContains(db,Path.Combine(changingTarget,"second.jpg"))||
                        receipts.Get(key,0)?.TargetRootId!=0||receipts.Get(key,1)?.TargetRootId!=0)
                        throw new Exception("Monitoring change rewrote copy identity or lost copied images.");
                    foreach(var monitored in folderRepo.GetAll().Where(item=>
                        FolderExclusionRules.IsAtOrBelow(item.LocalPath,driveRoot)).ToArray())folderRepo.Remove(monitored.Id);
                    Console.WriteLine("PASS: Actual drive-root copy and resume after monitoring change.");
                }
                finally{Subst(true);}
            }
            finally{if(Directory.Exists(outside))Directory.Delete(outside,true);}

            Console.WriteLine("START: Close WPF gallery window.");
            window.Close();
            window = null;
            Console.WriteLine("RESULT: Real WPF gallery copy/move/catalog tests passed.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL: Explorer gallery file operations: " + ex);
            return 1;
        }
        finally
        {
            try { window?.Close(); } catch { }
            try
            {
                var repository = new FolderRepository(new LocalDatabase());
                foreach (var monitored in repository.GetAll().Where(item =>
                    string.Equals(item.LocalPath, root,
                        StringComparison.OrdinalIgnoreCase)))
                    repository.Remove(monitored.Id);
            }
            catch { }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static IEnumerable<TreeViewItem> FindFolderItems(ItemsControl parent)
    {
        foreach (var item in parent.Items.OfType<TreeViewItem>())
        {
            yield return item;
            foreach (var nested in FindFolderItems(item))
                yield return nested;
        }
    }

    private static long CatalogIdAt(LocalDatabase db, string path)
    {
        using var connection = db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM images WHERE local_path = $path COLLATE NOCASE;";
        command.Parameters.AddWithValue("$path", path);
        return Convert.ToInt64(command.ExecuteScalar()
            ?? throw new Exception("Catalog image missing: " + path));
    }

    private static string[] ThumbnailIdentities(LocalDatabase db, long imageId)
    {
        using var connection = db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT tier, pack_file, byte_offset, byte_length,
                   source_modified_utc_ticks
            FROM thumbnail_entries WHERE image_id = $id ORDER BY tier;
            """;
        command.Parameters.AddWithValue("$id", imageId);
        using var reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read())
            values.Add(string.Join("|", Enumerable.Range(0, 5)
                .Select(index => reader.GetValue(index).ToString())));
        return values.ToArray();
    }

    private sealed record MoveMetadataIdentity(string? SourceFile, string? ExifContent,
        string? Keywords, string? Thumbnail, long? ExifSize, long? ExifTicks,
        double? Latitude, double? Longitude);

    private static MoveMetadataIdentity MetadataIdentity(LocalDatabase db, long imageId)
    {
        using var connection = db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
              json_extract(x.exif_json, '$.SourceFile'),
              json_remove(x.exif_json, '$.SourceFile'),
              (SELECT keywords FROM image_tags WHERE image_id = i.id),
              i.thumbnail_path, x.source_file_size, x.source_modified_utc_ticks,
              x.gps_latitude, x.gps_longitude
            FROM images i LEFT JOIN image_exif x ON x.image_id = i.id
            WHERE i.id = $id
            """;
        command.Parameters.AddWithValue("$id", imageId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new Exception("Missing EXIF/cache metadata.");
        string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
        long? Integer(int i) => reader.IsDBNull(i) ? null : reader.GetInt64(i);
        double? Real(int i) => reader.IsDBNull(i) ? null : reader.GetDouble(i);
        return new MoveMetadataIdentity(Text(0), Text(1), Text(2), Text(3),
            Integer(4), Integer(5), Real(6), Real(7));
    }

    private static bool CatalogContains(LocalDatabase db, string path)
    {
        using var connection = db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM images WHERE local_path = $path COLLATE NOCASE)";
        command.Parameters.AddWithValue("$path", path);
        return Convert.ToInt32(command.ExecuteScalar()) == 1;
    }

    private static int CountInRoot(LocalDatabase db, string path)
        => new ImageCatalogRepository(db).GetPhotoFolders()
            .Where(folder => FolderExclusionRules.IsAtOrBelow(folder.LocalPath, path))
            .Sum(folder => folder.ImageCount);

    private static Task StartTransfer(PCasa.App.MainWindow window,
        string[] paths, string target, bool move)
    {
        Console.WriteLine($"START: {(move?"Move":"Copy")} {string.Join(", ",paths.Select(Path.GetFileName))} -> {Path.GetFileName(target)}");
        // Use the identical production core with its existing strict error
        // contract. A failed transfer must fault the test, not open a modal
        // error window that an unattended runner cannot acknowledge.
        var method = typeof(PCasa.App.MainWindow).GetMethod(
            "TransferGalleryFilesCoreAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new Exception("Shared gallery file-operation path was not found.");
        return (Task?)method.Invoke(window, [paths, target, move, false, true])
            ?? throw new Exception("Transfer method did not return completion task.");
    }

    private static void Transfer(PCasa.App.MainWindow window,
        string[] paths, string target, bool move)
    {
        var task = StartTransfer(window, paths, target, move);
        Until(window, () => task.IsCompleted, "File transfer never completed.");
        task.GetAwaiter().GetResult();
    }

    private static void VerifyRowDrawingReuse()
    {
        using var cache=new BrowseThumbnailPageCache();
        var index=Enumerable.Range(1,96).Select(i=>new BrowseThumbnailIndexEntry(
            i,1,192,"unused.pack",0,1,180,120,$"photo-{i}.jpg")).ToArray();
        cache.SetIndex(index);
        var surface=new BrowseGallerySurface();
        surface.DeferViewportPageRequests(true);
        var folder=Path.Combine(Path.GetTempPath(),"pcasa-gallery-test","visible");
        surface.SetData(index,[new PhotoFolderSummary(1,1,folder,folder,"test",index.Length)],cache);
        surface.Measure(new Size(650,300));
        surface.Arrange(new Rect(0,0,650,surface.DesiredSize.Height));
        surface.SetViewport(0,220);
        var intersects=typeof(BrowseGallerySurface).GetMethod("ViewportIntersectsFolder",
            BindingFlags.Instance|BindingFlags.NonPublic)!;
        if(!(bool)intersects.Invoke(surface,[folder])! ||
            !(bool)intersects.Invoke(surface,[Path.GetDirectoryName(folder)!])! ||
            (bool)intersects.Invoke(surface,[Path.Combine(Path.GetDirectoryName(folder)!,"unrelated")])!)
            throw new Exception("Folder copy viewport check includes unrelated folders or misses visible ones.");
        var pixels=BitmapSource.Create(1,1,96,96,PixelFormats.Bgra32,null,new byte[]{1,2,3,255},4);
        pixels.Freeze();
        cache.ShowEditedImage(1,pixels);
        var flags=BindingFlags.Instance|BindingFlags.NonPublic;
        var rows=(System.Collections.IDictionary)typeof(BrowseGallerySurface).GetField("_rowDrawings",flags)!.GetValue(surface)!;
        var draw=typeof(BrowseGallerySurface).GetMethod("OnRender",flags)!;
        void Render()
        {
            var group=new DrawingGroup();
            using var context=group.Open();
            draw.Invoke(surface,[context]);
        }
        Render();
        var first=rows[0]??throw new Exception("Gallery row drawing fixture did not render.");
        surface.SetViewport(10,220);
        Render();
        if(!ReferenceEquals(first,rows[0]))
            throw new Exception("Scrolling rebuilt an unchanged gallery row.");
        cache.ShowEditedImage(96,pixels);
        surface.SetViewport(10,220);
        Render();
        if(!ReferenceEquals(first,rows[0]))
            throw new Exception("Offscreen page completion rebuilt an unchanged gallery row.");
        var replacement=BitmapSource.Create(1,1,96,96,PixelFormats.Bgra32,null,new byte[]{4,5,6,255},4);
        replacement.Freeze();
        cache.ShowEditedImage(1,replacement);
        Render();
        if(ReferenceEquals(first,rows[0]))
            throw new Exception("Changed visible pixels did not update the row drawing.");
        Console.WriteLine("PASS: gallery reuses unchanged rows during scroll and offscreen progress; visible changes repaint.");
    }

    private static void Until(Window window, Func<bool> ready, string message)
    {
        Console.WriteLine("WAIT: "+message);
        var limit = DateTime.UtcNow.AddSeconds(40);
        while (DateTime.UtcNow < limit)
        {
            window.UpdateLayout();
            var frame = new DispatcherFrame();
            window.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle,
                new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            if (ready()) return;
            Thread.Sleep(20);
        }
        throw new TimeoutException(message);
    }

    private static void WriteJpeg(string path)
    {
        const int width = 48, height = 32;
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 40;
            pixels[i + 1] = 110;
            pixels[i + 2] = 220;
            pixels[i + 3] = 255;
        }
        var bitmap = BitmapSource.Create(width, height, 96, 96,
            PixelFormats.Bgr32, null, pixels, width * 4);
        var encoder = new JpegBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }
}
