using PCasa.App.Data;

namespace PCasa.App.Services;

// A watcher notice is an observation, not yet work. Only drop cases
// already proven irrelevant. An unknown observation is accepted; explicit
// repair intents, legacy notices and remote existence checks stay with
// the normal revision-safe reconciliation worker.
internal static class AutomaticChangeAdmission
{
    internal static bool IsMaintenanceOnly(AutomaticChangeOrigin origins)
    {
        const AutomaticChangeOrigin maintenance=AutomaticChangeOrigin.ExifSource|
            AutomaticChangeOrigin.ExifCoordinates|AutomaticChangeOrigin.HashVerification|
            AutomaticChangeOrigin.DecoderRetry;
        return origins!=AutomaticChangeOrigin.None&&(origins&~maintenance)==0;
    }

    internal static string? ObsoleteReason(LocalDatabase database,BackgroundFolderChange change)
    {
        if(CatalogMediaFormats.IsInternalMetadataStagingPath(change.Path)||
            FolderTreeCopyService.IsStagingPath(change.Path))
            return "InternalStaging";
        if(change.ForceExifRefresh)return null;
        var origin=change.EffectiveOrigins;
        if(change.Kind==BackgroundFolderChangeKind.ScanDirectory&&
            (origin is AutomaticChangeOrigin.WatcherCreated or AutomaticChangeOrigin.WatcherRenamed)&&
            IsFixedLocal(change.Path)&&SourceFilePresence.Probe(change.Path)==FilePresence.ConfirmedMissing&&
            !IsRelevantRemoval(database,change.MonitoredFolderId,change.Path))
            return "TransientDirectoryGone";
        if(change.Recursive)return null;
        if(change.Kind==BackgroundFolderChangeKind.RemovePath&&origin==AutomaticChangeOrigin.WatcherRemoved)
        {
            if(!IsRelevantRemoval(database,change.MonitoredFolderId,change.Path))
                return "NoCatalogRemoval";
            if(IsFixedLocal(change.Path)&&SourceFilePresence.Probe(change.Path)==FilePresence.Present)
                return "PathPresent";
        }
        if(change.Kind==BackgroundFolderChangeKind.ScanFile&&origin==AutomaticChangeOrigin.WatcherCreated&&
            IsFixedLocal(change.Path)&&SourceFilePresence.Probe(change.Path)==FilePresence.ConfirmedMissing&&
            !IsRelevantRemoval(database,change.MonitoredFolderId,change.Path))
            return "TransientCreationGone";
        return null;
    }

    private static bool IsFixedLocal(string path)
    {
        // Do not probe a remote source just to decide whether to enqueue.
        var root=Path.GetPathRoot(path);
        return !string.IsNullOrEmpty(root)&&!root.StartsWith(@"\\",StringComparison.Ordinal)&&
            new DriveInfo(root).DriveType==DriveType.Fixed;
    }

    internal static bool IsRelevantRemoval(LocalDatabase database, long rootId, string path)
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
}
