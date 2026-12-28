using System.IO;
using Microsoft.Data.Sqlite;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App.Data;

public sealed class FolderRepository
{
    private readonly LocalDatabase _database;

    public FolderRepository(LocalDatabase database)
    {
        _database = database;
    }

    public IReadOnlyList<MonitoredFolder> GetAll()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, local_path, canonical_path, is_network, server_sync_enabled
            FROM monitored_folders
            ORDER BY local_path COLLATE NOCASE;
            """;

        using var reader = command.ExecuteReader();
        var result = new List<MonitoredFolder>();

        while (reader.Read())
        {
            result.Add(new MonitoredFolder
            {
                Id = reader.GetInt64(0),
                LocalPath = reader.GetString(1),
                CanonicalPath = reader.GetString(2),
                IsNetwork = reader.GetBoolean(3),
                ServerSyncEnabled = reader.GetBoolean(4)
            });
        }

        return result;
    }

    // File creation and durable folder-tree registration are one scheduled
    // operation. A client restart must not erase an empty NAS directory from
    // the tree merely because no image has been indexed there yet.
    public void RegisterCreatedDirectory(long monitoredFolderId, string localPath)
    {
        using var admission=_database.EnterCatalogWrite(manual:true);
        using var db = _database.OpenConnection();
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT INTO created_photo_directories
                (monitored_folder_id, local_path, created_utc)
            VALUES ($id, $path, $now)
            ON CONFLICT(monitored_folder_id,local_path) DO UPDATE SET
                created_utc=excluded.created_utc;
            """;
        command.Parameters.AddWithValue("$id", monitoredFolderId);
        command.Parameters.AddWithValue("$path", FolderExclusionRules.Normalize(localPath));
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    // Read on the scheduler catalog lane, then publish into the UI's
    // already-existing folder-tree snapshot. Never probe SMB from WPF.
    public IReadOnlyList<string> GetCreatedDirectories()
    {
        using var db = _database.OpenConnection();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT c.monitored_folder_id, c.local_path
            FROM created_photo_directories c
            JOIN monitored_folders m ON m.id = c.monitored_folder_id
            ORDER BY c.local_path COLLATE NOCASE;
            """;
        var rows = new List<(long RootId, string Path)>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) rows.Add((reader.GetInt64(0), reader.GetString(1)));
        var rules = rows.Select(row => row.RootId).Distinct().ToDictionary(
            id => id, id => (Excluded: GetExcludedPaths(id),
                           Included: GetIncludedPaths(id)));
        return rows.Where(row =>
            !FolderExclusionRules.IsExcluded(row.Path,
                rules[row.RootId].Excluded, rules[row.RootId].Included))
            .Select(row => row.Path).ToArray();
    }

    // The file system owns existence. A directory made through PCasa is
    // only a persistent tree projection while it actually exists. An
    // authoritative, successful manual inventory may prune absent paths.
    // Do NOT prune an unavailable NAS root: the user could simply be offline.
    // Disk probes remain in the scheduler's source worker, never in WPF.
    public IReadOnlyList<string> PruneMissingCreatedDirectories(
        long monitoredFolderId, string scannedDirectory,
        CancellationToken cancellationToken = default, string? restrictToSubtree = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(scannedDirectory))
            return Array.Empty<string>();

        var candidates = new List<(string Path, string Registration)>();
        using (var db = _database.OpenConnection())
        using (var read = db.CreateCommand())
        {
            read.CommandText = """
                SELECT local_path,created_utc FROM created_photo_directories
                WHERE monitored_folder_id = $owner;
                """;
            read.Parameters.AddWithValue("$owner", monitoredFolderId);
            using var reader = read.ExecuteReader();
            while (reader.Read()) candidates.Add((reader.GetString(0), reader.GetString(1)));
        }

        // All source evidence is collected BEFORE entering SQLite admission.
        // Unknown/denied/offline paths are never evidence of deletion.
        var missing = new List<(string Path, string Registration)>();
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FolderExclusionRules.IsAtOrBelow(candidate.Path, scannedDirectory) &&
                (restrictToSubtree is null||FolderExclusionRules.IsAtOrBelow(candidate.Path,restrictToSubtree)) &&
                SourceFilePresence.ProbeWithinRoot(candidate.Path, scannedDirectory)
                    == FilePresence.ConfirmedMissing)
                missing.Add(candidate);
        }
        if (missing.Count == 0) return Array.Empty<string>();

        // Recheck the negative evidence without holding the writer gate.
        var confirmed = new List<(string Path, string Registration)>();
        foreach (var candidate in missing)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (SourceFilePresence.ProbeWithinRoot(candidate.Path, scannedDirectory)
                == FilePresence.ConfirmedMissing)
                confirmed.Add(candidate);
        }
        if (confirmed.Count == 0) return Array.Empty<string>();

        var removed = new List<string>();
        using (var admission = _database.EnterCatalogWrite(manual:true, token:cancellationToken))
        using (var db = _database.OpenConnection())
        using (var transaction = db.BeginTransaction())
        using (var remove = db.CreateCommand())
        {
            remove.Transaction = transaction;
            remove.CommandText = """
                DELETE FROM created_photo_directories
                WHERE monitored_folder_id = $owner
                  AND local_path = $path COLLATE NOCASE
                  AND created_utc = $registration;
                """;
            remove.Parameters.AddWithValue("$owner", monitoredFolderId);
            var pathParam = remove.Parameters.Add("$path", SqliteType.Text);
            var registrationParam = remove.Parameters.Add("$registration", SqliteType.Text);
            foreach (var candidate in confirmed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                pathParam.Value = candidate.Path;
                registrationParam.Value = candidate.Registration;
                // A fresh PCasa registration supersedes stale absence evidence.
                if (remove.ExecuteNonQuery() != 0) removed.Add(candidate.Path);
            }
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
        }
        return removed;
    }

    public void Add(string path)
    {
        var classification = PathClassifier.Classify(path);

        using var admission = _database.EnterCatalogWrite(manual:true);
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT OR IGNORE INTO monitored_folders
                (local_path, canonical_path, is_network, server_sync_enabled,
                 created_utc, initial_scan_pending)
            VALUES
                ($localPath, $canonicalPath, $isNetwork, 0, $createdUtc, 1);
            """;
        command.Parameters.AddWithValue("$localPath", classification.LocalPath);
        command.Parameters.AddWithValue("$canonicalPath", classification.CanonicalPath);
        command.Parameters.AddWithValue("$isNetwork", classification.IsNetwork ? 1 : 0);
        command.Parameters.AddWithValue("$createdUtc", DateTime.UtcNow.ToString("O"));
        var inserted = command.ExecuteNonQuery();
        if (inserted > 0)
        {
            // Source identity is independent of the replaceable monitored-folder ID.
            // Only an actual new inclusion advances the durable generation.
            using var source = connection.CreateCommand();
            source.Transaction = transaction;
            source.CommandText = """
                INSERT INTO scheduler_sources
                    (canonical_path, generation, desired_present, updated_utc)
                VALUES ($path, 1, 1, $now)
                ON CONFLICT(canonical_path) DO UPDATE SET
                    generation = generation + 1,
                    desired_present = 1,
                    updated_utc = excluded.updated_utc;
                """;
            source.Parameters.AddWithValue("$path", classification.CanonicalPath);
            source.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            source.ExecuteNonQuery();
        }
        // Only genuinely NEW monitored roots start an import. The INSERT
        // above already establishes its one pending marker. Selecting an
        // existing root must never reopen a completed import or unpause a
        // partially completed one. An explicit refresh uses the scan path.
        // A new root is a user request, so allocate its LIFO acceptance
        // rank from the same sequence as manually submitted packages.
        // Both the source marker and queue position commit atomically.
        if (inserted > 0)
        {
            using var rank = connection.CreateCommand();
            rank.Transaction = transaction;
            rank.CommandText = """
                UPDATE monitored_folders
                   SET initial_scan_queue_order=$accepted
                 WHERE local_path=$path COLLATE NOCASE;
                """;
            rank.Parameters.AddWithValue("$accepted",
                LocalDatabase.NextSchedulerAcceptanceSequence(connection, transaction));
            rank.Parameters.AddWithValue("$path", classification.LocalPath);
            rank.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    // Import state is independent of every scheduler job identity.
    public sealed record FolderImportState(long FolderId, int CataloguedCount,
        bool InitialImportComplete, long LastCheckSequence);

    public FolderImportState? GetFolderImportState(long folderId)
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT m.id, (SELECT COUNT(*) FROM images i WHERE i.folder_id=m.id),
                   m.initial_scan_pending=0, m.last_check_sequence
              FROM monitored_folders m WHERE m.id=$id;
            """;
        cmd.Parameters.AddWithValue("$id", folderId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? new FolderImportState(reader.GetInt64(0),
            reader.GetInt32(1), reader.GetBoolean(2), reader.GetInt64(3)) : null;
    }

    public int CountCataloguedInDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) ||
            !Path.IsPathFullyQualified(directory)) return 0;
        var prefix = Path.TrimEndingDirectorySeparator(
            CatalogPathPolicy.NormalizeSeparators(Path.GetFullPath(directory)));
        if (!prefix.EndsWith(Path.DirectorySeparatorChar)) prefix += Path.DirectorySeparatorChar;
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*) FROM images
             WHERE local_path LIKE $pattern ESCAPE '!';
            """;
        cmd.Parameters.AddWithValue("$pattern",
            prefix.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_") + "%");
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public sealed record PendingFirstImport(long FolderId, string Directory,
        long QueueOrder, bool Paused, int CataloguedCount = 0);

    public IReadOnlyList<PendingFirstImport> GetPendingFirstImportQueue(bool includeTransferOwned = false)
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT m.id,m.local_path,
                   CASE WHEN m.initial_scan_queue_order >= 1000000000000
                        THEN -m.initial_scan_queue_order
                        WHEN m.initial_scan_queue_order > 0
                        THEN m.initial_scan_queue_order ELSE m.id END,
                   m.initial_scan_paused,
                   (SELECT COUNT(*) FROM images i WHERE i.folder_id=m.id)
              FROM monitored_folders m
              JOIN scheduler_sources s ON s.canonical_path=m.canonical_path
             WHERE m.initial_scan_pending=1 AND m.initial_scan_deleted=0
               AND s.desired_present=1
            """;
        // Registration retains the first-import recovery marker, but its
        // new obligation belongs to the existing copy recipe until that
        // recipe completes or is explicitly discarded. A pre-existing
        // pending ancestor import is never taken over.
        if (!includeTransferOwned)
        {
            using var schema = db.CreateCommand();
            schema.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='scheduler_packages')";
            if (Convert.ToInt32(schema.ExecuteScalar()) != 0)
                cmd.CommandText += """
                     AND NOT EXISTS (
                         SELECT 1 FROM scheduler_packages p
                          WHERE p.package_type='folder-copy-v2'
                            AND p.state IN ('queued','running','deferred','paused')
                            AND json_extract(p.payload_json,'$.AcknowledgeRegistrationImport')=1
                            AND (json_extract(p.payload_json,'$.RegisteredGeneration') IS NULL OR
                                 json_extract(p.payload_json,'$.RegisteredGeneration')=s.generation)
                            AND (json_extract(p.payload_json,'$.RegisteredOwnerId')=m.id OR
                                 (json_extract(p.payload_json,'$.RegisteredOwnerId') IS NULL AND
                                  json_extract(p.payload_json,'$.Target')=m.local_path COLLATE NOCASE))
                     )
                     AND NOT EXISTS (
                         SELECT 1 FROM scheduler_packages p
                         LEFT JOIN scan_resume_jobs j ON j.scan_key=p.package_key
                          WHERE p.package_type='manual-folder-scan-v1'
                            AND p.state IN ('queued','running','deferred','paused')
                            AND CASE WHEN json_valid(p.payload_json) THEN
                                json_extract(p.payload_json,'$.MonitoredRootId')=m.id
                                AND json_extract(p.payload_json,'$.AcknowledgeTargetedPending')=1
                                AND COALESCE(json_extract(p.payload_json,'$.RequirePendingInitialImport'),0)=0
                                AND rtrim(replace(json_extract(p.payload_json,'$.Directory'),char(92),'/'),'/')
                                    =rtrim(replace(m.local_path,char(92),'/'),'/') COLLATE NOCASE
                                ELSE 0 END
                            AND (j.scan_key IS NULL OR (j.monitored_folder_id=m.id AND j.source_generation=s.generation))
                     )
                    """;
        }
        cmd.CommandText += " ORDER BY 3 ASC,m.id ASC;";
        var pending = new List<PendingFirstImport>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            pending.Add(new PendingFirstImport(reader.GetInt64(0),
                reader.GetString(1), reader.GetInt64(2),
                reader.GetInt64(3) != 0, reader.GetInt32(4)));
        return pending;
    }

    // The initial-import pump reads the SAME persistent dispatch order
    // that Taskmanager changes. Completed roots disappear when their
    // initial_scan_pending flag is acknowledged by the scanner.
    public IReadOnlyList<MonitoredFolder> GetPendingInitialScans()
    {
        var byId = GetAll().ToDictionary(folder => folder.Id);
        return GetPendingFirstImportQueue(includeTransferOwned: true)
            .Where(row => !row.Paused && byId.ContainsKey(row.FolderId))
            .Select(row => byId[row.FolderId])
            .ToArray();
    }

    // A held first-import remains pending and retains every committed
    // file receipt. It is visible in Taskmanager until the user resumes it;
    // future process starts must not silently restart an explicitly held job.
    // Only invoked during application startup, not when a repository or
    // maintenance connection is opened in the current session.
    public void ReleaseStartupImportPauses()
    {
        using var admission = _database.EnterCatalogWrite();
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE monitored_folders SET initial_scan_paused=0
             WHERE initial_scan_pending=1 AND initial_scan_paused=1
               AND initial_scan_deleted=0;
            """;
        cmd.ExecuteNonQuery();
    }

    public bool SetPendingFirstImportPaused(long folderId, bool paused)
    {
        using var admission = _database.EnterCatalogWrite(manual:true);
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE monitored_folders SET initial_scan_paused=$paused
             WHERE id=$id AND initial_scan_pending=1
               AND initial_scan_deleted=0;
            """;
        cmd.Parameters.AddWithValue("$id", folderId);
        cmd.Parameters.AddWithValue("$paused", paused ? 1 : 0);
        return cmd.ExecuteNonQuery() == 1;
    }

    // Remove this import from the task queue without claiming the first
    // import finished. The incomplete source state survives permanently,
    // while a durable deleted marker suppresses automatic redispatch.
    // Catalog images, thumbnails and confirmed file cursors are untouched.
    public bool DeletePendingFirstImport(long folderId)
    {
        using var admission = _database.EnterCatalogWrite(manual:true);
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE monitored_folders
               SET initial_scan_deleted=1, initial_scan_paused=0
             WHERE id=$id AND initial_scan_pending=1
               AND initial_scan_deleted=0
               AND EXISTS (
                   SELECT 1 FROM scheduler_sources s
                    WHERE s.canonical_path=monitored_folders.canonical_path
                      AND s.desired_present=1);
            """;
        cmd.Parameters.AddWithValue("$id", folderId);
        return cmd.ExecuteNonQuery() == 1;
    }

    // Queue membership is not proof of completed inventory. A deleted or
    // paused first import still has its durable incomplete marker.
    public HashSet<long> GetCompletedInitialImportRootIds()
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id FROM monitored_folders WHERE initial_scan_pending=0;";
        using var reader = cmd.ExecuteReader();
        var ids = new HashSet<long>();
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        return ids;
    }

    public string? GetPendingInitialImportPath(long folderId)
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT m.local_path FROM monitored_folders m
            JOIN scheduler_sources s ON s.canonical_path=m.canonical_path
            WHERE m.id=$id AND m.initial_scan_pending=1 AND m.initial_scan_deleted=0
              AND s.desired_present=1;
            """;
        cmd.Parameters.AddWithValue("$id", folderId);
        return cmd.ExecuteScalar() as string;
    }

    // A manually requested complete root scan can continue and acknowledge
    // the same import even after its automatic task has been deleted.
    // Task-list visibility and completion state are different properties.
    public bool HasIncompleteImport(long folderId)
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM monitored_folders m
                JOIN scheduler_sources s ON s.canonical_path=m.canonical_path
                WHERE m.id=$id AND m.initial_scan_pending=1
                  AND s.desired_present=1);
            """;
        cmd.Parameters.AddWithValue("$id", folderId);
        return Convert.ToInt64(cmd.ExecuteScalar()) != 0;
    }

    public bool MovePendingFirstImport(long folderId, long targetFolderId)
    {
        if (folderId == targetFolderId) return false;
        using var admission = _database.EnterCatalogWrite(manual:true);
        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        var ordered = new List<long>();
        using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT m.id FROM monitored_folders m
                JOIN scheduler_sources s ON s.canonical_path=m.canonical_path
                WHERE m.initial_scan_pending=1
                  AND m.initial_scan_deleted=0 AND s.desired_present=1
                ORDER BY CASE WHEN m.initial_scan_queue_order>=1000000000000
                         THEN -m.initial_scan_queue_order
                         WHEN m.initial_scan_queue_order>0
                         THEN m.initial_scan_queue_order ELSE m.id END ASC,m.id ASC;
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) ordered.Add(reader.GetInt64(0));
        }
        var oldIndex = ordered.IndexOf(folderId);
        var newIndex = ordered.IndexOf(targetFolderId);
        if (oldIndex < 0 || newIndex < 0) return false;
        ordered.RemoveAt(oldIndex);
        ordered.Insert(newIndex, folderId);
        using var update = db.CreateCommand();
        update.Transaction = tx;
        update.CommandText = """
            UPDATE monitored_folders SET initial_scan_queue_order=$rank
             WHERE id=$id AND initial_scan_pending=1;
            """;
        var idParam = update.Parameters.Add("$id", SqliteType.Integer);
        var rankParam = update.Parameters.Add("$rank", SqliteType.Integer);
        for (var i = 0; i < ordered.Count; i++)
        {
            idParam.Value = ordered[i];
            rankParam.Value = i + 1L;
            if (update.ExecuteNonQuery() != 1)
                throw new IOException("First-import queue changed during reorder.");
        }
        tx.Commit();
        return true;
    }

    // A checkpoint is valid only for the same source membership and scan epoch.
    // Stale entries remain harmless and are ignored without touching catalog data.
    // Read only the already committed directory receipts of currently
    // pending first imports. Old scan epochs and changed root selections are
    // excluded in the DB; an indexed picture alone is NOT proof of a scan.
    // The existing scheduler catalog-read lane owns this snapshot.
    public IReadOnlyList<string> GetVerifiedPendingInitialDirectories()
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT d.local_path
            FROM initial_scan_directories d
            JOIN monitored_folders m ON m.id = d.monitored_folder_id
            JOIN scheduler_sources s ON s.canonical_path = m.canonical_path
            WHERE m.initial_scan_pending=1
              AND s.desired_present=1
              AND d.source_generation=s.generation
              AND d.scan_epoch=s.scan_epoch;
            """;
        using var reader = cmd.ExecuteReader();
        var paths = new List<string>();
        while (reader.Read()) paths.Add(reader.GetString(0));
        return paths;
    }

    public HashSet<string> GetCompletedInitialScanDirectories(
        long folderId, long generation, long epoch)
    {
        var completed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT d.local_path FROM initial_scan_directories d
            JOIN monitored_folders m ON m.id = d.monitored_folder_id
            JOIN scheduler_sources s ON s.canonical_path = m.canonical_path
            WHERE d.monitored_folder_id = $id AND m.initial_scan_pending = 1
              AND d.source_generation = $generation AND d.scan_epoch = $epoch
              AND s.generation = $generation AND s.scan_epoch = $epoch
              AND s.desired_present = 1;
            """;
        cmd.Parameters.AddWithValue("$id", folderId);
        cmd.Parameters.AddWithValue("$generation", generation);
        cmd.Parameters.AddWithValue("$epoch", epoch);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) completed.Add(reader.GetString(0));
        return completed;
    }

    public Dictionary<string, string> GetInitialScanFileCursors(
        long folderId, long generation, long epoch)
    {
        var cursors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT c.local_directory, c.last_file_name
            FROM initial_scan_file_cursors c
            JOIN monitored_folders m ON m.id = c.monitored_folder_id
            JOIN scheduler_sources s ON s.canonical_path = m.canonical_path
            WHERE c.monitored_folder_id = $id AND m.initial_scan_pending = 1
              AND c.source_generation = $generation AND c.scan_epoch = $epoch
              AND s.generation = $generation AND s.scan_epoch = $epoch
              AND s.desired_present = 1;
            """;
        cmd.Parameters.AddWithValue("$id", folderId);
        cmd.Parameters.AddWithValue("$generation", generation);
        cmd.Parameters.AddWithValue("$epoch", epoch);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) cursors[reader.GetString(0)] = reader.GetString(1);
        return cursors;
    }

    public sealed record PendingAutomaticInventory(
        long MonitoredFolderId, string ScanKey, string ScanRoot,
        long SourceGeneration);

    // The catalog owns the persistent verification order. Offline and
    // incomplete roots never block the other roots from being checked again.
    // utcNow is used only for the existing source-error retry mechanism.
    public IReadOnlyList<long> GetDueRootReviewIds(DateTime utcNow, TimeSpan? minimumCompletedInterval = null)
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT m.id
              FROM monitored_folders m
              JOIN scheduler_sources s ON s.canonical_path=m.canonical_path
              LEFT JOIN scan_root_review r ON r.monitored_folder_id=m.id
             WHERE s.desired_present=1 AND m.initial_scan_pending=0
               AND (r.monitored_folder_id IS NULL
                    OR r.source_generation != s.generation
                    OR r.retry_after_utc IS NULL
                    OR r.retry_after_utc <= $now)
               AND (r.monitored_folder_id IS NULL
                    OR r.source_generation != s.generation
                    OR r.requested_priority < 4
                    OR r.last_completed_utc IS NULL
                    OR r.last_completed_utc <= $completedBefore)
             ORDER BY m.last_check_sequence ASC, m.local_path COLLATE NOCASE ASC;
            """;
        cmd.Parameters.AddWithValue("$now", utcNow.ToUniversalTime().ToString("O"));
        // The monitor supplies a minimum cadence to avoid hot-looping healthy
        // roots. Explicit urgent checks still bypass the completed interval.
        cmd.Parameters.AddWithValue("$completedBefore", minimumCompletedInterval is { } interval
            ? (utcNow.ToUniversalTime() - interval).ToString("O")
            : DateTime.MaxValue.ToString("O"));
        using var reader = cmd.ExecuteReader();
        var ids = new List<long>();
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        return ids;
    }

    private static void AdvanceCheckSequence(
        Microsoft.Data.Sqlite.SqliteConnection db,
        Microsoft.Data.Sqlite.SqliteTransaction tx, long folderId)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE catalog_check_sequence SET last_value=last_value+1 WHERE id=1;
            UPDATE monitored_folders
               SET last_check_sequence=(SELECT last_value FROM catalog_check_sequence WHERE id=1)
             WHERE id=$id;
            """;
        cmd.Parameters.AddWithValue("$id", folderId);
        cmd.ExecuteNonQuery();
    }

    // Only a fully successful enumeration with the original source fence
    // can advance the global order. A canceled check never calls this.
    public bool CompleteRootCheck(long folderId, long generation, long epoch)
        => CompleteRootCheck(folderId, generation, epoch, []) is not null;

    // The verified source fence, discovered requests and check sequence
    // commit together. A crash cannot acknowledge a check while losing
    // its newly detected changes.
    public IReadOnlyList<AutomaticChangeJob>? CompleteRootCheck(
        long folderId, long generation, long epoch,
        IReadOnlyList<BackgroundFolderChange> changes, bool finishLegacyExifAudit=false)
    {
        using var admission=_database.EnterCatalogWrite();
        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO scan_root_review
                (monitored_folder_id,source_generation,last_completed_utc,retry_after_utc)
            SELECT m.id,s.generation,$now,NULL
              FROM monitored_folders m
              JOIN scheduler_sources s ON s.canonical_path=m.canonical_path
             WHERE m.id=$id AND m.initial_scan_pending=0 AND s.desired_present=1
               AND s.generation=$generation AND s.scan_epoch=$epoch
            ON CONFLICT(monitored_folder_id) DO UPDATE SET
                source_generation=excluded.source_generation,
                last_completed_utc=excluded.last_completed_utc,
                retry_after_utc=NULL,requested_priority=4;
            """;
        cmd.Parameters.AddWithValue("$id", folderId);
        cmd.Parameters.AddWithValue("$generation", generation);
        cmd.Parameters.AddWithValue("$epoch", epoch);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        if (cmd.ExecuteNonQuery() != 1) return null;
        var accepted = new List<AutomaticChangeJob>(changes.Count);
        foreach (var change in changes)
        {
            if (change.MonitoredFolderId != folderId ||
                change.Kind is not (BackgroundFolderChangeKind.ScanFile or
                    BackgroundFolderChangeKind.ScanDirectory or BackgroundFolderChangeKind.RemovePath))
                throw new ArgumentException("Invalid inventory change.", nameof(changes));
            var path = CatalogPathPolicy.NormalizeSeparators(Path.GetFullPath(change.Path));
            if(CatalogMediaFormats.IsInternalMetadataStagingPath(path))continue;
            var normalized = change with { Path = path };
            var key=$"automatic:{folderId}:{change.Kind}:{path}";
            if(finishLegacyExifAudit&&normalized.EffectiveOrigins is AutomaticChangeOrigin.ExifSource or AutomaticChangeOrigin.ExifCoordinates)
            {
                // Already accepted forced reads keep their revision and rank.
                // Legacy provenance remains unknown, even when repair overlaps.
                using var reuse=db.CreateCommand();reuse.Transaction=tx;
                reuse.CommandText="""
                    UPDATE automatic_change_jobs SET origin_mask=origin_mask|$origin
                    WHERE task_key=$key AND force_exif_refresh=1
                    RETURNING queue_order,revision,recursive,origin_mask,package_directory;
                    """;
                reuse.Parameters.AddWithValue("$key",key);
                reuse.Parameters.AddWithValue("$origin",(int)normalized.EffectiveOrigins);
                using var row=reuse.ExecuteReader();
                if(row.Read())
                {
                    accepted.Add(new(key,row.GetInt64(0),row.GetString(1),
                        normalized with {Recursive=row.GetBoolean(2),Origins=(AutomaticChangeOrigin)row.GetInt32(3),PackageDirectory=row.IsDBNull(4)?null:row.GetString(4)}));
                    continue;
                }
            }
            accepted.Add(AcceptAutomaticChange(db, tx,key, normalized));
        }
        if(finishLegacyExifAudit)
        {
            using var finish=db.CreateCommand();finish.Transaction=tx;
            finish.CommandText="DELETE FROM legacy_exif_audit_pending WHERE root_id=$id";
            finish.Parameters.AddWithValue("$id",folderId);finish.ExecuteNonQuery();
        }
        // A completed inventory and all of its change receipts have one
        // commit point. A crash before this transaction leaves the frontier.
        using(var clear=db.CreateCommand())
        {
            clear.Transaction=tx;
            clear.CommandText="DELETE FROM scan_review_frontier WHERE root_id=$id";
            clear.Parameters.AddWithValue("$id",folderId);clear.ExecuteNonQuery();
        }
        AdvanceCheckSequence(db, tx, folderId);
        tx.Commit();
        return accepted;
    }

    // Stable order of the one existing P4 root-review dispatcher. This
    // query intentionally does not advance the global review round: showing
    // or reordering Taskmanager rows must not manufacture scan work.
    public IReadOnlyList<long> GetRootReviewQueueOrder()
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT m.id FROM monitored_folders m
              JOIN scheduler_sources s ON s.canonical_path=m.canonical_path
              LEFT JOIN scan_root_review r ON r.monitored_folder_id=m.id
             WHERE s.desired_present=1 AND m.initial_scan_pending=0
             ORDER BY COALESCE(r.requested_priority,4) ASC,
                      CASE WHEN COALESCE(r.queue_order,0)>0 THEN 0 ELSE 1 END,
                      r.queue_order ASC,
                      COALESCE(r.last_completed_utc,'') ASC,
                      m.local_path COLLATE NOCASE ASC;
            """;
        var result = new List<long>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) result.Add(reader.GetInt64(0));
        return result;
    }

    // A manual Taskmanager move is a persistent order mutation, not a
    // duplicate scheduled scan. Keep every root's relative order intact,
    // and only promote within the P4 root-review class; P0 original writes
    // remain protected by the single scheduler priority rules.
    public bool MoveRootReview(long sourceId, long targetId)
    {
        if (sourceId == targetId) return false;
        using var admission = _database.EnterCatalogWrite(manual:true);
        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        var ordered = new List<long>();
        using (var read = db.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = """
                SELECT m.id FROM monitored_folders m
                  JOIN scheduler_sources s ON s.canonical_path=m.canonical_path
                  LEFT JOIN scan_root_review r ON r.monitored_folder_id=m.id
                 WHERE s.desired_present=1 AND m.initial_scan_pending=0
                 ORDER BY CASE WHEN COALESCE(r.queue_order,0)>0 THEN 0 ELSE 1 END,
                          r.queue_order ASC,
                          COALESCE(r.last_completed_utc,'') ASC,
                          m.local_path COLLATE NOCASE ASC;
                """;
            using var reader = read.ExecuteReader();
            while (reader.Read()) ordered.Add(reader.GetInt64(0));
        }
        var from = ordered.IndexOf(sourceId);
        var to = ordered.IndexOf(targetId);
        if (from < 0 || to < 0) return false;
        ordered.RemoveAt(from);
        // Drag target means its final slot, in either direction.
        var index = ordered.IndexOf(targetId);
        ordered.Insert(from < to ? index + 1 : index, sourceId);

        // Assign compact monotonic orders even when old rows had no rank.
        // The UPSERT changes only queue_order on existing scan receipts:
        // progress, retry timestamps, cycle completion and generation
        // always remain intact.
        for (var i = 0; i < ordered.Count; i++)
        {
            using var write = db.CreateCommand();
            write.Transaction = tx;
            write.CommandText = """
                INSERT INTO scan_root_review
                    (monitored_folder_id,source_generation,queue_order)
                SELECT m.id,s.generation,$order
                  FROM monitored_folders m
                  JOIN scheduler_sources s
                    ON s.canonical_path=m.canonical_path
                 WHERE m.id=$id AND s.desired_present=1
                ON CONFLICT(monitored_folder_id) DO UPDATE SET
                    queue_order=excluded.queue_order;
                """;
            write.Parameters.AddWithValue("$id", ordered[i]);
            write.Parameters.AddWithValue("$order", i + 1L);
            if (write.ExecuteNonQuery() != 1)
                throw new IOException("Root review order could not be persisted.");
        }
        tx.Commit();
        return true;
    }

    // Promotion is an edit of the ONE existing root-review intent, not
    // a second scan. The durable receipt survives restart and preserves
    // the source's confirmed inventory cursor.
    public bool RequestRootReviewNow(long folderId)
    {
        using var admission = _database.EnterCatalogWrite(manual:true);
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO scan_root_review
                (monitored_folder_id,source_generation,requested_priority,retry_after_utc)
            SELECT m.id,s.generation,2,NULL
              FROM monitored_folders m
              JOIN scheduler_sources s ON s.canonical_path=m.canonical_path
             WHERE m.id=$id AND m.initial_scan_pending=0 AND s.desired_present=1
            ON CONFLICT(monitored_folder_id) DO UPDATE SET
                requested_priority=2,retry_after_utc=NULL;
            """;
        cmd.Parameters.AddWithValue("$id", folderId);
        return cmd.ExecuteNonQuery() == 1;
    }

    public IReadOnlySet<long> GetUrgentRootReviewIds()
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT m.id FROM monitored_folders m
              JOIN scheduler_sources s ON s.canonical_path=m.canonical_path
              JOIN scan_root_review r ON r.monitored_folder_id=m.id
             WHERE s.desired_present=1 AND m.initial_scan_pending=0
               AND r.requested_priority=2;
            """;
        var ids = new HashSet<long>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        return ids;
    }

    public DateTime? GetLastCompletedRootReview(long monitoredFolderId)
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT last_completed_utc FROM scan_root_review
             WHERE monitored_folder_id=$id;
            """;
        cmd.Parameters.AddWithValue("$id", monitoredFolderId);
        var value = cmd.ExecuteScalar();
        return value is string date &&
            DateTime.TryParse(date, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed : null;
    }

    public IReadOnlyDictionary<string, DateTime> GetVerifiedDirectories(
        long monitoredFolderId, long sourceGeneration)
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT local_directory,verified_utc FROM scan_directory_verified
             WHERE monitored_folder_id=$id AND source_generation=$generation;
            """;
        cmd.Parameters.AddWithValue("$id", monitoredFolderId);
        cmd.Parameters.AddWithValue("$generation", sourceGeneration);
        var rows = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            rows[reader.GetString(0)] = DateTime.Parse(reader.GetString(1),
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind);
        return rows;
    }

    // Unreachable/invalid roots must not be picked again every 30 seconds.
    // No source/image/scan receipt is cleared. Its saved cursor remains ready
    // when the next retry window arrives or the user explicitly requests it.
    // Called only after the ONE source availability gate confirms that an
    // offline monitored root is reachable again (or when a new process first
    // sees it available). This releases a stale retry deadline without
    // changing the review round, saved directory receipts or prior progress.
    public bool ReleaseRootReviewRetryOnReconnect(long folderId)
    {
        using var admission = _database.EnterCatalogWrite();
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE scan_root_review SET retry_after_utc=NULL
             WHERE monitored_folder_id=$id AND retry_after_utc IS NOT NULL
               AND EXISTS (
                   SELECT 1 FROM monitored_folders m
                   JOIN scheduler_sources s ON s.canonical_path=m.canonical_path
                   WHERE m.id=$id AND s.desired_present=1
                     AND s.generation=scan_root_review.source_generation
               );
            """;
        cmd.Parameters.AddWithValue("$id", folderId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public void DeferRootReview(long folderId, long generation,
        DateTime retryAfterUtc)
    {
        using var admission = _database.EnterCatalogWrite();
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO scan_root_review(monitored_folder_id,source_generation,
                                         last_completed_utc,retry_after_utc)
            SELECT m.id,$generation,NULL,$retry
              FROM monitored_folders m
              JOIN scheduler_sources s ON s.canonical_path=m.canonical_path
             WHERE m.id=$id AND s.desired_present=1 AND s.generation=$generation
            ON CONFLICT(monitored_folder_id) DO UPDATE SET
                last_completed_utc=CASE
                    WHEN scan_root_review.source_generation=excluded.source_generation
                    THEN scan_root_review.last_completed_utc ELSE NULL END,
                source_generation=excluded.source_generation,
                completed_cycle=CASE
                    WHEN scan_root_review.source_generation=excluded.source_generation
                    THEN scan_root_review.completed_cycle ELSE 0 END,
                retry_after_utc=excluded.retry_after_utc;
            """;
        cmd.Parameters.AddWithValue("$id", folderId);
        cmd.Parameters.AddWithValue("$generation", generation);
        cmd.Parameters.AddWithValue("$retry", retryAfterUtc.ToUniversalTime().ToString("O"));
        cmd.ExecuteNonQuery();
    }

    // An unfinished automatic scan is a durable identity, not just a progress
    // counter. Startup must recover this exact key before considering a fresh
    // root inventory, otherwise a new request rechecks already committed files.
    // Only receipts still valid for the source generation AND scan epoch count.
    public IReadOnlyList<PendingAutomaticInventory> GetPendingAutomaticInventories()
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT j.monitored_folder_id, j.scan_key, j.scan_root,
                   j.source_generation
            FROM scan_resume_jobs j
            JOIN monitored_folders m ON m.id=j.monitored_folder_id
            JOIN scheduler_sources s ON s.canonical_path=m.canonical_path
            WHERE j.scan_key LIKE 'background:inventory:%'
              AND j.source_generation=s.generation
              AND j.scan_epoch=s.scan_epoch
              AND s.desired_present=1 AND m.initial_scan_pending=0
            ORDER BY j.started_utc, j.scan_key;
            """;
        var result = new List<PendingAutomaticInventory>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            result.Add(new PendingAutomaticInventory(
                reader.GetInt64(0), reader.GetString(1),
                reader.GetString(2), reader.GetInt64(3)));
        return result;
    }

    // Remove the request, not the catalog. Shallow and recursive
    // receipts share one external task key.
    public void DeleteAutomaticDirectoryInventory(long folderId, string directory)
    {
        using var admission=_database.EnterCatalogWrite();
        using var db = _database.OpenConnection();
        using var tx = db.BeginTransaction();
        DeleteAutomaticDirectoryInventory(db,tx,folderId,directory);
        tx.Commit();
    }

    private static void DeleteAutomaticDirectoryInventory(SqliteConnection db,SqliteTransaction tx,
        long folderId,string directory)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            DELETE FROM scan_resume_directories WHERE scan_key IN (
                SELECT scan_key FROM scan_resume_jobs
                WHERE monitored_folder_id=$id AND scan_root=$root COLLATE NOCASE
                  AND scan_key LIKE 'background:inventory:%:ScanDirectory:%');
            DELETE FROM scan_resume_jobs
                WHERE monitored_folder_id=$id AND scan_root=$root COLLATE NOCASE
                  AND scan_key LIKE 'background:inventory:%:ScanDirectory:%';
            """;
        cmd.Parameters.AddWithValue("$id", folderId);
        cmd.Parameters.AddWithValue("$root", directory);
        cmd.ExecuteNonQuery();
    }

    // A disappeared directory must retire BOTH its observation and the
    // resumable inventory. Otherwise startup/monitor recovery recreates it.
    // The exact revision is mandatory: a newly accepted recreation survives.
    public bool RetireAbsentDirectoryChange(string key,string revision,long folderId,string directory)
    {
        using var admission=_database.EnterCatalogWrite();
        using var db=_database.OpenConnection();using var tx=db.BeginTransaction();
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            DELETE FROM automatic_change_jobs
            WHERE task_key=$key AND revision=$revision AND monitored_folder_id=$root
              AND local_path=$path COLLATE NOCASE AND kind=$kind;
            """;
        cmd.Parameters.AddWithValue("$key",key);
        cmd.Parameters.AddWithValue("$revision",revision);
        cmd.Parameters.AddWithValue("$root",folderId);
        cmd.Parameters.AddWithValue("$path",directory);
        cmd.Parameters.AddWithValue("$kind",(int)BackgroundFolderChangeKind.ScanDirectory);
        if(cmd.ExecuteNonQuery()!=1)return false;
        DeleteAutomaticDirectoryInventory(db,tx,folderId,directory);
        tx.Commit();return true;
    }

    public sealed record AutomaticChangeJob(string Key, long Order,
        string Revision, BackgroundFolderChange Change);

    // Queue identity survives before the first worker starts. Coalescing
    // preserves FIFO position, but a new event has a new revision so a
    // completing older worker cannot acknowledge it.
    public AutomaticChangeJob AcceptAutomaticChange(string key,
        BackgroundFolderChange change)
    {
        if(CatalogMediaFormats.IsInternalMetadataStagingPath(change.Path))
            throw new ArgumentException("Internal staging files cannot own automatic jobs.",nameof(change));
        // Short admission transaction, outside WPF. Respect the same
        // database write gate as face decisions and matching.
        using var admission=_database.EnterCatalogWrite();
        using var db = _database.OpenConnection();
        using var tx=db.BeginTransaction();
        var accepted=AcceptAutomaticChange(db,tx,key,change);
        tx.Commit();return accepted;
    }

    // Watcher callbacks can outlive their monitoring root, or its old
    // path after a move. Check the current owner inside the SAME catalog
    // admission transaction as the queue insert, not against a UI snapshot.
    public AutomaticChangeJob? TryAcceptWatcherChange(string key,BackgroundFolderChange change,string? activePackageKey=null)
    {
        if(CatalogMediaFormats.IsInternalMetadataStagingPath(change.Path)||
            FolderTreeCopyService.IsStagingPath(change.Path))return null;
        using var admission=_database.EnterCatalogWrite();
        using var db=_database.OpenConnection();
        using var tx=db.BeginTransaction();
        using(var owner=db.CreateCommand())
        {
            owner.Transaction=tx;
            owner.CommandText="""
                SELECT m.local_path FROM monitored_folders m
                JOIN scheduler_sources s ON s.canonical_path=m.canonical_path
                WHERE m.id=$id AND s.desired_present=1;
                """;
            owner.Parameters.AddWithValue("$id",change.MonitoredFolderId);
            if(owner.ExecuteScalar() is not string root||
                !FolderExclusionRules.IsAtOrBelow(change.Path,root))
            {
                PCasaDiagnostics.WriteMessage("Automatic.Admission",
                    $"Decision=RetiredWatcherOwner; RootId={change.MonitoredFolderId}; File={change.Path}");
                return null;
            }
        }
        var accepted=AcceptAutomaticChange(db,tx,key,change,activePackageKey);
        tx.Commit();
        return accepted;
    }

    public bool LegacyExifAuditPending(long rootId)
    {
        using var db=_database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT EXISTS(SELECT 1 FROM legacy_exif_audit_pending WHERE root_id=$id)";
        cmd.Parameters.AddWithValue("$id",rootId);
        return Convert.ToInt32(cmd.ExecuteScalar())!=0;
    }

    // The durable receipt retains its real path/revision; only its
    // scheduler owner changes. A recursive watcher discovery owns the
    // whole tree until its last outstanding receipt is acknowledged.
    private static string? ResolveWatcherTreeOwner(SqliteConnection db,SqliteTransaction? tx,
        BackgroundFolderChange change,string? activePackageKey)
    {
        var directory=Path.TrimEndingDirectorySeparator(CatalogPathPolicy.NormalizeSeparators(
            FilePackageDirectory(change with {PackageDirectory=null})));
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            SELECT DISTINCT package_directory FROM automatic_change_jobs
            WHERE monitored_folder_id=$root AND package_directory IS NOT NULL AND
                (package_directory=$dir COLLATE NOCASE OR
                 substr($dir,1,length(package_directory)+CASE WHEN substr(package_directory,-1)=$sep THEN 0 ELSE 1 END)
                 = (package_directory||CASE WHEN substr(package_directory,-1)=$sep THEN '' ELSE $sep END) COLLATE NOCASE)
            ORDER BY length(package_directory),package_directory LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$root",change.MonitoredFolderId);
        cmd.Parameters.AddWithValue("$dir",directory);
        cmd.Parameters.AddWithValue("$sep",Path.DirectorySeparatorChar.ToString());
        var owner=cmd.ExecuteScalar() as string;
        bool discovery=change.Kind==BackgroundFolderChangeKind.ScanDirectory&&change.Recursive&&
            (change.EffectiveOrigins&(AutomaticChangeOrigin.WatcherCreated|AutomaticChangeOrigin.WatcherRenamed))!=0;
        if(owner is null&&!discovery)return null;
        owner??=directory;

        // Explicit taskmanager placement and a running/partially completed
        // package retain their existing identities, even if a parent notice
        // arrives later. Never move an executing receipt to a second owner.
        var protectedKeys=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if(activePackageKey is not null)protectedKeys.Add(activePackageKey);
        cmd.Parameters.Clear();
        cmd.CommandText="SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='scheduler_task_order');";
        if(Convert.ToInt32(cmd.ExecuteScalar())!=0)
        {
            cmd.CommandText="SELECT task_key FROM scheduler_task_order WHERE task_key LIKE 'automatic:%';";
            using var placements=cmd.ExecuteReader();
            while(placements.Read())protectedKeys.Add(placements.GetString(0));
        }
        cmd.CommandText="SELECT directory FROM automatic_file_package_progress WHERE monitored_folder_id=$root;";
        cmd.Parameters.AddWithValue("$root",change.MonitoredFolderId);
        using(var progress=cmd.ExecuteReader())
            while(progress.Read())protectedKeys.Add(FilePackageKey(change.MonitoredFolderId,progress.GetString(0)));
        if(!string.Equals(owner,directory,StringComparison.OrdinalIgnoreCase)&&
           protectedKeys.Contains(FilePackageKey(change.MonitoredFolderId,directory)))return null;

        if(discovery)
        {
            // Child observations can arrive BEFORE their parent notification.
            // Reparent only unstarted/unplaced receipts, preserving the
            // original accepted order, path, revision and force flags.
            var prefix=Path.EndsInDirectorySeparator(owner)?owner:owner+Path.DirectorySeparatorChar;
            cmd.CommandText="""
                SELECT task_key,local_path,kind,package_directory FROM automatic_change_jobs
                 WHERE monitored_folder_id=$root AND
                 (local_path=$owner COLLATE NOCASE OR substr(local_path,1,length($prefix))=$prefix COLLATE NOCASE);
                """;
            cmd.Parameters.AddWithValue("$owner",owner);
            cmd.Parameters.AddWithValue("$prefix",prefix);
            var adopt=new List<string>();
            using(var rows=cmd.ExecuteReader())
                while(rows.Read())
                {
                    var existingKind=(BackgroundFolderChangeKind)rows.GetInt32(2);
                    if(!IsFilePackageMember(existingKind))continue;
                    var oldDirectory=rows.IsDBNull(3)?
                        FilePackageDirectory(new BackgroundFolderChange(change.MonitoredFolderId,rows.GetString(1),existingKind,false)):
                        rows.GetString(3);
                    if(!string.Equals(oldDirectory,owner,StringComparison.OrdinalIgnoreCase)&&
                        !protectedKeys.Contains(FilePackageKey(change.MonitoredFolderId,oldDirectory))&&
                        !protectedKeys.Contains(rows.GetString(0)))adopt.Add(rows.GetString(0));
                }
            cmd.CommandText="UPDATE automatic_change_jobs SET package_directory=$owner WHERE task_key=$member;";
            var member=cmd.Parameters.Add("$member",SqliteType.Text);
            foreach(var key in adopt){member.Value=key;cmd.ExecuteNonQuery();}
        }
        return owner;
    }

    // Upgrade queued watcher discoveries without replacing their accepted
    // revisions or queue order. Exact packages with explicit placement or
    // recorded progress stay independent.
    internal static void RecoverWatcherTreeOwners(SqliteConnection db)
    {
        using var tx=db.BeginTransaction();
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            SELECT task_key,monitored_folder_id,local_path,origin_mask
              FROM automatic_change_jobs WHERE kind=$kind AND recursive=1 AND package_directory IS NULL
              AND (origin_mask & $watcher)<>0 ORDER BY length(local_path),queue_order;
            """;
        cmd.Parameters.AddWithValue("$kind",(int)BackgroundFolderChangeKind.ScanDirectory);
        cmd.Parameters.AddWithValue("$watcher",(int)(AutomaticChangeOrigin.WatcherCreated|AutomaticChangeOrigin.WatcherRenamed));
        var pending=new List<(string Key,BackgroundFolderChange Change)>();
        using(var rows=cmd.ExecuteReader())
            while(rows.Read())pending.Add((rows.GetString(0),new BackgroundFolderChange(rows.GetInt64(1),rows.GetString(2),
                BackgroundFolderChangeKind.ScanDirectory,true){Origins=(AutomaticChangeOrigin)rows.GetInt32(3)}));
        cmd.Parameters.Clear();
        cmd.CommandText="UPDATE automatic_change_jobs SET package_directory=$owner WHERE task_key=$key AND package_directory IS NULL;";
        var key=cmd.Parameters.Add("$key",SqliteType.Text);var owner=cmd.Parameters.Add("$owner",SqliteType.Text);
        foreach(var entry in pending)
        {
            var directory=ResolveWatcherTreeOwner(db,tx,entry.Change,null);
            if(directory is null)continue;
            key.Value=entry.Key;owner.Value=directory;cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static AutomaticChangeJob AcceptAutomaticChange(
        SqliteConnection db, SqliteTransaction? tx, string key,
        BackgroundFolderChange change,string? activePackageKey=null)
    {
        if(IsFilePackageMember(change.Kind))
            change=change with {PackageDirectory=ResolveWatcherTreeOwner(db,tx,change,activePackageKey)};
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        bool alreadyPending=false;
        if(change.Kind==BackgroundFolderChangeKind.ScanFile)
        {
            cmd.CommandText="SELECT EXISTS(SELECT 1 FROM automatic_change_jobs WHERE task_key=$key)";
            cmd.Parameters.AddWithValue("$key",key);
            alreadyPending=Convert.ToInt32(cmd.ExecuteScalar())!=0;
            cmd.Parameters.Clear();
        }
        cmd.CommandText = """
            INSERT INTO automatic_change_jobs
                (task_key,monitored_folder_id,local_path,kind,recursive,
                 force_exif_refresh,revision,origin_mask,package_directory)
            VALUES ($key,$id,$path,$kind,$recursive,$force,$revision,$origin,$package)
            ON CONFLICT(task_key) DO UPDATE SET
                recursive=MAX(automatic_change_jobs.recursive,excluded.recursive),
                force_exif_refresh=MAX(automatic_change_jobs.force_exif_refresh,
                    excluded.force_exif_refresh),
                origin_mask=automatic_change_jobs.origin_mask|excluded.origin_mask,
                package_directory=COALESCE(automatic_change_jobs.package_directory,excluded.package_directory),
                revision=excluded.revision
            RETURNING queue_order,revision,recursive,force_exif_refresh,origin_mask,package_directory;
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$id", change.MonitoredFolderId);
        cmd.Parameters.AddWithValue("$path", change.Path);
        cmd.Parameters.AddWithValue("$kind", (int)change.Kind);
        cmd.Parameters.AddWithValue("$recursive", change.Recursive ? 1 : 0);
        cmd.Parameters.AddWithValue("$force", change.ForceExifRefresh ? 1 : 0);
        cmd.Parameters.AddWithValue("$revision", Guid.NewGuid().ToString("N"));
        cmd.Parameters.AddWithValue("$origin",(int)change.EffectiveOrigins);
        cmd.Parameters.AddWithValue("$package",(object?)change.PackageDirectory??DBNull.Value);
        using var row = cmd.ExecuteReader();
        if (!row.Read()) throw new InvalidOperationException("Automatic request was not stored.");
        var accepted=new AutomaticChangeJob(key,row.GetInt64(0),row.GetString(1),
            change with { Recursive=row.GetBoolean(2),ForceExifRefresh=row.GetBoolean(3),Origins=(AutomaticChangeOrigin)row.GetInt32(4),
                PackageDirectory=row.IsDBNull(5)?null:row.GetString(5) });
        if(change.Kind==BackgroundFolderChangeKind.ScanFile)
            PCasaDiagnostics.WriteMessage("Automatic.FileAccepted",
                $"Origin={change.DiagnosticReason??"unspecified"}; Coalesced={alreadyPending}; ForceExif={accepted.Change.ForceExifRefresh}; File={change.Path}");
        return accepted;
    }

    public IReadOnlyList<AutomaticChangeJob> GetPendingAutomaticChanges()
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT task_key,queue_order,revision,monitored_folder_id,local_path,
                   kind,recursive,force_exif_refresh,origin_mask,package_directory
            FROM automatic_change_jobs ORDER BY queue_order;
            """;
        using var row = cmd.ExecuteReader();
        var result = new List<AutomaticChangeJob>();
        while (row.Read())
            result.Add(new AutomaticChangeJob(row.GetString(0), row.GetInt64(1),
                row.GetString(2), new BackgroundFolderChange(row.GetInt64(3),
                    row.GetString(4), (BackgroundFolderChangeKind)row.GetInt32(5),
                    row.GetBoolean(6), row.GetBoolean(7)){Origins=(AutomaticChangeOrigin)row.GetInt32(8),PackageDirectory=row.IsDBNull(9)?null:row.GetString(9)}));
        return result;
    }

    // Retire only exact reserved staging names and only the observed revision.
    // Called off Dispatcher; one transaction for all historical artifacts.
    public IReadOnlyList<AutomaticChangeJob> RetireInternalAutomaticChanges(IReadOnlyList<AutomaticChangeJob> snapshot)
    {
        var obsolete=snapshot.Where(j=>CatalogMediaFormats.IsInternalMetadataStagingPath(j.Change.Path)).ToArray();
        if(obsolete.Length==0)return snapshot;
        using var admission=_database.EnterCatalogWrite();
        using var db=_database.OpenConnection();
        using var tx=db.BeginTransaction();
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="DELETE FROM automatic_change_jobs WHERE task_key=$key AND revision=$revision;";
        cmd.Parameters.Add("$key",SqliteType.Text);
        cmd.Parameters.Add("$revision",SqliteType.Text);
        foreach(var job in obsolete)
        {
            cmd.Parameters["$key"].Value=job.Key;
            cmd.Parameters["$revision"].Value=job.Revision;
            cmd.ExecuteNonQuery();
        }
        foreach(var group in obsolete.GroupBy(j=>(j.Change.MonitoredFolderId,FilePackageDirectory(j.Change))))
        {
            using var progress=db.CreateCommand();progress.Transaction=tx;
            BindFilePackage(progress,group.Key.Item1,group.Key.Item2);
            progress.CommandText="DELETE FROM automatic_file_package_progress WHERE monitored_folder_id=$root AND directory=$dir AND NOT EXISTS(SELECT 1 FROM automatic_change_jobs WHERE "+ExactFilePackageScope+")";
            progress.ExecuteNonQuery();
        }
        tx.Commit();
        return snapshot.Where(j=>!CatalogMediaFormats.IsInternalMetadataStagingPath(j.Change.Path)).ToArray();
    }

    // A worker interruption is not a new watcher notification. Resolve the
    // current durable receipt without allocating a replacement revision.
    public AutomaticChangeJob? GetPendingAutomaticChange(string key)
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT task_key,queue_order,revision,monitored_folder_id,local_path,
                   kind,recursive,force_exif_refresh,origin_mask,package_directory
              FROM automatic_change_jobs WHERE task_key=$key;
            """;
        cmd.Parameters.AddWithValue("$key", key);
        using var row = cmd.ExecuteReader();
        return row.Read() ? new AutomaticChangeJob(row.GetString(0),
            row.GetInt64(1), row.GetString(2), new BackgroundFolderChange(
                row.GetInt64(3), row.GetString(4),
                (BackgroundFolderChangeKind)row.GetInt32(5),
                row.GetBoolean(6), row.GetBoolean(7)){Origins=(AutomaticChangeOrigin)row.GetInt32(8),PackageDirectory=row.IsDBNull(9)?null:row.GetString(9)}) : null;
    }

    public bool RetireAutomaticChange(string key, string? revision = null)
    {
        using var admission=_database.EnterCatalogWrite();
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            DELETE FROM automatic_change_jobs WHERE task_key=$key
              AND ($revision IS NULL OR revision=$revision);
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$revision", (object?)revision ?? DBNull.Value);
        return cmd.ExecuteNonQuery() != 0;
    }

    // A package is the scheduler identity of all accepted file changes in
    // one exact directory. Keep the existing per-file revision ledger as
    // durable child receipts, not as separate jobs. Legacy receipts already
    // have the required path and revision, so no rescan/migration rewrite.
    public static bool IsFilePackageMember(BackgroundFolderChangeKind kind)
        => kind is BackgroundFolderChangeKind.ScanFile or BackgroundFolderChangeKind.RemovePath or
            BackgroundFolderChangeKind.ScanDirectory;

    // A directory discovery is a receipt inside its OWN package, not in
    // the parent's package. Descendants keep their exact-directory scope.
    public static string FilePackageDirectory(BackgroundFolderChange change)
        => change.PackageDirectory??(change.Kind == BackgroundFolderChangeKind.ScanDirectory
            ? change.Path : Path.GetDirectoryName(change.Path) ?? change.Path);

    public static bool IsFilePackageKey(string key)
    {
        var parts=key.Split(':',4);
        return parts.Length==4&&parts[0]=="automatic"&&
            parts[2]==nameof(BackgroundFolderChangeKind.ScanFilePackage)&&
            long.TryParse(parts[1],out _)&&!string.IsNullOrWhiteSpace(parts[3]);
    }

    public static string FilePackageKey(long rootId,string directory)
        => $"automatic:{rootId}:{BackgroundFolderChangeKind.ScanFilePackage}:{Path.TrimEndingDirectorySeparator(CatalogPathPolicy.NormalizeSeparators(directory)).ToUpperInvariant()}";

    public sealed record FilePackage(int Completed,long Order,IReadOnlyList<AutomaticChangeJob> Files);

    private static void BindFilePackage(SqliteCommand cmd,long rootId,string directory)
    {
        directory=Path.TrimEndingDirectorySeparator(CatalogPathPolicy.NormalizeSeparators(directory));
        var prefix=Path.EndsInDirectorySeparator(directory)?directory:directory+Path.DirectorySeparatorChar;
        cmd.Parameters.AddWithValue("$root",rootId);
        cmd.Parameters.AddWithValue("$dir",directory);
        cmd.Parameters.AddWithValue("$kind",(int)BackgroundFolderChangeKind.ScanFile);
        cmd.Parameters.AddWithValue("$remove",(int)BackgroundFolderChangeKind.RemovePath);
        cmd.Parameters.AddWithValue("$directoryKind",(int)BackgroundFolderChangeKind.ScanDirectory);
        cmd.Parameters.AddWithValue("$volumeRoot",Path.GetDirectoryName(directory) is null?1:0);
        cmd.Parameters.AddWithValue("$prefix",prefix);
        cmd.Parameters.AddWithValue("$sep",Path.DirectorySeparatorChar.ToString());
        cmd.Parameters.AddWithValue("$pattern",prefix.Replace("!","!!").Replace("%","!%").Replace("_","!_")+"%");
    }
    private const string ExactFilePackageScope="""
        monitored_folder_id=$root AND (
            package_directory=$dir COLLATE NOCASE OR (package_directory IS NULL AND (
            (kind=$directoryKind AND local_path=$dir COLLATE NOCASE)
            OR ($volumeRoot=1 AND kind IN ($kind,$remove) AND local_path=$dir COLLATE NOCASE)
            OR (kind IN ($kind,$remove)
                AND local_path LIKE $pattern ESCAPE '!'
                AND substr(local_path,1,length($prefix))=$prefix COLLATE NOCASE
                AND instr(substr(local_path,length($prefix)+1),$sep)=0)
        )))
        """;

    public FilePackage ReadFilePackage(long rootId,string directory)
    {
        using var db=_database.OpenConnection();
        using var tx=db.BeginTransaction(deferred:true);
        using var cmd=db.CreateCommand();cmd.Transaction=tx;BindFilePackage(cmd,rootId,directory);
        cmd.CommandText="SELECT completed,queue_order FROM automatic_file_package_progress WHERE monitored_folder_id=$root AND directory=$dir";
        int completed=0;long order=long.MaxValue;
        using(var progress=cmd.ExecuteReader())
            if(progress.Read()){completed=progress.GetInt32(0);order=progress.GetInt64(1);}
        cmd.CommandText="""
            SELECT task_key,queue_order,revision,local_path,force_exif_refresh,origin_mask,kind,recursive,package_directory FROM automatic_change_jobs WHERE
            """+" "+ExactFilePackageScope+" ORDER BY queue_order";
        var files=new List<AutomaticChangeJob>();
        using(var rows=cmd.ExecuteReader())
            while(rows.Read())files.Add(new(rows.GetString(0),rows.GetInt64(1),rows.GetString(2),
                new BackgroundFolderChange(rootId,rows.GetString(3),(BackgroundFolderChangeKind)rows.GetInt32(6),rows.GetBoolean(7),rows.GetBoolean(4)){Origins=(AutomaticChangeOrigin)rows.GetInt32(5)|
                    ((BackgroundFolderChangeKind)rows.GetInt32(6)==BackgroundFolderChangeKind.RemovePath
                        ?AutomaticChangeOrigin.RemovalNotice:AutomaticChangeOrigin.None),
                    PackageDirectory=rows.IsDBNull(8)?null:rows.GetString(8)}));
        tx.Commit();
        return new(files.Count==0?0:completed,files.Count==0?long.MaxValue:Math.Min(order,files.Min(f=>f.Order)),files);
    }

    // One bounded catalog read, used before/after a successful directory
    // import to acknowledge only newly catalogued file receipts it covered.
    public HashSet<string> CataloguedPackagePaths(long rootId,string directory,bool recursive=false)
    {
        using var db=_database.OpenConnection();
        using var cmd=db.CreateCommand();
        BindFilePackage(cmd,rootId,directory);
        cmd.Parameters.AddWithValue("$recursive",recursive?1:0);
        cmd.CommandText="""
            SELECT local_path FROM images WHERE folder_id=$root
              AND local_path LIKE $pattern ESCAPE '!'
              AND substr(local_path,1,length($prefix))=$prefix COLLATE NOCASE
              AND ($recursive=1 OR instr(substr(local_path,length($prefix)+1),$sep)=0);
            """;
        var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var row=cmd.ExecuteReader();
        while(row.Read())paths.Add(row.GetString(0));
        return paths;
    }

    // Only the exact processed revision can advance the committed cursor.
    // A new notification received during the scan remains in the same
    // package. Commit acknowledgement and progress in ONE transaction.
    public bool CompleteFilePackageMember(long rootId,string directory,AutomaticChangeJob file)
        =>CompleteFilePackageMembers(rootId,directory,new[]{file})==1;

    public int CompleteFilePackageMembers(long rootId,string directory,IReadOnlyCollection<AutomaticChangeJob> files)
    {
        if(files.Count==0)return 0;
        if(files.Any(file=>file.Change.MonitoredFolderId!=rootId||!IsFilePackageMember(file.Change.Kind)||
           !string.Equals(FilePackageDirectory(file.Change),directory,StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("File outside package.");
        using var admission=_database.EnterCatalogWrite();
        using var db=_database.OpenConnection();using var tx=db.BeginTransaction();
        using var cmd=db.CreateCommand();cmd.Transaction=tx;BindFilePackage(cmd,rootId,directory);
        cmd.CommandText="SELECT MIN(queue_order) FROM automatic_change_jobs WHERE "+ExactFilePackageScope;
        var firstOrder=cmd.ExecuteScalar();
        if(firstOrder is null or DBNull)return 0;
        cmd.CommandText="DELETE FROM automatic_change_jobs WHERE task_key=$key AND revision=$revision AND "+ExactFilePackageScope;
        var key=cmd.Parameters.Add("$key",SqliteType.Text);var revision=cmd.Parameters.Add("$revision",SqliteType.Text);
        int completed=0;
        foreach(var file in files)
        {
            key.Value=file.Key;revision.Value=file.Revision;
            var acknowledged=cmd.ExecuteNonQuery();
            completed+=acknowledged;
            if(acknowledged!=0&&file.Change.Kind==BackgroundFolderChangeKind.ScanDirectory)
                DeleteAutomaticDirectoryInventory(db,tx,rootId,file.Change.Path);
        }
        if(completed==0)return 0;
        cmd.Parameters.AddWithValue("$order",Convert.ToInt64(firstOrder));
        cmd.Parameters.AddWithValue("$completed",completed);
        cmd.CommandText="""
            INSERT INTO automatic_file_package_progress(monitored_folder_id,directory,completed,queue_order)
            VALUES($root,$dir,$completed,$order) ON CONFLICT(monitored_folder_id,directory) DO UPDATE SET
                completed=completed+excluded.completed,queue_order=MIN(queue_order,excluded.queue_order);
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText="DELETE FROM automatic_file_package_progress WHERE monitored_folder_id=$root AND directory=$dir AND NOT EXISTS(SELECT 1 FROM automatic_change_jobs WHERE "+ExactFilePackageScope+")";
        cmd.ExecuteNonQuery();tx.Commit();return completed;
    }

    public void FinishFilePackage(long rootId,string directory,bool discard=false)
    {
        using var admission=_database.EnterCatalogWrite(manual:discard);
        using var db=_database.OpenConnection();using var tx=db.BeginTransaction();
        FinishFilePackage(db,tx,rootId,directory,discard);
        tx.Commit();
    }

    private static int FinishFilePackage(SqliteConnection db,SqliteTransaction tx,
        long rootId,string directory,bool discard)
    {
        using var cmd=db.CreateCommand();cmd.Transaction=tx;BindFilePackage(cmd,rootId,directory);
        int removed=0;
        if(discard)
        {
            cmd.CommandText="SELECT local_path FROM automatic_change_jobs WHERE kind=$directoryKind AND "+ExactFilePackageScope;
            var inventories=new List<string>();
            using(var rows=cmd.ExecuteReader())while(rows.Read())inventories.Add(rows.GetString(0));
            cmd.CommandText="DELETE FROM automatic_change_jobs WHERE "+ExactFilePackageScope;
            removed=cmd.ExecuteNonQuery();
            foreach(var inventory in inventories)DeleteAutomaticDirectoryInventory(db,tx,rootId,inventory);
        }
        cmd.CommandText="DELETE FROM automatic_file_package_progress WHERE monitored_folder_id=$root AND directory=$dir AND NOT EXISTS(SELECT 1 FROM automatic_change_jobs WHERE "+ExactFilePackageScope+")";
        cmd.ExecuteNonQuery();
        return removed;
    }

    // Explicit deletion of selected automatic packages only. No image,
    // manual intent or unrelated package is part of this transaction.
    public int DiscardFilePackages(IReadOnlyCollection<(long RootId,string Directory)> packages)
    {
        if(packages.Count==0)return 0;
        using var admission=_database.EnterCatalogWrite(manual:true);
        using var db=_database.OpenConnection();using var tx=db.BeginTransaction();
        int removed=0;
        foreach(var package in packages)
            removed+=FinishFilePackage(db,tx,package.RootId,package.Directory,true);
        SchedulerTaskOrderStore.DiscardExternalPlacements(db,tx,
            packages.Select(p=>FilePackageKey(p.RootId,p.Directory)));
        tx.Commit();
        return removed;
    }

    public sealed record RegularScanCheckpoint(
        long Generation, long Epoch, int Checked,
        HashSet<string> Completed, Dictionary<string, string> Cursors);

    // Read-only scan progress for every UI projection. The taskmanager and
    // floating progress window must not use different zero-based counters
    // after a process restart. The durable scan receipt is authoritative.
    public int GetConfirmedRegularScanCount(string scanKey)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT checked_count FROM scan_resume_jobs
            WHERE scan_key=$key LIMIT 1;
            """;
        command.Parameters.AddWithValue("$key", scanKey);
        return command.ExecuteScalar() is { } count
            ? Convert.ToInt32(count) : 0;
    }

    // One scan identity owns its receipts throughout a restart. A *new*
    // manual request has a new scheduler package key and creates a fresh
    // inventory epoch. Recovered packages reuse their old identity/epoch.
    public RegularScanCheckpoint BeginOrResumeRegularScan(
        string scanKey, long folderId, string scanRoot,
        string sourceCanonicalPath, bool beginManualEpoch,
        bool loadLegacyProgress = true, bool verifiedDirectoryReceipts = false)
    {
        using var admission = _database.EnterCatalogWrite();
        using var connection = _database.OpenConnection();
        using var tx = connection.BeginTransaction();
        using var source = connection.CreateCommand();
        source.Transaction = tx;
        source.CommandText = """
            SELECT generation, scan_epoch FROM scheduler_sources
            WHERE canonical_path=$path AND desired_present=1;
            """;
        source.Parameters.AddWithValue("$path", sourceCanonicalPath);
        long generation, currentEpoch;
        using (var reader = source.ExecuteReader())
        {
            if (!reader.Read())
                throw new OperationCanceledException("Scan source no longer monitored.");
            generation = reader.GetInt64(0);
            currentEpoch = reader.GetInt64(1);
        }

        long epoch;
        int checkedCount;
        int receiptVersion = 0;
        using (var previous = connection.CreateCommand())
        {
            previous.Transaction = tx;
            previous.CommandText = """
                SELECT monitored_folder_id, scan_root, source_generation,
                       scan_epoch, checked_count, receipt_version
                FROM scan_resume_jobs WHERE scan_key=$key;
                """;
            previous.Parameters.AddWithValue("$key", scanKey);
            using var reader = previous.ExecuteReader();
            if (reader.Read())
            {
                if (reader.GetInt64(0) != folderId ||
                    !string.Equals(reader.GetString(1), scanRoot,
                        StringComparison.OrdinalIgnoreCase) ||
                    reader.GetInt64(2) != generation)
                    throw new OperationCanceledException(
                        "Obsolete scan receipt belongs to another source generation.");
                epoch = reader.GetInt64(3);
                checkedCount = reader.GetInt32(4);
                receiptVersion = reader.GetInt32(5);
            }
            else
            {
                epoch = -1;
                checkedCount = 0;
            }
        }
        if (epoch < 0)
        {
            epoch = currentEpoch;
            if (beginManualEpoch)
            {
                using var advance = connection.CreateCommand();
                advance.Transaction = tx;
                advance.CommandText = """
                    UPDATE scheduler_sources
                    SET scan_epoch=scan_epoch+1, updated_utc=$now
                    WHERE canonical_path=$path AND generation=$generation
                      AND desired_present=1 RETURNING scan_epoch;
                    """;
                advance.Parameters.AddWithValue("$path", sourceCanonicalPath);
                advance.Parameters.AddWithValue("$generation", generation);
                advance.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
                epoch = advance.ExecuteScalar() is { } next
                    ? Convert.ToInt64(next)
                    : throw new OperationCanceledException("Scan source changed.");
            }
            using var create = connection.CreateCommand();
            create.Transaction = tx;
            create.CommandText = """
                INSERT INTO scan_resume_jobs
                    (scan_key,monitored_folder_id,scan_root,source_generation,
                     scan_epoch,checked_count,started_utc,receipt_version)
                VALUES ($key,$id,$root,$generation,$epoch,0,$now,$version);
                """;
            create.Parameters.AddWithValue("$key", scanKey);
            create.Parameters.AddWithValue("$id", folderId);
            create.Parameters.AddWithValue("$root", scanRoot);
            create.Parameters.AddWithValue("$generation", generation);
            create.Parameters.AddWithValue("$epoch", epoch);
            create.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            receiptVersion = verifiedDirectoryReceipts ? 1 : 0;
            create.Parameters.AddWithValue("$version", receiptVersion);
            create.ExecuteNonQuery();
        }
        if (verifiedDirectoryReceipts && receiptVersion != 1)
        {
            // Keep the accepted job and its source/epoch fence. Only legacy
            // traversal evidence is invalid: it may have skipped earlier files.
            using var migrate = connection.CreateCommand();
            migrate.Transaction = tx;
            migrate.CommandText = """
                DELETE FROM scan_resume_directories WHERE scan_key=$key;
                UPDATE scan_resume_jobs SET checked_count=0,receipt_version=1
                    WHERE scan_key=$key;
                """;
            migrate.Parameters.AddWithValue("$key", scanKey);
            migrate.ExecuteNonQuery();
            checkedCount = 0;
        }
        var completed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cursors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (loadLegacyProgress)
        using (var rows = connection.CreateCommand())
        {
            rows.Transaction = tx;
            rows.CommandText = """
                SELECT local_directory,last_file_name,completed
                FROM scan_resume_directories WHERE scan_key=$key;
                """;
            rows.Parameters.AddWithValue("$key", scanKey);
            using var reader = rows.ExecuteReader();
            while (reader.Read())
            {
                var directory = reader.GetString(0);
                if (reader.GetInt64(2) != 0) completed.Add(directory);
                else if (!reader.IsDBNull(1))
                    cursors[directory] = reader.GetString(1);
            }
        }
        tx.Commit();
        return new RegularScanCheckpoint(generation, epoch,
            loadLegacyProgress ? checkedCount : 0, completed, cursors);
    }

    // This is the durable *first-pass* frontier per physical directory.
    // Unlike scan_resume_jobs it deliberately outlives a completed package.
    // Only first imports/manual continuation read it; later low-priority
    // background reconciliation still does a full source inventory.
    public sealed record DirectoryFirstPass(
        HashSet<string> Completed, Dictionary<string, string> Cursors);

    public DirectoryFirstPass GetDirectoryFirstPass(
        long folderId, long generation, string scanRoot)
    {
        var completed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cursors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var connection = _database.OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT local_directory,last_file_name,completed
              FROM scan_directory_first_pass
             WHERE monitored_folder_id=$id AND source_generation=$generation;
            """;
        cmd.Parameters.AddWithValue("$id", folderId);
        cmd.Parameters.AddWithValue("$generation", generation);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var directory = reader.GetString(0);
            if (!FolderExclusionRules.IsAtOrBelow(directory, scanRoot))
                continue;
            if (reader.GetInt32(2) != 0)
                completed.Add(directory);
            else if (!reader.IsDBNull(1))
                cursors[directory] = reader.GetString(1);
        }
        return new DirectoryFirstPass(completed, cursors);
    }

    // Pending traversal belongs to the directory, not the scheduler job.
    // Null means no saved traversal; an empty array means completed.
    public string[]? GetImportFrontier(long folderId, long generation, string scanRoot)
    {
        using var connection = _database.OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT pending_json FROM scan_import_frontier
             WHERE monitored_folder_id=$id AND source_generation=$generation
               AND scan_root=$root COLLATE NOCASE;
            """;
        cmd.Parameters.AddWithValue("$id", folderId);
        cmd.Parameters.AddWithValue("$generation", generation);
        cmd.Parameters.AddWithValue("$root", scanRoot);
        return cmd.ExecuteScalar() is string json
            ? System.Text.Json.JsonSerializer.Deserialize<string[]>(json) : null;
    }

    public bool IsFirstPassDirectoryComplete(long folderId, long generation, string directory)
    {
        using var connection = _database.OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT EXISTS(SELECT 1 FROM scan_directory_first_pass
                WHERE monitored_folder_id=$id AND source_generation=$generation
                  AND local_directory=$directory COLLATE NOCASE AND completed=1);
            """;
        cmd.Parameters.AddWithValue("$id", folderId);
        cmd.Parameters.AddWithValue("$generation", generation);
        cmd.Parameters.AddWithValue("$directory", directory);
        return Convert.ToInt64(cmd.ExecuteScalar()) != 0;
    }

    public bool SaveImportFrontier(long folderId, long generation, string scanRoot,
        IReadOnlyCollection<string> pending)
    {
        using var admission = _database.EnterCatalogWrite();
        using var connection = _database.OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO scan_import_frontier(monitored_folder_id,scan_root,source_generation,pending_json)
            SELECT $id,$root,$generation,$pending
             WHERE EXISTS (
                SELECT 1 FROM monitored_folders m JOIN scheduler_sources s
                  ON s.canonical_path=m.canonical_path
                 WHERE m.id=$id AND s.desired_present=1 AND s.generation=$generation)
            ON CONFLICT(monitored_folder_id,scan_root) DO UPDATE SET
                source_generation=excluded.source_generation,
                pending_json=excluded.pending_json;
            """;
        cmd.Parameters.AddWithValue("$id", folderId);
        cmd.Parameters.AddWithValue("$generation", generation);
        cmd.Parameters.AddWithValue("$root", scanRoot);
        cmd.Parameters.AddWithValue("$pending", System.Text.Json.JsonSerializer.Serialize(pending));
        return cmd.ExecuteNonQuery() == 1;
    }

    // A monotonic prefix may advance only after a file's catalog commit (or
    // an explicitly logged skipped-file failure) and the regular scan receipt.
    // A change in source membership always invalidates the old frontier.
    // The INSERT SELECT is fenced by the live source generation. A restored
    // source may have a lower generation than a retired receipt; only equal
    // generations share progress, regardless of the numeric ordering.
    private const string FirstPassUpsert = """
        ON CONFLICT(monitored_folder_id,local_directory) DO UPDATE SET
            source_generation=excluded.source_generation,
            completed=CASE
                WHEN excluded.source_generation <>
                     scan_directory_first_pass.source_generation
                THEN excluded.completed
                ELSE MAX(scan_directory_first_pass.completed,excluded.completed)
            END,
            last_file_name=CASE
                WHEN excluded.source_generation <>
                     scan_directory_first_pass.source_generation
                THEN excluded.last_file_name
                WHEN scan_directory_first_pass.completed=1 OR excluded.completed=1
                THEN NULL
                WHEN scan_directory_first_pass.last_file_name IS NULL
                THEN excluded.last_file_name
                WHEN excluded.last_file_name IS NULL
                THEN scan_directory_first_pass.last_file_name
                WHEN excluded.last_file_name COLLATE NOCASE >
                     scan_directory_first_pass.last_file_name COLLATE NOCASE
                THEN excluded.last_file_name
                ELSE scan_directory_first_pass.last_file_name
            END,
            updated_utc=excluded.updated_utc
        """;

    public bool SaveDirectoryFirstPass(long folderId, long generation,
        string directory, string? fileName, bool completed)
    {
        using var admission = _database.EnterCatalogWrite();
        using var connection = _database.OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO scan_directory_first_pass(
                monitored_folder_id,local_directory,source_generation,
                last_file_name,completed,updated_utc)
            SELECT $id,$directory,$generation,$file,$completed,$now
             WHERE EXISTS(
                 SELECT 1 FROM monitored_folders m
                   JOIN scheduler_sources s ON s.canonical_path=m.canonical_path
                  WHERE m.id=$id AND s.desired_present=1
                    AND s.generation=$generation)
            {FirstPassUpsert};
            """;
        cmd.Parameters.AddWithValue("$id", folderId);
        cmd.Parameters.AddWithValue("$directory", directory);
        cmd.Parameters.AddWithValue("$generation", generation);
        cmd.Parameters.AddWithValue("$file", (object?)fileName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$completed", completed ? 1 : 0);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        if (cmd.ExecuteNonQuery() == 1) return true;
        // Diagnose a genuine source supersession without weakening its fence.
        cmd.Parameters.Clear();
        cmd.CommandText = """
            SELECT s.generation, s.desired_present
              FROM monitored_folders m LEFT JOIN scheduler_sources s
                ON s.canonical_path=m.canonical_path WHERE m.id=$id;
            """;
        cmd.Parameters.AddWithValue("$id", folderId);
        using var rejected = cmd.ExecuteReader();
        var live = rejected.Read() && !rejected.IsDBNull(0)
            ? $"generation={rejected.GetInt64(0)}; desired={rejected.GetInt64(1)}"
            : "source absent";
        PCasaDiagnostics.WriteMessage("Scan.FirstPassRejected",
            $"RootId={folderId}; Directory={directory}; ExpectedGeneration={generation}; {live}");
        return false;
    }

    // Upgrade ALL unfinished old scans belonging to the same monitored
    // source, not just the currently selected new job ID. This imports
    // already confirmed subdirectories from older P0 and initial restore
    // attempts without replaying any images or changing those original jobs.
    public void ImportFirstPassFromRegularScans(
        long folderId, long generation)
    {
        using var admission = _database.EnterCatalogWrite();
        using var connection = _database.OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO scan_directory_first_pass(
                monitored_folder_id,local_directory,source_generation,
                last_file_name,completed,updated_utc)
            SELECT j.monitored_folder_id,d.local_directory,j.source_generation,
                   d.last_file_name,d.completed,$now
              FROM scan_resume_directories d
              JOIN scan_resume_jobs j ON j.scan_key=d.scan_key
              JOIN monitored_folders m ON m.id=j.monitored_folder_id
              JOIN scheduler_sources s ON s.canonical_path=m.canonical_path
             WHERE j.monitored_folder_id=$id
               AND j.source_generation=$generation
               AND s.generation=$generation AND s.desired_present=1
            {FirstPassUpsert};
            """;
        cmd.Parameters.AddWithValue("$id", folderId);
        cmd.Parameters.AddWithValue("$generation", generation);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    // A file receipt is durable only AFTER the image's catalog transaction
    // committed. Both the file cursor and its visible progress count are
    // persisted in this single short transaction.
    public bool SaveRegularScanFile(string scanKey, string directory,
        string fileName, int checkedCount, long generation, long epoch)
    {
        return SaveRegularScanReceipt(scanKey, directory,
            fileName, completed: false, checkedCount, generation, epoch);
    }

    public bool CompleteRegularScanDirectory(string scanKey, string directory,
        int checkedCount, long generation, long epoch)
    {
        return SaveRegularScanReceipt(scanKey, directory,
            null, completed: true, checkedCount, generation, epoch);
    }

    private bool SaveRegularScanReceipt(string scanKey, string directory,
        string? fileName, bool completed, int checkedCount,
        long generation, long epoch)
    {
        using var admission = _database.EnterCatalogWrite();
        using var connection = _database.OpenConnection();
        using var tx = connection.BeginTransaction();
        using var validate = connection.CreateCommand();
        validate.Transaction = tx;
        validate.CommandText = """
            UPDATE scan_resume_jobs
            SET checked_count=MAX(checked_count,$count)
            WHERE scan_key=$key AND source_generation=$generation AND scan_epoch=$epoch
              AND EXISTS (
                SELECT 1 FROM monitored_folders m
                JOIN scheduler_sources s ON s.canonical_path=m.canonical_path
                WHERE m.id=scan_resume_jobs.monitored_folder_id
                  AND s.generation=$generation AND s.desired_present=1);
            """;
        validate.Parameters.AddWithValue("$key", scanKey);
        validate.Parameters.AddWithValue("$generation", generation);
        validate.Parameters.AddWithValue("$epoch", epoch);
        validate.Parameters.AddWithValue("$count", checkedCount);
        if (validate.ExecuteNonQuery() != 1)
        {
            tx.Rollback();
            return false;
        }
        using var receipt = connection.CreateCommand();
        receipt.Transaction = tx;
        receipt.CommandText = """
            INSERT INTO scan_resume_directories
                (scan_key,local_directory,last_file_name,completed)
            VALUES ($key,$dir,$file,$completed)
            ON CONFLICT(scan_key,local_directory) DO UPDATE SET
                last_file_name=excluded.last_file_name,
                completed=excluded.completed;
            """;
        receipt.Parameters.AddWithValue("$key", scanKey);
        receipt.Parameters.AddWithValue("$dir", directory);
        receipt.Parameters.AddWithValue("$file", (object?)fileName ?? DBNull.Value);
        receipt.Parameters.AddWithValue("$completed", completed ? 1 : 0);
        receipt.ExecuteNonQuery();

        // A directory timestamp is proof of a successfully enumerated
        // directory only, never of a whole-root cycle. The same source/epoch
        // fence and transaction guard both the checkpoint and timestamp.
        if (completed && scanKey.StartsWith("background:inventory:",
                StringComparison.Ordinal))
        {
            using var verified = connection.CreateCommand();
            verified.Transaction = tx;
            verified.CommandText = """
                INSERT INTO scan_directory_verified
                    (monitored_folder_id,local_directory,
                     source_generation,verified_utc)
                SELECT j.monitored_folder_id,$directory,j.source_generation,$now
                  FROM scan_resume_jobs j
                  JOIN monitored_folders m ON m.id=j.monitored_folder_id
                  JOIN scheduler_sources s ON s.canonical_path=m.canonical_path
                 WHERE j.scan_key=$key AND j.source_generation=$generation
                   AND j.scan_epoch=$epoch AND s.generation=$generation
                   AND s.scan_epoch=$epoch AND s.desired_present=1
                ON CONFLICT(monitored_folder_id,local_directory) DO UPDATE SET
                    source_generation=excluded.source_generation,
                    verified_utc=excluded.verified_utc;
                """;
            verified.Parameters.AddWithValue("$directory", directory);
            verified.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            verified.Parameters.AddWithValue("$key", scanKey);
            verified.Parameters.AddWithValue("$generation", generation);
            verified.Parameters.AddWithValue("$epoch", epoch);
            verified.ExecuteNonQuery();
        }
        tx.Commit();
        return true;
    }

    public void FinishRegularScan(string scanKey, long generation, long epoch)
    {
        using var admission = _database.EnterCatalogWrite();
        using var connection = _database.OpenConnection();
        using var tx = connection.BeginTransaction();
        // Mark a *root-wide* cycle complete only after the caller has
        // enumerated every included subdirectory and reached the scanner's
        // normal success path. The directory receipt itself was written
        // earlier, but is not proof that the subtree was finished.
        long? completedRoot = null;
        if (scanKey.StartsWith("background:inventory:", StringComparison.Ordinal) &&
            scanKey.Contains(":RescanRoot:True:", StringComparison.Ordinal))
        {
            using var root = connection.CreateCommand();
            root.Transaction = tx;
            root.CommandText = """
                SELECT j.monitored_folder_id,j.scan_root,m.local_path
                  FROM scan_resume_jobs j
                  JOIN monitored_folders m ON m.id=j.monitored_folder_id
                  JOIN scheduler_sources s ON s.canonical_path=m.canonical_path
                 WHERE j.scan_key=$key AND j.source_generation=$generation
                   AND j.scan_epoch=$epoch AND s.generation=$generation
                   AND s.scan_epoch=$epoch AND s.desired_present=1;
                """;
            root.Parameters.AddWithValue("$key", scanKey);
            root.Parameters.AddWithValue("$generation", generation);
            root.Parameters.AddWithValue("$epoch", epoch);
            using var reader = root.ExecuteReader();
            if (reader.Read() &&
                string.Equals(FolderExclusionRules.Normalize(reader.GetString(1)),
                    FolderExclusionRules.Normalize(reader.GetString(2)),
                    StringComparison.OrdinalIgnoreCase))
                completedRoot = reader.GetInt64(0);
        }
        if (completedRoot is not null)
        {
            using var verified = connection.CreateCommand();
            verified.Transaction = tx;
            verified.CommandText = """
                INSERT INTO scan_root_review
                    (monitored_folder_id,source_generation,
                     last_completed_utc,retry_after_utc,completed_cycle)
                VALUES ($id,$generation,$now,NULL,
                        (SELECT current_cycle FROM scan_review_cycle WHERE id=1))
                ON CONFLICT(monitored_folder_id) DO UPDATE SET
                    source_generation=excluded.source_generation,
                    last_completed_utc=excluded.last_completed_utc,
                    completed_cycle=excluded.completed_cycle,
                    retry_after_utc=NULL,
                    requested_priority=4;
                """;
            verified.Parameters.AddWithValue("$id", completedRoot.Value);
            verified.Parameters.AddWithValue("$generation", generation);
            verified.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            verified.ExecuteNonQuery();
            AdvanceCheckSequence(connection, tx, completedRoot.Value);
        }

        using var clear = connection.CreateCommand();
        clear.Transaction = tx;
        clear.CommandText = """
            DELETE FROM scan_resume_directories WHERE scan_key=$key
              AND EXISTS (SELECT 1 FROM scan_resume_jobs
                  WHERE scan_key=$key AND source_generation=$generation
                    AND scan_epoch=$epoch);
            """;
        clear.Parameters.AddWithValue("$key", scanKey);
        clear.Parameters.AddWithValue("$generation", generation);
        clear.Parameters.AddWithValue("$epoch", epoch);
        clear.ExecuteNonQuery();
        using var finish = connection.CreateCommand();
        finish.Transaction = tx;
        finish.CommandText = """
            DELETE FROM scan_resume_jobs WHERE scan_key=$key
              AND source_generation=$generation AND scan_epoch=$epoch;
            """;
        finish.Parameters.AddWithValue("$key", scanKey);
        finish.Parameters.AddWithValue("$generation", generation);
        finish.Parameters.AddWithValue("$epoch", epoch);
        finish.ExecuteNonQuery();
        tx.Commit();
    }

    public bool SaveInitialScanFileCursor(
        long folderId, string directory, string fileName,
        long generation, long epoch)
    {
        using var admission = _database.EnterCatalogWrite();
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO initial_scan_file_cursors
                (monitored_folder_id, local_directory, last_file_name,
                 source_generation, scan_epoch, updated_utc)
            SELECT m.id, $directory, $file, $generation, $epoch, $now
            FROM monitored_folders m
            JOIN scheduler_sources s ON s.canonical_path = m.canonical_path
            WHERE m.id = $id AND m.initial_scan_pending = 1
              AND s.generation = $generation AND s.scan_epoch = $epoch
              AND s.desired_present = 1
            ON CONFLICT(monitored_folder_id, local_directory) DO UPDATE SET
                last_file_name = excluded.last_file_name,
                source_generation = excluded.source_generation,
                scan_epoch = excluded.scan_epoch,
                updated_utc = excluded.updated_utc;
            """;
        cmd.Parameters.AddWithValue("$id", folderId);
        cmd.Parameters.AddWithValue("$directory", directory);
        cmd.Parameters.AddWithValue("$file", fileName);
        cmd.Parameters.AddWithValue("$generation", generation);
        cmd.Parameters.AddWithValue("$epoch", epoch);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool CompleteInitialScanDirectory(
        long folderId, string path, long generation, long epoch)
    {
        using var admission = _database.EnterCatalogWrite();
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO initial_scan_directories
                (monitored_folder_id, local_path, source_generation, scan_epoch, completed_utc)
            SELECT m.id, $path, $generation, $epoch, $now
            FROM monitored_folders m
            JOIN scheduler_sources s ON s.canonical_path = m.canonical_path
            WHERE m.id = $id AND m.initial_scan_pending = 1
              AND s.generation = $generation AND s.scan_epoch = $epoch
              AND s.desired_present = 1
            ON CONFLICT(monitored_folder_id, local_path) DO UPDATE SET
                source_generation = excluded.source_generation,
                scan_epoch = excluded.scan_epoch,
                completed_utc = excluded.completed_utc;
            """;
        cmd.Parameters.AddWithValue("$id", folderId);
        cmd.Parameters.AddWithValue("$path", path);
        cmd.Parameters.AddWithValue("$generation", generation);
        cmd.Parameters.AddWithValue("$epoch", epoch);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool CompleteInitialScan(long folderId, long expectedGeneration,
        long? expectedScanEpoch = null)
    {
        using var admission = _database.EnterCatalogWrite();
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE monitored_folders
               SET initial_scan_pending=0, initial_scan_deleted=0,
                   initial_scan_paused=0
            WHERE id = $id AND initial_scan_pending = 1
              AND EXISTS (
                  SELECT 1 FROM scheduler_sources s
                  WHERE s.canonical_path = monitored_folders.canonical_path
                    AND s.generation = $generation AND s.desired_present = 1
                    AND ($scanEpoch IS NULL OR s.scan_epoch = $scanEpoch));
            """;
        update.Parameters.AddWithValue("$id", folderId);
        update.Parameters.AddWithValue("$generation", expectedGeneration);
        update.Parameters.AddWithValue("$scanEpoch", (object?)expectedScanEpoch ?? DBNull.Value);
        var completed = update.ExecuteNonQuery() == 1;
        if (completed)
        {
            AdvanceCheckSequence(connection, transaction, folderId);
            // Checkpoints have no purpose once the initial import is done.
            // Remove them atomically with the durable completion marker.
            using var cleanup = connection.CreateCommand();
            cleanup.Transaction = transaction;
            cleanup.CommandText =
                "DELETE FROM initial_scan_directories WHERE monitored_folder_id = $id;";
            cleanup.Parameters.AddWithValue("$id", folderId);
            cleanup.ExecuteNonQuery();
            using var clearCursors = connection.CreateCommand();
            clearCursors.Transaction = transaction;
            clearCursors.CommandText =
                "DELETE FROM initial_scan_file_cursors WHERE monitored_folder_id = $id;";
            clearCursors.Parameters.AddWithValue("$id", folderId);
            clearCursors.ExecuteNonQuery();
        }
        transaction.Commit();
        return completed;
    }

    public void Remove(long id, IProgress<string>? progress = null)
    {
        // User-visible removal is a single transactional catalog change.
        // Expensive physical thumbnail cleanup is persisted and runs at idle,
        // not while the folder manager is waiting.
        progress?.Report("Ordner aus dem Katalog entfernen …");
        new CatalogRemovalService(_database).DetachMonitoredFolder(id);
        progress?.Report("Ordner entfernt · Cache-Bereinigung erfolgt im Leerlauf");
    }

    public IReadOnlyList<string> GetExcludedPaths(long monitoredFolderId)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT local_path FROM excluded_folders
            WHERE monitored_folder_id = $id
            ORDER BY local_path COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$id", monitoredFolderId);
        using var reader = command.ExecuteReader();
        var result = new List<string>();
        while (reader.Read()) result.Add(reader.GetString(0));
        return result;
    }

    public IReadOnlyList<string> GetIncludedPaths(long monitoredFolderId)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT local_path FROM included_folders
            WHERE monitored_folder_id = $id
            ORDER BY local_path COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$id", monitoredFolderId);
        using var reader = command.ExecuteReader();
        var result = new List<string>();
        while (reader.Read()) result.Add(reader.GetString(0));
        return result;
    }

    public long SetExcluded(long monitoredFolderId, string subfolderPath, bool excluded)
    {
        var monitored = GetAll().FirstOrDefault(item => item.Id == monitoredFolderId)
            ?? throw new InvalidOperationException("Der überwachte Ordner existiert nicht mehr.");
        var normalized = FolderExclusionRules.Normalize(subfolderPath);
        if (!FolderExclusionRules.IsAtOrBelow(normalized, monitored.LocalPath))
        {
            throw new InvalidOperationException(
                "Ordner liegt nicht innerhalb der überwachten Wurzel.");
        }

        using var admission = _database.EnterCatalogWrite(manual:true);
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = excluded
            ? """
              INSERT OR IGNORE INTO excluded_folders
                  (monitored_folder_id, local_path, created_utc)
              VALUES ($id, $path, $now);
              """
            : """
              DELETE FROM excluded_folders
              WHERE monitored_folder_id = $id AND local_path = $path COLLATE NOCASE;
              """;
        command.Parameters.AddWithValue("$id", monitoredFolderId);
        command.Parameters.AddWithValue("$path", normalized);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        var changed = command.ExecuteNonQuery();

        if (excluded)
        {
            // Redundant exclusions nested under a newly excluded parent are
            // removed so re-including the parent behaves predictably.
            using var descendants = connection.CreateCommand();
            descendants.Transaction = transaction;
            descendants.CommandText = """
                SELECT local_path FROM excluded_folders
                WHERE monitored_folder_id = $id;
                """;
            descendants.Parameters.AddWithValue("$id", monitoredFolderId);
            using var reader = descendants.ExecuteReader();
            var redundant = new List<string>();
            while (reader.Read())
            {
                var path = reader.GetString(0);
                if (!string.Equals(path, normalized, StringComparison.OrdinalIgnoreCase) &&
                    FolderExclusionRules.IsAtOrBelow(path, normalized))
                {
                    redundant.Add(path);
                }
            }

            reader.Close();
            foreach (var path in redundant)
            {
                using var delete = connection.CreateCommand();
                delete.Transaction = transaction;
                delete.CommandText = """
                    DELETE FROM excluded_folders
                    WHERE monitored_folder_id = $id AND local_path = $path;
                    """;
                delete.Parameters.AddWithValue("$id", monitoredFolderId);
                delete.Parameters.AddWithValue("$path", path);
                delete.ExecuteNonQuery();
            }
        }

        if (changed > 0)
        {
            // A change to exclusions invalidates old scans in the SAME transaction.
            using var source = connection.CreateCommand();
            source.Transaction = transaction;
            source.CommandText = """
                UPDATE scheduler_sources
                SET generation = generation + 1, updated_utc = $now
                WHERE canonical_path = $path AND desired_present = 1;
                """;
            source.Parameters.AddWithValue("$path", monitored.CanonicalPath);
            source.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            if (source.ExecuteNonQuery() != 1)
                throw new OperationCanceledException("Source removed during exclusion.");
        }
        // Capture the generation inside the decision's own write transaction.
        // A later lookup can observe a different request for this same path.
        using var readGeneration = connection.CreateCommand();
        readGeneration.Transaction = transaction;
        readGeneration.CommandText = """
            SELECT generation FROM scheduler_sources
            WHERE canonical_path = $path AND desired_present = 1;
            """;
        readGeneration.Parameters.AddWithValue("$path", monitored.CanonicalPath);
        var generation = readGeneration.ExecuteScalar();
        if (generation is null)
            throw new OperationCanceledException("Monitored source was removed.");
        transaction.Commit();
        return Convert.ToInt64(generation);
    }

    // Starting a newer scan invalidates ONLY the older inventory's authority
    // to prune missing paths. It must not invalidate already completed EXIF,
    // thumbnails, or the enumeration cursor of a suspended older scan.
    // Source generation remains reserved for remove/re-add/exclusion changes.
    public long BeginManualScan(string canonicalPath)
    {
        using var admission = _database.EnterCatalogWrite(manual:true);
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE scheduler_sources
            SET scan_epoch = scan_epoch + 1, updated_utc = $now
            WHERE canonical_path = $path AND desired_present = 1
            RETURNING scan_epoch;
            """;
        update.Parameters.AddWithValue("$path", canonicalPath);
        update.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        var generation = update.ExecuteScalar();
        if (generation is null)
            throw new OperationCanceledException(
                "Der überwachte Ordner wurde inzwischen entfernt.");
        transaction.Commit();
        return Convert.ToInt64(generation);
    }

    // Every asynchronous operation captures this token before starting work.
    // A token is valid only while the same source is still desired at the
    // same generation. No old scan or cleanup may commit after re-inclusion.
    public long GetScanEpoch(string canonicalPath)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT scan_epoch FROM scheduler_sources WHERE canonical_path = $path AND desired_present = 1;";
        command.Parameters.AddWithValue("$path", canonicalPath);
        return command.ExecuteScalar() is { } epoch
            ? Convert.ToInt64(epoch)
            : throw new OperationCanceledException("The monitored source was removed.");
    }

    public (long Generation, bool DesiredPresent)? GetSourceState(string canonicalPath)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT generation, desired_present
            FROM scheduler_sources
            WHERE canonical_path = $path;
            """;
        command.Parameters.AddWithValue("$path", canonicalPath);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        return (reader.GetInt64(0), reader.GetInt64(1) != 0);
    }

    public bool IsCurrentSourceGeneration(string canonicalPath, long generation, bool desiredPresent)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM scheduler_sources
                WHERE canonical_path = $path
                  AND generation = $generation
                  AND desired_present = $desired
            );
            """;
        command.Parameters.AddWithValue("$path", canonicalPath);
        command.Parameters.AddWithValue("$generation", generation);
        command.Parameters.AddWithValue("$desired", desiredPresent ? 1 : 0);
        return Convert.ToInt32(command.ExecuteScalar()) != 0;
    }

    public void SetServerSync(long id, bool enabled)
    {
        using var admission = _database.EnterCatalogWrite(manual:true);
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE monitored_folders
            SET server_sync_enabled = CASE
                WHEN is_network = 1 AND substr(canonical_path, 1, 2) = '\\' THEN $enabled
                ELSE 0
            END
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);
        command.ExecuteNonQuery();
    }
}

