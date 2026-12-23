using System.IO.Compression;
using PCasa.App.Data;
using PCasa.App.Services;

// Exercise the real portable archive implementation and scheduler against
// isolated roots, with no writes to the executing user's PCasa profile.
internal static class DatabaseBackupSettingsTests
{
    private sealed class InlineProgress(Action<DatabaseBackupProgress> report)
        : IProgress<DatabaseBackupProgress>
    {
        public void Report(DatabaseBackupProgress value) => report(value);
    }

    private sealed class RestoreProgress(Action<DatabaseMaintenanceOperationProgress> report)
        : IProgress<DatabaseMaintenanceOperationProgress>
    {
        public void Report(DatabaseMaintenanceOperationProgress value) => report(value);
    }

    public static async Task Run(string parent)
    {
        var root = Path.Combine(parent, "backup-settings-regression");
        var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
        var profile = Directory.CreateDirectory(Path.Combine(root, "profile")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(root, "target")).FullName;
        var targetProfile = Directory.CreateDirectory(Path.Combine(root, "target-profile")).FullName;
        var work = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
        var database = new LocalDatabase(Path.Combine(data, "pcasa.db"));
        database.Initialize();
        var original = Directory.CreateDirectory(Path.Combine(root, "photos")).FullName;
        new FolderRepository(database).Add(original);
        var service = new DatabaseMaintenance(data, profile, work);
        var restored = new DatabaseMaintenance(target, targetProfile, work);
        const string program = "{\"Theme\":\"Light\"}";
        const string external = "{\"Programs\":[]}";
        const string raw = "{\"RawExtension\":\".jpg\"}";
        const string undo = "{\"MaximumVersionsPerImage\":8}";
        const string localValue = "{\"Local\":true}";
        File.WriteAllText(Path.Combine(profile, "appearance.json"), program);
        File.WriteAllText(Path.Combine(profile, "external-editors.json"), external);
        File.WriteAllText(Path.Combine(profile, "raw-output.json"), raw);
        File.WriteAllText(Path.Combine(data, "undo-options.json"), undo);
        File.WriteAllText(Path.Combine(profile, "carddav.json"), "{\"ProtectedPassword\":\"never-export\"}");
        File.WriteAllText(Path.Combine(profile, "session.json"), "{}");

        var previews = Directory.CreateDirectory(Path.Combine(data, "thumbnails")).FullName;
        var browse = Directory.CreateDirectory(Path.Combine(data, "browse-cache")).FullName;
        File.WriteAllBytes(Path.Combine(previews, "stored.jpg"), new byte[65536]);
        File.WriteAllBytes(Path.Combine(browse, "stored.pack"), new byte[65536]);
        var archive = Path.Combine(root, "both.zip");
        var both = new DatabaseMaintenance.SettingsSelection(true, true);
        service.Backup(archive, settings: both);
        var info = service.InspectBackupDetails(archive);
        if (info.AvailableSettings != both || info.Folders.Count != 1)
            throw new Exception("Backup settings discovery failed.");
        using (var zip = ZipFile.OpenRead(archive))
        {
            foreach (var entry in zip.Entries.Where(e => e.FullName.StartsWith("thumbnails/") || e.FullName.StartsWith("browse-cache/")))
                if (entry.CompressedLength != entry.Length)
                    throw new Exception("Already encoded previews must use ZIP storage without compression.");
            var names = zip.Entries.Select(entry => entry.FullName).ToHashSet();
            if (!names.Contains("settings/program/appearance.json") ||
                !names.Contains("settings/program/undo-options.json") ||
                !names.Contains("settings/external/external-editors.json") ||
                !names.Contains("settings/external/raw-output.json") ||
                names.Any(name => name.Contains("carddav", StringComparison.OrdinalIgnoreCase) ||
                                  name.Contains("session.json", StringComparison.OrdinalIgnoreCase)))
                throw new Exception("Backup violated the settings allowlist.");
        }
        if (DatabaseMaintenance.CompareLocation(true,"volume:A","volume:a") != DatabaseMaintenance.RestoreLocation.Matching ||
            DatabaseMaintenance.CompareLocation(true,"unc:server1","unc:server2") != DatabaseMaintenance.RestoreLocation.Different ||
            DatabaseMaintenance.CompareLocation(true,null,"volume:A") != DatabaseMaintenance.RestoreLocation.Unknown ||
            DatabaseMaintenance.CompareLocation(false,"volume:A","volume:A") != DatabaseMaintenance.RestoreLocation.Matching)
            throw new Exception("Restore location identity comparison failed.");
        // Availability and identity are UI defaults, not restore permissions.
        // An explicitly selected missing target must pass mapping validation.
        var offlineTarget = Path.Combine(root,"not-created-restore-target");
        var offlineChoices = info.Folders.Select(folder => new DatabaseMaintenance.FolderChoice(
            folder.Id, folder.LocalPath, folder.CanonicalPath, offlineTarget, true)).ToArray();
        if(offlineChoices.Length==1)
            DatabaseMaintenance.ValidateRestoreChoices(info.Folders,offlineChoices);
        var choices = info.Folders.Select(folder => new DatabaseMaintenance.FolderChoice(
            folder.Id, folder.LocalPath, folder.CanonicalPath, folder.LocalPath, true)).ToArray();

        // Each checkbox is independent in both directions. CardDAV and
        // absent optional settings always keep the destination value.
        foreach (var selection in new DatabaseMaintenance.SettingsSelection[] {
            default, new(true, false), new(false, true), both })
        {
            var selectedArchive = Path.Combine(root,
                $"settings-{selection.ProgramSettings}-{selection.ExternalPrograms}.zip");
            service.Backup(selectedArchive, settings: selection);
            if (service.InspectBackupDetails(selectedArchive).AvailableSettings != selection)
                throw new Exception("Backup ignored independent settings selection.");

            File.WriteAllText(Path.Combine(targetProfile, "appearance.json"), localValue);
            File.WriteAllText(Path.Combine(targetProfile, "external-editors.json"), localValue);
            File.WriteAllText(Path.Combine(targetProfile, "raw-output.json"), localValue);
            File.WriteAllText(Path.Combine(targetProfile, "carddav.json"), localValue);
            File.WriteAllText(Path.Combine(targetProfile, "viewer-settings.json"), localValue);
            File.WriteAllText(Path.Combine(target, "undo-options.json"), localValue);

            restored.Restore(archive, choices, settings: selection);
            if (restored.ReadSummary().Roots != 1 ||
                File.ReadAllText(Path.Combine(targetProfile, "appearance.json")) !=
                    (selection.ProgramSettings ? program : localValue) ||
                File.ReadAllText(Path.Combine(target, "undo-options.json")) !=
                    (selection.ProgramSettings ? undo : localValue) ||
                File.ReadAllText(Path.Combine(targetProfile, "external-editors.json")) !=
                    (selection.ExternalPrograms ? external : localValue) ||
                File.ReadAllText(Path.Combine(targetProfile, "raw-output.json")) !=
                    (selection.ExternalPrograms ? raw : localValue) ||
                File.ReadAllText(Path.Combine(targetProfile, "carddav.json")) != localValue ||
                File.ReadAllText(Path.Combine(targetProfile, "viewer-settings.json")) != localValue)
                throw new Exception("Restore ignored settings selection or modified an excluded preference.");
        }

        var excluded = Directory.CreateDirectory(Path.Combine(root,"excluded")).FullName;
        new FolderRepository(database).Add(excluded);
        var partialArchive = Path.Combine(root,"partial.zip");
        service.Backup(partialArchive);
        var partialChoices = service.InspectBackup(partialArchive).Select(f=>new DatabaseMaintenance.FolderChoice(
            f.Id,f.LocalPath,f.CanonicalPath,f.LocalPath,f.LocalPath==original)).ToArray();
        restored.Restore(partialArchive,partialChoices);
        if(restored.ReadSummary().Roots!=1 ||
            File.Exists(Path.Combine(target,"thumbnails","stored.jpg")) ||
            File.Exists(Path.Combine(target,"browse-cache","stored.pack")) ||
            !File.Exists(Path.Combine(previews,"stored.jpg")))
            throw new Exception("Partial restore retained excluded cache bytes or affected the source.");

        // Catalog-only archives retain no settings and do not clear any
        // destination settings even if requested by a newer client.
        var oldArchive = Path.Combine(root, "settings-False-False.zip");
        restored.Restore(oldArchive, choices, settings: both);
        if (File.ReadAllText(Path.Combine(targetProfile, "external-editors.json")) != external ||
            File.ReadAllText(Path.Combine(targetProfile, "appearance.json")) != program)
            throw new Exception("Catalog-only backup modified settings.");

        // Corrupt settings are not treated as damaged derived thumbnails.
        // Unchecked settings can be ignored, but selected settings must fail
        // before any catalog or target profile is published.
        var malformed = Path.Combine(root, "bad-settings.zip");
        File.Copy(archive, malformed);
        using (var zip = ZipFile.Open(malformed, ZipArchiveMode.Update))
        {
            zip.GetEntry("settings/program/appearance.json")!.Delete();
            using var writer = new StreamWriter(zip.CreateEntry("settings/program/appearance.json").Open());
            writer.Write("not-json");
        }
        try
        {
            restored.Restore(malformed, choices, rebuildDamagedPreviews: true, settings: both);
            throw new Exception("Invalid selected settings were published.");
        }
        catch (System.Text.Json.JsonException) { }
        if (restored.ReadSummary().Roots != 1 ||
            File.ReadAllText(Path.Combine(targetProfile, "appearance.json")) != program ||
            File.ReadAllText(Path.Combine(targetProfile, "carddav.json")) != localValue)
            throw new Exception("Invalid settings changed the destination.");
        restored.Restore(malformed, choices, settings: new(false, true));

        // A legacy independently registered nested root has its own rules,
        // images and face policy. Consolidate only ownership, not the data.
        var nested = Directory.CreateDirectory(Path.Combine(original, "AI")).FullName;
        var skipped = Path.Combine(nested,"Skip");
        var kept = Path.Combine(skipped,"Keep");
        var repository = new FolderRepository(database);
        repository.Add(nested);
        var parentId = repository.GetAll().Single(x => x.LocalPath == original).Id;
        var nestedId = repository.GetAll().Single(x => x.LocalPath == nested).Id;
        using (var db = database.OpenConnection())
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO excluded_folders VALUES($parent,$nested,'2026-01-01');
                INSERT INTO excluded_folders VALUES($child,$skip,'2026-01-01');
                INSERT INTO included_folders VALUES($child,$keep,'2026-01-01');
                INSERT INTO photo_folders(id,monitored_folder_id,local_path,canonical_path,display_name,indexed_utc)
                VALUES(123,$child,$keep,$keep,'Keep','2026-01-01');
                INSERT INTO images(id,folder_id,photo_folder_id,local_path,canonical_path,file_name,extension,file_size,
                    modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
                VALUES(456,$child,123,$image,$image,'photo.jpg','.jpg',1,123,1,1,'','2026-01-01');
                INSERT INTO image_tags VALUES(456,'PreserveMe',123);
                INSERT INTO face_folder_rules VALUES($child,$nested,1);
                INSERT INTO face_analysis(image_id,model_key,pixel_fingerprint,completed_utc)
                VALUES(456,'test',X'010203','2026-01-01');
                """;
            cmd.Parameters.AddWithValue("$parent",parentId);
            cmd.Parameters.AddWithValue("$child",nestedId);
            cmd.Parameters.AddWithValue("$nested",nested);
            cmd.Parameters.AddWithValue("$skip",skipped);
            cmd.Parameters.AddWithValue("$keep",kept);
            cmd.Parameters.AddWithValue("$image",Path.Combine(kept,"photo.jpg"));
            cmd.ExecuteNonQuery();
        }
        void VerifyConsolidated(LocalDatabase catalog,string path)
        {
            var folders = new FolderRepository(catalog);
            var owner = folders.GetAll().Single(x => x.LocalPath == path);
            if(folders.GetAll().Count!=2 ||
                folders.GetExcludedPaths(owner.Id).Single()!=Path.Combine(path,"AI","Skip") ||
                folders.GetIncludedPaths(owner.Id).Single()!=Path.Combine(path,"AI","Skip","Keep"))
                throw new Exception("Nested monitoring rules were not consolidated correctly.");
            using var db = catalog.OpenConnection();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT (SELECT COUNT(*) FROM images WHERE id=456 AND folder_id=$owner AND photo_folder_id=123)
                    +(SELECT COUNT(*) FROM photo_folders WHERE id=123 AND monitored_folder_id=$owner)
                    +(SELECT COUNT(*) FROM image_tags WHERE image_id=456 AND keywords='PreserveMe')
                    +(SELECT COUNT(*) FROM face_analysis WHERE image_id=456)
                    +(SELECT COUNT(*) FROM face_folder_rules WHERE monitored_folder_id=$owner AND enabled=1);
                """;
            cmd.Parameters.AddWithValue("$owner",owner.Id);
            if(Convert.ToInt32(cmd.ExecuteScalar())!=5)
                throw new Exception("Consolidation lost photo IDs, tags, or face data.");
        }

        // Construct an Alpha.225-style archive with the three old roots.
        // The new backup path intentionally no longer writes this topology.
        var legacyCopy = Path.Combine(root,"legacy-nested.db");
        using (var source = database.OpenConnection())
        using (var destination = new Microsoft.Data.Sqlite.SqliteConnection("Data Source="+legacyCopy))
        {
            destination.Open();
            source.BackupDatabase(destination);
        }
        var legacyArchive = Path.Combine(root,"legacy-nested.zip");
        using (var zip = ZipFile.Open(legacyArchive,ZipArchiveMode.Create))
        {
            zip.CreateEntryFromFile(legacyCopy,"pcasa.db");
            using var manifest = new StreamWriter(zip.CreateEntry("manifest.json").Open());
            manifest.Write("{\"Format\":\"PCasa-local-backup\",\"Version\":1}");
        }
        var nestedArchive = Path.Combine(root, "nested.zip");
        service.Backup(nestedArchive);
        var nestedFolders = service.InspectBackup(nestedArchive);
        if(nestedFolders.Count!=2 || repository.GetAll().Count!=3)
            throw new Exception("Backup failed to flatten only its own snapshot.");
        var nestedChoices = nestedFolders.Select(f => new DatabaseMaintenance.FolderChoice(
            f.Id,f.LocalPath,f.CanonicalPath,f.LocalPath,true)).ToArray();
        restored.Restore(nestedArchive,nestedChoices);
        var restoredDb = new LocalDatabase(Path.Combine(target,"pcasa.db"));
        VerifyConsolidated(restoredDb,original);

        var legacyFolders = service.InspectBackup(legacyArchive);
        var legacyChoices = legacyFolders.Select(f => new DatabaseMaintenance.FolderChoice(
            f.Id,f.LocalPath,f.CanonicalPath,f.LocalPath,true)).ToArray();
        DatabaseMaintenance.ValidateRestoreChoices(legacyFolders,legacyChoices);
        restored.Restore(legacyArchive,legacyChoices);
        VerifyConsolidated(restoredDb,original);

        var movedRoot = Directory.CreateDirectory(Path.Combine(root,"remapped")).FullName;
        var movedChild = Path.Combine(movedRoot,"AI");
        var remappedHierarchy = legacyChoices.Select(c => c with {
            TargetPath = c.OriginalPath == original ? movedRoot :
                c.OriginalPath == nested ? movedChild : c.TargetPath }).ToArray();
        restored.Restore(legacyArchive,remappedHierarchy);
        VerifyConsolidated(restoredDb,movedRoot);
        var conflict = remappedHierarchy.Select(c => c.OriginalPath == excluded
            ? c with { TargetPath = movedChild } : c).ToArray();
        var phases = new List<string>();
        try
        {
            restored.Restore(legacyArchive,conflict,new RestoreProgress(value => phases.Add(value.Phase)));
            throw new Exception("New collision was accepted.");
        }
        catch(InvalidDataException) {}
        if(phases.Contains("Datenbank und Vorschaudaten entpacken") || restored.ReadSummary().Roots!=2)
            throw new Exception("Invalid restore extracted previews or modified the destination.");

        var manager = new FolderManagerSelectionService(database);
        if(!manager.ConsolidateExistingRoots() || manager.ConsolidateExistingRoots())
            throw new Exception("Existing root consolidation was not idempotent.");
        VerifyConsolidated(database,original);

        // A new broader selection must also absorb an already registered
        // child, not start a second independent inventory.
        var broad = Directory.CreateDirectory(Path.Combine(root,"broad")).FullName;
        var narrow = Path.Combine(broad,"narrow");
        repository.Add(narrow);
        var broaderChoices = repository.GetAll().Select(f => new FolderManagerRootChoice(
            f.LocalPath,repository.GetExcludedPaths(f.Id),f.ServerSyncEnabled,
            repository.GetIncludedPaths(f.Id))).Append(new FolderManagerRootChoice(
                broad,new[]{narrow},false)).ToArray();
        if(!manager.Apply(new FolderManagerSelection(broaderChoices,true)) ||
            repository.GetAll().Any(f => f.LocalPath==narrow) ||
            !repository.GetAll().Any(f=>f.LocalPath==broad))
            throw new Exception("Adding a parent retained a redundant child root.");

        var oldBytes = File.ReadAllBytes(archive);
        await using var scheduler = new PCasaScheduler();
        scheduler.EnableDurablePackages(database);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string key = "database:backup:regression";
        var completion = await scheduler.AdmitDatabaseBackupAsync(key, archive, token =>
        {
            service.Backup(archive, new InlineProgress(progress =>
            {
                scheduler.ReportProgress(key, progress.Phase, progress.ProcessedFiles,
                    progress.TotalFiles, archive);
                if (progress.Phase != "Sicherungsarchiv prüfen") return;
                entered.TrySetResult();
                if (!token.WaitHandle.WaitOne(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException("Backup cancellation was not delivered.");
                token.ThrowIfCancellationRequested();
            }), token, both);
            return Task.CompletedTask;
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var job = scheduler.Snapshot().Single(s => s.Key == key);
            if (job.State != SchedulerJobState.Running ||
                job.WorkKind != SchedulerWorkKind.DatabaseBackup || !job.SessionWrite ||
                !Directory.EnumerateFiles(root, "both.zip.part-*").Any())
                throw new Exception("Backup not owned by the active scheduler identity.");
        }
        finally
        {
            if (!await scheduler.CancelActiveTaskAsync(key).WaitAsync(TimeSpan.FromSeconds(30)))
                throw new Exception("Could not cancel the active backup.");
        }
        try
        {
            await completion;
            throw new Exception("Canceled backup was marked successful.");
        }
        catch (OperationCanceledException) { }
        if (!File.ReadAllBytes(archive).SequenceEqual(oldBytes) ||
            Directory.EnumerateFiles(root, "*.part-*").Any() ||
            Directory.EnumerateFileSystemEntries(work).Any())
            throw new Exception("Cancel left temporary artifacts or damaged an earlier backup.");
        Console.WriteLine("PASS: optional settings round trips, no CardDAV, verified backup cancellation and cleanup.");
    }
}

