using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using PCasa.App.Data;

namespace PCasa.App.Services;

public sealed record DatabaseBackupProgress(
    string Phase, long ProcessedBytes, long TotalBytes,
    string? CurrentFile = null, int ProcessedFiles = 0, int TotalFiles = 0);

// The isolated maintenance process reports real stages of offline work.
// These notifications never enter the normal P0-P4 scheduler.
public sealed record DatabaseMaintenanceOperationProgress(
    string Phase, string? Detail = null, int Completed = 0, int Total = 0);

/// <summary>
/// Offline owner of PCasa's local catalog. Restores and resets are deliberately
/// executed by a separate PCasa process AFTER the UI/scheduler has exited.
/// Never touch user originals. The original catalog and caches are moved aside
/// before publication so a failure can restore them.
/// </summary>
public sealed class DatabaseMaintenance
{
    public sealed record FolderChoice(long Id, string OriginalPath,
        string OriginalCanonicalPath, string TargetPath, bool Include, string? TargetIdentity = null);

    public readonly record struct SettingsSelection(bool ProgramSettings, bool ExternalPrograms);

    public sealed record Request(string Operation, string? Archive,
        FolderChoice[] Folders, int ParentProcessId, bool RebuildDamagedPreviews = false,
        SettingsSelection Settings = default);

    public enum RestoreLocation { Matching, Missing, Different, Unknown }
    public sealed record FolderInfo(long Id, string LocalPath, string CanonicalPath,
        RestoreLocation Location = RestoreLocation.Unknown, string? TargetIdentity = null, bool IsNetwork = false);

    // Drive letters are aliases, not disk identities. A saved UNC root
    // remains meaningful even in old archives; local volumes need a GUID.
    public static string? ReadLocationIdentity(string path)
    {
        try
        {
            return ReadLocationIdentity(path, PathClassifier.ClassifyConfigured(path));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        { return null; }
    }

    private static string? ReadLocationIdentity(string path, PathClassification classification)
    {
        try
        {
            if (classification.IsNetwork)
                return classification.CanonicalPath.StartsWith(@"\\", StringComparison.Ordinal)
                    ? "unc:" + classification.CanonicalPath.TrimEnd('\\') : null;
            if (!OperatingSystem.IsWindows()) return null;
            var mount = new StringBuilder(32768);
            var volume = new StringBuilder(1024);
            if (!GetVolumePathName(path, mount, (uint)mount.Capacity)) { mount.Clear(); mount.Append(Path.GetPathRoot(path)); }
            return mount.Length > 0 &&
                GetVolumeNameForVolumeMountPoint(mount.ToString(), volume, (uint)volume.Capacity)
                ? "volume:" + volume.ToString() : null;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        { return null; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathName(string file, StringBuilder volumePath, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mount, StringBuilder volume, uint size);

    public static RestoreLocation CompareLocation(bool exists, string? saved, string? current)
        => saved is null || current is null ? RestoreLocation.Unknown :
            string.Equals(saved, current, StringComparison.OrdinalIgnoreCase) ? RestoreLocation.Matching : RestoreLocation.Different;

    private static string? SavedUnc(string canonical) => canonical.StartsWith(@"\\", StringComparison.Ordinal)
        ? "unc:" + canonical.TrimEnd('\\') : null;

    private static Dictionary<long,string> SnapshotLocationIdentities(string snapshot)
    {
        using var connection = OpenReadOnly(snapshot);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,local_path,canonical_path FROM monitored_folders;";
        using var reader = command.ExecuteReader();
        var result = new Dictionary<long,string>();
        while (reader.Read())
        {
            var identity = SavedUnc(reader.GetString(2)) ?? ReadLocationIdentity(reader.GetString(1));
            if (identity is not null) result.Add(reader.GetInt64(0), identity);
        }
        return result;
    }
    public sealed record BackupInfo(IReadOnlyList<FolderInfo> Folders, SettingsSelection AvailableSettings);
    public sealed record OptimizationResult(long DatabaseBefore,long WalBefore,long DatabaseAfter,long WalAfter,long ElapsedTicks)
    {
        public long Before=>DatabaseBefore+WalBefore;
        public long After=>DatabaseAfter+WalAfter;
        public long Freed=>Before-After;
        public double Percent=>Before==0?0:100d*Freed/Before;
    }
    public sealed record MaintenanceResult(string Message,OptimizationResult? Optimization=null);
    public sealed record Summary(string Path, long Images, long Roots,
        long OpenWrites, long OpenTasks, long DatabaseBytes, long CacheBytes);

    private const string CatalogName = "pcasa.db";
    private const string ArchiveManifest = "manifest.json";
    private readonly string _directory;
    private readonly string _databasePath;
    private readonly string _profileDirectory;
    private readonly string _workRoot;

    // Explicit allowlist of persisted preferences. Never enumerate the
    // profile directory: sessions, logs, recent targets, caches and CardDAV
    // (including its Windows-bound password) do not belong in this archive.
    private sealed record SettingFile(string Name, bool External = false, bool Shared = false)
    {
        public string Entry => "settings/" + (External ? "external/" : "program/") + Name;
        public bool Selected(SettingsSelection selection) => External
            ? selection.ExternalPrograms : selection.ProgramSettings;
    }

    private static readonly SettingFile[] SettingFiles =
    [
        new("appearance.json"), new("ui-settings.json"),
        new("folder-tree.json"), new("viewer-settings.json"),
        new("slideshow-settings.json"), new("scan-settings.json"),
        new("gedcom.json"), new("gpx-options.json"), new("photo-share.json"),
        new("undo-options.json", Shared: true), new("raw-preview-cache.json"),
        new("external-editors.json", External: true),
        new("raw-output.json", External: true)
    ];

    public DatabaseMaintenance(string? directory = null,
        string? profileDirectory = null, string? workRoot = null)
    {
        _directory = directory ?? PcasaDataPaths.SharedDataRoot;
        _databasePath = Path.Combine(_directory, CatalogName);
        _profileDirectory = profileDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCasa");
        _workRoot = workRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    }

    private string SettingsTarget(SettingFile file) =>
        Path.Combine(file.Shared ? _directory : _profileDirectory, file.Name);

    private static SettingFile? FindSetting(string entry) =>
        SettingFiles.FirstOrDefault(file => string.Equals(file.Entry, entry, StringComparison.Ordinal));

    private static void VerifySettingsJson(string path)
    {
        using var stream = File.OpenRead(path);
        using var json = JsonDocument.Parse(stream);
        if (json.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Ungültige PCasa-Einstellungsdatei: " + Path.GetFileName(path));
    }

    public Summary ReadSummary()
    {
        var db = new LocalDatabase(_databasePath);
        using var connection = db.OpenConnection();
        long Count(string table) => HasTable(connection, table)
            ? Scalar(connection, "SELECT COUNT(*) FROM " + table) : 0;
        var imageCount = Count("images");
        var roots = Count("monitored_folders");
        var pending = Count("pending_tag_edits");
        var tasks = HasTable(connection, "scheduler_packages")
            ? Scalar(connection,
                "SELECT COUNT(*) FROM scheduler_packages WHERE state!='completed'") : 0;
        var size = File.Exists(_databasePath) ? new FileInfo(_databasePath).Length : 0;
        var wal = _databasePath + "-wal";
        if (File.Exists(wal)) size += new FileInfo(wal).Length;
        return new Summary(_databasePath, imageCount, roots, pending, tasks,
            size, FolderBytes(Path.Combine(_directory, "thumbnails")) +
                  FolderBytes(Path.Combine(_directory, "browse-cache")));
    }

    public IReadOnlyList<FolderInfo> InspectBackup(string archivePath)
        => InspectBackupDetails(archivePath).Folders;

    public BackupInfo InspectBackupDetails(string archivePath)
    {
        using var zip = ZipFile.OpenRead(archivePath);
        var identities = VerifyArchive(zip);
        var temp = CreateWorkDir();
        try
        {
            var dbPath = Path.Combine(temp, CatalogName);
            ExtractVerifiedEntry(zip.GetEntry(CatalogName)!, dbPath);
            using var db = OpenReadOnly(dbPath);
            VerifyIntegrity(db);
            using var command = db.CreateCommand();
            command.CommandText =
                "SELECT id, local_path, canonical_path, is_network FROM monitored_folders ORDER BY local_path COLLATE NOCASE";
            using var reader = command.ExecuteReader();
            var folders = new List<FolderInfo>();
            while (reader.Read())
            {
                var id = reader.GetInt64(0);
                var local = reader.GetString(1);
                var canonical = reader.GetString(2);
                var current = ReadLocationIdentity(local);
                var saved = identities.GetValueOrDefault(id) ?? SavedUnc(canonical);
                folders.Add(new FolderInfo(id, local, canonical,
                    CompareLocation(true, saved, current), current, reader.GetBoolean(3)));
            }
            return new BackupInfo(folders, new SettingsSelection(
                SettingFiles.Any(file => !file.External && zip.GetEntry(file.Entry) is not null),
                SettingFiles.Any(file => file.External && zip.GetEntry(file.Entry) is not null)));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteWorkDir(temp);
        }
    }

    public static string SaveRequest(Request request)
    {
        var file = Path.Combine(Path.GetTempPath(),
            "pcasa-maintenance-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(file, JsonSerializer.Serialize(request));
        return file;
    }

    // Safe, read-only request metadata for the maintenance window title.
    // RunRequest still independently validates and owns the work itself.
    public static string ReadRequestOperation(string requestPath)
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(requestPath));
            return json.RootElement.TryGetProperty("Operation", out var value)
                ? value.GetString() ?? string.Empty : string.Empty;
        }
        catch (Exception ex) when (ex is IOException or
            UnauthorizedAccessException or JsonException)
        {
            return string.Empty;
        }
    }

    public static MaintenanceResult RunRequest(string requestPath, int parentProcessId,
        IProgress<DatabaseMaintenanceOperationProgress>? progress = null)
    {
        if (parentProcessId <= 0 || !File.Exists(requestPath))
            throw new InvalidOperationException("Ungültiger Wartungsauftrag.");
        Request request;
        try
        {
            request = JsonSerializer.Deserialize<Request>(File.ReadAllText(requestPath))
                ?? throw new InvalidDataException("Wartungsauftrag ist leer.");
        }
        finally
        {
            // A failed request is never retried silently at the next startup.
            File.Delete(requestPath);
        }
        if (request.ParentProcessId != parentProcessId)
            throw new InvalidDataException("Wartungsauftrag gehört zu einem anderen Prozess.");
        // Keep the existing desktop instance mutex alive before waiting
        // for its current owner to exit. Normal startup uses createdNew,
        // so no new desktop process can enter the handoff gap.
        using var exclusive=new Mutex(false,@"Global\PCasa.Desktop.SingleInstance");
        progress?.Report(new("PCasa wird beendet – warte auf Freigabe der Datenbank"));
        try
        {
            using var parent = Process.GetProcessById(parentProcessId);
            // No SQLite file replacement while even a stalled old process
            // could still hold a background worker or native file writer.
            if (!parent.WaitForExit(120000))
                throw new TimeoutException(
                    "PCasa konnte nicht vollständig beendet werden. Die Datenbank wurde nicht verändert.");
        }
        catch (ArgumentException) { /* Parent has already exited. */ }

        bool owns=false;
        try
        {
            try{owns=exclusive.WaitOne(0);}
            catch(AbandonedMutexException){owns=true;}
            if(!owns)throw new IOException("PCasa ist noch geöffnet. Die Datenbank wurde nicht verändert.");
            progress?.Report(new("Datenbank freigegeben"));
            var maintenance = new DatabaseMaintenance();
            switch (request.Operation)
        {
            case "backup":
                if (string.IsNullOrWhiteSpace(request.Archive))
                    throw new InvalidDataException("Sicherungsziel fehlt.");
                maintenance.Backup(request.Archive, settings: request.Settings);
                return new("Die PCasa-Sicherung wurde erfolgreich erstellt.");
            case "restore":
                if (string.IsNullOrWhiteSpace(request.Archive))
                    throw new InvalidDataException("Sicherung fehlt.");
                var rebuildPreviews = maintenance.Restore(request.Archive, request.Folders,
                    progress, request.RebuildDamagedPreviews, request.Settings);
                return new(rebuildPreviews
                    ? "Die PCasa-Datenbank wurde wiederhergestellt. Beschädigte Vorschaudaten werden neu aufgebaut."
                    : "Die PCasa-Datenbank wurde wiederhergestellt. Neue Bestandsprüfungen können beginnen.");
            case "optimize":
                return new("Die PCasa-Datenbank wurde optimiert.",maintenance.Optimize(progress));
            case "reset":
                maintenance.Reset(progress);
                return new("Die lokale PCasa-Datenbank wurde vollständig zurückgesetzt.");
                default:
                    throw new InvalidDataException("Unbekannte Datenbankoperation.");
            }
        }
        finally{if(owns)exclusive.ReleaseMutex();}
    }

    public void Backup(string destination,
        IProgress<DatabaseBackupProgress>? progress = null,
        CancellationToken cancellationToken = default,
        SettingsSelection settings = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fullDestination = Path.GetFullPath(destination);
        if (PathIsUnder(fullDestination, _directory) || PathIsUnder(fullDestination, _profileDirectory))
            throw new InvalidOperationException(
                "Eine Sicherung darf nicht im aktiven PCasa-Datenverzeichnis liegen.");
        Directory.CreateDirectory(Path.GetDirectoryName(fullDestination)!);
        var work = CreateWorkDir();
        var temporaryArchive = fullDestination + ".part-" + Guid.NewGuid().ToString("N");
        long bytesProcessed = 0, bytesTotal = 0;
        int filesProcessed = 0, filesTotal = 0;
        long lastProgressTick = 0;
        void Report(string phase, string? current = null, bool force = false)
        {
            var tick = Environment.TickCount64;
            if (!force && tick - lastProgressTick < 170) return;
            lastProgressTick = tick;
            progress?.Report(new DatabaseBackupProgress(phase,
                Math.Min(bytesProcessed, bytesTotal), bytesTotal, current,
                filesProcessed, filesTotal));
        }
        void Transfer(Stream input, Stream output, string name, string phase)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
            try
            {
                int read;
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    read = input.Read(buffer, 0, buffer.Length);
                    if (read == 0) break;
                    cancellationToken.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, read);
                    bytesProcessed += read;
                    Report(phase, name);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
            filesProcessed++;
            Report(phase, name, force: true);
        }
        void Archive(ZipArchive zip, string source, string entryName,
            string phase)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = zip.CreateEntry(entryName, entryName == CatalogName || FindSetting(entryName) is not null
                ? CompressionLevel.Fastest : CompressionLevel.NoCompression);
            using var input = new FileStream(source, FileMode.Open,
                FileAccess.Read, FileShare.Read, 1024 * 1024,
                FileOptions.SequentialScan);
            using var output = entry.Open();
            Transfer(input, output, entryName, phase);
        }

        try
        {
            Report("SQLite-Sicherung erstellen", force: true);
            // The selected settings have a fixed entry name and a frozen
            // copy. No package/profile file can be changed while it is read.
            var settingsFiles = new List<(string Snapshot, string Entry, long Bytes)>();
            foreach (var file in SettingFiles.Where(file => file.Selected(settings)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sourcePath = SettingsTarget(file);
                if (!File.Exists(sourcePath)) continue;
                var staged = Path.Combine(work, file.Entry.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
                using (var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var buffer = ArrayPool<byte>.Shared.Rent(65536);
                    try
                    {
                        while (true)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var read = input.Read(buffer, 0, buffer.Length);
                            if (read == 0) break;
                            output.Write(buffer, 0, read);
                        }
                    }
                    finally { ArrayPool<byte>.Shared.Return(buffer); }
                }
                VerifySettingsJson(staged);
                settingsFiles.Add((staged, file.Entry, new FileInfo(staged).Length));
            }
            var snapshot = Path.Combine(work, CatalogName);
            (string Source, string Snapshot, string Entry, long Bytes)[] cacheFiles;
            // Protect pack/index identity ONLY while creating the frozen
            // local snapshot. Time-consuming ZIP compression runs after
            // releasing the cache lock, so manual P0 writes are not blocked
            // for the full archive duration.
            lock (CatalogRemovalService.CacheLock)
            {
                using (var source = new SqliteConnection(
                    new SqliteConnectionStringBuilder {
                        DataSource = _databasePath, Mode = SqliteOpenMode.ReadOnly
                    }.ToString()))
                using (var target = new SqliteConnection(
                    new SqliteConnectionStringBuilder {
                        DataSource = snapshot, Mode = SqliteOpenMode.ReadWriteCreate
                    }.ToString()))
                {
                    source.Open();
                    target.Open();
                    source.BackupDatabase(target);
                }
                using (var verified = OpenReadOnly(snapshot)) VerifyIntegrity(verified);
                SqliteConnection.ClearAllPools();
                cancellationToken.ThrowIfCancellationRequested();

                cacheFiles = new[] { "thumbnails", "browse-cache" }
                    .Where(name => Directory.Exists(Path.Combine(_directory, name)))
                    .SelectMany(name => Directory.EnumerateFiles(
                        Path.Combine(_directory, name), "*",
                        SearchOption.AllDirectories).Select(file =>
                        (
                            Source: file,
                            Snapshot: Path.Combine(work, name,
                                Path.GetRelativePath(Path.Combine(_directory, name), file)),
                            Entry: name + "/" + Path.GetRelativePath(
                                Path.Combine(_directory, name), file).Replace('\\', '/'),
                            Bytes: new FileInfo(file).Length
                        )))
                    .ToArray();
                var cacheBytes = cacheFiles.Sum(file => file.Bytes);
                bytesTotal = new FileInfo(snapshot).Length * 2 + cacheBytes * 3 +
                    settingsFiles.Sum(file => file.Bytes) * 2;
                filesTotal = 2 + cacheFiles.Length * 3 + settingsFiles.Count * 2;
                // Fail BEFORE committing a backup when the staging volume
                // cannot accommodate an uncompressed cache snapshot.
                var localRoot = Path.GetPathRoot(work);
                if (localRoot is not null &&
                    new DriveInfo(localRoot).AvailableFreeSpace < cacheBytes + 64L * 1024 * 1024)
                    throw new IOException(
                        "Zu wenig lokaler Speicherplatz für die konsistente Cache-Sicherung.");

                Report("Vorschaudaten sichern", force: true);
                foreach (var file in cacheFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Directory.CreateDirectory(Path.GetDirectoryName(file.Snapshot)!);
                    using var input = new FileStream(file.Source, FileMode.Open,
                        FileAccess.Read, FileShare.Read, 1024 * 1024,
                        FileOptions.SequentialScan);
                    using var output = new FileStream(file.Snapshot, FileMode.CreateNew,
                        FileAccess.Write, FileShare.None, 1024 * 1024);
                    Transfer(input, output, file.Entry,
                        "Vorschaudaten sichern");
                }
            }

            // Flatten legacy monitoring scopes in the offline snapshot too.
            // The live catalog and its scheduler are never rewritten by backup.
            var snapshotDb = new LocalDatabase(snapshot);
            try
            {
                if (new FolderManagerSelectionService(snapshotDb).ConsolidateExistingRoots(cancellationToken))
                    Checkpoint(snapshot);
            }
            catch (Exception ex) when (ex is DurablePackageRetryException or InvalidDataException)
            {
                PCasaDiagnostics.Write("Database.BackupConsolidationDeferred",ex);
            }
            SqliteConnection.ClearAllPools();

            // All ZIP input now resides in a frozen local snapshot. The
            // original PCasa cache is no longer locked while compressing.
            Report("Datenbank archivieren", force: true);
            using (var zip = ZipFile.Open(temporaryArchive, ZipArchiveMode.Create))
            {
                Archive(zip, snapshot, CatalogName, "Datenbank archivieren");
                var info = zip.CreateEntry(ArchiveManifest, CompressionLevel.Fastest);
                using (var writer = new StreamWriter(info.Open()))
                    writer.Write(JsonSerializer.Serialize(new {
                        Format = "PCasa-local-backup", Version = 3,
                        RootIdentities = SnapshotLocationIdentities(snapshot),
                        CreatedUtc = DateTimeOffset.UtcNow
                    }));
                foreach (var file in cacheFiles)
                    Archive(zip, file.Snapshot, file.Entry,
                        "Vorschaudaten archivieren");
                foreach (var file in settingsFiles)
                    Archive(zip, file.Snapshot, file.Entry, "Einstellungen archivieren");
            }
            // A successful ZIP write is not evidence that the archived bytes
            // can be read back. Verify every entry before replacing a backup.
            Report("Sicherungsarchiv prüfen", force: true);
            using (var zip = ZipFile.OpenRead(temporaryArchive))
            {
                VerifyArchive(zip);
                foreach (var entry in zip.Entries)
                {
                    if (entry.FullName == ArchiveManifest) continue;
                    ReadVerifiedEntry(entry, Stream.Null, cancellationToken, read =>
                    {
                        bytesProcessed += read;
                        Report("Sicherungsarchiv prüfen", entry.FullName);
                    });
                    filesProcessed++;
                    Report("Sicherungsarchiv prüfen", entry.FullName, force: true);
                }
            }
            if (bytesProcessed != bytesTotal || filesProcessed != filesTotal)
                throw new InvalidDataException("Sicherungsarchiv unvollständig.");
            cancellationToken.ThrowIfCancellationRequested();
            Report("Sicherung abschließen", force: true);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryArchive, fullDestination, overwrite: true);
            bytesProcessed = bytesTotal;
            Report("Sicherung abgeschlossen", force: true);
        }
        finally
        {
            // Both artifacts belong only to this attempt. Preserve the final
            // destination (including a previous verified archive) on abort.
            // Never report successful cancellation if cleanup itself failed.
            try { if (File.Exists(temporaryArchive)) File.Delete(temporaryArchive); }
            finally
            {
                SqliteConnection.ClearAllPools();
                if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
            }
        }
    }

    public bool Restore(string archivePath, IReadOnlyList<FolderChoice> choices,
        IProgress<DatabaseMaintenanceOperationProgress>? progress = null,
        bool rebuildDamagedPreviews = false, SettingsSelection settings = default)
    {
        progress?.Report(new("Sicherungsarchiv öffnen und prüfen"));
        var work = CreateWorkDir();
        var previewsDamaged = false;
        try
        {
            using (var zip = ZipFile.OpenRead(archivePath))
            {
                VerifyArchive(zip);
                // Validate the selected mapping against the archived catalog
                // BEFORE extracting potentially millions of preview files.
                var catalogPath = Path.Combine(work, CatalogName);
                ExtractVerifiedEntry(zip.GetEntry(CatalogName)!, catalogPath);
                progress?.Report(new("Wiederhergestellte Datenbank prüfen"));
                using (var check = OpenReadOnly(catalogPath))
                {
                    VerifyIntegrity(check);
                    ValidateRestoreChoices(ReadRestoreFolders(check), choices);
                }
                var totalFiles = zip.Entries.Count(entry =>
                    entry.FullName != ArchiveManifest &&
                    !entry.FullName.EndsWith("/", StringComparison.Ordinal));
                var processedFiles = 1;
                long lastProgressTick = 0;
                progress?.Report(new("Datenbank und Vorschaudaten entpacken",
                    CatalogName, processedFiles, totalFiles));
                foreach (var entry in zip.Entries.OrderBy(entry => entry.FullName == CatalogName ? 0 : 1))
                {
                    var name = entry.FullName.Replace('\\', '/');
                    if (name == CatalogName || name == ArchiveManifest || name.EndsWith("/", StringComparison.Ordinal))
                        continue;
                    var setting = FindSetting(name);
                    var preview = name.StartsWith("thumbnails/", StringComparison.Ordinal) ||
                                  name.StartsWith("browse-cache/", StringComparison.Ordinal);
                    if (name != CatalogName && !preview && setting is null)
                        throw new InvalidDataException("Fremde Datei in PCasa-Sicherung: " + name);
                    var target = Path.GetFullPath(Path.Combine(work,
                        name.Replace('/', Path.DirectorySeparatorChar)));
                    if (!PathIsUnder(target, work))
                        throw new InvalidDataException("Ungültiger Sicherungspfad.");
                    // Only derived previews can be discarded, and only after
                    // explicit consent. Filesystem failures still abort.
                    if (setting is not null)
                    {
                        if (setting.Selected(settings))
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                            ExtractVerifiedEntry(entry, target);
                            // Selected settings must pass verification even
                            // if derived previews are intentionally rebuilt.
                            VerifySettingsJson(target);
                        }
                    }
                    else if (!preview || !previewsDamaged)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        try { ExtractVerifiedEntry(entry, target); }
                        catch (InvalidDataException ex) when (preview && rebuildDamagedPreviews)
                        {
                            PCasaDiagnostics.Write("Database.RestorePreview", ex);
                            previewsDamaged = true;
                        }
                    }
                    processedFiles++;
                    var now = Environment.TickCount64;
                    if (processedFiles == totalFiles || now - lastProgressTick >= 150)
                    {
                        lastProgressTick = now;
                        progress?.Report(new("Datenbank und Vorschaudaten entpacken",
                            name, processedFiles, totalFiles));
                    }
                }
            }
            var restored = Path.Combine(work, CatalogName);
            var db = new LocalDatabase(restored);
            db.Initialize(); // additive migrations on the staged DB, not the live catalog
            if (previewsDamaged)
            {
                progress?.Report(new("Beschädigte Vorschaudaten neu aufbauen"));
                // Do not publish a mixture of partial files and packed index
                // locations. The original catalogue remains untouched until
                // the fresh staged database and derived cache are consistent.
                foreach (var name in new[] { "thumbnails", "browse-cache" })
                {
                    var directory = Path.Combine(work, name);
                    if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
                }
            }
            progress?.Report(new("Ordnerzuordnung und Katalog vorbereiten"));
            var partial = choices.Any(choice => !choice.Include);
            PrepareRestoredDatabase(restored, choices, previewsDamaged, partial ? work : _directory);
            try
            {
                if (new FolderManagerSelectionService(db).ConsolidateExistingRoots())
                    Checkpoint(restored);
            }
            catch (Exception ex) when (ex is DurablePackageRetryException or InvalidDataException)
            { PCasaDiagnostics.Write("Database.RestoreConsolidationDeferred",ex); }
            if (partial && !previewsDamaged)
            {
                progress?.Report(new("Nicht ausgewählte Vorschaudaten entfernen"));
                var cleanup = new CatalogRemovalService(db, work);
                cleanup.RunPendingMaintenance(offlineCache: true);
                if (cleanup.HasPendingMaintenance())
                    throw new IOException("Vorschaudaten der abgewählten Verzeichnisse konnten nicht entfernt werden.");
                using var connection = db.OpenConnection();
                connection.CreateFunction<string,string>("pcasa_thumb", value =>
                    RehomeThumbnailPath(value, Path.Combine(_directory, "thumbnails")));
                Sql(connection, "UPDATE images SET thumbnail_path=pcasa_thumb(thumbnail_path) WHERE thumbnail_path<>'';");
            }
            if (partial) Checkpoint(restored);
            SqliteConnection.ClearAllPools();
            progress?.Report(new("Datenbank und Cache sicher austauschen"));
            Publish(work, replaceCache: true, settings: settings);
            progress?.Report(new("Wiederherstellung abgeschlossen"));
            return previewsDamaged;
        }
        finally { DeleteWorkDir(work); }
    }

    public OptimizationResult Optimize(
        IProgress<DatabaseMaintenanceOperationProgress>? progress = null)
    {
        long Size(string path)=>File.Exists(path)?new FileInfo(path).Length:0;
        var before=Size(_databasePath);var walBefore=Size(_databasePath+"-wal");
        var clock=Stopwatch.StartNew();
        progress?.Report(new("Datenbank prüfen"));
        using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{
            DataSource=_databasePath,Mode=SqliteOpenMode.ReadWrite,Pooling=false}.ToString()))
        {
            db.Open();
            VerifyIntegrity(db);
            using var command=db.CreateCommand();
            void Checkpoint()
            {
                command.CommandText="PRAGMA wal_checkpoint(TRUNCATE);";
                using var checkpointResult=command.ExecuteReader();
                if(checkpointResult.Read()&&checkpointResult.GetInt64(0)!=0)
                    throw new IOException("Transaktionsprotokoll konnte nicht vollständig konsolidiert werden.");
            }
            progress?.Report(new("Transaktionsprotokoll konsolidieren"));Checkpoint();
            progress?.Report(new("Datenbank komprimieren (VACUUM)"));
            command.CommandText="VACUUM;";command.ExecuteNonQuery();
            progress?.Report(new("SQLite-Statistiken optimieren"));
            command.CommandText="PRAGMA optimize;";command.ExecuteNonQuery();
            progress?.Report(new("Optimierte Datenbank verifizieren"));VerifyIntegrity(db);
            // VACUUM/statistics may themselves write WAL pages.
            Checkpoint();
        }
        var result=new OptimizationResult(before,walBefore,Size(_databasePath),Size(_databasePath+"-wal"),clock.Elapsed.Ticks);
        progress?.Report(new("Optimierung abgeschlossen"));
        return result;
    }

    public void Reset(
        IProgress<DatabaseMaintenanceOperationProgress>? progress = null)
    {
        progress?.Report(new("Neue Datenbank vorbereiten"));
        var work = CreateWorkDir();
        try
        {
            var fresh = Path.Combine(work, CatalogName);
            new LocalDatabase(fresh).Initialize();
            Checkpoint(fresh);
            SqliteConnection.ClearAllPools();
            progress?.Report(new("Katalog und Cache sicher zurücksetzen"));
            // No original photo paths are enumerated or deleted.
            Publish(work, replaceCache: true);
            progress?.Report(new("Zurücksetzen abgeschlossen"));
        }
        finally { DeleteWorkDir(work); }
    }

    private static List<FolderInfo> ReadRestoreFolders(SqliteConnection connection)
    {
        var original = new List<FolderInfo>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText =
                "SELECT id,local_path,canonical_path,is_network FROM monitored_folders;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                original.Add(new FolderInfo(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), IsNetwork: reader.GetBoolean(3)));
        }
        return original;
    }

    public static void ValidateRestoreChoices(IReadOnlyList<FolderInfo> original,
        IReadOnlyList<FolderChoice> choices)
        => _ = BuildRestoreMappings(original, choices);

    private static Mapping[] BuildRestoreMappings(IReadOnlyList<FolderInfo> original,
        IReadOnlyList<FolderChoice> choices)
    {
        if (choices.Select(c => c.Id).Distinct().Count() != choices.Count)
            throw new InvalidDataException("Die Verzeichnisliste gehört nicht zu dieser Sicherung.");
        var requested = choices.ToDictionary(c => c.Id);
        if (requested.Count != choices.Count || requested.Count != original.Count ||
            original.Any(root => !requested.TryGetValue(root.Id, out var c) ||
                !string.Equals(c.OriginalPath, root.LocalPath,
                    StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(c.OriginalCanonicalPath, root.CanonicalPath,
                    StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException(
                "Die Verzeichnisliste gehört nicht zu dieser Sicherung.");
        var included = original.Where(f => requested[f.Id].Include)
            .Select(f =>
            {
                var choice = requested[f.Id];
                if (!Path.IsPathFullyQualified(choice.TargetPath))
                    throw new InvalidDataException("Ungültiger Zielpfad: " + choice.TargetPath);
                var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(choice.TargetPath));
                var samePath = string.Equals(target, Path.TrimEndingDirectorySeparator(Path.GetFullPath(f.LocalPath)), StringComparison.OrdinalIgnoreCase);
                var classification = samePath
                    ? new PathClassification(target, f.CanonicalPath, f.IsNetwork)
                    : PathClassifier.ClassifyConfigured(target);
                var canonical = classification.CanonicalPath;
                var network = classification.IsNetwork;
                return new Mapping(f.Id, f.LocalPath, f.CanonicalPath,
                    target, canonical, network);
            }).ToArray();
        if (included.Length == 0 && original.Count > 0)
            throw new InvalidDataException(
                "Mindestens ein Verzeichnis muss übernommen werden.");
        for (var i = 0; i < included.Length; i++)
            for (var j = i + 1; j < included.Length; j++)
            {
                var a = included[i];
                var b = included[j];
                if (ConflictingTargets(a, b, false) || ConflictingTargets(b, a, false) ||
                    ConflictingTargets(a, b, true) || ConflictingTargets(b, a, true))
                    throw new InvalidDataException(
                        "Zielverzeichnisse dürfen sich nicht überlappen: " +
                        a.TargetLocal + " / " + b.TargetLocal);
            }
        return included;
    }

    // Existing nested roots are legitimate independent scan owners. A
    // target overlap is safe only when it preserves the same relative
    // hierarchy, including the relative child folder name.
    private static bool ConflictingTargets(Mapping parent, Mapping child, bool canonical)
    {
        var targetParent = canonical ? parent.TargetCanonical : parent.TargetLocal;
        var targetChild = canonical ? child.TargetCanonical : child.TargetLocal;
        if (!PathIsUnder(targetChild, targetParent)) return false;
        static string Relative(string path, string root) =>
            path[root.TrimEnd('\\', '/').Length..].TrimStart('\\', '/').Replace('/', '\\');
        var targetSuffix = Relative(targetChild, targetParent);
        if (targetSuffix.Length == 0) return true;
        return !(
            PathIsUnder(child.OldLocal, parent.OldLocal) &&
            string.Equals(Relative(child.OldLocal, parent.OldLocal), targetSuffix, StringComparison.OrdinalIgnoreCase) ||
            PathIsUnder(child.OldCanonical, parent.OldCanonical) &&
            string.Equals(Relative(child.OldCanonical, parent.OldCanonical), targetSuffix, StringComparison.OrdinalIgnoreCase));
    }

    private void PrepareRestoredDatabase(string path, IReadOnlyList<FolderChoice> choices,
        bool rebuildPreviews, string cacheDestination)
    {
        using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder {
                DataSource = path, Mode = SqliteOpenMode.ReadWrite
            }.ToString());
        connection.Open();
        Sql(connection, "PRAGMA foreign_keys=ON;");
        var original = ReadRestoreFolders(connection);
        var included = BuildRestoreMappings(original, choices);
        var requested = choices.ToDictionary(c => c.Id);

        using var tx = connection.BeginTransaction();
        // Mark ONLY images with unresolved original-file edits stale before
        // deleting their write intentions. The next normal scan re-reads
        // those originals; successfully indexed unchanged photos must NOT
        // be decoded again just because a database was restored.
        if (HasTable(connection, "pending_tag_edits", tx) &&
            HasTable(connection, "original_write_failures", tx))
            Sql(connection, """
                UPDATE images SET modified_utc_ticks=0
                WHERE id IN (
                    SELECT image_id FROM pending_tag_edits
                    UNION
                    SELECT image_id FROM original_write_failures
                );
                """, tx);
        // Purge all recovered work BEFORE any path remapping; never replay a
        // pre-restore mutation against a different physical photo.
        foreach (var table in new[] {
            "scheduler_task_order", "scheduler_packages", "file_transfer_intents",
            "original_write_failures", "pending_tag_edits",
            "scan_resume_directories", "scan_resume_jobs",
            "initial_scan_directories", "initial_scan_file_cursors",
            "scan_directory_first_pass", "scan_directory_verified",
            "scan_root_review", "browse_cache_jobs"
        })
            if (HasTable(connection, table, tx))
                Sql(connection, "DELETE FROM " + table + ";", tx);
        Sql(connection,
            "UPDATE cache_maintenance SET cleanup_pending=1, request_generation=request_generation+1 WHERE id=1;", tx);
        Sql(connection,
            "UPDATE scan_review_cycle SET current_cycle=1, started_utc=strftime('%Y-%m-%dT%H:%M:%fZ','now') WHERE id=1;", tx);

        // Local tag projections may have reflected P0 intentions that never
        // reached original files. Force a source refresh for those photos on
        // the next scan, before dropping the pending edit table: a restored
        // catalog must never advertise uncommitted metadata as verified.
        // This is currently handled by the full-root initial recheck below.
        foreach (var f in original.Where(f => !requested[f.Id].Include))
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM monitored_folders WHERE id=$id;";
            cmd.Parameters.AddWithValue("$id", f.Id);
            cmd.ExecuteNonQuery();
        }

        // Two-phase mapping avoids violating UNIQUE path constraints when
        // users swap two drive letters or roots. Only paths inside a chosen
        // monitored root are rewritten; local cache paths are independent.
        var stagingPrefix = "PCASA_RESTORE_" + Guid.NewGuid().ToString("N") + ":";
        connection.CreateFunction<string, string>("pcasa_local", value =>
            stagingPrefix + Map(value, included, canonical: false));
        connection.CreateFunction<string, string>("pcasa_canonical", value =>
            stagingPrefix + Map(value, included, canonical: true));
        foreach (var (table, column, canonical) in new[] {
            ("monitored_folders","local_path",false),
            ("monitored_folders","canonical_path",true),
            ("photo_folders","local_path",false),
            ("photo_folders","canonical_path",true),
            ("images","local_path",false),
            ("images","canonical_path",true),
            ("excluded_folders","local_path",false),
            ("included_folders","local_path",false),
            ("face_folder_rules","local_path",false),
            ("created_photo_directories","local_path",false)
        })
        {
            if (!HasTable(connection, table, tx)) continue;
            Sql(connection, $"UPDATE {table} SET {column}=pcasa_{(canonical ? "canonical" : "local")}({column}) WHERE {column} IS NOT NULL;", tx);
        }
        foreach (var (table, column) in new[] {
            ("monitored_folders","local_path"),
            ("monitored_folders","canonical_path"),
            ("photo_folders","local_path"),
            ("photo_folders","canonical_path"),
            ("images","local_path"),
            ("images","canonical_path"),
            ("excluded_folders","local_path"),
            ("included_folders","local_path"),
            ("face_folder_rules","local_path"),
            ("created_photo_directories","local_path")
        })
        {
            if (!HasTable(connection, table, tx)) continue;
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                $"UPDATE {table} SET {column}=substr({column},$offset) WHERE {column} IS NOT NULL;";
            cmd.Parameters.AddWithValue("$offset", stagingPrefix.Length + 1);
            cmd.ExecuteNonQuery();
        }
        foreach (var map in included)
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "UPDATE monitored_folders SET is_network=$network, initial_scan_pending=1, initial_scan_paused=0, initial_scan_deleted=0, initial_scan_queue_order=id WHERE id=$id;";
            cmd.Parameters.AddWithValue("$id", map.Id);
            cmd.Parameters.AddWithValue("$network", map.IsNetwork ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
        // The old source/generation/epoch is unrelated to the newly selected
        // machine and paths. Start one clean scan generation, reusing indexed
        // image metadata and thumbnails where still valid.
        Sql(connection, "DELETE FROM scheduler_sources;", tx);
        Sql(connection, """
            INSERT INTO scheduler_sources(canonical_path,generation,scan_epoch,desired_present,updated_utc)
            SELECT canonical_path,1,0,1,strftime('%Y-%m-%dT%H:%M:%fZ','now')
            FROM monitored_folders;
            """, tx);
        // The archive retains the exact thumbnails/<hash-prefix>/<hash>
        // layout. Rehome the relative suffix, NOT just the final filename:
        // flattening it makes folder-tree previews disappear after restore.
        // Preserve ordinary flat legacy thumbnails as well.
        if (rebuildPreviews)
        {
            // Missing tiers are discovered by the normal cache builder;
            // the initial root scan repairs legacy folder thumbnails.
            // Keep photos, face identities, tags, GPS and source stamps.
            Sql(connection, "DELETE FROM thumbnail_entries;", tx);
            Sql(connection, "UPDATE images SET thumbnail_path='';", tx);
        }
        else
        {
            var localCache = Path.Combine(cacheDestination, "thumbnails");
            connection.CreateFunction<string, string>("pcasa_thumb", value =>
                RehomeThumbnailPath(value, localCache));
            Sql(connection, "UPDATE images SET thumbnail_path=pcasa_thumb(thumbnail_path) WHERE thumbnail_path<>'';", tx);
        }
        // The next fresh root scan checks every file, but unchanged images
        // retain their existing thumbnails and EXIF. Unfinished metadata
        // edits were selectively invalidated above instead.
        tx.Commit();
        VerifyIntegrity(connection);
        using (var checkpoint = connection.CreateCommand())
        {
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            checkpoint.ExecuteNonQuery();
        }
    }

    public static string RehomeThumbnailPath(string originalPath, string localCache)
    {
        // Cross-user and cross-machine restores may change the profile root.
        // Both classic flat thumbnails and the current hash-bucket layout
        // must resolve to the files actually included in the ZIP.
        var normalized = originalPath.Replace('/', '\\');
        var marker = "\\thumbnails\\";
        var index = normalized.LastIndexOf(marker,
            StringComparison.OrdinalIgnoreCase);
        var relative = index >= 0
            ? normalized[(index + marker.Length)..]
            : normalized[(normalized.LastIndexOf('\\') + 1)..];
        // Also accept paths originally stored relative to thumbnails/.
        if (index < 0 && normalized.StartsWith("thumbnails\\",
                StringComparison.OrdinalIgnoreCase))
            relative = normalized["thumbnails\\".Length..];
        // Keep the restored path inside the local thumbnail root even if a
        // damaged database contains traversal segments.
        if (string.IsNullOrWhiteSpace(relative) ||
            relative.Split('\\').Any(part => part is "." or ".." or ""))
            throw new InvalidDataException(
                "Ungültiger Vorschaudateipfad in der Sicherung: " + originalPath);
        var fullRoot = Path.GetFullPath(localCache);
        var fullPath = Path.GetFullPath(Path.Combine(fullRoot,
            relative.Replace('\\', Path.DirectorySeparatorChar)));
        if (!PathIsUnder(fullPath, fullRoot))
            throw new InvalidDataException(
                "Vorschaudateipfad liegt außerhalb des PCasa-Caches.");
        return fullPath;
    }

    private sealed record Mapping(long Id, string OldLocal, string OldCanonical,
        string TargetLocal, string TargetCanonical, bool IsNetwork);

    private static string Map(string path, IReadOnlyList<Mapping> maps, bool canonical)
    {
        var match = maps
            .Where(m => PathIsUnder(path, canonical ? m.OldCanonical : m.OldLocal))
            .OrderByDescending(m => (canonical ? m.OldCanonical : m.OldLocal).Length)
            .FirstOrDefault();
        if (match is null) return path;
        var prefix = canonical ? match.OldCanonical : match.OldLocal;
        var target = canonical ? match.TargetCanonical : match.TargetLocal;
        var tail = path.Substring(prefix.TrimEnd('\\', '/').Length)
            .TrimStart('\\', '/');
        if (tail.Length == 0) return target;
        return Path.Combine(target, tail.Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar));
    }

    private static void Checkpoint(string file)
    {
        using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder {
                DataSource = file, Mode = SqliteOpenMode.ReadWrite
            }.ToString());
        connection.Open();
        Sql(connection, "PRAGMA wal_checkpoint(TRUNCATE);");
        VerifyIntegrity(connection);
    }

    private void Publish(string preparedDir, bool replaceCache, SettingsSelection settings = default)
    {
        Directory.CreateDirectory(_directory);
        foreach (var setting in SettingFiles.Where(file => file.Selected(settings)))
        {
            var prepared = Path.Combine(preparedDir, setting.Entry.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(prepared) && Directory.Exists(SettingsTarget(setting)))
                throw new IOException("Einstellungsdatei ist ein Verzeichnis: " + setting.Name);
        }
        var rollback = CreateWorkDir();
        var names = replaceCache
            ? new[] { CatalogName, CatalogName + "-wal", CatalogName + "-shm",
                "thumbnails", "browse-cache" }
            : new[] { CatalogName, CatalogName + "-wal", CatalogName + "-shm" };
        var files = names.Select(name => (
            Prepared: Path.Combine(preparedDir, name),
            Target: Path.Combine(_directory, name),
            Saved: Path.Combine(rollback, name),
            Install: !name.EndsWith("-wal", StringComparison.Ordinal) &&
                     !name.EndsWith("-shm", StringComparison.Ordinal))).ToList();

        // Missing files, old archives and unchecked settings never reset
        // local preferences. Settings that are present join the very same
        // publication/rollback operation as the restored SQLite catalog.
        foreach (var setting in SettingFiles.Where(file => file.Selected(settings)))
        {
            var prepared = Path.Combine(preparedDir, setting.Entry.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(prepared))
                files.Add((prepared, SettingsTarget(setting),
                    Path.Combine(rollback, setting.Entry.Replace('/', Path.DirectorySeparatorChar)), true));
        }

        var installed = new List<string>();
        var moved = new List<(string Target, string Saved)>();
        var complete = false;
        try
        {
            foreach (var file in files)
            {
                if (!File.Exists(file.Target) && !Directory.Exists(file.Target)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(file.Saved)!);
                Move(file.Target, file.Saved);
                moved.Add((file.Target, file.Saved));
            }
            foreach (var file in files.Where(file => file.Install))
            {
                if (!File.Exists(file.Prepared) && !Directory.Exists(file.Prepared)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
                Move(file.Prepared, file.Target);
                installed.Add(file.Target);
            }
            complete = true;
        }
        catch
        {
            foreach (var target in installed.AsEnumerable().Reverse())
            {
                if (File.Exists(target)) File.Delete(target);
                if (Directory.Exists(target)) Directory.Delete(target, true);
            }
            foreach (var file in moved.AsEnumerable().Reverse())
                Move(file.Saved, file.Target);
            throw;
        }
        finally
        {
            // On a failed rollback retain the moved-aside original directory
            // instead of ever deleting the last surviving copy.
            if (complete || moved.All(file =>
                !File.Exists(file.Saved) && !Directory.Exists(file.Saved)))
                DeleteWorkDir(rollback);
        }
    }

    private static void Move(string from, string to)
    {
        if (File.Exists(from)) File.Move(from, to);
        else if (Directory.Exists(from)) Directory.Move(from, to);
    }

    private static readonly uint[] ZipCrcTable = CreateZipCrcTable();

    private static uint[] CreateZipCrcTable()
    {
        var table = new uint[256];
        for (uint index = 0; index < table.Length; index++)
        {
            uint crc = index;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? 0xedb88320u ^ (crc >> 1) : crc >> 1;
            table[index] = crc;
        }
        return table;
    }

    // .NET 10 does not validate entry CRCs during extraction. Use the same
    // streaming verifier for backup readback, inspection and restoration.
    private static void ReadVerifiedEntry(ZipArchiveEntry entry, Stream destination,
        CancellationToken token = default, Action<int>? onRead = null)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        try
        {
            using var input = entry.Open();
            long length = 0;
            uint crc = uint.MaxValue;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int read = input.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                length += read;
                if (length > entry.Length)
                    throw new InvalidDataException("Ungültige Eintragslänge.");
                for (int i = 0; i < read; i++)
                    crc = ZipCrcTable[(byte)(crc ^ buffer[i])] ^ (crc >> 8);
                destination.Write(buffer, 0, read);
                onRead?.Invoke(read);
            }
            if (length != entry.Length || ~crc != entry.Crc32)
                throw new InvalidDataException("Längen- oder CRC-Prüfung fehlgeschlagen.");
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException(
                $"Sicherungseintrag '{entry.FullName}': {ex.Message}", ex);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static void ExtractVerifiedEntry(ZipArchiveEntry entry, string target)
    {
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
        ReadVerifiedEntry(entry, output);
    }

    private static Dictionary<long,string> VerifyArchive(ZipArchive zip)
    {
        var manifest = zip.GetEntry(ArchiveManifest)
            ?? throw new InvalidDataException("Dies ist keine PCasa-Datenbanksicherung.");
        using var manifestData = new MemoryStream();
        ReadVerifiedEntry(manifest, manifestData);
        manifestData.Position = 0;
        using var json = JsonDocument.Parse(manifestData);
        if (!json.RootElement.TryGetProperty("Format", out var format) ||
            format.GetString() != "PCasa-local-backup" ||
            !json.RootElement.TryGetProperty("Version", out var version) ||
            version.GetInt32() is not (1 or 2 or 3) ||
            zip.GetEntry(CatalogName) is null)
            throw new InvalidDataException("Nicht unterstütztes PCasa-Sicherungsformat.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            if (!names.Add(name))
                throw new InvalidDataException("Doppelte Datei in der Sicherung.");
            if (name.StartsWith("/", StringComparison.Ordinal) ||
                name.Contains("../", StringComparison.Ordinal) ||
                name.Contains(':', StringComparison.Ordinal) ||
                (name != CatalogName && name != ArchiveManifest &&
                 !name.StartsWith("thumbnails/", StringComparison.Ordinal) &&
                 !name.StartsWith("browse-cache/", StringComparison.Ordinal) &&
                 !(version.GetInt32() >= 2 && entry.FullName == name && FindSetting(name) is not null)))
                throw new InvalidDataException("Ungültiger Sicherungseintrag: " + name);
        }
        return json.RootElement.TryGetProperty("RootIdentities", out var identities) && version.GetInt32() == 3
            ? identities.Deserialize<Dictionary<long,string>>() ?? throw new InvalidDataException("Ungültige Laufwerksidentitäten.")
            : new Dictionary<long,string>();
    }

    private static SqliteConnection OpenReadOnly(string path)
    {
        var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly
            }.ToString());
        connection.Open();
        return connection;
    }

    private static void VerifyIntegrity(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA integrity_check;";
        var result = cmd.ExecuteScalar()?.ToString();
        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("SQLite-Integritätsprüfung fehlgeschlagen: " + result);
    }

    private static bool HasTable(SqliteConnection db, string name,
        SqliteTransaction? tx = null)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name)";
        cmd.Parameters.AddWithValue("$name", name);
        return Convert.ToInt64(cmd.ExecuteScalar()) != 0;
    }

    private static long Scalar(SqliteConnection db, string query)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = query;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static void Sql(SqliteConnection connection, string query,
        SqliteTransaction? tx = null)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = query;
        cmd.ExecuteNonQuery();
    }

    private static long FolderBytes(string folder)
    {
        if (!Directory.Exists(folder)) return 0;
        long bytes = 0;
        foreach (var file in Directory.EnumerateFiles(folder, "*",
                     SearchOption.AllDirectories))
            try { bytes += new FileInfo(file).Length; }
            catch (IOException) { }
        return bytes;
    }

    private static bool PathIsUnder(string path, string root)
    {
        var normalizedRoot = root.TrimEnd('\\', '/');
        var normalizedPath = path.TrimEnd('\\', '/');
        return string.Equals(normalizedPath, normalizedRoot,
            StringComparison.OrdinalIgnoreCase) ||
            normalizedPath.StartsWith(normalizedRoot + "\\",
                StringComparison.OrdinalIgnoreCase) ||
            normalizedPath.StartsWith(normalizedRoot + "/",
                StringComparison.OrdinalIgnoreCase);
    }

    private string CreateWorkDir()
    {
        var folder = Path.Combine(_workRoot,
            "PCasa-maintenance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static void DeleteWorkDir(string path)
    {
        if (!Directory.Exists(path)) return;
        try { Directory.Delete(path, recursive: true); }
        catch (IOException) { /* Restart can reclaim abandoned temp dirs. */ }
        catch (UnauthorizedAccessException) { }
    }
}

