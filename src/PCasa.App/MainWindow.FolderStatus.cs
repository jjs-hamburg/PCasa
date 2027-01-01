using System.IO;
using System.Windows.Controls;
using PCasa.App.Models;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private readonly FolderScanStatusTracker _folderScanStatuses = new();

    private HashSet<long> _rawFolderIds = new();
    private bool IsRawFolder(FolderTreeTag? tag)
        => tag?.PhotoFolderId is long id && _rawFolderIds.Contains(id);

    private void RefreshRawFolderMarkers(bool force=false)
    {
        var ids = _photoFolders.Where(folder=>folder.IsRawFolder).Select(folder=>folder.Id).ToHashSet();
        foreach(var (id,latest) in _liveFolderCountSummaries)
            if(latest?.IsRawFolder==true) ids.Add(id); else ids.Remove(id);
        if(!force && _rawFolderIds.SetEquals(ids)) return;
        _rawFolderIds=ids;
        foreach(var row in _folderTreeItems.Values.Concat(FlatFolderRows()))
            if(row.Tag is FolderTreeTag tag) tag.ShowRawBadge=_rawOutputOptions.ShowRawFolders&&IsRawFolder(tag);
    }

    private Dictionary<long,FavoriteRepository.Folder>? _favoriteColorDefinitions;
    private HashSet<string> _physicalFavoritePaths=new(StringComparer.OrdinalIgnoreCase);
    internal bool IsPhysicalFavoritePath(string path)
    {
        if(!ReferenceEquals(_favoriteColorDefinitions,_favoriteFolders))
        {
            _favoriteColorDefinitions=_favoriteFolders;
            _physicalFavoritePaths=_favoriteFolders.Values.Where(f=>f.Mode=="Physical"&&f.Created&&f.TargetPath is not null)
                .Select(f=>f.TargetPath!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        return _physicalFavoritePaths.Contains(path);
    }

    private FolderTreeTag CreateFolderTreeTag(string path, long? photoFolderId)
    {
        var tag = new FolderTreeTag(path, photoFolderId){IsConverted=IsConvertedVirtualFolder(path)||IsConvertedVirtualFolderRoot(path),IsFavorite=IsPhysicalFavoritePath(path)};
        tag.ShowRawBadge = _rawOutputOptions.ShowRawFolders && IsRawFolder(tag);
        ApplyFolderStatus(tag);

        var normalized = path.Replace('/', '\\').TrimEnd('\\');
        tag.HasPendingTagWrites = _pendingTagDirect.Contains(normalized);
        tag.HasPendingChildTagWrites = !tag.HasPendingTagWrites && _pendingTagAncestors.Contains(normalized);
        return tag;
    }

    private int _pendingTagDisplayVersion;
    private IReadOnlySet<string> _pendingTagDirect = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private IReadOnlySet<string> _pendingTagAncestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    private async Task RefreshPendingTagDotsAsync()
    {
        if (Dispatcher.HasShutdownStarted || FoldersTree is null) return;
        var version = ++_pendingTagDisplayVersion;
        IReadOnlyList<string> paths;
        try
        {
            paths = await _scheduler.RunAsync(
                "catalog:pending-tag-dots:" + version,
                SchedulerPriority.Interactive,
                token =>
                {
                    token.ThrowIfCancellationRequested();
                    // Both existing durable write sources contribute to one
                    // red dot; there is no additional persisted marker state.
                    var paths = new List<string>(
                        new ImageTagRepository(_database).PendingTagPaths());
                    using var db = _database.OpenConnection();
                    using var cmd = db.CreateCommand();
                    cmd.CommandText = """
                        SELECT DISTINCT i.local_path
                        FROM scheduler_packages p
                        JOIN json_each(p.payload_json, '$.ImageIds') image
                        JOIN images i ON i.id=CAST(image.value AS INTEGER)
                        WHERE p.package_type='gps-edit-v1'
                          AND p.state IN ('queued','running','deferred')
                          AND CAST(image.key AS INTEGER)>=p.completed_steps;
                        """;
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read()) paths.Add(reader.GetString(0));
                    return paths;
                },
                () => version == _pendingTagDisplayVersion,
                workKind: SchedulerWorkKind.CatalogRead);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { PCasaDiagnostics.Write("Tags.PendingDots", ex); return; }
        if (version != _pendingTagDisplayVersion || Dispatcher.HasShutdownStarted) return;
        // Red dots belong to FOLDER nodes. The one durable truth is the
        // tag intents and GPS journal steps; no independent marker state.
        // Build direct/ancestor lookups once instead of scanning all pending
        // paths for EVERY tree node (quadratic on large NAS trees).
        var direct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ancestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in paths)
        {
            var own = Path.GetDirectoryName(file.Replace('/', '\\'))?.TrimEnd('\\');
            if (string.IsNullOrWhiteSpace(own)) continue;
            direct.Add(own);
            var parent = Path.GetDirectoryName(own);
            while (!string.IsNullOrWhiteSpace(parent))
            {
                var normalized = parent.TrimEnd('\\');
                if (normalized.Length == 0 || !ancestors.Add(normalized))
                    break;
                parent = Path.GetDirectoryName(normalized);
            }
        }
        _pendingTagDirect = direct;
        _pendingTagAncestors = ancestors;
        foreach (var root in FoldersTree.Items.OfType<TreeViewItem>())
            SetPendingTagDot(root, direct, ancestors);
    }

    private static void SetPendingTagDot(TreeViewItem item,
        IReadOnlySet<string> direct, IReadOnlySet<string> ancestors)
    {
        if (item.Tag is FolderTreeTag folder)
        {
            var path = folder.FullPath.Replace('/', '\\').TrimEnd('\\');
            folder.HasPendingTagWrites = direct.Contains(path);
            folder.HasPendingChildTagWrites =
                !folder.HasPendingTagWrites && ancestors.Contains(path);
        }
        foreach (var child in item.Items.OfType<TreeViewItem>())
            SetPendingTagDot(child, direct, ancestors);
    }

    private void ApplyFolderStatusMode()
    {
        RefreshFolderStatusVisuals();
    }

    private void TrackFolderActivity(string path, string code, bool recursive = false)
    {
        try { _folderScanStatuses.Set(path, code, recursive); }
        catch (ArgumentException) { }
        catch (NotSupportedException) { }
    }

    private void ForgetFolderActivity(string path)
    {
        try
        {
            _folderScanStatuses.Forget(path);
            RefreshFolderStatusVisuals();
        }
        catch (ArgumentException) { }
        catch (NotSupportedException) { }
    }

    private void RefreshFolderStatusVisuals()
    {
        if (FoldersTree is null) return;
        foreach (var root in FoldersTree.Items.OfType<TreeViewItem>())
            RefreshFolderStatusVisuals(root);
    }

    private void RefreshFolderStatusVisuals(TreeViewItem item)
    {
        if (item.Tag is FolderTreeTag tag)
            ApplyFolderStatus(tag);
        foreach (var child in item.Items.OfType<TreeViewItem>())
            RefreshFolderStatusVisuals(child);
    }

    private void ApplyFolderStatus(FolderTreeTag tag)
    {
        if (_appearance.FolderStatusMode == "None")
        {
            tag.StatusCode = "None";
            tag.StatusDescription = "";
            return;
        }

        if (IsPathKnownOffline(tag.FullPath))
        {
            tag.StatusCode = "Offline";
            tag.StatusDescription = UiLanguage.T("SMB-Ordner derzeit nicht erreichbar. Der Katalog bleibt erhalten.");
            return;
        }

        FolderScanStatusTracker.State? tracked;
        try { tracked = _folderScanStatuses.Get(tag.FullPath); }
        catch (ArgumentException) { tracked = null; }
        catch (NotSupportedException) { tracked = null; }
        // Use the existing per-target receipts to aggregate structural
        // ancestors. A green child alone is not proof of a green parent.
        if (tracked is null)
        {
            var owner = DisplayedMonitoredRoot(tag.FullPath);
            if (owner is null || FolderExclusionRules.IsExcluded(tag.FullPath,
                DisplayedExcludedPaths(owner.Id), DisplayedIncludedPaths(owner.Id)))
                tracked = _folderScanStatuses.GetScope(
                    FolderExclusionRules.ManualScanTargets(tag.FullPath, _dropTargetProjection));
        }
        var state = tracked ?? default;
        var code = state.Code ?? "Unknown";
        if (_appearance.FolderStatusMode != "Always" && code is "Ready" or "Unknown")
            code = "None";

        tag.StatusCode = code;
        tag.StatusDescription = code switch
        {
            "Ready" => state.UpdatedUtc == DateTime.MinValue
                ? UiLanguage.T("Vollständiger Erstscan früher bestätigt (Katalog)")
                : UiLanguage.T("Bekannte Änderungen verarbeitet: ") + state.UpdatedUtc.ToLocalTime().ToString("g"),
            "Working" => UiLanguage.T("Ordner wird gerade aktualisiert"),
            "Pending" => UiLanguage.T("Aktualisierung steht aus"),
            "Failed" => UiLanguage.T("Letzte Aktualisierung fehlgeschlagen"),
            "Offline" => UiLanguage.T("Netzwerkverbindung derzeit unterbrochen"),
            "Unknown" => UiLanguage.T("Noch kein Prüfstatus aus dieser Sitzung vorhanden"),
            _ => ""
        };
    }
}
