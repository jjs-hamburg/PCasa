using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using PCasa.App.Data;
using PCasa.App.Services;

internal static class GlobalTaskOrderFlow
{
    [STAThread]
    public static int Run()
    {
        var root = Path.Combine(Path.GetTempPath(),
            "PCasa-GlobalScheduler-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        PCasaScheduler? scheduler = null;
        PCasa.App.TaskManagerWindow? manager = null;
        var releaseWorker = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseFactory = new ManualResetEventSlim(false);
        try
        {
            var app = new PCasa.App.App();
            app.InitializeComponent();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var database = new LocalDatabase(Path.Combine(root, "pcasa.db"));
            database.Initialize();
            scheduler = new PCasaScheduler();
            scheduler.EnableDurablePackages(database);
            var journal = new DurablePackageJournal(database);
            var executed = new List<string>();
            var sync = new object();
            var started = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var blocker = scheduler.EnqueueAsync(
                "global:test-blocker", SchedulerPriority.ManualAction,
                async _ =>
                {
                    started.TrySetResult();
                    await releaseWorker.Task;
                }, workKind: SchedulerWorkKind.Catalog);
            AwaitWithPump(() => started.Task.IsCompleted,
                "Manual P0 worker did not start.");

            // Control-plane changes cannot be enqueued behind the P0
            // worker being reprioritized. This was why a clicked P4
            // review could stay "waiting" long after its button was used.
            var priorityRoot = Path.Combine(root, "PendingReview");
            Directory.CreateDirectory(priorityRoot);
            var folderRepo = new FolderRepository(database);
            folderRepo.Add(priorityRoot);
            var monitored = folderRepo.GetAll().Single(folder =>
                string.Equals(folder.LocalPath, priorityRoot,
                    StringComparison.OrdinalIgnoreCase));
            var sourceState = folderRepo.GetSourceState(monitored.CanonicalPath);
            if (sourceState is null ||
                !folderRepo.CompleteInitialScan(
                    monitored.Id, sourceState.Value.Generation))
                throw new Exception("Could not prepare reviewed source.");
            var priorityWatch = Stopwatch.StartNew();
            var promoted = scheduler.ChangeTaskIntent(() =>
                folderRepo.RequestRootReviewNow(monitored.Id));
            priorityWatch.Stop();
            var urgent = folderRepo.GetUrgentRootReviewIds().Contains(monitored.Id);
            var blockerCompleted = blocker.IsCompleted;
            Console.WriteLine($"P4 promotion: accepted={promoted}, urgent={urgent}, " +
                $"P0 status={blocker.Status}, elapsed={priorityWatch.Elapsed.TotalMilliseconds:F1} ms");
            if (!promoted)
                throw new Exception("P4 promotion did not accept the reviewed source.");
            if (!urgent)
                throw new Exception("P4 promotion was not persisted as urgent.");
            if (blockerCompleted)
                throw new Exception("P0 test worker completed before it was released.");
            if (priorityWatch.Elapsed > TimeSpan.FromMilliseconds(500))
                throw new Exception($"P4 promotion exceeded the 500 ms latency budget: " +
                    $"{priorityWatch.Elapsed.TotalMilliseconds:F1} ms while P0 remained blocked.");

            var factoryEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            SchedulerTaskPackage GpsRecipe(string key, string _)
            {
                factoryEntered.TrySetResult();
                if (!releaseFactory.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("GPS test factory stayed blocked.");
                var pkg = new SchedulerTaskPackage(key);
                pkg.AddStep(token =>
                {
                    token.ThrowIfCancellationRequested();
                    lock (sync) executed.Add(key);
                    return Task.CompletedTask;
                });
                return pkg;
            }
            SchedulerTaskPackage WriteRecipe(string key, string _)
            {
                var pkg = new SchedulerTaskPackage(key);
                pkg.AddStep(token =>
                {
                    token.ThrowIfCancellationRequested();
                    lock (sync) executed.Add(key);
                    return Task.CompletedTask;
                });
                return pkg;
            }
            scheduler.RegisterDurablePackageType("gps-edit-v2", GpsRecipe);
            scheduler.RegisterDurablePackageType("global-write-test", WriteRecipe);
            var acceptedSignals = 0;
            scheduler.TaskAccepted += () => Interlocked.Increment(ref acceptedSignals);
            var watch = Stopwatch.StartNew();
            var gps = scheduler.EnqueueDurableRecipeAsync(
                "gps:edit:filmstrip", "gps-edit-v2", "{}",
                SchedulerPriority.ManualAction);
            watch.Stop();
            if (watch.Elapsed > TimeSpan.FromMilliseconds(500) ||
                !journal.Pending().Any(x => x.Key == "gps:edit:filmstrip") ||
                acceptedSignals != 1)
                throw new Exception("GPS registration waited for validation or file preparation.");
            AwaitWithPump(() => factoryEntered.Task.IsCompleted,
                "Manual GPS factory did not begin.");
            if (gps.IsCompleted)
                throw new Exception("Blocked GPS factory should not have completed yet.");

            // The screenshot showed 'Import file' while a GPS copy was
            // missing. These are separate scheduler identities, NOT two
            // labels for one job. Verify the real projection before changing
            // any previously working executor or scan scheduling behavior.
            var scanFile = new PCasa.App.AutomaticScanTask(
                @"automatic:12:ScanFile:C:\\TestRoot\\sample.jpg",
                "Datei einlesen", @"C:\\TestRoot", "–", "Wartet", 3, 50);
            var view = scheduler.CreateTaskView(database,
                canMoveAutomatic: true, canResumeAutomatic: true,
                canStopAutomatic: true, canRetryFailed: true,
                canDiscardFailed: true);
            var projected = view.Snapshot([scanFile], includeCompleted: false);
            if (projected.Rows.Count(x => x.Key == "gps:edit:filmstrip") != 1 ||
                projected.Rows.Single(x => x.Key == "gps:edit:filmstrip").Title
                    != "GPS schreiben" ||
                projected.Rows.Count(x => x.Key == scanFile.Key) != 1 ||
                projected.Rows.Single(x => x.Key == scanFile.Key).Title
                    != "★ Datei einlesen")
                throw new Exception("Unified projection must distinguish manual GPS writing from an automatic ScanFile task.");

            var tags = scheduler.EnqueueDurablePackageAsync(
                WriteRecipe("tag:edit:waiting", "{}"),
                "global-write-test", "{}", SchedulerPriority.ManualAction);
            const string reviewKey = "automatic:88:ScanDirectory:C:\\TestRoot";
            var review = scheduler.EnqueueAsync(reviewKey,
                SchedulerPriority.Background, token =>
                {
                    token.ThrowIfCancellationRequested();
                    lock (sync) executed.Add(reviewKey);
                    return Task.CompletedTask;
                }, workKind: SchedulerWorkKind.CatalogScan);
            if (acceptedSignals != 2)
                throw new Exception("Durable admission event was not raised.");

            manager = new PCasa.App.TaskManagerWindow(
                scheduler, database,
                automaticScans: () => [
                    new PCasa.App.AutomaticScanTask(
                        reviewKey, "Neue Fotos einsammeln", @"C:\TestRoot",
                        "–", "Wartet", 3, 90)
                ],
                moveGlobalTask: (source,target,keys) => Task.FromResult(
                    scheduler.MoveTaskGlobally(source,target,keys)));
            manager.Show();
            var grid = Descendants<DataGrid>(manager).Single();
            AwaitWithPump(() =>
                grid.Items.Cast<object>().Any(item => RowKey(item) == "gps:edit:filmstrip") &&
                grid.Items.Cast<object>().Any(item => RowKey(item) == reviewKey),
                "GPS or queued directory scan is invisible before factory completion.");
            var gpsRow = grid.Items.Cast<object>().Single(item =>
                RowKey(item) == "gps:edit:filmstrip");
            if (!Equals(gpsRow.GetType().GetProperty("Title")?.GetValue(gpsRow),
                    "GPS schreiben"))
                throw new Exception("Accepted GPS v2 shows a technical recipe instead of a task title.");
            var automaticRow = grid.Items.Cast<object>().Single(item => RowKey(item) == reviewKey);
            if (!Equals(automaticRow.GetType().GetProperty("Title")?.GetValue(automaticRow),
                    "★ Neue Fotos einsammeln"))
                throw new Exception("Automatic directory scan must retain its origin marker in the actual Taskmanager.");
            if(grid.SelectionMode!=DataGridSelectionMode.Extended||grid.ContextMenu is null)
                throw new Exception("Taskmanager requires Explorer selection and a row context menu.");
            grid.SelectedItems.Add(gpsRow);
            grid.SelectedItems.Add(grid.Items.Cast<object>().Single(item=>RowKey(item)==reviewKey));
            manager.RequestRefresh();
            AwaitWithPump(()=>grid.SelectedItems.Count==2,"Taskmanager lost multiple selection.");
            grid.UnselectAll();
            var initial = VisibleKeys(grid);
            var reviewIndex = Array.IndexOf(initial, reviewKey);
            if (reviewIndex < 1)
                throw new Exception("Expected directory scan below P0 jobs initially.");
            grid.SelectedItem = grid.Items.Cast<object>()
                .Single(item => RowKey(item) == reviewKey);
            Pump(manager);
            var up = Descendants<Button>(manager).Single(b =>
                Equals(b.Content, "Nach oben"));
            var down = Descendants<Button>(manager).Single(b =>
                Equals(b.Content, "Nach unten"));
            if (!up.IsEnabled)
                throw new Exception("Global Move up remains disabled across priorities.");
            up.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, up));
            AwaitWithPump(() =>
                Array.IndexOf(VisibleKeys(grid), reviewKey) == reviewIndex - 1,
                "Move up did not move the review in the visible global queue.");
            var next = VisibleKeys(grid);
            grid.SelectedItem = grid.Items.Cast<object>()
                .Single(item => RowKey(item) == reviewKey);
            Pump(manager);
            if (!down.IsEnabled)
                throw new Exception("Global Move down remains disabled.");
            down.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, down));
            AwaitWithPump(() =>
                Array.IndexOf(VisibleKeys(grid), reviewKey) == reviewIndex,
                "Move down was a no-op.");
            var all = VisibleKeys(grid);
            var firstKey = all[0];
            if (!scheduler.MoveTaskGlobally(reviewKey,firstKey,VisibleOrders(grid)))
                throw new Exception("Cross-type scheduler move rejected a directory scan above P0.");
            AwaitWithPump(() => VisibleKeys(grid).FirstOrDefault() == reviewKey,
                "Scheduler rank change did not refresh the Taskmanager.");
            var persisted = new SchedulerTaskOrderStore(database).ReadAll();
            if (!persisted.TryGetValue(reviewKey, out var reviewStored) ||
                persisted[firstKey].Order <= reviewStored.Order)
                throw new Exception("Global order did not persist in SQLite.");
            // The same accepted task receives the persisted rank directly,
            // without any separate executor key or alias.
            var placement = scheduler.EffectiveTaskPlacement(
                reviewKey, SchedulerPriority.Background, 90);
            if (placement.Priority != SchedulerPriority.ManualAction ||
                placement.QueueOrder != reviewStored.Order)
                throw new Exception("Physical scanner did not inherit user-selected rank.");

            releaseFactory.Set();
            releaseWorker.TrySetResult();
            AwaitWithPump(() => Task.WhenAll(gps,tags,review,blocker).IsCompleted,
                "Global reorder stranded a scheduler lane.");
            Task.WhenAll(gps,tags,review,blocker).GetAwaiter().GetResult();
            lock (sync)
            {
                if (executed.Count != 3 || executed[0] != reviewKey)
                    throw new Exception("Executor ignored global order: " +
                        string.Join(" -> ", executed));
            }
            // Group moves use the same persistent order and preserve the
            // original relative order, even when crossing priority levels.
            var groupDb=new LocalDatabase(Path.Combine(root,"group-order.db"));groupDb.Initialize();
            var groupStore=new SchedulerTaskOrderStore(groupDb);
            var order=new[]{
                new SchedulerTaskOrderItem("a",SchedulerPriority.ManualAction),
                new SchedulerTaskOrderItem("b",SchedulerPriority.ManualAction),
                new SchedulerTaskOrderItem("c",SchedulerPriority.Background),
                new SchedulerTaskOrderItem("d",SchedulerPriority.Idle)};
            var group=groupStore.ReorderGroup(order,new[]{"d","c"},"a");
            if(group is null||!group.OrderBy(x=>x.Value.Order).Select(x=>x.Key).SequenceEqual(new[]{"c","d","a","b"})||
                group["c"].PriorityOverride!=SchedulerPriority.ManualAction||
                group["d"].PriorityOverride!=SchedulerPriority.ManualAction)
                throw new Exception("Multi-task order lost relative ordering or priority.");
            AssertBackupTaskIsVisibleAndCancelable(scheduler, manager, grid, root);
            AssertDefaultP0AndBackgroundSafety(root);
            AssertManualWritesPrecedeNewImageScan(root);
            AssertOwnedMetadataChangeStaysInItsPackage(root);
            AssertCopyOwnsRegistrationImport(root);
            AssertManualScanDuringExternalEdit();
            AssertReorderNeverWaitsForNetworkCancellation();
            Console.WriteLine("PASS: GPS accepted before eligibility, visible in TM; " +
                "free cross-priority up/down and real persisted execution order.");
            Console.WriteLine("PASS: Default P0 LIFO, manual metadata priority and background isolation.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL: Global scheduler regression: " + ex);
            return 1;
        }
        finally
        {
            releaseFactory.Set();
            releaseWorker.TrySetResult();
            manager?.Close();
            if (scheduler is not null)
            {
                try
                {
                    var cleanup = Task.Run(async () => await scheduler.DisposeAsync());
                    if (!cleanup.Wait(TimeSpan.FromSeconds(5)))
                        Console.Error.WriteLine("Scheduler disposal still pending.");
                }
                catch (Exception ex) { Console.Error.WriteLine(ex); }
            }
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void AssertBackupTaskIsVisibleAndCancelable(
        PCasaScheduler scheduler, PCasa.App.TaskManagerWindow manager, DataGrid grid, string root)
    {
        const string key = "database:backup:taskmanager-test";
        var destination = Path.Combine(root, "backup.pcasa.zip");
        var admitted = scheduler.AdmitDatabaseBackupAsync(key, destination, async token =>
        {
            scheduler.ReportProgress(key, "Sicherungsarchiv prüfen", 2, 4, destination);
            await Task.Delay(Timeout.Infinite, token);
        });
        AwaitWithPump(() => admitted.IsCompleted, "Backup task was not admitted.");
        var execution = admitted.GetAwaiter().GetResult();
        try
        {
            AwaitWithPump(() => grid.Items.Cast<object>().Any(item =>
                RowKey(item) == key && item is SchedulerTaskViewItem { Status: "Läuft" }),
                "Active backup missing from the actual Taskmanager.");
            var row = grid.Items.Cast<SchedulerTaskViewItem>().Single(item => item.Key == key);
            if (row.Title != "Datenbanksicherung" || row.Directory != destination ||
                !row.Deletable || row.WorkKind != SchedulerWorkKind.DatabaseBackup)
                throw new Exception("Taskmanager backup has incorrect title, location or cancellation capability.");
            TypographyContract.CheckWindowFamily(manager);
            // Invoke the real row deletion route after the confirmation
            // boundary, not a second backup-specific cancellation mechanism.
            var delete = typeof(PCasa.App.TaskManagerWindow).GetMethod("DeleteSelectedRowAsync",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?? throw new Exception("Taskmanager deletion route missing.");
            var confirmedDelete = (Task<bool>)delete.Invoke(manager, new object[] { row })!;
            AwaitWithPump(() => confirmedDelete.IsCompleted && execution.IsCompleted,
                "Deleting a backup row did not settle the real worker.");
            if (!confirmedDelete.GetAwaiter().GetResult() || !execution.IsCanceled)
                throw new Exception("Taskmanager did not cancel its backup worker.");
        }
        finally
        {
            if (!execution.IsCompleted)
            {
                // Cancellation awaits worker completion on this STA context.
                // Keep pumping the dispatcher even on an earlier assertion
                // failure instead of hiding it in a synchronous deadlock.
                var cancellation = scheduler.CancelActiveTaskAsync(key);
                AwaitWithPump(() => cancellation.IsCompleted && execution.IsCompleted,
                    "Backup regression cleanup did not settle the worker.");
                cancellation.GetAwaiter().GetResult();
            }
        }
        Console.WriteLine("PASS: Database backup has one live Taskmanager row and is cancelable.");
    }

    // Exercise ORIGINAL scheduler behavior on an isolated new instance.
    // A presentation refactor must never change P0 manual LIFO, cancel a
    // committed operation, or let a P4 background scan block manual writes.
    private static void AssertDefaultP0AndBackgroundSafety(string parent)
    {
        var database = new LocalDatabase(Path.Combine(parent, "baseline.db"));
        database.Initialize();
        var engine = new PCasaScheduler();
        engine.EnableDurablePackages(database);
        var started = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var executed = new List<string>();
        var gate = new object();
        try
        {
            var blocker = engine.EnqueueAsync("baseline:running-manual",
                SchedulerPriority.ManualAction, async token =>
                {
                    started.TrySetResult();
                    await release.Task;
                    token.ThrowIfCancellationRequested();
                }, workKind: SchedulerWorkKind.Catalog);
            AwaitWithPump(() => started.Task.IsCompleted,
                "Default manual P0 lane did not start.");
            var old = engine.EnqueueAsync("baseline:old-manual",
                SchedulerPriority.ManualAction, token =>
                {
                    token.ThrowIfCancellationRequested();
                    lock (gate) executed.Add("old");
                    return Task.CompletedTask;
                }, workKind: SchedulerWorkKind.Catalog);
            var newer = engine.EnqueueAsync("baseline:new-manual",
                SchedulerPriority.ManualAction, token =>
                {
                    token.ThrowIfCancellationRequested();
                    lock (gate) executed.Add("new");
                    return Task.CompletedTask;
                }, workKind: SchedulerWorkKind.Catalog);
            var background = engine.EnqueueAsync("baseline:background",
                SchedulerPriority.Idle, token =>
                {
                    token.ThrowIfCancellationRequested();
                    lock (gate) executed.Add("background");
                    return Task.CompletedTask;
                }, workKind: SchedulerWorkKind.CatalogScan);
            release.TrySetResult();
            AwaitWithPump(() => Task.WhenAll(old, newer, background, blocker).IsCompleted,
                "Existing P0/background worker lanes stalled.");
            Task.WhenAll(old, newer, background, blocker).GetAwaiter().GetResult();
            lock (gate)
            {
                if (!executed.SequenceEqual(new[] { "new", "old", "background" }))
                    throw new Exception("Default scheduler dispatch regression: " +
                        string.Join(" -> ", executed));
            }
        }
        finally
        {
            release.TrySetResult();
            var cleanup = Task.Run(async () => await engine.DisposeAsync());
            if (!cleanup.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Safety scheduler shutdown stalled.");
        }
    }

    // Manual GPS and original tag writes outrank automatic discovery.
    // Local tag intent may commit even while discovery is stuck in SMB;
    // original writes wait for the safe boundary, then win over the scan.
    private static void AssertManualWritesPrecedeNewImageScan(string parent)
    {
        var database = new LocalDatabase(Path.Combine(parent, "blocked-manual-scan.db"));
        database.Initialize();
        var engine = new PCasaScheduler();
        engine.EnableDurablePackages(database);
        var scanEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseScan = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var gpsStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var localTagCommitted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var originalTagStarted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int scanAttempts=0;
        try
        {
            engine.RegisterDurablePackageType("test-manual-nas-scan-v1",
                (key, _) =>
                {
                    var pkg = new SchedulerTaskPackage(key);
                    pkg.AddStep(async token =>
                    {
                        if(Interlocked.Increment(ref scanAttempts)==1)
                        {
                            scanEntered.TrySetResult();
                            // Simulates one uninterruptible synchronous SMB call.
                            await releaseScan.Task;
                            token.ThrowIfCancellationRequested();
                        }
                        if(!gpsStarted.Task.IsCompleted||!originalTagStarted.Task.IsCompleted)
                            throw new Exception("Scan resumed ahead of manual metadata writes.");
                    });
                    return pkg;
                });
            var scan = engine.EnqueueDurableRecipeAsync(
                "catalog:scan:regression-blocked-manual-nas",
                "test-manual-nas-scan-v1", "{}",
                SchedulerPriority.UserAction, SchedulerWorkKind.CatalogScan);
            AwaitWithPump(() => scanEntered.Task.IsCompleted,
                "New-image NAS scan did not occupy its execution capacity.");
            engine.RegisterDurablePackageType("gps-edit-v2", (key, _) =>
            {
                var pkg = new SchedulerTaskPackage(key);
                pkg.AddStep(token =>
                {
                    token.ThrowIfCancellationRequested();
                    gpsStarted.TrySetResult();
                    return Task.CompletedTask;
                });
                return pkg;
            });
            var gps = engine.EnqueueDurableRecipeAsync(
                "gps:edit:regression-blocked-nas", "gps-edit-v2", "{}",
                SchedulerPriority.ManualAction);
            AwaitWithPump(() => engine.Snapshot().Any(x =>
                x.Key == "gps:edit:regression-blocked-nas" &&
                x.State == SchedulerJobState.Queued),
                "GPS intent was not admitted while the scan was blocked.");
            var gpsSnapshot = engine.Snapshot().Single(x =>
                x.Key == "gps:edit:regression-blocked-nas");
            var scanSnapshot = engine.Snapshot().Single(x =>
                x.Key == "catalog:scan:regression-blocked-manual-nas");
            if (gpsSnapshot.Priority != SchedulerPriority.ManualAction ||
                scanSnapshot.Priority != SchedulerPriority.UserAction)
                throw new Exception("Manual GPS must retain priority over automatic discovery.");
            engine.RegisterDurablePackageType("tag-edit-v2",(key,payload) =>
            {
                var pkg=new SchedulerTaskPackage(key);
                pkg.AddStep(_=>{localTagCommitted.TrySetResult();return Task.CompletedTask;});
                pkg.AddStep(_=>{originalTagStarted.TrySetResult();return Task.CompletedTask;});
                return pkg;
            });
            var tag=engine.EnqueueDurableRecipeAsync("tags:package:blocked-scan","tag-edit-v2","{}",SchedulerPriority.ManualAction);
            AwaitWithPump(()=>localTagCommitted.Task.IsCompleted,
                "Local tag commit waited behind an unrelated blocked scan.");
            if(originalTagStarted.Task.IsCompleted)
                throw new Exception("Original tag write bypassed the scan's safe boundary.");
            AwaitWithPump(()=>engine.Snapshot().Any(x=>x.Key=="catalog:scan:regression-blocked-manual-nas"&&x.State==SchedulerJobState.YieldRequested),
                "Manual metadata did not request a scan yield.");
            if (gpsStarted.Task.IsCompleted || scan.IsCompleted)
                throw new Exception("Two durable jobs executed before the scan released its safe boundary.");
            releaseScan.TrySetResult();
            AwaitWithPump(() => Task.WhenAll(scan,gps,tag).IsCompleted,
                "Manual metadata and resumed scan did not finish after release.");
            Task.WhenAll(scan,gps,tag).GetAwaiter().GetResult();
            if (!gpsStarted.Task.IsCompleted||!originalTagStarted.Task.IsCompleted||scanAttempts!=2)
                throw new Exception("Manual writes did not complete before resumed discovery.");
        }
        finally
        {
            releaseScan.TrySetResult();
            var cleanup = Task.Run(async () => await engine.DisposeAsync());
            if (!cleanup.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Blocked-scan scheduler cleanup stalled.");
        }
    }

    private static void AssertOwnedMetadataChangeStaysInItsPackage(string root)
    {
        var path = Path.Combine(root, "self-owned-original.jpg");
        File.WriteAllText(path, "initial");
        using (var edit = OriginalFileMutationReceipts.Begin(path))
        {
            if (!OriginalFileMutationReceipts.IsOwnedNotification(path))
                throw new Exception("Active original-file package was treated as external.");
            File.WriteAllText(path, "modified by original package");
            var info = new FileInfo(path);
            edit.Confirm(info.Length, info.LastWriteTimeUtc.Ticks);
        }
        if (!OriginalFileMutationReceipts.IsOwnedNotification(path))
            throw new Exception("Verified original-file write spawned an unrelated ScanFile.");
        File.AppendAllText(path, "external modification");
        if (OriginalFileMutationReceipts.IsOwnedNotification(path))
            throw new Exception("External modification was suppressed as a package step.");
        using(var removal=OriginalFileMutationReceipts.Begin(path))
        {
            File.Delete(path);
            removal.ConfirmMissing();
        }
        if(!OriginalFileMutationReceipts.IsOwnedNotification(path))
            throw new Exception("Delayed own delete was not acknowledged.");
        File.WriteAllText(path,"external replacement");
        if(OriginalFileMutationReceipts.IsOwnedNotification(path))
            throw new Exception("External replacement was hidden by a deletion receipt.");
    }

    private static void AssertCopyOwnsRegistrationImport(string root)
    {
        var path=Path.Combine(root,"copy-owned-import");
        Directory.CreateDirectory(path);
        var db=new LocalDatabase(Path.Combine(root,"copy-owned-import.db"));
        db.Initialize();
        var journal=new DurablePackageJournal(db);
        var folders=new FolderRepository(db);
        const string key="folder:copy:owned-import-test";
        journal.Put(key,"folder-copy-v2",System.Text.Json.JsonSerializer.Serialize(new
        {
            Target=path,AcknowledgeRegistrationImport=true
        }),SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
        new FolderManagerSelectionService(db).EnsureMonitoredFolder(path);
        if(!folders.GetPendingInitialScans().Any(row=>row.LocalPath==path)||
            folders.GetPendingFirstImportQueue().Any(row=>row.Directory==path))
            throw new Exception("Copy-owned import marker was lost or duplicated.");
        journal.SetState(key,"canceled",0);
        if(!folders.GetPendingFirstImportQueue().Any(row=>row.Directory==path))
            throw new Exception("Discarded copy stranded the first-import recovery marker.");
    }

    private static void AssertManualScanDuringExternalEdit()
    {
        var engine=new PCasaScheduler();
        try
        {
            using var external=engine.BeginExternalEditInteraction();
            var scan=engine.EnqueueAsync("test:manual-scan-during-external",SchedulerPriority.ManualAction,
                _=>Task.CompletedTask,workKind:SchedulerWorkKind.CatalogScan);
            AwaitWithPump(()=>scan.IsCompleted,"External-edit hold blocked explicit manual scan.");
            scan.GetAwaiter().GetResult();
        }
        finally
        {
            var cleanup=Task.Run(async()=>await engine.DisposeAsync());
            if(!cleanup.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("External-edit scheduler cleanup stalled.");
        }
    }

    // Scanner cancellation callbacks may be blocked in native SMB I/O.
    // The Taskmanager must release its buttons after the scheduler rank is
    // persisted, not after waiting for those callbacks to finish.
    private static void AssertReorderNeverWaitsForNetworkCancellation()
    {
        var method = typeof(PCasa.App.MainWindow).GetMethod(
            "RequestTaskManagerYield",
            System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.NonPublic)
            ?? throw new Exception("No asynchronous scan-yield notification.");
        using var cancellation = new CancellationTokenSource();
        using var callbackStarted = new ManualResetEventSlim(false);
        using var releaseCallback = new ManualResetEventSlim(false);
        using var registration = cancellation.Token.Register(() =>
        {
            callbackStarted.Set();
            if (!releaseCallback.Wait(TimeSpan.FromSeconds(8)))
                throw new TimeoutException("Test cancellation callback never released.");
        });
        var watch = Stopwatch.StartNew();
        try
        {
            method.Invoke(null, new object[] { cancellation });
            watch.Stop();
            if (watch.Elapsed > TimeSpan.FromMilliseconds(300))
                throw new Exception("Taskmanager blocks on network cancellation callbacks.");
            if (!callbackStarted.Wait(TimeSpan.FromSeconds(5)))
                throw new Exception("Scan yield cancellation was never requested.");
        }
        finally { releaseCallback.Set(); }
    }

    private static string? RowKey(object item) =>
        item.GetType().GetProperty("Key")?.GetValue(item)?.ToString();

    private static string[] VisibleKeys(DataGrid grid) =>
        grid.Items.Cast<object>().Select(RowKey)
            .Where(key => key is not null).Select(key => key!).ToArray();

    private static SchedulerTaskOrderItem[] VisibleOrders(DataGrid grid) =>
        grid.Items.Cast<object>().Where(item => RowKey(item) is not null)
            .Select(item => new SchedulerTaskOrderItem(
                RowKey(item)!,
                (SchedulerPriority)(int)(item.GetType()
                    .GetProperty("Priority")?.GetValue(item) ?? 4)))
            .ToArray();

    private static IEnumerable<T> Descendants<T>(DependencyObject root)
        where T : DependencyObject
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root,i);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static void AwaitWithPump(Func<bool> predicate,string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(
                DispatcherPriority.ContextIdle,
                new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            if (predicate()) return;
            Thread.Sleep(20);
        }
        throw new TimeoutException(message);
    }

    private static void Pump(Window window)
    {
        window.UpdateLayout();
        var frame = new DispatcherFrame();
        window.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }
}
