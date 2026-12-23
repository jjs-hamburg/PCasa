using System.IO;
using Microsoft.Data.Sqlite;
using PCasa.App.Services;

namespace PCasa.App.Data;

/// <summary>
/// Sole durable commit boundary for an entire folder-manager OK decision.
/// No dialog checkbox writes to the database or starts a scanner. Root,
/// exclusion and source-generation changes are atomic; foreign-key cascades
/// remove obsolete catalog rows in this same transaction.
/// </summary>
public sealed class FolderManagerSelectionService
{
    private readonly LocalDatabase _database;

    public FolderManagerSelectionService(LocalDatabase database) => _database = database;

    public readonly record struct ExplorerRegistration(
        bool Changed, bool CreatedRoot, bool AcknowledgeTargetedPending = false);

    // The manager's one transaction is also the only Explorer registration
    // path. An excluded direct child belongs to its existing monitored root:
    // reactivate its checkbox, never create a duplicate independent root.
    public ExplorerRegistration EnsureMonitoredFolder(string path,
        CancellationToken cancellationToken = default,string? moveOperationId=null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = FolderExclusionRules.Normalize(path);
        var repository = new FolderRepository(_database);
        var roots = repository.GetAll();
        var covering = FolderExclusionRules.FindOwner(normalized, roots);

        var choices = roots.Select(root => new FolderManagerRootChoice(
            root.LocalPath, repository.GetExcludedPaths(root.Id).ToArray(),
            root.ServerSyncEnabled, repository.GetIncludedPaths(root.Id).ToArray())).ToList();
        if (covering is not null)
        {
            var pendingBefore = repository.GetPendingInitialScans().Any(
                pending => pending.Id == covering.Id);
            var exclusions = repository.GetExcludedPaths(covering.Id);
            var inclusions = repository.GetIncludedPaths(covering.Id);
            if (!FolderExclusionRules.IsExcluded(normalized, exclusions, inclusions))
                return new ExplorerRegistration(false, false);

            // Re-include this exact subtree even if its ancestor remains
            // excluded. Never make its siblings visible as a side effect.
            choices = choices.Select(choice =>
            {
                if (!string.Equals(FolderExclusionRules.Normalize(choice.LocalPath),
                        FolderExclusionRules.Normalize(covering.LocalPath),
                        StringComparison.OrdinalIgnoreCase))
                    return choice;
                var wantedExclusions = choice.ExcludedPaths
                    .Where(path => !FolderExclusionRules.IsAtOrBelow(path, normalized))
                    .ToArray();
                var wantedInclusions = (choice.IncludedPaths ?? Array.Empty<string>())
                    .Where(path => !FolderExclusionRules.IsAtOrBelow(path, normalized))
                    .ToList();
                if (FolderExclusionRules.IsExcluded(
                        normalized, wantedExclusions, wantedInclusions))
                    wantedInclusions.Add(normalized);
                return choice with
                {
                    ExcludedPaths = wantedExclusions,
                    IncludedPaths = wantedInclusions
                };
            }).ToList();
            var changed = Apply(new FolderManagerSelection(
                choices, BackgroundScanSettings.Load().Enabled),
                cancellationToken,moveOperationId);
            // Reactivating one previously excluded child creates a durable
            // initial-import marker for its parent. If its parent was already
            // fully imported, the successful targeted manual scan can
            // acknowledge that NEW marker. Pre-existing pending imports remain.
            return new ExplorerRegistration(changed, false,
                AcknowledgeTargetedPending: changed && !pendingBefore);
        }

        // No monitored ancestor exists: only now is this a new root.
        choices.Add(new FolderManagerRootChoice(normalized, [], false));
        return new ExplorerRegistration(Apply(new FolderManagerSelection(
            choices, BackgroundScanSettings.Load().Enabled),
            cancellationToken,moveOperationId), true);
    }

    // Existing catalogs can contain independent nested scan scopes. Flatten
    // them using the same atomic selection transition as a new manager OK.
    // The persisted mappings are authoritative, even with an offline NAS.
    public bool ConsolidateExistingRoots(CancellationToken cancellationToken = default)
    {
        var repository = new FolderRepository(_database);
        var roots = repository.GetAll();
        if (!roots.Any(child => roots.Any(parent => parent.Id != child.Id &&
                CanAbsorb(new(parent.LocalPath,parent.CanonicalPath,parent.IsNetwork),
                    new(child.LocalPath,child.CanonicalPath,child.IsNetwork)) &&
                parent.ServerSyncEnabled == child.ServerSyncEnabled))) return false;
        var choices = roots.Select(root => new FolderManagerRootChoice(root.LocalPath,
            repository.GetExcludedPaths(root.Id),root.ServerSyncEnabled,
            repository.GetIncludedPaths(root.Id))).ToArray();
        return Apply(new FolderManagerSelection(choices,true),
            cancellationToken,preserveExistingImages:true);
    }

    private static bool CanAbsorb(PathClassification parent,PathClassification child)
    {
        if (parent.IsNetwork != child.IsNetwork ||
            string.Equals(parent.LocalPath,child.LocalPath,StringComparison.OrdinalIgnoreCase) ||
            !FolderExclusionRules.IsAtOrBelow(child.LocalPath,parent.LocalPath)) return false;
        var relative = Path.GetRelativePath(parent.LocalPath,child.LocalPath).Replace('\\','/');
        var expected = parent.CanonicalPath.Replace('\\','/').TrimEnd('/') + "/" + relative;
        return string.Equals(expected,child.CanonicalPath.Replace('\\','/').TrimEnd('/'),
            StringComparison.OrdinalIgnoreCase);
    }

    private static (FolderManagerRootChoice Choice, PathClassification Classified)[] NormalizeRoots(
        (FolderManagerRootChoice Choice, PathClassification Classified)[] requested)
    {
        var result = new List<(FolderManagerRootChoice Choice,PathClassification Classified)>();
        foreach (var child in requested.OrderBy(x => x.Classified.LocalPath.Length))
        {
            // Different explicitly configured server-sync scopes and mismatched
            // stored network mappings must not be silently broadened.
            var owner = result.FindLastIndex(parent => CanAbsorb(parent.Classified,child.Classified));
            if (owner < 0 || result[owner].Choice.ServerSyncEnabled != child.Choice.ServerSyncEnabled)
            {
                result.Add(child);
                continue;
            }

            var parent = result[owner];
            var exclusions = parent.Choice.ExcludedPaths.Select(FolderExclusionRules.Normalize)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var inclusions = (parent.Choice.IncludedPaths ?? Array.Empty<string>())
                .Select(FolderExclusionRules.Normalize).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var path = child.Classified.LocalPath;
            // Under an independent child it was the child's own policy
            // (including its default inclusion) that governed the subtree.
            exclusions.RemoveWhere(rule => FolderExclusionRules.IsAtOrBelow(rule,path));
            inclusions.RemoveWhere(rule => FolderExclusionRules.IsAtOrBelow(rule,path));
            if (FolderExclusionRules.IsExcluded(path,exclusions,inclusions)) inclusions.Add(path);
            exclusions.UnionWith(child.Choice.ExcludedPaths.Select(FolderExclusionRules.Normalize));
            inclusions.UnionWith((child.Choice.IncludedPaths ?? Array.Empty<string>())
                .Select(FolderExclusionRules.Normalize));
            result[owner] = (parent.Choice with { ExcludedPaths = exclusions.ToArray(),
                IncludedPaths = inclusions.ToArray() },parent.Classified);
        }
        return result.ToArray();
    }

    public bool Apply(FolderManagerSelection selection, CancellationToken cancellationToken = default,string? moveOperationId=null, bool preserveExistingImages=false)
    {
        ArgumentNullException.ThrowIfNull(selection);

        // UNC classification may consult a network provider: do it BEFORE
        // holding the catalog/cache commit lock.
        var stored = new FolderRepository(_database).GetAll()
            .ToDictionary(root => FolderExclusionRules.Normalize(root.LocalPath),
                StringComparer.OrdinalIgnoreCase);
        var desired = selection.Roots.Select(choice => (
            Choice: choice,
            Classified: stored.TryGetValue(FolderExclusionRules.Normalize(choice.LocalPath),out var root)
                ? new PathClassification(root.LocalPath,root.CanonicalPath,root.IsNetwork)
                : PathClassifier.Classify(choice.LocalPath))).ToArray();
        if (desired.Select(x => x.Classified.LocalPath).Distinct(
                StringComparer.OrdinalIgnoreCase).Count() != desired.Length)
            throw new ArgumentException("Ein Überwachungsordner wurde mehrfach ausgewählt.");
        foreach (var (choice,classified) in desired)
            foreach (var rule in choice.ExcludedPaths.Concat(choice.IncludedPaths ?? Array.Empty<string>()))
                if (!FolderExclusionRules.IsAtOrBelow(rule,classified.LocalPath) ||
                    string.Equals(FolderExclusionRules.Normalize(rule),
                        FolderExclusionRules.Normalize(classified.LocalPath),StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException($"Ordnerregel liegt außerhalb einer Unterstruktur: {rule}");
        desired = NormalizeRoots(desired);

        lock (CatalogRemovalService.CacheLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var admission = _database.EnterCatalogWrite(manual:true, token:cancellationToken);
            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction();
            long CountImages()
            {
                using var count = Command(connection,transaction,"SELECT COUNT(*) FROM images;");
                return Convert.ToInt64(count.ExecuteScalar());
            }
            var before = preserveExistingImages ? CountImages() : 0;
            var existing = new Dictionary<string, (long Id, string Canonical)>(
                StringComparer.OrdinalIgnoreCase);

            using (var all = Command(connection, transaction, """
                SELECT id, local_path, canonical_path FROM monitored_folders;
                """))
            using (var reader = all.ExecuteReader())
            {
                while (reader.Read())
                    existing.Add(reader.GetString(1), (reader.GetInt64(0), reader.GetString(2)));
            }

            var selectedPaths = desired.Select(x => x.Classified.LocalPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var modified = false;
            var reclaim = false;
            var timestamp = DateTime.UtcNow.ToString("O");

            var desiredRootIds = new Dictionary<string, long>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var (choice, classified) in desired)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long id;
                if (existing.TryGetValue(classified.LocalPath, out var current))
                    id = current.Id;
                else
                {
                    if(CatalogRenameService.HasUncommittedMove(connection,transaction,classified.LocalPath,moveOperationId))
                        throw new DurablePackageRetryException("Pending folder transfer protects monitoring configuration.");
                    using (var insert = Command(connection, transaction, """
                        INSERT INTO monitored_folders (
                            local_path, canonical_path, is_network,
                            server_sync_enabled, created_utc, initial_scan_pending)
                        VALUES ($local, $canonical, $network, $sync, $now, 1)
                        RETURNING id;
                        """))
                    {
                        insert.Parameters.AddWithValue("$local", classified.LocalPath);
                        insert.Parameters.AddWithValue("$canonical", classified.CanonicalPath);
                        insert.Parameters.AddWithValue("$network", classified.IsNetwork ? 1 : 0);
                        insert.Parameters.AddWithValue("$sync",
                            classified.IsNetwork && classified.CanonicalPath.StartsWith(@"\\",
                                StringComparison.Ordinal) && choice.ServerSyncEnabled ? 1 : 0);
                        insert.Parameters.AddWithValue("$now", timestamp);
                        id = Convert.ToInt64(insert.ExecuteScalar());
                    }

                    using (var source = Command(connection, transaction, """
                        INSERT INTO scheduler_sources (
                            canonical_path, generation, desired_present, updated_utc)
                        VALUES ($path, 1, 1, $now)
                        ON CONFLICT(canonical_path) DO UPDATE SET
                            generation = generation + 1,
                            desired_present = 1,
                            updated_utc = excluded.updated_utc;
                        """))
                    {
                        source.Parameters.AddWithValue("$path", classified.CanonicalPath);
                        source.Parameters.AddWithValue("$now", timestamp);
                        source.ExecuteNonQuery();
                    }
                    modified = true;
                }

                desiredRootIds[classified.LocalPath] = id;
                var wanted = choice.ExcludedPaths.Select(FolderExclusionRules.Normalize)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                foreach (var excluded in wanted)
                    if (!FolderExclusionRules.IsAtOrBelow(excluded, classified.LocalPath))
                        throw new ArgumentException($"Ausschluss liegt außerhalb der Wurzel: {excluded}");

                // Folder manager and context-menu exclusions share this one
                // transactional transition: desired rules, source generation,
                // catalog rows and deferred cache-reclaim intent.
                var included = (choice.IncludedPaths ?? Array.Empty<string>())
                    .Select(FolderExclusionRules.Normalize)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var transition = ApplyExclusionSet(connection, transaction, id,
                    classified.LocalPath, classified.CanonicalPath, wanted,
                    included, cancellationToken,moveOperationId);
                if (transition.Changed)
                {
                    modified = true;
                    reclaim |= transition.Removed > 0;
                }

                using (var sync = Command(connection, transaction, """
                    UPDATE monitored_folders SET server_sync_enabled = $enabled
                    WHERE id = $id AND server_sync_enabled != $enabled;
                    """))
                {
                    sync.Parameters.AddWithValue("$id", id);
                    sync.Parameters.AddWithValue("$enabled",
                        classified.IsNetwork &&
                        classified.CanonicalPath.StartsWith(@"\\", StringComparison.Ordinal) &&
                        choice.ServerSyncEnabled ? 1 : 0);
                    if (sync.ExecuteNonQuery() > 0) modified = true;
                }
            }

            // IMPORTANT: Existing monitored roots must be removed LAST.
            // If a user replaces a broad root (e.g. a whole drive) with
            // selected already-indexed descendants, cascading the old root
            // first would destroy image IDs, GPS/tags and thumbnail mappings.
            // Rehome covered catalog records inside this SAME transaction.
            // This is a general root-to-roots transition, never S:-specific.
            var retainedRoots = desired.Select(x => (
                Path: x.Classified.LocalPath,
                Id: desiredRootIds[x.Classified.LocalPath],
                Excluded: x.Choice.ExcludedPaths,
                Included: x.Choice.IncludedPaths ?? Array.Empty<string>()))
                .OrderByDescending(x => x.Path.Length)
                .ToArray();
            foreach (var (path, old) in existing)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (selectedPaths.Contains(path)) continue;
                if(CatalogRenameService.HasUncommittedMove(connection,transaction,path,moveOperationId))
                    throw new DurablePackageRetryException("Pending folder transfer protects monitoring configuration.");
                RehomeCatalogRows(connection, transaction, old.Id,
                    retainedRoots.Select(target =>
                        (target.Path, target.Id, target.Excluded, target.Included)).ToArray(),
                    cancellationToken);
                var absorbed = retainedRoots.FirstOrDefault(target =>
                    FolderExclusionRules.IsAtOrBelow(path,target.Path));
                if (absorbed.Id != 0)
                {
                    using var pending = Command(connection,transaction,"""
                        UPDATE monitored_folders SET initial_scan_pending=1, initial_scan_deleted=0
                        WHERE id=$id;
                        UPDATE scheduler_sources SET generation=generation+1,updated_utc=$now
                        WHERE canonical_path=(SELECT canonical_path FROM monitored_folders WHERE id=$id);
                        """);
                    pending.Parameters.AddWithValue("$id",absorbed.Id);
                    pending.Parameters.AddWithValue("$now",timestamp);
                    pending.ExecuteNonQuery();
                }
            }

            // Obsolete root sources are then invalidated and deleted. Image
            // rows no longer under any requested root retain their deliberate
            // remove-from-PCasa semantics; covered images keep their IDs.
            foreach (var (path, old) in existing)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (selectedPaths.Contains(path)) continue;
                var oldHadImages = false;

                using (var stale = Command(connection, transaction, """
                    UPDATE scheduler_sources
                    SET generation = generation + 1, desired_present = 0,
                        updated_utc = $now
                    WHERE canonical_path = $path;
                    """))
                {
                    stale.Parameters.AddWithValue("$path", old.Canonical);
                    stale.Parameters.AddWithValue("$now", timestamp);
                    stale.ExecuteNonQuery();
                }
                using (var count = Command(connection, transaction,
                    "SELECT COUNT(*) FROM images WHERE folder_id=$id;"))
                {
                    count.Parameters.AddWithValue("$id", old.Id);
                    oldHadImages = Convert.ToInt64(count.ExecuteScalar()) > 0;
                }
                using (var delete = Command(connection, transaction,
                    "DELETE FROM monitored_folders WHERE id = $id;"))
                {
                    delete.Parameters.AddWithValue("$id", old.Id);
                    delete.ExecuteNonQuery();
                }
                // Do not discard packed thumbnails for images that have
                // just been reassigned to another requested monitoring root.
                // Only actually removed images require idle cache cleanup.
                reclaim |= oldHadImages;
                modified = true;
            }

            // All staged face rules are installed before any face results
            // are purged. Only the final accepted folder selection matters.
            // A staged change for a subsequently removed/excluded directory
            // is intentionally ignored. Newly created roots already have IDs.
            bool faceModified = false;
            using (var faceRule = Command(connection, transaction, """
                INSERT INTO face_folder_rules(monitored_folder_id,local_path,enabled)
                VALUES($id,$path,$enabled)
                ON CONFLICT(monitored_folder_id,local_path) DO UPDATE SET enabled=excluded.enabled
                WHERE face_folder_rules.enabled!=excluded.enabled;
                """))
            {
                var ownerParameter = faceRule.Parameters.Add("$id", SqliteType.Integer);
                var pathParameter = faceRule.Parameters.Add("$path", SqliteType.Text);
                var enabledParameter = faceRule.Parameters.Add("$enabled", SqliteType.Integer);
                foreach (var (path, enabled) in selection.FaceRules)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var normalized = FolderExclusionRules.Normalize(path);
                    var owner = retainedRoots.FirstOrDefault(root =>
                        FolderExclusionRules.IsAtOrBelow(normalized, root.Path));
                    if (owner.Id == 0 || FolderExclusionRules.IsExcluded(normalized,
                        owner.Excluded, owner.Included)) continue;
                    ownerParameter.Value = owner.Id;
                    pathParameter.Value = normalized;
                    enabledParameter.Value = enabled ? 1 : 0;
                    faceModified |= faceRule.ExecuteNonQuery() > 0;
                }
            }
            // A root removal can cascade-delete an enabling rule while
            // rehomed images survive. Fence old tickets and remove any face
            // analysis which no longer has an effective enabling rule.
            if ((faceModified || modified) && !preserveExistingImages)
                FaceCatalogRepository.FolderPathsChanged(connection, transaction);
            modified |= faceModified;

            if (reclaim)
            {
                using var maintenance = Command(connection, transaction, """
                    UPDATE cache_maintenance
                    SET cleanup_pending = 1, request_generation = request_generation + 1
                    WHERE id = 1;
                    """);
                maintenance.ExecuteNonQuery();
            }
            cancellationToken.ThrowIfCancellationRequested();
            // An automatic topology repair is not permission to remove
            // any indexed photo (even a legacy inconsistent exclusion).
            if (preserveExistingImages && CountImages() != before)
                throw new InvalidDataException("Consolidation would remove existing catalog images.");
            transaction.Commit();
            return modified;
        }
    }


    // The ONE atomic root transition for every drive and NAS share.
    // No disk or SMB access; ownership follows normalized indexed paths.
    // Moving a row only updates its owner key, so all image IDs, EXIF/GPS,
    // tags, undo associations and packed thumbnail_entries remain intact.
    private static void RehomeCatalogRows(
        SqliteConnection connection, SqliteTransaction tx, long removedRootId,
        IReadOnlyList<(string Path, long Id, IReadOnlyList<string> Excluded,
            IReadOnlyList<string> Included)> desired,
        CancellationToken token)
    {
        long? FindTarget(string localPath)
        {
            foreach (var target in desired)
            {
                if (FolderExclusionRules.IsAtOrBelow(localPath, target.Path) &&
                    !FolderExclusionRules.IsExcluded(localPath, target.Excluded,
                        target.Included))
                    return target.Id;
            }
            return null;
        }

        void TransferRows(string table, string idColumn, string ownerColumn)
        {
            var found = new List<(long Id, string Path)>();
            using (var select = Command(connection, tx,
                $"SELECT {idColumn},local_path FROM {table} WHERE {ownerColumn}=$root;"))
            {
                select.Parameters.AddWithValue("$root", removedRootId);
                using var reader = select.ExecuteReader();
                while (reader.Read())
                    found.Add((reader.GetInt64(0), reader.GetString(1)));
            }
            using var update = Command(connection, tx,
                $"UPDATE {table} SET {ownerColumn}=$owner WHERE {idColumn}=$id AND {ownerColumn}=$old;");
            update.Parameters.AddWithValue("$old", removedRootId);
            var ownerParam = update.Parameters.Add("$owner", SqliteType.Integer);
            var idParam = update.Parameters.Add("$id", SqliteType.Integer);
            foreach (var record in found)
            {
                token.ThrowIfCancellationRequested();
                if (FindTarget(record.Path) is not long owner) continue;
                ownerParam.Value = owner;
                idParam.Value = record.Id;
                update.ExecuteNonQuery();
            }
        }

        // Move photo_folders FIRST to avoid deleting their identity when the
        // old root is removed; then the images' own folder_id.
        TransferRows("photo_folders", "id", "monitored_folder_id");
        TransferRows("images", "id", "folder_id");

        var faceRules = new List<(string Path,bool Enabled)>();
        using (var select = Command(connection,tx,
            "SELECT local_path,enabled FROM face_folder_rules WHERE monitored_folder_id=$root;"))
        {
            select.Parameters.AddWithValue("$root",removedRootId);
            using var reader = select.ExecuteReader();
            while(reader.Read()) faceRules.Add((reader.GetString(0),reader.GetBoolean(1)));
        }
        using (var face = Command(connection,tx,"""
            INSERT INTO face_folder_rules(monitored_folder_id,local_path,enabled)
            VALUES($owner,$path,$enabled)
            ON CONFLICT(monitored_folder_id,local_path) DO UPDATE SET enabled=excluded.enabled;
            """))
        {
            var ownerParam=face.Parameters.Add("$owner",SqliteType.Integer);
            var pathParam=face.Parameters.Add("$path",SqliteType.Text);
            var enabledParam=face.Parameters.Add("$enabled",SqliteType.Integer);
            foreach(var rule in faceRules)
            {
                token.ThrowIfCancellationRequested();
                // Rules beneath an excluded ancestor can still apply to
                // its re-included descendants. Keep the policy boundary.
                var target=desired.FirstOrDefault(x => FolderExclusionRules.IsAtOrBelow(rule.Path,x.Path));
                if(target.Id==0)continue;
                ownerParam.Value=target.Id;pathParam.Value=rule.Path;enabledParam.Value=rule.Enabled?1:0;
                face.ExecuteNonQuery();
            }
        }

        var directories = new List<(string Path, string CreatedUtc)>();
        using (var select = Command(connection, tx, """
            SELECT local_path,created_utc FROM created_photo_directories
            WHERE monitored_folder_id=$root;
            """))
        {
            select.Parameters.AddWithValue("$root", removedRootId);
            using var reader = select.ExecuteReader();
            while (reader.Read())
                directories.Add((reader.GetString(0), reader.GetString(1)));
        }
        using var insert = Command(connection, tx, """
            INSERT OR IGNORE INTO created_photo_directories (
                monitored_folder_id,local_path,created_utc)
            VALUES ($owner,$path,$created);
            """);
        var dOwner = insert.Parameters.Add("$owner", SqliteType.Integer);
        var dPath = insert.Parameters.Add("$path", SqliteType.Text);
        var dCreated = insert.Parameters.Add("$created", SqliteType.Text);
        foreach (var entry in directories)
        {
            token.ThrowIfCancellationRequested();
            if (FindTarget(entry.Path) is not long owner) continue;
            dOwner.Value = owner;
            dPath.Value = entry.Path;
            dCreated.Value = entry.CreatedUtc;
            insert.ExecuteNonQuery();
        }
    }

    public readonly record struct ExclusionTransition(bool Changed, int Removed);

    // Explicit single-subtree decision. This is a complete durable operation,
    // not a metadata update followed by a second cleanup request. The root
    // decision in the folder manager uses the SAME ApplyExclusionSet method.
    public ExclusionTransition ChangeExclusion(long folderId, string path,
        bool excluded, CancellationToken cancellationToken = default)
    {
        var normalized = FolderExclusionRules.Normalize(path);
        lock (CatalogRemovalService.CacheLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var admission = _database.EnterCatalogWrite(manual:true, token:cancellationToken);
            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction();
            string rootPath;
            string canonicalPath;
            using (var root = Command(connection, transaction,
                "SELECT local_path, canonical_path FROM monitored_folders WHERE id=$id;"))
            {
                root.Parameters.AddWithValue("$id", folderId);
                using var reader = root.ExecuteReader();
                if (!reader.Read())
                    throw new OperationCanceledException(
                        "Der überwachte Ordner ist inzwischen entfernt.");
                rootPath = reader.GetString(0);
                canonicalPath = reader.GetString(1);
            }
            if (!FolderExclusionRules.IsAtOrBelow(normalized, rootPath) ||
                string.Equals(normalized,
                    FolderExclusionRules.Normalize(rootPath),
                    StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException(
                    "Nur Unterordner innerhalb einer überwachten Wurzel dürfen ausgeschlossen werden.");

            var wanted = ReadExcludedPaths(connection, transaction, folderId);
            var inclusions = ReadIncludedPaths(connection, transaction, folderId);
            // A toggle sets the complete selected subtree. Existing deeper
            // overrides below this path are intentionally superseded.
            wanted.RemoveWhere(current =>
                FolderExclusionRules.IsAtOrBelow(current, normalized));
            inclusions.RemoveWhere(current =>
                FolderExclusionRules.IsAtOrBelow(current, normalized));
            if (excluded)
            {
                if (!FolderExclusionRules.IsExcluded(normalized, wanted, inclusions))
                    wanted.Add(normalized);
            }
            else if (FolderExclusionRules.IsExcluded(normalized, wanted, inclusions))
                inclusions.Add(normalized);

            var transition = ApplyExclusionSet(connection, transaction,
                folderId, rootPath, canonicalPath, wanted, inclusions,
                cancellationToken);
            if (transition.Removed > 0)
            {
                using var cleanup = Command(connection, transaction, """
                    UPDATE cache_maintenance
                    SET cleanup_pending=1, request_generation=request_generation+1
                    WHERE id=1;
                    """);
                cleanup.ExecuteNonQuery();
            }
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
            return transition;
        }
    }


    // Startup repair for durable exclusions written by older, split-phase
    // context operations. The desired rules are already in SQLite; only
    // catalog rows that violate them can be removed. No network probe or
    // original-file mutation occurs here.
    public int ReconcilePersistedExclusions(
        CancellationToken cancellationToken = default)
    {
        lock (CatalogRemovalService.CacheLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var admission = _database.EnterCatalogWrite(manual:false, token:cancellationToken);
            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction();
            var roots = new List<(long Id, string Local, string Canonical)>();
            using (var query = Command(connection, transaction, """
                SELECT id, local_path, canonical_path FROM monitored_folders;
                """))
            using (var reader = query.ExecuteReader())
            {
                while (reader.Read())
                    roots.Add((reader.GetInt64(0), reader.GetString(1),
                        reader.GetString(2)));
            }

            var removed = 0;
            foreach (var root in roots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var persisted = ReadExcludedPaths(connection, transaction, root.Id);
                if (persisted.Count == 0) continue;
                var included = ReadIncludedPaths(connection, transaction, root.Id);
                var outcome = ApplyExclusionSet(connection, transaction,
                    root.Id, root.Local, root.Canonical, persisted,
                    included, cancellationToken);
                removed += outcome.Removed;
            }
            if (removed > 0)
            {
                using var cleanup = Command(connection, transaction, """
                    UPDATE cache_maintenance
                    SET cleanup_pending=1, request_generation=request_generation+1
                    WHERE id=1;
                    """);
                cleanup.ExecuteNonQuery();
            }
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
            return removed;
        }
    }

    private static HashSet<string> ReadExcludedPaths(
        SqliteConnection connection, SqliteTransaction transaction, long folderId)
    {
        using var read = Command(connection, transaction, """
            SELECT local_path FROM excluded_folders WHERE monitored_folder_id=$id;
            """);
        read.Parameters.AddWithValue("$id", folderId);
        using var reader = read.ExecuteReader();
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read()) result.Add(reader.GetString(0));
        return result;
    }

    private static HashSet<string> ReadIncludedPaths(
        SqliteConnection connection, SqliteTransaction transaction, long folderId)
    {
        using var read = Command(connection, transaction, """
            SELECT local_path FROM included_folders WHERE monitored_folder_id=$id;
            """);
        read.Parameters.AddWithValue("$id", folderId);
        using var reader = read.ExecuteReader();
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read()) result.Add(reader.GetString(0));
        return result;
    }

    // A complete, atomic rule-set and catalog transaction. Longest matching
    // directory rule wins; a deliberately included child survives pruning
    // of its excluded parent without losing image IDs or metadata.
    private static ExclusionTransition ApplyExclusionSet(
        SqliteConnection connection, SqliteTransaction transaction,
        long folderId, string rootPath, string canonicalPath,
        IEnumerable<string> targetPaths, IEnumerable<string> includedPaths,
        CancellationToken cancellationToken,string? moveOperationId=null)
    {
        var wanted = targetPaths.Select(FolderExclusionRules.Normalize)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var included = includedPaths.Select(FolderExclusionRules.Normalize)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in wanted.Concat(included))
            if (!FolderExclusionRules.IsAtOrBelow(path, rootPath) ||
                string.Equals(path, FolderExclusionRules.Normalize(rootPath),
                    StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException(
                    $"Ordnerregel liegt außerhalb einer Unterstruktur: {path}");
        if (wanted.Overlaps(included))
            throw new ArgumentException("Ordner darf nicht gleichzeitig ein- und ausgeschlossen sein.");

        var previous = ReadExcludedPaths(connection, transaction, folderId);
        var previousInclusions = ReadIncludedPaths(connection, transaction, folderId);
        var rulesChanged = !previous.SetEquals(wanted) ||
                           !previousInclusions.SetEquals(included);

        if(rulesChanged)
        {
            var changedPaths=previous.Except(wanted,StringComparer.OrdinalIgnoreCase)
                .Concat(wanted.Except(previous,StringComparer.OrdinalIgnoreCase))
                .Concat(previousInclusions.Except(included,StringComparer.OrdinalIgnoreCase))
                .Concat(included.Except(previousInclusions,StringComparer.OrdinalIgnoreCase));
            if(changedPaths.Any(path=>CatalogRenameService.HasUncommittedMove(connection,transaction,path,moveOperationId)))
                throw new DurablePackageRetryException("Pending folder transfer protects monitoring configuration.");
        }
        // Select only indexed images below excluded rules, not all 500k.
        // A more-specific inclusion protects its image IDs and metadata.
        var obsolete = new HashSet<long>();
        foreach (var excluded in wanted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var find = Command(connection, transaction, """
                SELECT id, local_path FROM images WHERE folder_id=$id AND
                    (local_path=$path COLLATE NOCASE OR
                     substr(local_path,1,length($prefix))=$prefix COLLATE NOCASE);
                """);
            find.Parameters.AddWithValue("$id", folderId);
            find.Parameters.AddWithValue("$path", excluded);
            find.Parameters.AddWithValue("$prefix",
                Path.TrimEndingDirectorySeparator(excluded) + "\\");
            using var reader = find.ExecuteReader();
            while (reader.Read())
            {
                if (FolderExclusionRules.IsExcluded(
                        reader.GetString(1), wanted, included))
                    obsolete.Add(reader.GetInt64(0));
            }
        }
        if (!rulesChanged && obsolete.Count == 0)
            return new ExclusionTransition(false, 0);

        cancellationToken.ThrowIfCancellationRequested();
        if (rulesChanged)
        {
            foreach (var table in new[] { "excluded_folders", "included_folders" })
            {
                using var clear = Command(connection, transaction,
                    $"DELETE FROM {table} WHERE monitored_folder_id=$id;");
                clear.Parameters.AddWithValue("$id", folderId);
                clear.ExecuteNonQuery();
            }
            foreach (var (table, paths) in new[]
                     {
                         (Table: "excluded_folders", Paths: wanted),
                         (Table: "included_folders", Paths: included)
                     })
            {
                using var insert = Command(connection, transaction,
                    $"INSERT INTO {table}(monitored_folder_id, local_path, created_utc) " +
                    "VALUES($id,$path,$now);");
                insert.Parameters.AddWithValue("$id", folderId);
                var pathParam = insert.Parameters.Add("$path", SqliteType.Text);
                insert.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
                foreach (var path in paths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    pathParam.Value = path;
                    insert.ExecuteNonQuery();
                }
            }
        }

        // Source generation and visible catalog change share one commit.
        using (var advance = Command(connection, transaction, """
            UPDATE scheduler_sources
            SET generation=generation+1, updated_utc=$now
            WHERE canonical_path=$canonical AND desired_present=1;
            """))
        {
            advance.Parameters.AddWithValue("$canonical", canonicalPath);
            advance.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            if (advance.ExecuteNonQuery() != 1)
                throw new OperationCanceledException(
                    "Der Überwachungsordner wurde inzwischen entfernt.");
        }

        if (rulesChanged && (previous.Except(wanted).Any() ||
                             included.Except(previousInclusions).Any()))
        {
            using var pending = Command(connection, transaction, """
                UPDATE monitored_folders
                   SET initial_scan_pending=1, initial_scan_deleted=0,
                       initial_scan_paused=0 WHERE id=$id;
                """);
            pending.Parameters.AddWithValue("$id", folderId);
            pending.ExecuteNonQuery();
        }

        var ids = obsolete.ToArray();
        var removed = 0;
        for (var offset = 0; offset < ids.Length; offset += 200)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = ids.Skip(offset).Take(200).ToArray();
            using var prune = Command(connection, transaction,
                "DELETE FROM images WHERE folder_id=$root AND id IN (" +
                string.Join(",", batch.Select((_, index) => "$p" + index)) + ");");
            prune.Parameters.AddWithValue("$root", folderId);
            for (var i = 0; i < batch.Length; i++)
                prune.Parameters.AddWithValue("$p" + i, batch[i]);
            removed += prune.ExecuteNonQuery();
        }
        using (var empty = Command(connection, transaction, """
            DELETE FROM photo_folders
            WHERE monitored_folder_id=$id
              AND NOT EXISTS (SELECT 1 FROM images WHERE photo_folder_id=photo_folders.id);
            """))
        {
            empty.Parameters.AddWithValue("$id", folderId);
            empty.ExecuteNonQuery();
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new ExclusionTransition(rulesChanged || removed > 0, removed);
    }

    private static SqliteCommand Command(SqliteConnection connection,
        SqliteTransaction transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }
}
