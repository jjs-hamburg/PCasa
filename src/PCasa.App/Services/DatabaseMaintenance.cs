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

    public readonly record struct SettingsSelection(bool ProgramSettings, bool ExternalPrograms,string[]? Categories=null)
    {
        public static SettingsSelection Granular(IEnumerable<string> categories)=>new(false,false,categories.Distinct(StringComparer.Ordinal).ToArray());
        public bool Includes(string category)=>Categories?.Contains(category,StringComparer.Ordinal)==true;
    }

    // One functional allowlist, shared by archive selection, discovery and
    // property-level restore. Runtime navigation and scheduler state omitted.
    private static readonly Dictionary<string,string[]> AppearanceCategories=new(StringComparer.Ordinal)
    {
        ["Darstellung"]=["Theme","Background","PngPattern","TextureFileName","GallerySortBy","GallerySortDescending",
            "FolderStatusMode","HideCollapsedFolders","HideCollapsedInFlatView","FlatFolderView","SearchGalleryViewOnly",
            "TooltipsEnabled","ThumbnailSpacing","ThumbnailWidth","ShowThumbnailShadows","ThumbnailShadowStrength",
            "RestoreGalleryPosition","ShowThumbnailFileNames","BoldThumbnailFileNames","ThumbnailFilenameFontSize",
            "ShowThumbnailIcons","WindowLeft","WindowTop","WindowWidth","WindowHeight","WindowMaximized",
            "FolderSidebarVisible","FolderSidebarFraction","FolderSidebarWidth","ViewerEditingSidebarVisible",
            "ViewerEditingSidebarFraction","ViewerEditingSidebarWidth","RightSidebarWidth","SidebarFraction",
            "ExpandedGpsFraction","GpsExpanded","ShowGpsFilmstrip","ShowGpxImport"],
        ["Namensvorlagen"]=["InfoRenameTemplates"],
        ["Virtuelle Ordner"]=["VirtualFoldersEnabled","VirtualFolderDisplayMode","VirtualFolderPosition","VirtualFolderAnchorPath","VirtualFolderAnchorPlacement","VirtualFolderPlacement","VirtualFolderCustomRoot","VirtualFolderSuffix","VirtualAlbumPlacements","FavoriteFolderMode","FavoriteFolderSuffix","FavoriteFolderPlacement","FavoriteFolderCustomRoot"],
        ["Gesichtserkennung"]=["FaceRecognitionEnabled","ShowFaceReviewBounds","GroupFaceReview","FaceWorkspaceFraction",
            "FaceTileSize","FaceReviewSort","FaceReviewDescending","PersonIndexByFamilyName"],
        ["GEDCOM"]=["GedcomFitToScreen","GedcomZoom","GedcomSpacing"],
        ["GPS / GPX"]=["ActiveGpsProviderId","GpsProviders"]
    };
    public static IReadOnlyList<string> SettingCategories {get;}=new[]{
        "Darstellung","Namensvorlagen","CardDAV (Synchronisation)","GEDCOM","Gesichtserkennung",
        "Externe Programme","Virtuelle Ordner","RAW / Panorama","Teilen","GPS / GPX","Diashow","Undo-Einstellungen","KI-Prompt-Bibliothek"};
    private static readonly string[] CardDavProperties=["Enabled","SyncMinutes"];

    public sealed record Request(string Operation, string? Archive,
        FolderChoice[] Folders, int ParentProcessId, bool RebuildDamagedPreviews = false,
        SettingsSelection Settings = default, bool RestoreCatalog=true, bool IncludeGalleryPreviews=true);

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
    public sealed record BackupInfo(IReadOnlyList<FolderInfo> Folders, SettingsSelection AvailableSettings,
        IReadOnlyList<string>? AvailableCategories=null, bool HasGalleryPreviews=true);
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
    private sealed record SettingFile(string Name, bool External = false, bool Shared = false,string? Category=null)
    {
        public string Entry => "settings/" + (External ? "external/" : "program/") + Name;
        public bool Selected(SettingsSelection selection)
        {
            if(selection.Categories is null)
                return (Name=="appearance.json"||Category is not null&&Name!="carddav.json")&&
                    (External?selection.ExternalPrograms:selection.ProgramSettings);
            return Name=="appearance.json"?AppearanceCategories.Keys.Any(selection.Includes):
                Category is not null&&selection.Includes(Category);
        }
        public string[]? Properties(SettingsSelection selection)
        {
            return Name=="appearance.json"?AppearanceCategories.Where(p=>selection.Categories is null||selection.Includes(p.Key)).SelectMany(p=>p.Value).ToArray():
                Name=="carddav.json"?CardDavProperties:null;
        }
    }

    private static readonly SettingFile[] SettingFiles =
    [
        new("appearance.json"), new("ui-settings.json"), new("folder-tree.json"),
        new("viewer-settings.json",Category:"Darstellung"),
        new("slideshow-settings.json",Category:"Diashow"),
        new("scan-settings.json"),
        new("gedcom.json",Category:"GEDCOM"), new("gpx-options.json",Category:"GPS / GPX"),
        new("photo-share.json",Category:"Teilen"),
        new("undo-options.json", Shared: true,Category:"Undo-Einstellungen"),
        new("raw-preview-cache.json"),
        new("external-editors.json", External: true,Category:"Externe Programme"),
        new("raw-output.json", External: true,Category:"RAW / Panorama"),
        new("carddav.json",Category:"CardDAV (Synchronisation)"),
        new("ai-prompts.json",Category:"KI-Prompt-Bibliothek")
    ];

    private static Dictionary<string,JsonElement> ReadSettingsObject(string path)
    {
        using var stream=File.OpenRead(path);
        using var doc=JsonDocument.Parse(stream);
        if(doc.RootElement.ValueKind!=JsonValueKind.Object)
            throw new InvalidDataException("Ungültige PCasa-Einstellungsdatei: "+Path.GetFileName(path));
        return doc.RootElement.EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value.Clone(),StringComparer.Ordinal);
    }

    private static void LimitSettings(string staged,string[] properties)
    {
        var values=ReadSettingsObject(staged);
        File.WriteAllText(staged,JsonSerializer.Serialize(values.Where(p=>properties.Contains(p.Key,StringComparer.Ordinal))
            .ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal)));
    }

    /// <summary>
    /// A preview owns an isolated, read-only snapshot, not a restored profile.
    /// No settings, scheduler, original paths or live catalog are opened.
    /// The normal archive format and CRC/integrity checks are shared.
    /// </summary>
    public sealed class BackupPreview : IDisposable
    {
        private readonly ZipArchive _archive;
        private readonly string _work;
        public LocalDatabase Catalog { get; }
        public string CacheRoot => Path.Combine(_work, "browse-cache");
        public bool HasGalleryPreviews { get; }

        public BackupPreview(string archivePath, CancellationToken token = default)
        {
            _work = Path.Combine(Path.GetTempPath(), "PCasa-AvaloniaPreview-" + Guid.NewGuid().ToString("N"));
            _archive = ZipFile.OpenRead(archivePath);
            try
            {
                HasGalleryPreviews = VerifyArchive(_archive).HasGalleryPreviews;
                Directory.CreateDirectory(_work);
                string dbPath = Path.Combine(_work, CatalogName);
                using (var output = new FileStream(dbPath, FileMode.CreateNew, FileAccess.Write))
                    ReadVerifiedEntry(_archive.GetEntry(CatalogName)!, output, token);
                Catalog = new LocalDatabase(dbPath, readOnly:true);
                using var db = Catalog.OpenConnection();
                VerifyIntegrity(db);
            }
            catch { Dispose(); throw; }
        }

        // Lazily extract only the verified pack needed by a visible page.
        // Never follow a path supplied by the archived database.
        public bool PreparePack(string packName, CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(packName) || packName.IndexOfAny(['/', '\\', ':']) >= 0 ||
                packName is "." or "..") return false;
            var entry = _archive.GetEntry("browse-cache/" + packName);
            if (entry is null) return false;
            Directory.CreateDirectory(CacheRoot);
            var target = Path.Combine(CacheRoot, packName);
            if (File.Exists(target)) return true;
            try
            {
                using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
                ReadVerifiedEntry(entry, output, token);
            }
            catch { File.Delete(target); throw; }
            return true;
        }

        public byte[]? ReadLegacyPreview(string? archivedPath, CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(archivedPath)) return null;
            var normalized = archivedPath.Replace('\\', '/');
            var i = normalized.LastIndexOf("/thumbnails/", StringComparison.OrdinalIgnoreCase);
            var name = i >= 0 ? normalized[(i+1)..] : normalized;
            if (!name.StartsWith("thumbnails/", StringComparison.Ordinal) ||
                name.Split('/').Any(part => part is "." or "..")) return null;
            var entry = _archive.GetEntry(name);
            if (entry is null || entry.Length > 32*1024*1024) return null;
            using var output = new MemoryStream();
            ReadVerifiedEntry(entry, output, token);
            return output.ToArray();
        }

        public void Dispose()
        {
            _archive.Dispose();
            if (Directory.Exists(_work)) Directory.Delete(_work, recursive:true);
        }
    }

    private static IReadOnlyList<string> DiscoverCategories(ZipArchive zip)
    {
        var found=new HashSet<string>(StringComparer.Ordinal);
        foreach(var file in SettingFiles)
        {
            var entry=zip.GetEntry(file.Entry);if(entry is null)continue;
            if(file.Name!="appearance.json")
            {
                if(file.Category is not null)found.Add(file.Category);
                continue;
            }
            try
            {
                using var input=entry.Open();
                using var json=JsonDocument.Parse(input);
                foreach(var category in AppearanceCategories)
                    if(category.Value.Any(key=>json.RootElement.TryGetProperty(key,out _)))found.Add(category.Key);
            }
            catch(Exception ex) when(ex is JsonException or InvalidOperationException or IOException)
            {
                // A selected malformed settings entry is rejected on restore;
                // unrelated categories and the catalog remain selectable.
                found.UnionWith(AppearanceCategories.Keys);
            }
        }
        return SettingCategories.Where(found.Contains).ToArray();
    }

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
        var archive = VerifyArchive(zip);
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
                var saved = archive.Identities.GetValueOrDefault(id) ?? SavedUnc(canonical);
                folders.Add(new FolderInfo(id, local, canonical,
                    CompareLocation(true, saved, current), current, reader.GetBoolean(3)));
            }
            return new BackupInfo(folders, new SettingsSelection(
                SettingFiles.Any(file => !file.External && (file.Name=="appearance.json"||file.Category is not null) && zip.GetEntry(file.Entry) is not null),
                SettingFiles.Any(file => file.External && zip.GetEntry(file.Entry) is not null)),
                DiscoverCategories(zip), archive.HasGalleryPreviews);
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
                maintenance.Backup(request.Archive, settings: request.Settings, includeGalleryPreviews:request.IncludeGalleryPreviews);
                return new("Die PCasa-Sicherung wurde erfolgreich erstellt.");
            case "restore":
                if (string.IsNullOrWhiteSpace(request.Archive))
                    throw new InvalidDataException("Sicherung fehlt.");
                var rebuildPreviews = maintenance.Restore(request.Archive, request.Folders,
                    progress, request.RebuildDamagedPreviews, request.Settings,request.RestoreCatalog,request.IncludeGalleryPreviews);
                if(!request.RestoreCatalog)return new("Die PCasa-Einstellungen wurden wiederhergestellt.");
                return new(rebuildPreviews
                    ? "Die PCasa-Datenbank wurde wiederhergestellt. Vorschaudaten werden neu aufgebaut."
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
        SettingsSelection settings = default, bool includeGalleryPreviews=true)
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
                if(file.Properties(settings) is { } properties)LimitSettings(staged,properties);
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
                    .Where(name => includeGalleryPreviews && Directory.Exists(Path.Combine(_directory, name)))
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

                if(cacheFiles.Length>0)Report("Vorschaudaten sichern", force: true);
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
                        Format = "PCasa-local-backup", Version = 4,
                        IncludesGalleryPreviews = includeGalleryPreviews,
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
        bool rebuildDamagedPreviews = false, SettingsSelection settings = default,bool restoreCatalog=true,bool includeGalleryPreviews=true)
    {
        if(!restoreCatalog)
        {
            RestoreSettingsOnly(archivePath,settings,progress);
            return false;
        }
        progress?.Report(new("Sicherungsarchiv öffnen und prüfen"));
        var work = CreateWorkDir();
        var rebuildPreviews = !includeGalleryPreviews;
        try
        {
            using (var zip = ZipFile.OpenRead(archivePath))
            {
                var archive = VerifyArchive(zip);
                rebuildPreviews |= !archive.HasGalleryPreviews;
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
                var extractionPhase=rebuildPreviews?"Datenbank und Einstellungen entpacken":"Datenbank und Vorschaudaten entpacken";
                progress?.Report(new(extractionPhase,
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
                    else if (!preview || !rebuildPreviews)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        try { ExtractVerifiedEntry(entry, target); }
                        catch (InvalidDataException ex) when (preview && rebuildDamagedPreviews)
                        {
                            PCasaDiagnostics.Write("Database.RestorePreview", ex);
                            rebuildPreviews = true;
                        }
                    }
                    processedFiles++;
                    var now = Environment.TickCount64;
                    if (processedFiles == totalFiles || now - lastProgressTick >= 150)
                    {
                        lastProgressTick = now;
                        progress?.Report(new(extractionPhase,
                            name, processedFiles, totalFiles));
                    }
                }
            }
            var restored = Path.Combine(work, CatalogName);
            var db = new LocalDatabase(restored);
            db.Initialize(); // additive migrations on the staged DB, not the live catalog
            if (rebuildPreviews)
            {
                progress?.Report(new("Vorschaudaten neu aufbauen"));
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
            var detachedPaths=partial ? ReadExcludedDerivationPaths(restored,choices) : new Dictionary<long,string>();
            PrepareRestoredDatabase(restored, choices, rebuildPreviews, partial ? work : _directory);
            try
            {
                if (new FolderManagerSelectionService(db).ConsolidateExistingRoots())
                    Checkpoint(restored);
            }
            catch (Exception ex) when (ex is DurablePackageRetryException or InvalidDataException)
            { PCasaDiagnostics.Write("Database.RestoreConsolidationDeferred",ex); }
            if (partial && !rebuildPreviews)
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
            var publication=PrepareSelectiveDestination(restored,work,progress,partial,detachedPaths);
            SqliteConnection.ClearAllPools();
            progress?.Report(new("Datenbank und Cache sicher austauschen"));
            progress?.Report(new("Bisherige Datenbank sichern"));
            SavePreRestoreDatabase();
            Publish(publication, replaceCache: true, settings: settings);
            progress?.Report(new("Wiederherstellung abgeschlossen"));
            return rebuildPreviews;
        }
        finally { DeleteWorkDir(work); }
    }

    private void RestoreSettingsOnly(string archivePath,SettingsSelection settings,
        IProgress<DatabaseMaintenanceOperationProgress>? progress)
    {
        var work=CreateWorkDir();
        try
        {
            using(var zip=ZipFile.OpenRead(archivePath))
            {
                VerifyArchive(zip);
                foreach(var file in SettingFiles.Where(f=>f.Selected(settings)))
                {
                    if(zip.GetEntry(file.Entry) is not { } entry)continue;
                    var staged=Path.Combine(work,file.Entry.Replace('/',Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
                    ExtractVerifiedEntry(entry,staged);VerifySettingsJson(staged);
                }
            }
            progress?.Report(new("Einstellungen wiederherstellen"));
            Publish(work,replaceCache:false,settings:settings,replaceCatalog:false);
        }
        finally{DeleteWorkDir(work);}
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

    private static Dictionary<long,string> ReadExcludedDerivationPaths(string catalog,IReadOnlyList<FolderChoice> choices)
    {
        using var db=OpenReadOnly(catalog);
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT a.id,i.canonical_path FROM derivation_assets a JOIN images i ON i.id=a.image_id
            WHERE i.folder_id IN (SELECT value FROM json_each($excluded));
            """;
        cmd.Parameters.AddWithValue("$excluded",JsonSerializer.Serialize(choices.Where(c=>!c.Include).Select(c=>c.Id)));
        var result=new Dictionary<long,string>();
        using var rows=cmd.ExecuteReader();
        while(rows.Read())result.Add(rows.GetInt64(0),rows.GetString(1));
        return result;
    }

    // The archive is a donor, never the replacement for unrelated live
    // roots. All modifications below are confined to an offline snapshot
    // of the destination; Publish is the only point that touches live data.
    private string PrepareSelectiveDestination(string incoming, string work,
        IProgress<DatabaseMaintenanceOperationProgress>? progress, bool partial, IReadOnlyDictionary<long,string> detachedPaths)
    {
        if (!File.Exists(_databasePath)) return work;
        List<FolderInfo> donor, existing;
        using (var read = OpenReadOnly(incoming)) donor = ReadRestoreFolders(read);
        using (var read = OpenReadOnly(_databasePath)) existing = ReadRestoreFolders(read);
        var replace = new List<FolderInfo>();
        foreach (var root in existing)
        {
            var covered = donor.Any(d => PathIsUnder(root.LocalPath,d.LocalPath) &&
                PathIsUnder(root.CanonicalPath,d.CanonicalPath));
            if (covered) { replace.Add(root); continue; }
            // Never remove a broader live root merely because one child
            // was selected. A conflicting alias is not proof of identity.
            if (donor.Any(d => PathIsUnder(root.LocalPath,d.LocalPath) ||
                PathIsUnder(d.LocalPath,root.LocalPath) ||
                PathIsUnder(root.CanonicalPath,d.CanonicalPath) ||
                PathIsUnder(d.CanonicalPath,root.CanonicalPath)))
                throw new InvalidDataException("Zielverzeichnis überschneidet sich mit einer nicht ausgewählten Katalogwurzel: "+root.LocalPath);
        }
        // Every existing root is selected for replacement: the ordinary
        // full-catalog publication preserves the archived identities.
        if (replace.Count == existing.Count) return work;
        progress?.Report(new("Ordnerzuordnung und Katalog vorbereiten"));
        var merged = Path.Combine(work,"destination");
        Directory.CreateDirectory(merged);
        var destination = Path.Combine(merged,CatalogName);
        using (var source = OpenReadOnly(_databasePath))
        using (var snapshot = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource=destination, Mode=SqliteOpenMode.ReadWriteCreate }.ToString()))
        {
            snapshot.Open();
            source.BackupDatabase(snapshot);
        }
        var target = new LocalDatabase(destination);
        target.Initialize();

        // Copy the destination cache verbatim. Each imported pack and
        // loose thumbnail receives an unused namespace, so equal file
        // names on the two machines cannot overwrite unrelated previews.
        var cacheNamespace = "restore-"+Guid.NewGuid().ToString("N");
        static void CopyTree(string from, string to)
        {
            if(!Directory.Exists(from))return;
            foreach(var file in Directory.EnumerateFiles(from,"*",SearchOption.AllDirectories))
            {
                var path=Path.Combine(to,Path.GetRelativePath(from,file));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.Copy(file,path);
            }
        }
        foreach(var name in new[]{"thumbnails","browse-cache"})
            CopyTree(Path.Combine(_directory,name),Path.Combine(merged,name));
        CopyTree(Path.Combine(work,"thumbnails"),Path.Combine(merged,"thumbnails",cacheNamespace));
        var donorPacks=Path.Combine(work,"browse-cache");
        if(Directory.Exists(donorPacks))
        {
            Directory.CreateDirectory(Path.Combine(merged,"browse-cache"));
            foreach(var file in Directory.EnumerateFiles(donorPacks))
                File.Copy(file,Path.Combine(merged,"browse-cache",cacheNamespace+"-"+Path.GetFileName(file)));
        }
        CopyTree(Path.Combine(work,"settings"),Path.Combine(merged,"settings"));

        // Relevant identities include named people whose ordinary tags
        // occur in restored images, not just recognized face observations.
        var tagged = new List<long>();
        using(var read=OpenReadOnly(incoming))
        {
            using var cmd=read.CreateCommand();
            cmd.CommandText="SELECT id,tag FROM face_people WHERE tag IS NOT NULL;";
            var people=new List<(long Id,string Tag)>();
            using(var rows=cmd.ExecuteReader())
                while(rows.Read())people.Add((rows.GetInt64(0),rows.GetString(1)));
            var membership=PersonRegister.ReadExactTagMembership(read,null,people.Select(p=>p.Tag),CancellationToken.None);
            tagged.AddRange(people.Where(p=>membership.TryGetValue(p.Tag,out var ids)&&ids.Count>0).Select(p=>p.Id));
        }
        using(var db=target.OpenConnection())
        {
            Sql(db,"PRAGMA foreign_keys=ON;");
            using(var attach=db.CreateCommand())
            {
                attach.CommandText="ATTACH DATABASE $file AS donor;";
                attach.Parameters.AddWithValue("$file",incoming);
                attach.ExecuteNonQuery();
            }
            using var tx=db.BeginTransaction();
            void Run(string statement)=>Sql(db,statement,tx);
            long Number(string statement)
            {
                using var cmd=db.CreateCommand();cmd.Transaction=tx;cmd.CommandText=statement;
                return Convert.ToInt64(cmd.ExecuteScalar());
            }
            // IDs must exceed even deleted historical IDs: outstanding
            // destination work must never mistake an imported photo for
            // an old one. Offsets are calculated before deleting anything.
            long Offset(string table,bool sequence=true)=>Number(
                "SELECT max(COALESCE((SELECT max(id) FROM main."+table+"),0),"+
                (sequence?"COALESCE((SELECT seq FROM main.sqlite_sequence WHERE name='"+table+"'),0)":"0")+")");
            var roots=Offset("monitored_folders");
            var folders=Offset("photo_folders");
            var images=Offset("images");
            var peopleOffset=Offset("face_people");
            var faces=Offset("face_observations");
            var assets=Offset("derivation_assets",false);
            Run("CREATE TEMP TABLE restore_excluded_paths(id INTEGER PRIMARY KEY,path TEXT NOT NULL);");
            using(var excluded=db.CreateCommand())
            {
                excluded.Transaction=tx;
                excluded.CommandText="INSERT INTO restore_excluded_paths VALUES($id,$path);";
                var id=excluded.Parameters.Add("$id",SqliteType.Integer);
                var path=excluded.Parameters.Add("$path",SqliteType.Text);
                foreach(var entry in detachedPaths)
                {
                    id.Value=entry.Key;path.Value=entry.Value;excluded.ExecuteNonQuery();
                }
            }
            if(replace.Count>0)
            {
                // A durable recipe can refer to several roots and original
                // writes. Do not silently drop it or retarget it to new IDs.
                if(HasTable(db,"scheduler_packages",tx)&&Number(
                    "SELECT count(*) FROM scheduler_packages WHERE state IN ('queued','running','deferred','paused');")>0 ||
                    Number("SELECT count(*) FROM file_transfer_intents;")>0 ||
                    Number("SELECT count(*) FROM folder_rename_intents;")>0)
                    throw new InvalidDataException("Vor dem Ersetzen vorhandener Verzeichnisse müssen offene Aufträge abgeschlossen werden.");
                foreach(var root in replace)
                {
                    using var cmd=db.CreateCommand();cmd.Transaction=tx;
                    cmd.CommandText="""
                        DELETE FROM original_write_failures WHERE image_id IN
                            (SELECT id FROM images WHERE folder_id=$id);
                        UPDATE scheduler_sources SET desired_present=0,generation=generation+1
                            WHERE canonical_path=$path COLLATE NOCASE;
                        DELETE FROM monitored_folders WHERE id=$id;
                        """;
                    cmd.Parameters.AddWithValue("$id",root.Id);
                    cmd.Parameters.AddWithValue("$path",root.CanonicalPath);
                    cmd.ExecuteNonQuery();
                }
            }

            // Transfer all current columns, but remap only the explicit
            // identity domains. A matching schema is mandatory, and all
            // constraints remain active (no INSERT OR REPLACE).
            void Import(string table,Dictionary<string,string>? substitutions=null,string where="")
            {
                using var cols=db.CreateCommand();cols.Transaction=tx;
                cols.CommandText="PRAGMA main.table_info("+table+");";
                var names=new List<string>();
                using(var rows=cols.ExecuteReader())while(rows.Read())names.Add(rows.GetString(1));
                var columns=string.Join(",",names.Select(n=>"\""+n+"\""));
                var expressions=string.Join(",",names.Select(n=>substitutions?.GetValueOrDefault(n)??("s.\""+n+"\"")));
                Run($"INSERT INTO main.{table}({columns}) SELECT {expressions} FROM donor.{table} s {where};");
            }
            Dictionary<string,string> Ids(params (string Name,long Offset)[] values)=>
                values.ToDictionary(v=>v.Name,v=>"s."+v.Name+"+"+v.Offset);
            var rootId=Ids(("monitored_folder_id",roots));
            var imageId=Ids(("image_id",images));
            var faceId=Ids(("face_id",faces));
            Import("monitored_folders",Ids(("id",roots),("initial_scan_queue_order",roots)));
            foreach(var table in new[]{"created_photo_directories","excluded_folders","included_folders","face_folder_rules"})
                Import(table,rootId);
            Import("photo_folders",Ids(("id",folders),("monitored_folder_id",roots)));
            // Keep the live derivation auto-binding trigger from attaching
            // unrelated detached endpoints to imported files by hash alone.
            // Recreate its exact original definition in the same transaction.
            string derivationTrigger;
            using(var cmd=db.CreateCommand())
            {
                cmd.Transaction=tx;cmd.CommandText="SELECT sql FROM sqlite_master WHERE type='trigger' AND name='derivation_image_insert';";
                derivationTrigger=(string)cmd.ExecuteScalar()!;
            }
            Run("DROP TRIGGER derivation_image_insert;");
            db.CreateFunction<string,string>("pcasa_import_thumb",value=>string.IsNullOrEmpty(value)?value:
                RehomeThumbnailPath(value,Path.Combine(_directory,"thumbnails",cacheNamespace)));
            db.CreateFunction<string,string>("pcasa_import_pack",value=>
                value==Path.GetFileName(value)?cacheNamespace+"-"+value:throw new InvalidDataException("Invalid pack filename."));
            var imageColumns=Ids(("id",images),("folder_id",roots),("photo_folder_id",folders));
            imageColumns["thumbnail_path"]="pcasa_import_thumb(s.thumbnail_path)";
            Import("images",imageColumns);
            // Stable virtual folder IDs survive cross-computer restores.
            // Retain destination definitions, importing only new identities.
            Run("""
                INSERT INTO main.virtual_folders(id,parent_id,name)
                SELECT s.id,s.parent_id,
                  CASE WHEN EXISTS(SELECT 1 FROM main.virtual_folders t
                      WHERE COALESCE(t.parent_id,'')=COALESCE(s.parent_id,'')
                      AND t.name=s.name COLLATE NOCASE)
                  THEN s.name||' ('||s.id||')' ELSE s.name END
                FROM donor.virtual_folders s
                WHERE NOT EXISTS(SELECT 1 FROM main.virtual_folders t WHERE t.id=s.id);
                """);
            Run($"INSERT OR IGNORE INTO main.virtual_folder_images(folder_id,image_id) SELECT folder_id,image_id+{images} FROM donor.virtual_folder_images;");
            Run("""
                INSERT OR IGNORE INTO main.virtual_folder_pending_images(folder_id,canonical_path,local_path,sha256)
                SELECT folder_id,canonical_path,local_path,sha256 FROM donor.virtual_folder_pending_images;
                """);
            VirtualFolderRepository.ResolvePendingPaths(db,tx);
            Run(derivationTrigger);
            Run("""
                INSERT OR IGNORE INTO main.pixel_hashes(source_sha256,pixel_sha256)
                SELECT p.source_sha256,p.pixel_sha256 FROM donor.pixel_hashes p
                WHERE EXISTS(SELECT 1 FROM donor.images i WHERE i.content_sha256=p.source_sha256);
                """);

            foreach(var table in new[]{"image_favorites","raw_gps_overrides","image_exif","image_tags",
                "metadata_hash_verification","face_manual_removals","face_analysis","face_manual_analysis",
                "face_explicit_reset_generation","face_generated_tags","face_manual_tags"})
                Import(table,imageId);
            var thumbnails=Ids(("image_id",images));
            thumbnails["pack_file"]="pcasa_import_pack(s.pack_file)";
            Import("thumbnail_entries",thumbnails);
            var favorites=Ids(("source_folder_id",folders));
            Import("favorite_folders",favorites);
            Import("favorite_folder_copies",favorites);

            Run("CREATE TEMP TABLE restore_people(old_id INTEGER PRIMARY KEY,new_id INTEGER NOT NULL);");
            Run("CREATE TEMP TABLE restore_tagged(id INTEGER PRIMARY KEY);");
            foreach(var id in tagged) Run("INSERT INTO restore_tagged VALUES("+id+");");
            Run($"""
                INSERT INTO restore_people
                SELECT p.id,COALESCE((SELECT q.id FROM main.face_people q WHERE q.tag_key=p.tag_key),p.id+{peopleOffset})
                FROM donor.face_people p
                WHERE {(partial?"0":"1")} OR p.id IN (SELECT person_id FROM donor.face_observations)
                    OR p.id IN (SELECT person_id FROM donor.face_rejected_assignments)
                    OR p.id IN (SELECT person_id FROM donor.face_person_portraits)
                    OR p.id IN (SELECT id FROM restore_tagged);
                """);
            var personMap="(SELECT new_id FROM restore_people WHERE old_id=s.person_id)";
            Import("face_people",new(){{"id","(SELECT new_id FROM restore_people WHERE old_id=s.id)"}},
                "WHERE s.id IN (SELECT old_id FROM restore_people) AND NOT EXISTS(SELECT 1 FROM main.face_people p WHERE p.id=(SELECT new_id FROM restore_people WHERE old_id=s.id))");
            var observations=Ids(("id",faces),("image_id",images));
            observations["person_id"]=personMap;
            Import("face_observations",observations);
            Import("face_vector_buckets",faceId);
            var rejected=Ids(("face_id",faces));rejected["person_id"]=personMap;
            Import("face_rejected_assignments",rejected);
            // Shared named people retain the destination's metadata. For
            // links, only a nonconflicting missing relationship is added.
            foreach(var table in new[]{"face_person_tag_opt_out","face_ignored_people","person_contact_data"})
                Import(table,new(){{"person_id",personMap}},
                    $"WHERE {personMap} IS NOT NULL AND {personMap}>={peopleOffset+1}");
            var portrait=Ids(("image_id",images));portrait["person_id"]=personMap;
            Import("face_person_portraits",portrait,
                $"WHERE {personMap} IS NOT NULL AND NOT EXISTS(SELECT 1 FROM main.face_person_portraits p WHERE p.person_id={personMap})");
            if(Number($"""
                SELECT count(*) FROM donor.face_external_links s JOIN main.face_external_links t
                ON t.provider=s.provider AND t.source_key=s.source_key
                WHERE {personMap} IS NOT NULL AND
                ((t.person_id={personMap} AND t.external_id<>s.external_id) OR
                 (t.person_id<>{personMap} AND t.external_id=s.external_id));
                """)>0)throw new InvalidDataException("Widersprüchliche Personenverknüpfungen im Zielkatalog und in der Sicherung.");
            Import("face_external_links",new(){{"person_id",personMap}},
                $"WHERE {personMap} IS NOT NULL AND NOT EXISTS(SELECT 1 FROM main.face_external_links p WHERE p.person_id={personMap} AND p.provider=s.provider AND p.source_key=s.source_key AND p.external_id=s.external_id)");

            // Both staged catalogs have the current portable-only schema.
            // A portable identity, never an old numeric publication ID or a
            // path alone, identifies the same endpoint across catalog domains.
            Run($"""
                CREATE TEMP TABLE restore_assets(old_id INTEGER PRIMARY KEY,new_id INTEGER NOT NULL UNIQUE,bind_id INTEGER);
                WITH RECURSIVE connected(id) AS (
                    SELECT id FROM donor.derivation_assets WHERE image_id IS NOT NULL OR {(partial?"0":"1")}
                    UNION
                    SELECT CASE WHEN d.source_asset_id=c.id THEN d.output_asset_id ELSE d.source_asset_id END
                    FROM donor.media_derivations d JOIN connected c ON d.source_asset_id=c.id OR d.output_asset_id=c.id
                ), candidates AS (
                    SELECT s.id,s.identity_key,
                        CASE WHEN s.image_id IS NOT NULL THEN s.image_id+{images}
                             ELSE existing.id END AS bind_id,
                        a.id AS previous_id,a.image_id AS previous_image
                    FROM donor.derivation_assets s JOIN connected c ON c.id=s.id
                    LEFT JOIN main.derivation_assets a ON a.identity_key=s.identity_key
                    LEFT JOIN restore_excluded_paths excluded ON excluded.id=s.id
                    LEFT JOIN main.images existing
                        ON existing.canonical_path=excluded.path COLLATE NOCASE
                        AND length(s.fingerprint)=32 AND s.fingerprint=existing.content_sha256
                )
                INSERT INTO restore_assets
                SELECT c.id,COALESCE(c.previous_id,c.id+{assets}),c.bind_id
                FROM candidates c
                WHERE (c.bind_id IS NULL OR c.previous_image IS NULL OR c.previous_image=c.bind_id)
                  AND (c.bind_id IS NULL OR NOT EXISTS(
                      SELECT 1 FROM main.derivation_assets a WHERE a.image_id=c.bind_id
                      AND a.identity_key<>c.identity_key));
                """);
            var assetMap="(SELECT new_id FROM restore_assets WHERE old_id=s.id)";
            var bindMap="(SELECT bind_id FROM restore_assets WHERE old_id=s.id)";
            Run("""
                UPDATE main.derivation_assets SET image_id=(
                    SELECT m.bind_id FROM restore_assets m WHERE m.new_id=derivation_assets.id)
                WHERE image_id IS NULL AND id IN (
                    SELECT new_id FROM restore_assets WHERE bind_id IS NOT NULL);
                """);
            // Refresh derived fingerprint only for the endpoint actually
            // restored; an excluded root's local record is not rewritten.
            var derivations=new Dictionary<string,string>{{"image_id",bindMap},{"id",assetMap}};
            Import("derivation_assets",derivations,$"WHERE {assetMap} IS NOT NULL AND NOT EXISTS(SELECT 1 FROM main.derivation_assets a WHERE a.id={assetMap})");
            Run("""
                UPDATE main.derivation_assets SET
                    panorama_result=COALESCE((SELECT s.panorama_result FROM donor.derivation_assets s JOIN restore_assets m ON m.old_id=s.id WHERE m.new_id=derivation_assets.id AND s.image_id IS NOT NULL),panorama_result),
                    fingerprint=COALESCE((SELECT i.content_sha256 FROM main.images i WHERE i.id=derivation_assets.image_id),fingerprint)
                WHERE id IN (SELECT new_id FROM restore_assets);
                """);
            // Selected results bring their authoritative cached relationships.
            // Detached donor results must not overwrite those of a live,
            // unselected result already present at the destination.
            Run("""
                DELETE FROM main.media_derivations WHERE output_asset_id IN (
                    SELECT m.new_id FROM restore_assets m JOIN donor.derivation_assets a ON a.id=m.old_id
                    WHERE a.image_id IS NOT NULL);
                """);
            var sourceAsset="(SELECT new_id FROM restore_assets WHERE old_id=s.source_asset_id)";
            var outputAsset="(SELECT new_id FROM restore_assets WHERE old_id=s.output_asset_id)";
            Import("media_derivations",new(){{"source_asset_id",sourceAsset},{"output_asset_id",outputAsset}},
                 $"WHERE {sourceAsset} IS NOT NULL AND {outputAsset} IS NOT NULL AND (EXISTS(SELECT 1 FROM donor.derivation_assets a WHERE a.id=s.output_asset_id AND a.image_id IS NOT NULL) OR EXISTS(SELECT 1 FROM main.derivation_assets a WHERE a.id={outputAsset} AND a.image_id IS NULL)) AND NOT EXISTS(SELECT 1 FROM main.media_derivations d WHERE d.source_asset_id={sourceAsset} AND d.output_asset_id={outputAsset} AND d.kind=s.kind)");
            // Imported roots have their own fresh scan generation. Other
            // scheduler and scan state remains exactly as in the target.
            Run("""
                INSERT INTO scheduler_sources(canonical_path,generation,scan_epoch,desired_present,updated_utc)
                SELECT canonical_path,1,0,1,strftime('%Y-%m-%dT%H:%M:%fZ','now') FROM donor.monitored_folders WHERE 1
                ON CONFLICT(canonical_path) DO UPDATE SET generation=scheduler_sources.generation+1,
                    scan_epoch=0,desired_present=1,updated_utc=excluded.updated_utc;
                """);
            if(Number("SELECT count(*) FROM pragma_foreign_key_check;")!=0)
                throw new InvalidDataException("Wiederhergestellter Katalog enthält ungültige Verknüpfungen.");
            tx.Commit();
        }
        SqliteConnection.ClearAllPools();
        Checkpoint(destination);
        return merged;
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
            ("created_photo_directories","local_path",false),
            ("favorite_folders","target_path",false),
            ("favorite_folders","custom_root",false)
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
            ("created_photo_directories","local_path"),
            ("favorite_folders","target_path"),
            ("favorite_folders","custom_root")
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

    // One verified database-only recovery snapshot on the catalog volume.
    // Keep the previous version until the replacement snapshot is complete.
    private void SavePreRestoreDatabase()
    {
        if(!File.Exists(_databasePath))return;
        var directory=Path.Combine(_directory,"restore-previous");
        Directory.CreateDirectory(directory);
        var saved=Path.Combine(directory,CatalogName);
        var staged=Path.Combine(directory,CatalogName+".new");
        try
        {
            foreach(var name in new[]{staged,staged+"-wal",staged+"-shm"})
                if(File.Exists(name))File.Delete(name);
            using(var source=OpenReadOnly(_databasePath))
            using(var target=new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource=staged,Mode=SqliteOpenMode.ReadWriteCreate,Pooling=false
            }.ToString()))
            {
                target.Open();
                source.BackupDatabase(target);
                Sql(target,"PRAGMA wal_checkpoint(TRUNCATE);");
                Sql(target,"PRAGMA journal_mode=DELETE;");
                VerifyIntegrity(target);
            }
            SqliteConnection.ClearAllPools();
            // The snapshot is self-contained, no WAL or SHM from live DB.
            File.Move(staged,saved,overwrite:true);
        }
        finally
        {
            foreach(var name in new[]{staged,staged+"-wal",staged+"-shm"})
                if(File.Exists(name))File.Delete(name);
        }
    }

    private void Publish(string preparedDir, bool replaceCache, SettingsSelection settings = default,bool replaceCatalog=true)
    {
        Directory.CreateDirectory(_directory);
        var settingsToInstall = new List<SettingFile>();
        // Prepare all selected settings before creating the rollback directory.
        foreach (var setting in SettingFiles.Where(file => file.Selected(settings)))
        {
            var prepared = Path.Combine(preparedDir, setting.Entry.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(prepared)) continue;
            var target = SettingsTarget(setting);
            if (Directory.Exists(target))
                throw new IOException("Einstellungsdatei ist ein Verzeichnis: " + setting.Name);
            if (setting.Properties(settings) is { } properties)
            {
                if (setting.Name == "carddav.json" && !File.Exists(target)) continue;
                var incoming = ReadSettingsObject(prepared);
                var local = File.Exists(target) ? ReadSettingsObject(target) : new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                bool changed = false;
                foreach (var property in properties)
                    if (incoming.TryGetValue(property, out var value)) { local[property] = value; changed = true; }
                if (!changed) continue;
                File.WriteAllText(prepared, JsonSerializer.Serialize(local));
            }
            settingsToInstall.Add(setting);
        }
        var rollback = CreateWorkDir();
        var names = !replaceCatalog?Array.Empty<string>():replaceCache
            ? new[] { CatalogName, CatalogName + "-wal", CatalogName + "-shm",
                "thumbnails", "browse-cache" }
            : new[] { CatalogName, CatalogName + "-wal", CatalogName + "-shm" };
        var files = names.Select(name => (
            Prepared: Path.Combine(preparedDir, name),
            Target: Path.Combine(_directory, name),
            Saved: Path.Combine(rollback, name),
            Install: !name.EndsWith("-wal", StringComparison.Ordinal) &&
                     !name.EndsWith("-shm", StringComparison.Ordinal))).ToList();

        foreach (var setting in settingsToInstall)
        {
            var relative = setting.Entry.Replace('/', Path.DirectorySeparatorChar);
            files.Add((Path.Combine(preparedDir, relative), SettingsTarget(setting),
                Path.Combine(rollback, relative), true));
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

    private sealed record ArchiveContents(Dictionary<long,string> Identities, bool HasGalleryPreviews);

    private static ArchiveContents VerifyArchive(ZipArchive zip)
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
            version.GetInt32() is not (1 or 2 or 3 or 4) ||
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
        var hasPreviews = names.Any(name => !name.EndsWith("/",StringComparison.Ordinal) &&
            (name.StartsWith("thumbnails/",StringComparison.Ordinal)||name.StartsWith("browse-cache/",StringComparison.Ordinal)));
        if(version.GetInt32()==4 &&
            (!json.RootElement.TryGetProperty("IncludesGalleryPreviews",out var included) ||
             included.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
             (!included.GetBoolean()&&hasPreviews)))
            throw new InvalidDataException("Nicht unterstütztes PCasa-Sicherungsformat.");
        var rootIdentities = json.RootElement.TryGetProperty("RootIdentities", out var identities) && version.GetInt32() >= 3
            ? identities.Deserialize<Dictionary<long,string>>() ?? throw new InvalidDataException("Ungültige Laufwerksidentitäten.")
            : new Dictionary<long,string>();
        return new(rootIdentities,hasPreviews);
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



