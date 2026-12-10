using System.IO;
using PCasa.App.Models;
using PCasa.App.Data;

namespace PCasa.App.Services;

public enum BackgroundFolderChangeKind
{
    ScanDirectory,
    ScanFile,
    RemovePath,
    RescanRoot,
    RecoverCache,
    // Controller identity only; the journal keeps individual file revisions.
    ScanFilePackage
}

// Stable persisted cause flags. Coalescing must not erase a still-pending
// reason. Legacy rows with no recorded provenance remain Unknown.
[Flags]
public enum AutomaticChangeOrigin
{
    None=0, Unknown=1, WatcherCreated=2, WatcherChanged=4, WatcherRenamed=8,
    InventoryNew=16, InventoryChanged=32, HashVerification=64, DecoderRetry=128,
    ExifSource=256, ExifCoordinates=512, Reinclude=1024, InventoryRemoved=2048, WatcherRemoved=4096, RemovalNotice=8192
}

public sealed record BackgroundFolderChange(
    long MonitoredFolderId,
    string Path,
    BackgroundFolderChangeKind Kind,
    bool Recursive,
    bool ForceExifRefresh = false)
{
    public string? DiagnosticReason {get;init;}
    public AutomaticChangeOrigin Origins {get;init;}
    public AutomaticChangeOrigin EffectiveOrigins
    {
        get
        {
            if(Origins!=AutomaticChangeOrigin.None)return Origins;
            var reason=DiagnosticReason??"";
            if(reason=="Watcher.Created")return AutomaticChangeOrigin.WatcherCreated;
            if(reason=="Watcher.Changed")return AutomaticChangeOrigin.WatcherChanged;
            if(reason=="Watcher.Renamed")return AutomaticChangeOrigin.WatcherRenamed;
            if(reason.StartsWith("Inventory.New;",StringComparison.Ordinal))return AutomaticChangeOrigin.InventoryNew;
            if(reason.StartsWith("Inventory.Difference;",StringComparison.Ordinal))
            {
                var result=AutomaticChangeOrigin.InventoryChanged;
                if(reason.Contains("HashVerification=True",StringComparison.Ordinal))result|=AutomaticChangeOrigin.HashVerification;
                if(reason.Contains("DecoderRetry=True",StringComparison.Ordinal))result|=AutomaticChangeOrigin.DecoderRetry;
                return result;
            }
            return AutomaticChangeOrigin.Unknown;
        }
    }
}

public sealed class BackgroundFolderMonitor : IDisposable
{
    private readonly Dictionary<long, WatcherState> _watchers = new();
    private readonly Func<string, FileSystemWatcher> _watcherFactory;
    private readonly SourceAvailabilityGate? _sources;
    private readonly LocalDatabase? _database;
    private bool _disposed;

    public BackgroundFolderMonitor(Func<string, FileSystemWatcher>? watcherFactory = null,
        SourceAvailabilityGate? sources = null, LocalDatabase? database = null)
    {
        // A single scheduler source gate is shared with Tag and scan work.
        // Tests can still inject a deterministic watcher factory.
        _watcherFactory = watcherFactory ?? (path => new FileSystemWatcher(path));
        _sources = sources;
        _database = database;
    }

    public event EventHandler<BackgroundFolderChange>? Changed;

    // This method probes disk/network paths and constructs FileSystemWatchers.
    // NEVER invoke it on WPF's UI thread. MainWindow runs it on a background
    // worker and publishes the resulting availability snapshot on Dispatcher.
    public IReadOnlyDictionary<long, bool> Refresh(
        IReadOnlyList<MonitoredFolder> folders,
        bool enabled)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!enabled)
        {
            Clear();
        }

        var desired = folders.Select(folder => folder.Id).ToHashSet();
        foreach (var existingId in _watchers.Keys
                     .Where(id => !desired.Contains(id))
                     .ToArray())
        {
            Remove(existingId);
        }

        var availability = new Dictionary<long, bool>(folders.Count);
        foreach (var folder in folders)
        {
            // Even a single Directory.Exists can block for seconds or longer
            // when an SMB server disappears. Only the background worker probes.
            bool reachable;
            try
            {
                var rootReady = _sources?.CanAccess(folder.LocalPath) ?? true;
                reachable = rootReady && Directory.Exists(folder.LocalPath);
                // A VPN may disappear AFTER a recent successful source probe.
                // Confirm one missing monitored directory against the root;
                // if the root is offline, every other folder on that drive
                // skips its own expensive Directory.Exists immediately.
                if (rootReady && !reachable && _sources is not null)
                    _sources.CheckAfterSourceError(folder.LocalPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                reachable = false;
            }

            availability[folder.Id] = reachable;

            if (!reachable)
            {
                Remove(folder.Id);
                continue;
            }

            if (!enabled)
            {
                continue;
            }

            if (_watchers.TryGetValue(folder.Id, out var existing) &&
                string.Equals(existing.Folder.LocalPath, folder.LocalPath,
                    StringComparison.OrdinalIgnoreCase) &&
                Volatile.Read(ref existing.Faulted) == 0)
            {
                continue;
            }
            // A faulted watcher must be replaced, but transient SMB/VPN
            // loss is NORMAL. Replacement must not start a full root scan.

            Remove(folder.Id);
            TryAdd(folder);
        }

        return availability;
    }

    private void TryAdd(MonitoredFolder folder)
    {
        try
        {
            var watcher = _watcherFactory(folder.LocalPath);
            watcher.IncludeSubdirectories = true;
            watcher.NotifyFilter = NotifyFilters.FileName |
                                   NotifyFilters.DirectoryName |
                                   NotifyFilters.LastWrite |
                                   NotifyFilters.Size |
                                   NotifyFilters.CreationTime;
            watcher.Filter = "*";
            watcher.InternalBufferSize = 64 * 1024;
            watcher.EnableRaisingEvents = false;

            var state = new WatcherState(folder, watcher);
            watcher.Created += (_, e) =>
                RunWatcherCallback(() => OnCreatedOrChanged(state, e.FullPath, created: true));
            watcher.Changed += (_, e) =>
                RunWatcherCallback(() => OnCreatedOrChanged(state, e.FullPath, created: false));
            watcher.Deleted += (_, e) =>
                RunWatcherCallback(() => OnDeleted(state, e.FullPath));
            watcher.Renamed += (_, e) =>
                RunWatcherCallback(() => OnRenamed(state, e));
            watcher.Error += (_, e) => RunWatcherCallback(() =>
            {
                // The callback may run on another thread during Refresh().
                // Do not mutate the watcher dictionary from this callback;
                // only mark this particular watcher for replacement.
                // Mark this handle unusable; the next ordinary monitor
                // refresh will reattach a watcher. No action, no log and,
                // critically, NO 7,000-file root inventory on failure.
                Interlocked.Exchange(ref state.Faulted, 1);
            });

            watcher.EnableRaisingEvents = true;
            _watchers[folder.Id] = state;
        }
        catch
        {
            // An unavailable network share must not prevent PCasa from running.
            // Refresh() will retry when the monitored-folder list is refreshed.
        }
    }

    private bool IsOwnMutation(string path) =>
        OriginalFileMutationReceipts.IsOwnedNotification(path) ||
        (_database is not null && OriginalFileMutationReceipts.IsConfirmedNotification(_database, path, notificationOnly:true));

    private void OnCreatedOrChanged(WatcherState state, string path, bool created)
    {
        if (_disposed)
        {
            return;
        }

        if(CatalogMediaFormats.IsInternalMetadataStagingPath(path)||FolderTreeCopyService.IsStagingPath(path))return;
        if (Directory.Exists(path))
        {
            if(!FolderScanner.IsInventoryDirectory(new DirectoryInfo(path)))return;
            if(_database is not null&&CatalogRenameService.IsPendingDirectoryMutation(_database,path))return;
            if (created)
            {
                Raise(new BackgroundFolderChange(
                    state.Folder.Id,
                    path,
                    BackgroundFolderChangeKind.ScanDirectory,
                    Recursive: true));
            }

            return;
        }

        if (!CatalogMediaFormats.IsSupported(path))
        {
            return;
        }
        // An acknowledged original mutation is already part of its parent
        // GPS/tag package, not a new independent scan request.
        if (IsOwnMutation(path))
        {
            PCasaDiagnostics.WriteMessage("Automatic.FileNotice",$"Origin=Watcher; Decision=OwnMutation; File={path}");
            return;
        }

        Raise(new BackgroundFolderChange(
            state.Folder.Id,
            path,
            BackgroundFolderChangeKind.ScanFile,
            Recursive: false,
            ForceExifRefresh: !created){DiagnosticReason=created?"Watcher.Created":"Watcher.Changed"});
    }

    // ExifTool and native writers delete temporary, unsupported files too.
    // Those never belonged to the photo catalog. An unsupported extension
    // can still be a directory name: retain catalogued directory removals.
    public static bool IsRelevantRemoval(LocalDatabase database, long rootId, string path)
    {
        if (CatalogMediaFormats.IsInternalMetadataStagingPath(path)) return false;
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var prefix = Path.EndsInDirectorySeparator(full) ? full : full + Path.DirectorySeparatorChar;
        cmd.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM images WHERE folder_id=$root AND local_path=$path COLLATE NOCASE
                UNION ALL
                SELECT 1 FROM photo_folders WHERE monitored_folder_id=$root
                  AND (local_path=$path COLLATE NOCASE OR
                       substr(local_path,1,length($prefix))=$prefix COLLATE NOCASE)
                UNION ALL
                SELECT 1 FROM created_photo_directories WHERE monitored_folder_id=$root
                  AND local_path=$path COLLATE NOCASE
                UNION ALL
                SELECT 1 FROM monitored_folders WHERE id=$root AND local_path=$path COLLATE NOCASE);
            """;
        cmd.Parameters.AddWithValue("$root", rootId);
        cmd.Parameters.AddWithValue("$path", full);
        cmd.Parameters.AddWithValue("$prefix", prefix);
        return Convert.ToInt32(cmd.ExecuteScalar()) != 0;
    }

    private void OnDeleted(WatcherState state, string path)
    {
        if (_disposed)
        {
            return;
        }
        // A native metadata writer may atomically replace the original.
        // Its temporary deletion is owned by the same durable package.
        if (CatalogMediaFormats.IsInternalMetadataStagingPath(path)||FolderTreeCopyService.IsStagingPath(path)||IsOwnMutation(path)) return;
        if (_database is not null && !CatalogMediaFormats.IsSupported(path)&&CatalogRenameService.IsPendingDirectoryMutation(_database,path))return;
        if (_database is not null && !IsRelevantRemoval(_database, state.Folder.Id, path)) return;

        Raise(new BackgroundFolderChange(
            state.Folder.Id,
            path,
            BackgroundFolderChangeKind.RemovePath,
            Recursive: false){Origins=AutomaticChangeOrigin.WatcherRemoved});

        // A deletion (including a directory) is already reconciled by the
        // targeted RemovePath request. Re-enumerating its entire parent here
        // caused thousands of unrelated images to be checked after ExifTool's
        // safe original-file replacement. The watcher also emits Created and
        // Changed for the resulting file, each handled by ScanFile.
    }

    private void OnRenamed(WatcherState state, RenamedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }
        // Metadata writers may rename a temporary file over the original.
        // Neither half of that replacement is a new source task.
        if (CatalogMediaFormats.IsInternalMetadataStagingPath(e.FullPath)||
            IsOwnMutation(e.FullPath)||FolderTreeCopyService.IsStagingPath(e.FullPath)||
            FolderTreeCopyService.IsStagingPath(e.OldFullPath)) return;
        if(_database is not null&&Directory.Exists(e.FullPath)&&
            CatalogRenameService.IsPendingDirectoryMutation(_database,e.OldFullPath,e.FullPath))return;
        // A receipt for the OLD name alone must not hide an external rename.

        if (!CatalogMediaFormats.IsInternalMetadataStagingPath(e.OldFullPath)&&
            (_database is null || IsRelevantRemoval(_database, state.Folder.Id, e.OldFullPath)))
            Raise(new BackgroundFolderChange(
                state.Folder.Id,
                e.OldFullPath,
                BackgroundFolderChangeKind.RemovePath,
                Recursive: false){Origins=AutomaticChangeOrigin.WatcherRemoved});

        if (Directory.Exists(e.FullPath))
        {
            if(!FolderScanner.IsInventoryDirectory(new DirectoryInfo(e.FullPath)))return;
            Raise(new BackgroundFolderChange(
                state.Folder.Id,
                e.FullPath,
                BackgroundFolderChangeKind.ScanDirectory,
                Recursive: true));
            return;
        }

        if (CatalogMediaFormats.IsSupported(e.FullPath))
        {
            // The destination FILE (not its parent) owns this inventory.
            // Its source metadata and packed thumbnail will be checked via
            // the same scanner path as an ordinary Changed/Created event.
            Raise(new BackgroundFolderChange(
                state.Folder.Id,
                e.FullPath,
                BackgroundFolderChangeKind.ScanFile,
                Recursive: false){DiagnosticReason="Watcher.Renamed"});
        }
    }

    private void RunWatcherCallback(Action callback)
    {
        if (_disposed) return;
        try
        {
            callback();
        }
        catch (Exception ex)
        {
            // A lost VPN share can raise events on background OS threads.
            // Never let a watcher exception become an unhandled process fault.
            PCasaDiagnostics.Write("FileSystemWatcher.Callback", ex);
        }
    }

    private void Raise(BackgroundFolderChange change)
    {
        if (!_disposed) Changed?.Invoke(this, change);
    }

    private void Remove(long folderId)
    {
        if (!_watchers.Remove(folderId, out var state))
        {
            return;
        }

        try
        {
            state.Watcher.EnableRaisingEvents = false;
            state.Watcher.Dispose();
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("FileSystemWatcher.Dispose", ex);
        }
    }

    private void Clear()
    {
        foreach (var folderId in _watchers.Keys.ToArray())
        {
            Remove(folderId);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Clear();
    }

    private sealed record WatcherState(MonitoredFolder Folder, FileSystemWatcher Watcher)
    {
        public int Faulted;
    }
}
