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

        // A registered child root is a valid independent scope. Backup and
        // restore must support the same hierarchy; newly colliding targets
        // must fail before extracting the large preview entries.
        var nested = Directory.CreateDirectory(Path.Combine(original, "AI")).FullName;
        new FolderRepository(database).Add(nested);
        var nestedArchive = Path.Combine(root, "nested.zip");
        service.Backup(nestedArchive);
        var nestedFolders = service.InspectBackup(nestedArchive);
        if (nestedFolders.Count != 3)
            throw new Exception("Nested backup lost registered roots.");
        var nestedChoices = nestedFolders.Select(f => new DatabaseMaintenance.FolderChoice(
            f.Id, f.LocalPath, f.CanonicalPath, f.LocalPath, true)).ToArray();
        DatabaseMaintenance.ValidateRestoreChoices(nestedFolders, nestedChoices);
        restored.Restore(nestedArchive, nestedChoices);
        if (restored.ReadSummary().Roots != 3)
            throw new Exception("Restore discarded a valid nested scan owner.");
        var movedRoot = Directory.CreateDirectory(Path.Combine(root, "remapped")).FullName;
        var movedChild = Directory.CreateDirectory(Path.Combine(movedRoot, "AI")).FullName;
        var remappedHierarchy = nestedChoices.Select(c => c with {
            TargetPath = c.OriginalPath == original ? movedRoot :
                c.OriginalPath == nested ? movedChild : c.TargetPath }).ToArray();
        restored.Restore(nestedArchive, remappedHierarchy);
        if (restored.ReadSummary().Roots != 3)
            throw new Exception("Consistent remapped hierarchy was rejected.");
        var conflict = remappedHierarchy.Select(c => c.OriginalPath == excluded
            ? c with { TargetPath = movedChild } : c).ToArray();
        var phases = new List<string>();
        try
        {
            restored.Restore(nestedArchive, conflict,
                new RestoreProgress(value => phases.Add(value.Phase)));
            throw new Exception("New collision was accepted.");
        }
        catch (InvalidDataException) { }
        if (phases.Contains("Datenbank und Vorschaudaten entpacken") ||
            restored.ReadSummary().Roots != 3)
            throw new Exception("Invalid restore extracted previews or modified the destination.");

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

