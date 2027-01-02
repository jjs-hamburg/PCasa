using System.IO;
using Microsoft.Data.Sqlite;
using PCasa.App.Data;
using PCasa.App.Models;

namespace PCasa.App.Services;

/// <summary>
/// A same-parent folder rename must keep the IDs of ALL existing images and
/// photo folders. Metadata, tags, embedded GPS and packed thumbnails are keyed
/// by image ID and therefore must not be recreated or reread.
/// </summary>
public sealed class CatalogRenameService(LocalDatabase database)
{
    private static bool Under(string path, string root) =>
        FolderExclusionRules.IsAtOrBelow(path, root);

    // Fence an existing scan BEFORE the directory changes on disk. A stale
    // scanner cannot commit images or prune missing files against its older
    // source generation while Windows is renaming the tree.
    public void InvalidateScans(string sourceDirectory)
    {
        using var admission = database.EnterCatalogWrite(manual:true);
        using var connection = database.OpenConnection();
        using var tx = connection.BeginTransaction();
        using var read = connection.CreateCommand();
        read.Transaction = tx;
        read.CommandText = "SELECT local_path, canonical_path FROM monitored_folders";
        var roots = new List<string>();
        using (var reader = read.ExecuteReader())
            while (reader.Read())
                if (Under(sourceDirectory, reader.GetString(0)) ||
                    Under(reader.GetString(0), sourceDirectory))
                    roots.Add(reader.GetString(1));
        foreach (var canonicalRoot in roots)
        {
            using var update = connection.CreateCommand();
            update.Transaction = tx;
            update.CommandText = """
                UPDATE scheduler_sources
                SET generation=generation+1, updated_utc=$now
                WHERE canonical_path=$canonical COLLATE NOCASE;
                """;
            update.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            update.Parameters.AddWithValue("$canonical", canonicalRoot);
            if (update.ExecuteNonQuery() != 1)
                throw new InvalidOperationException(
                    "Scanner source generation could not be fenced.");
        }
        tx.Commit();
    }

    public sealed record PendingRename(string Id, string Source, string Target,
        string CanonicalSource, string CanonicalTarget, bool CatalogApplied);

    /// <summary>
    /// Durable receipt precedes the physical Directory.Move. It is preserved
    /// until all path-dependent state (SQLite, Undo, appearance) is updated.
    /// If the process exits at any point, RecoverPendingRenames can distinguish
    /// an unexecuted operation from a moved directory and finish the latter.
    /// </summary>
    public void PrepareDirectoryRename(string operationId, string source,
        string target, string canonicalSource, string canonicalTarget)
    {
        InvalidateScans(source);
        if(operationId.StartsWith("folder:move:",StringComparison.Ordinal))InvalidateScans(target);
        using var admission = database.EnterCatalogWrite(manual:true);
        using var db = database.OpenConnection();
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT INTO folder_rename_intents
                (operation_id,source_path,target_path,canonical_source,
                 canonical_target,catalog_applied,created_utc)
            VALUES ($id,$source,$target,$cs,$ct,0,$now);
            """;
        command.Parameters.AddWithValue("$id", operationId);
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$target", target);
        command.Parameters.AddWithValue("$cs", canonicalSource);
        command.Parameters.AddWithValue("$ct", canonicalTarget);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    internal static bool IsPendingDirectoryMutation(LocalDatabase database,string path,string? target=null)
    {
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText=target is null?
            "SELECT EXISTS(SELECT 1 FROM folder_rename_intents WHERE source_path=$p COLLATE NOCASE OR target_path=$p COLLATE NOCASE)":
            "SELECT EXISTS(SELECT 1 FROM folder_rename_intents WHERE source_path=$p COLLATE NOCASE AND target_path=$t COLLATE NOCASE)";
        cmd.Parameters.AddWithValue("$p",path);
        if(target is not null)cmd.Parameters.AddWithValue("$t",target);
        return Convert.ToInt32(cmd.ExecuteScalar())!=0;
    }

    // The durable move recipe, not the legacy rename startup heuristic,
    // owns both endpoints until its catalog transaction is committed.
    public static bool HasUncommittedMove(LocalDatabase database,string path,string? exceptOperationId=null)
    {
        using var db=database.OpenConnection();
        return HasUncommittedMove(db,null,path,exceptOperationId);
    }

    internal static bool HasUncommittedMove(SqliteConnection db,SqliteTransaction? transaction,
        string path,string? exceptOperationId=null)
    {
        using var cmd=db.CreateCommand();cmd.Transaction=transaction;
        cmd.CommandText="SELECT source_path,target_path FROM folder_rename_intents WHERE catalog_applied=0 AND operation_id LIKE 'folder:move:%' AND ($except IS NULL OR operation_id<>$except)";
        cmd.Parameters.AddWithValue("$except",(object?)exceptOperationId??DBNull.Value);
        using var rows=cmd.ExecuteReader();
        while(rows.Read())
        {
            string source=rows.GetString(0),target=rows.GetString(1);
            if(Under(path,source)||Under(source,path)||Under(path,target)||Under(target,path))return true;
        }
        return false;
    }

    public IReadOnlyList<PendingRename> PendingRenames()
    {
        var result = new List<PendingRename>();
        using var db = database.OpenConnection();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT operation_id,source_path,target_path,canonical_source,
                   canonical_target,catalog_applied
            FROM folder_rename_intents ORDER BY created_utc,operation_id;
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(new PendingRename(reader.GetString(0), reader.GetString(1),
                reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetInt64(5) != 0));
        return result;
    }

    /// <summary>
    /// Do not guess when both paths exist or neither can be reached (NAS
    /// offline). Such intents remain durable and inspectable; startup must
    /// never erase the identity of an unverified rename.
    /// </summary>
    public (IReadOnlyList<PendingRename> Applied,
        IReadOnlyList<PendingRename> Unresolved) RecoverPendingRenames()
    {
        var applied = new List<PendingRename>();
        var unresolved = new List<PendingRename>();
        foreach (var receipt in PendingRenames())
        {
            if(receipt.Id.StartsWith("folder:move:",StringComparison.Ordinal))
            {
                // Both paths may exist during a verified cross-volume move.
                // Only its durable recipe can authorize completion/cleanup.
                unresolved.Add(receipt);continue;
            }
            try
            {
                var sourcePresence=SourceFilePresence.Probe(receipt.Source);
                var targetPresence=SourceFilePresence.Probe(receipt.Target);
                if (targetPresence==FilePresence.Present&&Directory.Exists(receipt.Target)&&
                    sourcePresence==FilePresence.ConfirmedMissing)
                {
                    if (!receipt.CatalogApplied)
                        RebaseDirectory(receipt.Source, receipt.Target,
                            receipt.CanonicalSource, receipt.CanonicalTarget,
                            receipt.Id);
                    applied.Add(receipt with { CatalogApplied = true });
                }
                else if (sourcePresence==FilePresence.Present&&Directory.Exists(receipt.Source)&&
                    targetPresence==FilePresence.ConfirmedMissing&&!receipt.CatalogApplied)
                {
                    // Power loss before Directory.Move, or a successful
                    // filesystem rollback after a failed database operation.
                    AbortDirectoryRename(receipt.Id);
                }
                else
                {
                    // Both paths present, both missing, or a previously
                    // committed rename apparently reverted outside PCasa.
                    unresolved.Add(receipt);
                }
            }
            catch (Exception ex) when (ex is IOException or
                UnauthorizedAccessException or SqliteException)
            {
                PCasaDiagnostics.Write("Rename.FolderRecovery", ex);
                unresolved.Add(receipt);
            }
        }
        return (applied, unresolved);
    }

    public void CompleteDirectoryRename(string operationId)
    {
        using var admission = database.EnterCatalogWrite(manual:true);
        using var db = database.OpenConnection();
        using var command = db.CreateCommand();
        command.CommandText = """
            DELETE FROM folder_rename_intents
            WHERE operation_id=$id AND catalog_applied=1;
            """;
        command.Parameters.AddWithValue("$id", operationId);
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException(
                "Completed folder rename receipt not found.");
    }

    public void AbortDirectoryRename(string operationId)
    {
        using var admission = database.EnterCatalogWrite(manual:true);
        using var db = database.OpenConnection();
        using var command = db.CreateCommand();
        command.CommandText = """
            DELETE FROM folder_rename_intents
            WHERE operation_id=$id AND catalog_applied=0;
            """;
        command.Parameters.AddWithValue("$id", operationId);
        command.ExecuteNonQuery();
    }

    public void RebaseDirectory(string sourcePath, string targetPath,
        string canonicalSource, string canonicalTarget,
        string? operationId = null,long? targetRootId=null,bool? movedRootIsNetwork=null,bool progressive=false)
    {
        using var admission = database.EnterCatalogWrite(manual:true);
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction();
        if(progressive)
        {
            // Per-file relocation has already created destination folder rows.
            // Remove only redundant EMPTY source rows; never discard images.
            using var duplicates=db.CreateCommand();duplicates.Transaction=tx;
            duplicates.CommandText="""
                DELETE FROM photo_folders AS old
                WHERE (old.canonical_path=$canonical COLLATE NOCASE OR substr(old.canonical_path,1,length($canonicalPrefix))=$canonicalPrefix COLLATE NOCASE)
                  AND NOT EXISTS (SELECT 1 FROM images WHERE photo_folder_id=old.id)
                  AND EXISTS (SELECT 1 FROM photo_folders AS dest WHERE dest.canonical_path=($canonicalTarget||substr(old.canonical_path,length($canonical)+1)) COLLATE NOCASE);
                DELETE FROM created_photo_directories AS old
                WHERE (old.local_path=$source COLLATE NOCASE OR substr(old.local_path,1,length($sourcePrefix))=$sourcePrefix COLLATE NOCASE)
                  AND EXISTS (SELECT 1 FROM created_photo_directories AS dest WHERE dest.local_path=($target||substr(old.local_path,length($source)+1)) COLLATE NOCASE AND dest.monitored_folder_id=$owner);
                """;
            duplicates.Parameters.AddWithValue("$canonical",canonicalSource);
            duplicates.Parameters.AddWithValue("$canonicalPrefix",canonicalSource+Path.DirectorySeparatorChar);
            duplicates.Parameters.AddWithValue("$canonicalTarget",canonicalTarget);
            duplicates.Parameters.AddWithValue("$source",sourcePath);
            duplicates.Parameters.AddWithValue("$sourcePrefix",sourcePath+Path.DirectorySeparatorChar);
            duplicates.Parameters.AddWithValue("$target",targetPath);
            duplicates.Parameters.AddWithValue("$owner",(object?)targetRootId??DBNull.Value);
            duplicates.ExecuteNonQuery();
        }
        ImageCatalogRepository.RebaseExifSource(db,tx,sourcePath,targetPath);
        // Path columns are rewritten in ONE SQLite transaction. Numeric IDs,
        // content fingerprints, original timestamps, thumbnail paths and
        // thumbnail_entries are unchanged. Prefixes include a slash boundary,
        // so moving C:\Album cannot affect C:\AlbumExtra.
        foreach (var (table, column, canonical) in new (string, string, bool)[]
        {
            ("images", "local_path", false),
            ("images", "canonical_path", true),
            ("photo_folders", "local_path", false),
            ("photo_folders", "canonical_path", true),
            ("favorite_folders", "target_path", false),
            ("favorite_folders", "custom_root", false),
            ("monitored_folders", "local_path", false),
            ("monitored_folders", "canonical_path", true),
            ("created_photo_directories", "local_path", false),
            ("excluded_folders", "local_path", false),
            ("included_folders", "local_path", false),
            ("face_folder_rules", "local_path", false),
            ("initial_scan_directories", "local_path", false),
            ("initial_scan_file_cursors", "local_directory", false),
            ("scan_resume_jobs", "scan_root", false),
            ("scan_resume_directories", "local_directory", false),
            ("scan_directory_first_pass", "local_directory", false),
            ("scan_directory_verified", "local_directory", false),
            ("original_write_failures", "file_path", false),
            ("file_transfer_intents", "source_path", false),
            ("file_transfer_intents", "destination_path", false),
            ("scheduler_sources", "canonical_path", true)
        })
        {
            // Table/column names are constants, never untrusted input.
            var previous = canonical ? canonicalSource : sourcePath;
            var replacement = canonical ? canonicalTarget : targetPath;
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = $"""
                UPDATE {table}
                SET {column} = $new || substr({column},length($old)+1)
                WHERE {column}=$old COLLATE NOCASE
                    OR substr({column},1,length($old)+1)
                       = ($old || $separator) COLLATE NOCASE;
                """;
            command.Parameters.AddWithValue("$old", previous);
            command.Parameters.AddWithValue("$new", replacement);
            command.Parameters.AddWithValue("$separator", Path.DirectorySeparatorChar.ToString());
            command.ExecuteNonQuery();
        }
        using (var folderName = db.CreateCommand())
        {
            folderName.Transaction = tx;
            folderName.CommandText = """
                UPDATE photo_folders SET display_name=$name
                WHERE local_path=$new COLLATE NOCASE;
                """;
            folderName.Parameters.AddWithValue("$new", targetPath);
            folderName.Parameters.AddWithValue("$name",
                Path.GetFileName(Path.TrimEndingDirectorySeparator(targetPath)));
            folderName.ExecuteNonQuery();
        }
        if(targetRootId is long newOwner)
        {
            // Path rewrites above retain all primary keys. Transfer ownership
            // of the moved rows in the same commit, not by rescanning them.
            foreach(var (table,ownerColumn,pathColumn) in new (string,string,string)[]
            {
                ("images","folder_id","local_path"),
                ("photo_folders","monitored_folder_id","local_path"),
                ("created_photo_directories","monitored_folder_id","local_path"),
                ("excluded_folders","monitored_folder_id","local_path"),
                ("included_folders","monitored_folder_id","local_path"),
                ("face_folder_rules","monitored_folder_id","local_path"),
                ("initial_scan_directories","monitored_folder_id","local_path"),
                ("initial_scan_file_cursors","monitored_folder_id","local_directory"),
                ("scan_directory_first_pass","monitored_folder_id","local_directory"),
                ("scan_directory_verified","monitored_folder_id","local_directory"),
                ("scan_resume_jobs","monitored_folder_id","scan_root")
            })
            {
                using var owner=db.CreateCommand();owner.Transaction=tx;
                owner.CommandText=$"""
                    UPDATE {table} SET {ownerColumn}=$owner
                    WHERE {pathColumn}=$path COLLATE NOCASE OR substr({pathColumn},1,length($prefix))=$prefix COLLATE NOCASE;
                    """;
                owner.Parameters.AddWithValue("$owner",newOwner);
                owner.Parameters.AddWithValue("$path",targetPath);
                owner.Parameters.AddWithValue("$prefix",targetPath+Path.DirectorySeparatorChar);
                owner.ExecuteNonQuery();
            }
            // Inventory receipts are tied to the old root generation and
            // cannot prove completeness at the new location. Keep image
            // identities, but let future ordinary inventory verify paths.
            using var stale=db.CreateCommand();stale.Transaction=tx;
            stale.CommandText="""
                DELETE FROM scan_resume_jobs WHERE scan_root=$old COLLATE NOCASE OR substr(scan_root,1,length($oldPrefix))=$oldPrefix COLLATE NOCASE OR scan_root=$new COLLATE NOCASE OR substr(scan_root,1,length($newPrefix))=$newPrefix COLLATE NOCASE;
                DELETE FROM scan_import_frontier WHERE monitored_folder_id=$owner OR monitored_folder_id IN(SELECT id FROM monitored_folders WHERE substr($old,1,length(local_path)+1)=(local_path||$sep) COLLATE NOCASE);
                DELETE FROM scan_review_frontier WHERE directory=$old COLLATE NOCASE OR substr(directory,1,length($oldPrefix))=$oldPrefix COLLATE NOCASE;
                """;
            stale.Parameters.AddWithValue("$owner",newOwner);
            stale.Parameters.AddWithValue("$old",sourcePath);stale.Parameters.AddWithValue("$new",targetPath);
            stale.Parameters.AddWithValue("$oldPrefix",sourcePath+Path.DirectorySeparatorChar);
            stale.Parameters.AddWithValue("$newPrefix",targetPath+Path.DirectorySeparatorChar);
            stale.Parameters.AddWithValue("$sep",Path.DirectorySeparatorChar.ToString());
            stale.ExecuteNonQuery();

        }
        // A same-owner rename changes paths just as a move does. Keep the
        // accepted revisions and exact-directory packages in the same commit
        // as the image and folder rows, even when ownership stays unchanged.
        RebaseAutomaticWork(db,tx,sourcePath,targetPath,targetRootId);
        if(movedRootIsNetwork is bool network)
        {
            using var location=db.CreateCommand();location.Transaction=tx;
            location.CommandText="UPDATE monitored_folders SET is_network=$network,server_sync_enabled=CASE WHEN $network=1 THEN server_sync_enabled ELSE 0 END WHERE local_path=$target COLLATE NOCASE";
            location.Parameters.AddWithValue("$network",network?1:0);
            location.Parameters.AddWithValue("$target",targetPath);location.ExecuteNonQuery();
        }
        FaceCatalogRepository.FolderPathsChanged(db,tx);
        // Mark the SQLite part complete IN THE SAME transaction as every
        // path rewrite. Recovery can then finish Undo / appearance without
        // mistakenly replaying a previously committed path change.
        if (operationId is not null)
        {
            using var receipt = db.CreateCommand();
            receipt.Transaction = tx;
            receipt.CommandText = """
                UPDATE folder_rename_intents SET catalog_applied=1
                WHERE operation_id=$id AND catalog_applied=0;
                """;
            receipt.Parameters.AddWithValue("$id", operationId);
            if (receipt.ExecuteNonQuery() != 1)
                throw new InvalidOperationException(
                    "Folder rename receipt disappeared before commit.");
        }
        // Reuse the same primary keys; only verified EXIF source paths
        // change. Tags, coordinates, overrides and thumbnail packs stay intact.
        tx.Commit();
    }

    private static void RebaseAutomaticWork(SqliteConnection db, SqliteTransaction tx,
        string source, string target, long? targetOwner)
    {
        var prefix=source+Path.DirectorySeparatorChar;
        var changes=new List<(string Key,long Root,string Path,int Kind,long Order,int Recursive,int Force,int Origins)>();
        using(var read=db.CreateCommand())
        {
            read.Transaction=tx;
            read.CommandText="""
                SELECT task_key,monitored_folder_id,local_path,kind,queue_order,
                    recursive,force_exif_refresh,origin_mask
                FROM automatic_change_jobs WHERE local_path=$old COLLATE NOCASE
                    OR substr(local_path,1,length($prefix))=$prefix COLLATE NOCASE
                """;
            read.Parameters.AddWithValue("$old",source);
            read.Parameters.AddWithValue("$prefix",prefix);
            using var rows=read.ExecuteReader();
            while(rows.Read())changes.Add((rows.GetString(0),rows.GetInt64(1),rows.GetString(2),
                rows.GetInt32(3),rows.GetInt64(4),rows.GetInt32(5),rows.GetInt32(6),rows.GetInt32(7)));
        }
        bool hasControls;
        using(var check=db.CreateCommand())
        {
            check.Transaction=tx;
            check.CommandText="SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='scheduler_task_order')";
            hasControls=Convert.ToInt32(check.ExecuteScalar())!=0;
        }
        foreach(var change in changes)
        {
            long owner=targetOwner??change.Root;
            string path=target+change.Path[source.Length..];
            string key=$"automatic:{owner}:{(BackgroundFolderChangeKind)change.Kind}:{path}";
            using var update=db.CreateCommand();update.Transaction=tx;
            update.Parameters.AddWithValue("$owner",owner);
            update.Parameters.AddWithValue("$path",path);
            update.Parameters.AddWithValue("$key",key);
            update.Parameters.AddWithValue("$old",change.Key);
            update.Parameters.AddWithValue("$revision",Guid.NewGuid().ToString("N"));
            update.Parameters.AddWithValue("$order",change.Order);
            update.Parameters.AddWithValue("$recursive",change.Recursive);
            update.Parameters.AddWithValue("$force",change.Force);
            update.Parameters.AddWithValue("$origins",change.Origins);
            // A watcher may already have accepted the same destination.
            // Merge its flags and oldest order; invalidate BOTH old revisions.
            update.CommandText="""
                UPDATE automatic_change_jobs SET recursive=MAX(recursive,$recursive),
                    force_exif_refresh=MAX(force_exif_refresh,$force),
                    origin_mask=origin_mask|$origins,revision=$revision
                WHERE task_key=$key AND task_key<>$old COLLATE NOCASE
                """;
            if(update.ExecuteNonQuery()>0)
            {
                update.CommandText="""
                    DELETE FROM automatic_change_jobs WHERE task_key=$old;
                    UPDATE automatic_change_jobs SET queue_order=MIN(queue_order,$order)
                    WHERE task_key=$key;
                    """;
            }
            else update.CommandText="""
                UPDATE automatic_change_jobs SET monitored_folder_id=$owner,local_path=$path,
                    task_key=$key,revision=$revision WHERE task_key=$old
                """;
            update.ExecuteNonQuery();
            if(hasControls) RebaseAutomaticControl(db,tx,change.Key,key);
        }

        // Preserve the durable package cursor even when source and target
        // have independently accepted members. They represent completed
        // revisions, not a count of the filesystem's current images.
        var progressRows=new List<(long Root,string Directory,int Completed,long Order)>();
        using(var read=db.CreateCommand())
        {
            read.Transaction=tx;
            read.CommandText="""
                SELECT monitored_folder_id,directory,completed,queue_order
                FROM automatic_file_package_progress WHERE directory=$old COLLATE NOCASE
                    OR substr(directory,1,length($prefix))=$prefix COLLATE NOCASE
                """;
            read.Parameters.AddWithValue("$old",source);
            read.Parameters.AddWithValue("$prefix",prefix);
            using var rows=read.ExecuteReader();
            while(rows.Read())progressRows.Add((rows.GetInt64(0),rows.GetString(1),rows.GetInt32(2),rows.GetInt64(3)));
        }
        foreach(var row in progressRows)
        {
            using var progress=db.CreateCommand();progress.Transaction=tx;
            progress.CommandText="""
                DELETE FROM automatic_file_package_progress WHERE monitored_folder_id=$from AND directory=$old COLLATE NOCASE;
                INSERT INTO automatic_file_package_progress(monitored_folder_id,directory,completed,queue_order)
                VALUES($owner,$new,$completed,$order)
                ON CONFLICT(monitored_folder_id,directory) DO UPDATE SET
                    completed=completed+excluded.completed,queue_order=MIN(queue_order,excluded.queue_order);
                """;
            progress.Parameters.AddWithValue("$from",row.Root);
            progress.Parameters.AddWithValue("$old",row.Directory);
            progress.Parameters.AddWithValue("$owner",targetOwner??row.Root);
            progress.Parameters.AddWithValue("$new",target+row.Directory[source.Length..]);
            progress.Parameters.AddWithValue("$completed",row.Completed);
            progress.Parameters.AddWithValue("$order",row.Order);
            progress.ExecuteNonQuery();
        }

        if(!hasControls)return;
        // Scheduler controls are stored under the directory package key,
        // not the child receipt. Do not migrate a parent package outside the
        // moved subtree, which may contain unrelated files.
        var packageKeys=new List<string>();
        using(var read=db.CreateCommand())
        {
            read.Transaction=tx;
            read.CommandText="SELECT task_key FROM scheduler_task_order WHERE task_key GLOB 'automatic:*:ScanFilePackage:*'";
            using var rows=read.ExecuteReader();
            while(rows.Read())packageKeys.Add(rows.GetString(0));
        }
        foreach(var old in packageKeys)
        {
            var parts=old.Split(':',4);
            if(parts.Length!=4||!long.TryParse(parts[1],out var owner)||!Under(parts[3],source))continue;
            var key=FolderRepository.FilePackageKey(targetOwner??owner,target+parts[3][source.Length..]);
            RebaseAutomaticControl(db,tx,old,key);
        }
    }

    private static void RebaseAutomaticControl(SqliteConnection db,SqliteTransaction tx,string old,string key)
    {
        if(string.Equals(old,key,StringComparison.Ordinal))return;
        using var move=db.CreateCommand();move.Transaction=tx;
        // Same collision policy as the legacy file-package migration:
        // keep the existing destination placement, and keep either hold.
        move.CommandText="""
            UPDATE scheduler_task_order SET paused=MAX(paused,
                COALESCE((SELECT paused FROM scheduler_task_order WHERE task_key=$old),0))
                WHERE task_key=$new;
            UPDATE scheduler_task_order SET task_key=$new
                WHERE task_key=$old AND NOT EXISTS(
                    SELECT 1 FROM scheduler_task_order WHERE task_key=$new);
            DELETE FROM scheduler_task_order WHERE task_key=$old;
            """;
        move.Parameters.AddWithValue("$old",old);
        move.Parameters.AddWithValue("$new",key);
        move.ExecuteNonQuery();
    }

    internal static void MarkMoveApplied(SqliteConnection db,SqliteTransaction tx,string key,string source)
    {
        using var receipt=db.CreateCommand();receipt.Transaction=tx;
        receipt.CommandText="UPDATE folder_rename_intents SET catalog_applied=1 WHERE operation_id=$key AND source_path=$source COLLATE NOCASE AND catalog_applied=0";
        receipt.Parameters.AddWithValue("$key",key);receipt.Parameters.AddWithValue("$source",source);
        if(receipt.ExecuteNonQuery()!=1)throw new IOException("Folder move receipt missing or changed.");
    }

    public void MarkPhysicalOnlyMoveApplied(string key,string source)
    {
        using var admission=database.EnterCatalogWrite(manual:true);
        using var db=database.OpenConnection();using var tx=db.BeginTransaction();
        MarkMoveApplied(db,tx,key,source);tx.Commit();
    }

    public static string CanonicalTarget(MonitoredFolder owner,
        string oldPath, string newPath)
    {
        if (string.Equals(owner.LocalPath, oldPath, StringComparison.OrdinalIgnoreCase))
        {
            // Renaming the monitored root itself changes the prefix the
            // scanner uses for this drive/share. UNC paths are preserved.
            return Path.Combine(Path.GetDirectoryName(owner.CanonicalPath)!,
                Path.GetFileName(Path.TrimEndingDirectorySeparator(newPath)));
        }
        return FolderScanner.ResolveCanonicalFullPath(owner, newPath);
    }
}
