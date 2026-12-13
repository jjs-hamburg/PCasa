using Microsoft.Data.Sqlite;
using PCasa.App.Services;

namespace PCasa.App.Data;

// Portable, catalog-owned face data. No model or source-file access is needed
// to read or change the policy. An empty rule set means disabled everywhere.
public sealed class FaceCatalogRepository(LocalDatabase database)
{
    internal static void Initialize(SqliteConnection connection)
    {
        using var tx = connection.BeginTransaction();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS face_folder_rules (
                monitored_folder_id INTEGER NOT NULL REFERENCES monitored_folders(id) ON DELETE CASCADE,
                local_path TEXT NOT NULL COLLATE NOCASE,
                enabled INTEGER NOT NULL CHECK(enabled IN (0,1)),
                PRIMARY KEY(monitored_folder_id,local_path));
            CREATE TABLE IF NOT EXISTS face_policy_state (
                id INTEGER PRIMARY KEY CHECK(id=1), revision INTEGER NOT NULL);
            INSERT OR IGNORE INTO face_policy_state VALUES(1,0);
            -- A removed photo must not be re-created by an earlier queued
            -- selected-photo request. A later explicit request is allowed.
            CREATE TABLE IF NOT EXISTS face_manual_removals(
                image_id INTEGER PRIMARY KEY REFERENCES images(id) ON DELETE CASCADE,
                removed_utc TEXT NOT NULL);

            CREATE TABLE IF NOT EXISTS face_people (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                tag_key TEXT UNIQUE,
                tag TEXT,
                given_name TEXT,
                family_name TEXT,
                CHECK((tag_key IS NULL) = (tag IS NULL)));
            -- A registered identity and the ordinary tag's presentation
            -- classification are separate: unmarking a tag cannot delete
            -- an existing face assignment or an external link.
            CREATE TABLE IF NOT EXISTS face_person_tag_opt_out (
                person_id INTEGER PRIMARY KEY REFERENCES face_people(id) ON DELETE CASCADE);
            -- Keep ignored person identities and their reference embeddings;
            -- future matching observations remain attached to that identity.
            CREATE TABLE IF NOT EXISTS face_ignored_people (
                person_id INTEGER PRIMARY KEY REFERENCES face_people(id) ON DELETE CASCADE);
            -- Only keywords whose initial insertion was performed by face
            -- confirmation are exclusively face-owned. Legacy tags have no
            -- reliable provenance and must never be retroactively claimed.
            CREATE TABLE IF NOT EXISTS face_generated_tags (
                image_id INTEGER NOT NULL REFERENCES images(id) ON DELETE CASCADE,
                tag_key TEXT NOT NULL, tag TEXT NOT NULL,
                PRIMARY KEY(image_id,tag_key));
            CREATE TABLE IF NOT EXISTS face_manual_tags (
                image_id INTEGER NOT NULL REFERENCES images(id) ON DELETE CASCADE,
                tag_key TEXT NOT NULL, PRIMARY KEY(image_id,tag_key));
            CREATE TABLE IF NOT EXISTS face_analysis (
                image_id INTEGER PRIMARY KEY REFERENCES images(id) ON DELETE CASCADE,
                model_key TEXT NOT NULL,
                pixel_fingerprint BLOB NOT NULL,
                completed_utc TEXT NOT NULL);
            -- The durable scheduler key is the sole owner of new analysis
            -- results. Historical detection totals survive decisions and
            -- replacement by another job; current ownership follows the
            -- current analysis receipt and cascades with its deletion.
            CREATE TABLE IF NOT EXISTS face_analysis_request(
                image_id INTEGER PRIMARY KEY REFERENCES face_analysis(image_id) ON DELETE CASCADE,
                package_key TEXT, requested_utc TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS idx_face_analysis_request_key ON face_analysis_request(package_key);
            CREATE TABLE IF NOT EXISTS face_request_results(
                package_key TEXT NOT NULL,image_id INTEGER NOT NULL REFERENCES images(id) ON DELETE CASCADE,
                detected_count INTEGER NOT NULL, PRIMARY KEY(package_key,image_id));
            -- Explicit restart identity for derived previews. Old caches
            -- remain available for images that were not reanalysed.
            CREATE TABLE IF NOT EXISTS face_explicit_reset_generation (
                image_id INTEGER PRIMARY KEY REFERENCES face_analysis(image_id) ON DELETE CASCADE,
                generation TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS face_manual_analysis (
                image_id INTEGER PRIMARY KEY REFERENCES face_analysis(image_id) ON DELETE CASCADE);
            CREATE TABLE IF NOT EXISTS face_source_failures (
                image_id INTEGER PRIMARY KEY REFERENCES images(id) ON DELETE CASCADE,
                file_size INTEGER NOT NULL,
                modified_utc_ticks INTEGER NOT NULL,
                indexed_utc TEXT NOT NULL,
                reanalysis_revision INTEGER NOT NULL,
                message TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS face_reanalysis (
                image_id INTEGER PRIMARY KEY REFERENCES face_analysis(image_id) ON DELETE CASCADE,
                revision INTEGER NOT NULL DEFAULT 1);
            -- Verified metadata transitions are scoped to one transaction.
            CREATE TABLE IF NOT EXISTS metadata_hash_transition(
                image_id INTEGER PRIMARY KEY REFERENCES images(id) ON DELETE CASCADE,
                old_hash BLOB NOT NULL,new_hash BLOB NOT NULL);
            DROP TRIGGER IF EXISTS face_mark_content_change;
            CREATE TRIGGER face_mark_content_change
            AFTER UPDATE OF content_sha256, width, height, import_error ON images
            WHEN ((OLD.content_sha256 IS NOT NEW.content_sha256 AND NOT EXISTS(
                  SELECT 1 FROM metadata_hash_transition h WHERE h.image_id=NEW.id
                    AND h.old_hash=OLD.content_sha256 AND h.new_hash=NEW.content_sha256)) OR
                  OLD.width IS NOT NEW.width OR OLD.height IS NOT NEW.height OR
                  OLD.import_error IS NOT NEW.import_error OR
                  (NEW.content_sha256 IS NULL AND
                   (OLD.file_size IS NOT NEW.file_size OR OLD.modified_utc_ticks IS NOT NEW.modified_utc_ticks)))
              AND EXISTS(SELECT 1 FROM face_analysis WHERE image_id=NEW.id)
            BEGIN
                INSERT INTO face_reanalysis(image_id,revision) VALUES(NEW.id,1)
                ON CONFLICT(image_id) DO UPDATE SET revision=revision+1;
            END;
            CREATE TABLE IF NOT EXISTS face_observations (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                image_id INTEGER NOT NULL REFERENCES face_analysis(image_id) ON DELETE CASCADE,
                person_id INTEGER REFERENCES face_people(id) ON DELETE SET NULL,
                x REAL NOT NULL CHECK(x>=0 AND x<=1),
                y REAL NOT NULL CHECK(y>=0 AND y<=1),
                width REAL NOT NULL CHECK(width>0 AND width<=1),
                height REAL NOT NULL CHECK(height>0 AND height<=1),
                detection_score REAL NOT NULL CHECK(detection_score>=0 AND detection_score<=1),
                embedding BLOB NOT NULL,
                assignment_state INTEGER NOT NULL DEFAULT 0 CHECK(assignment_state IN (0,1,2,3)),
                CHECK(x+width<=1.000001 AND y+height<=1.000001));
            CREATE INDEX IF NOT EXISTS ix_face_observations_image ON face_observations(image_id);
            CREATE INDEX IF NOT EXISTS ix_face_observations_person ON face_observations(person_id);
            CREATE TABLE IF NOT EXISTS face_vector_buckets (
                face_id INTEGER NOT NULL REFERENCES face_observations(id) ON DELETE CASCADE,
                model_key TEXT NOT NULL,
                band INTEGER NOT NULL,
                bucket INTEGER NOT NULL,
                PRIMARY KEY(face_id,band));
            CREATE INDEX IF NOT EXISTS ix_face_vector_bucket
                ON face_vector_buckets(model_key,band,bucket,face_id);
            -- Sparse exact cosine receipts and a high-water cursor per
            -- immutable reference observation. FK cascades invalidate
            -- scores when the source image is reanalysed or removed.
            CREATE TABLE IF NOT EXISTS face_named_reference_progress(
                reference_face_id INTEGER PRIMARY KEY REFERENCES face_observations(id) ON DELETE CASCADE,
                last_face_id INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS face_named_similarity(
                face_id INTEGER NOT NULL REFERENCES face_observations(id) ON DELETE CASCADE,
                reference_face_id INTEGER NOT NULL REFERENCES face_observations(id) ON DELETE CASCADE,
                score REAL NOT NULL,
                PRIMARY KEY(face_id,reference_face_id));
            CREATE INDEX IF NOT EXISTS ix_face_named_similarity_reference
                ON face_named_similarity(reference_face_id);
            CREATE TABLE IF NOT EXISTS face_named_dirty_pairs(
                face_id INTEGER NOT NULL REFERENCES face_observations(id) ON DELETE CASCADE,
                reference_face_id INTEGER NOT NULL REFERENCES face_observations(id) ON DELETE CASCADE,
                PRIMARY KEY(face_id,reference_face_id));
            CREATE INDEX IF NOT EXISTS ix_face_named_dirty_reference
                ON face_named_dirty_pairs(reference_face_id);
            -- Existing face IDs survive reconciliation, but their embeddings
            -- need not. Retire only affected scores and frontier receipts.
            CREATE TRIGGER IF NOT EXISTS face_invalidate_similarity
            AFTER UPDATE OF embedding ON face_observations
            WHEN OLD.embedding IS NOT NEW.embedding
            BEGIN
                INSERT OR IGNORE INTO face_named_dirty_pairs(face_id,reference_face_id)
                    SELECT NEW.id,reference_face_id FROM face_named_reference_progress
                    WHERE last_face_id>=NEW.id AND reference_face_id!=NEW.id;
                DELETE FROM face_named_similarity
                    WHERE face_id=NEW.id OR reference_face_id=NEW.id;
                DELETE FROM face_named_reference_progress WHERE reference_face_id=NEW.id;
                DELETE FROM face_named_dirty_pairs WHERE reference_face_id=NEW.id;
                DELETE FROM catalog_migrations
                    WHERE migration_key LIKE 'face-named-suggestions-alpha98-v3%';
            END;
            -- A rejection or restore can turn an older confirmed/ignored
            -- observation into a new candidate below an existing frontier.
            CREATE TRIGGER IF NOT EXISTS face_candidate_became_unknown
            AFTER UPDATE OF assignment_state,person_id ON face_observations
            WHEN NEW.assignment_state IN(0,2) AND EXISTS(
                SELECT 1 FROM face_people p WHERE p.id=NEW.person_id AND p.tag_key IS NULL)
                AND NOT (OLD.assignment_state=0 OR (OLD.assignment_state=2 AND EXISTS(
                    SELECT 1 FROM face_people p WHERE p.id=OLD.person_id AND p.tag_key IS NULL)))
            BEGIN
                INSERT OR IGNORE INTO face_named_dirty_pairs(face_id,reference_face_id)
                    SELECT NEW.id,reference_face_id FROM face_named_reference_progress
                    WHERE last_face_id>=NEW.id AND reference_face_id!=NEW.id;
                DELETE FROM catalog_migrations WHERE migration_key LIKE 'face-named-suggestions-alpha98-v3%';
            END;
            -- v2 scores cannot prove their embeddings were unchanged.
            -- One conservative migration, not a recurrent full replay.
            DELETE FROM face_named_similarity WHERE NOT EXISTS(
                SELECT 1 FROM catalog_migrations WHERE migration_key='face-similarity-alpha98-v3');
            DELETE FROM face_named_reference_progress WHERE NOT EXISTS(
                SELECT 1 FROM catalog_migrations WHERE migration_key='face-similarity-alpha98-v3');
            INSERT OR IGNORE INTO catalog_migrations(migration_key) VALUES('face-similarity-alpha98-v3');
            CREATE TABLE IF NOT EXISTS face_rejected_assignments (
                face_id INTEGER NOT NULL REFERENCES face_observations(id) ON DELETE CASCADE,
                person_id INTEGER NOT NULL REFERENCES face_people(id) ON DELETE CASCADE,
                PRIMARY KEY(face_id,person_id));
            CREATE TABLE IF NOT EXISTS face_person_portraits (
                person_id INTEGER PRIMARY KEY REFERENCES face_people(id) ON DELETE CASCADE,
                image_id INTEGER NOT NULL REFERENCES images(id) ON DELETE CASCADE);
            CREATE TABLE IF NOT EXISTS person_contact_data (
                person_id INTEGER PRIMARY KEY REFERENCES face_people(id) ON DELETE CASCADE,
                revision INTEGER NOT NULL, data TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS face_external_links (
                person_id INTEGER NOT NULL REFERENCES face_people(id) ON DELETE CASCADE,
                provider TEXT NOT NULL CHECK(provider IN ('carddav','gedcom')),
                source_key TEXT NOT NULL,
                external_id TEXT NOT NULL,
                PRIMARY KEY(person_id,provider,source_key,external_id));
            CREATE TRIGGER IF NOT EXISTS face_remove_empty_unknown
            AFTER DELETE ON face_observations WHEN OLD.person_id IS NOT NULL
            BEGIN
                DELETE FROM face_people WHERE id=OLD.person_id AND tag_key IS NULL
                    AND NOT EXISTS(SELECT 1 FROM face_observations WHERE person_id=OLD.person_id);
            END;
            """;
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    // Stored image paths and folder rules are already absolute catalog
    // identities. GetFullPath on Windows can expand short names via the
    // filesystem (including SMB), even inside a SQLite scalar callback.
    // Never do that while holding a catalog transaction.
    private static string NormalizeCatalogPath(string path)
        => Path.TrimEndingDirectorySeparator(CatalogPathPolicy.NormalizeSeparators(path));

    private static bool IsCatalogPathAtOrBelow(string path, string root)
    {
        var p = NormalizeCatalogPath(path);
        var r = NormalizeCatalogPath(root);
        return string.Equals(p, r, StringComparison.OrdinalIgnoreCase) ||
            p.StartsWith(r.EndsWith(Path.DirectorySeparatorChar) ? r : r + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
    }

    // Immutable-by-interface snapshot for a directory walk: no database
    // query per image and no file-system enumeration.
    public sealed class FolderPolicy
    {
        private readonly Dictionary<string, bool> _rules;
        public long Revision { get; }
        public bool HasEnabledRules => _rules.ContainsValue(true);
        internal FolderPolicy(long revision, Dictionary<string,bool> rules)
        {
            Revision = revision;
            _rules = rules;
        }

        // Aggregate only catalogued image directories; no filesystem walk.
        // 0=off, 1=on, 2=mixed. Missing entries have no images.
        public IReadOnlyDictionary<string,int> DirectoryStates(IEnumerable<string> imageDirectories)
        {
            var result=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
            foreach(var directory in imageDirectories)
            {
                string? current=NormalizeCatalogPath(directory);
                int value=IsEnabled(current)?1:0;
                while(current is not null)
                {
                    if(result.TryGetValue(current,out int previous))
                        result[current]=previous==value?value:2;
                    else result.Add(current,value);
                    var parent=Path.GetDirectoryName(current);
                    if(parent is null||string.Equals(current,parent,StringComparison.OrdinalIgnoreCase))break;
                    current=NormalizeCatalogPath(parent);
                }
            }
            return result;
        }

        // A disabled parent may contain explicitly enabled descendants.
        public bool HasEnabledAtOrBelow(string directory)
            => IsEnabled(directory) || _rules.Any(rule => rule.Value &&
                IsCatalogPathAtOrBelow(rule.Key, directory));

        // A dialog can stage rules without changing persistent state.
        public FolderPolicy WithOverrides(IReadOnlyDictionary<string,bool> changes)
        {
            var rules=new Dictionary<string,bool>(_rules,StringComparer.OrdinalIgnoreCase);
            foreach(var change in changes)
                rules[NormalizeCatalogPath(change.Key)]=change.Value;
            return new FolderPolicy(Revision,rules);
        }

        public bool IsEnabled(string directory)
        {
            string? current = NormalizeCatalogPath(directory);
            while (current is not null)
            {
                if (_rules.TryGetValue(current, out var enabled)) return enabled;
                var parent = Path.GetDirectoryName(current);
                if (parent is null || string.Equals(parent,current,StringComparison.OrdinalIgnoreCase)) break;
                current = NormalizeCatalogPath(parent);
            }
            return false;
        }
    }

    public FolderPolicy ReadPolicy()
    {
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction(deferred: true);
        var policy = ReadPolicy(db,tx);
        tx.Commit();
        return policy;
    }

    private static FolderPolicy ReadPolicy(SqliteConnection db, SqliteTransaction tx)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT revision FROM face_policy_state WHERE id=1";
        var revision = Convert.ToInt64(cmd.ExecuteScalar());
        cmd.CommandText = "SELECT local_path,enabled FROM face_folder_rules";
        var rules = new Dictionary<string,bool>(StringComparer.OrdinalIgnoreCase);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            rules[NormalizeCatalogPath(reader.GetString(0))] = reader.GetInt64(1)!=0;
        return new FolderPolicy(revision,rules);
    }

    // Upgrade without calling SetFolderEnabled/PurgeDisabled: those were
    // deliberately destructive under the old folder-policy contract.
    public const string SelectedOnlyMarker="face-selected-only-alpha125";
    public void SwitchToSelectedAnalysis()
    {
        using var admission=database.EnterCatalogWrite(manual:true);
        using var db=database.OpenConnection();using var tx=db.BeginTransaction();
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT EXISTS(SELECT 1 FROM catalog_migrations WHERE migration_key=$key)";
        cmd.Parameters.AddWithValue("$key",SelectedOnlyMarker);
        if(Convert.ToInt64(cmd.ExecuteScalar())==0)
        {
            cmd.CommandText="""
                INSERT OR IGNORE INTO face_manual_analysis(image_id) SELECT image_id FROM face_analysis;
                DELETE FROM face_folder_rules;
                UPDATE face_policy_state SET revision=revision+1 WHERE id=1;
                -- Resume comparisons from the earliest formerly excluded
                -- unknown. Do not materialize a potentially enormous
                -- reference-by-candidate cross product during startup.
                UPDATE face_named_reference_progress SET last_face_id=MIN(last_face_id,
                    COALESCE((SELECT MIN(f.id)-1 FROM face_observations f
                        JOIN face_people p ON p.id=f.person_id
                        WHERE p.tag_key IS NULL AND f.assignment_state=2),last_face_id));
                DELETE FROM catalog_migrations WHERE migration_key LIKE 'face-named-suggestions-alpha98-v3%';
                INSERT INTO catalog_migrations(migration_key) VALUES($key);
                """;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    // Reset derived recognition only. Previously generated keywords become ordinary tags.
    public void ClearRecognitionData()
    {
        using var admission=database.EnterCatalogWrite(manual:true);
        using var db=database.OpenConnection();using var tx=db.BeginTransaction();
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            UPDATE face_policy_state SET revision=revision+1 WHERE id=1;
            INSERT OR IGNORE INTO face_manual_tags(image_id,tag_key) SELECT image_id,tag_key FROM face_generated_tags;
            DELETE FROM face_generated_tags;
            DELETE FROM face_analysis;
            DELETE FROM face_request_results;
            DELETE FROM face_source_failures;
            DELETE FROM face_ignored_people;
            DELETE FROM face_people WHERE tag_key IS NULL;
            DELETE FROM catalog_migrations WHERE migration_key LIKE 'face-named-suggestions-alpha98-v3%'
                OR migration_key='face-matching-followup-pending-v1';
            """;
        cmd.ExecuteNonQuery();tx.Commit();
    }

    public bool HasRecognitionData(IReadOnlyCollection<long> ids,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT EXISTS(SELECT 1 FROM face_analysis WHERE image_id IN(SELECT value FROM json_each($ids)))";
        cmd.Parameters.AddWithValue("$ids",System.Text.Json.JsonSerializer.Serialize(ids));
        return Convert.ToInt64(cmd.ExecuteScalar())!=0;
    }

    // Same preservation policy as global deletion, restricted to the
    // selected photo IDs. Do not modify accepted tag intents or contacts.
    public void ClearRecognitionData(IReadOnlyCollection<long> ids,CancellationToken token=default)
    {
        if(ids.Count==0)return;
        token.ThrowIfCancellationRequested();
        using var admission=database.EnterCatalogWrite(manual:true,token:token);
        using var db=database.OpenConnection();using var tx=db.BeginTransaction();
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        var json=System.Text.Json.JsonSerializer.Serialize(ids.Distinct());
        cmd.Parameters.AddWithValue("$ids",json);
        cmd.Parameters.AddWithValue("$removed",DateTime.UtcNow.ToString("O"));
        cmd.CommandText="""
            SELECT DISTINCT person_id FROM face_observations
            WHERE person_id IS NOT NULL AND image_id IN(SELECT value FROM json_each($ids));
            """;
        var people=new List<long>();
        using(var rows=cmd.ExecuteReader())while(rows.Read())people.Add(rows.GetInt64(0));
        cmd.CommandText="""
            INSERT INTO face_manual_removals(image_id,removed_utc)
                SELECT id,$removed FROM images WHERE id IN(SELECT value FROM json_each($ids))
                ON CONFLICT(image_id) DO UPDATE SET removed_utc=excluded.removed_utc;
            INSERT OR IGNORE INTO face_manual_tags(image_id,tag_key)
                SELECT image_id,tag_key FROM face_generated_tags WHERE image_id IN(SELECT value FROM json_each($ids));
            DELETE FROM face_generated_tags WHERE image_id IN(SELECT value FROM json_each($ids));
            DELETE FROM face_analysis WHERE image_id IN(SELECT value FROM json_each($ids));
            DELETE FROM face_source_failures WHERE image_id IN(SELECT value FROM json_each($ids));
            DELETE FROM catalog_migrations WHERE migration_key LIKE 'face-named-suggestions-alpha98-v3%';
            """;
        cmd.ExecuteNonQuery();token.ThrowIfCancellationRequested();tx.Commit();
        admission.Dispose();
        database.NotifyFaceMembershipCommitted(people.ToArray());
    }

    public const string ClearUnassignedMarker="face-clear-unassigned-alpha131";

    // One explicit upgrade cleanup, not a recurrent policy. Preserve the
    // analysis receipts, all real person assignments and every ignored face
    // (including legacy ignored groups). Do not touch photos, tags or links.
    public int ClearUnassignedOnce()
    {
        using var admission=database.EnterCatalogWrite(manual:true);
        using var db=database.OpenConnection();using var tx=db.BeginTransaction();
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT EXISTS(SELECT 1 FROM catalog_migrations WHERE migration_key=$key)";
        cmd.Parameters.AddWithValue("$key",ClearUnassignedMarker);
        if(Convert.ToInt64(cmd.ExecuteScalar())!=0)return 0;
        cmd.CommandText="""
            DELETE FROM face_observations
            WHERE assignment_state!=3
              AND NOT EXISTS(SELECT 1 FROM face_ignored_people i
                WHERE i.person_id=face_observations.person_id)
              AND (assignment_state=0 OR NOT EXISTS(
                SELECT 1 FROM face_people p
                WHERE p.id=face_observations.person_id AND p.tag_key IS NOT NULL));
            """;
        int removed=cmd.ExecuteNonQuery();
        cmd.CommandText="""
            DELETE FROM face_people WHERE tag_key IS NULL
              AND NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=face_people.id)
              AND NOT EXISTS(SELECT 1 FROM face_observations f WHERE f.person_id=face_people.id)
              AND NOT EXISTS(SELECT 1 FROM face_external_links l WHERE l.person_id=face_people.id)
              AND NOT EXISTS(SELECT 1 FROM person_contact_data c WHERE c.person_id=face_people.id)
              AND NOT EXISTS(SELECT 1 FROM face_person_portraits p WHERE p.person_id=face_people.id);
            INSERT INTO catalog_migrations(migration_key) VALUES($key);
            """;
        cmd.ExecuteNonQuery();
        FaceRegrouping.InvalidateSuggestions(db,tx);
        tx.Commit();
        return removed;
    }

    private static bool SelectedOnly(SqliteConnection db,SqliteTransaction tx)
    {
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT EXISTS(SELECT 1 FROM catalog_migrations WHERE migration_key=$key)";
        cmd.Parameters.AddWithValue("$key",SelectedOnlyMarker);
        return Convert.ToInt64(cmd.ExecuteScalar())!=0;
    }

    // The deepest explicit rule wins. Changing a parent never overwrites
    // explicit child exceptions. Publication and cleanup share a transaction.
    public int SetFolderEnabled(long monitoredFolderId, string directory, bool enabled)
    {
        directory = NormalizeCatalogPath(directory);
        using var admission=database.EnterCatalogWrite(manual:true);
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        if(SelectedOnly(db,tx))throw new InvalidOperationException("Face analysis is selected-photo only.");
        cmd.CommandText = "SELECT id,local_path FROM monitored_folders";
        var owner = -1L;
        var depth = -1;
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                var root = NormalizeCatalogPath(reader.GetString(1));
                if (root.Length > depth && IsCatalogPathAtOrBelow(directory,root))
                {
                    owner = reader.GetInt64(0);
                    depth = root.Length;
                }
            }
        }
        if (owner != monitoredFolderId) throw new ArgumentException("Directory is not owned by this monitored root.", nameof(directory));
        cmd.CommandText = """
            INSERT INTO face_folder_rules(monitored_folder_id,local_path,enabled)
            VALUES($id,$path,$enabled)
            ON CONFLICT(monitored_folder_id,local_path) DO UPDATE SET enabled=excluded.enabled;
            UPDATE face_policy_state SET revision=revision+1 WHERE id=1;
            """;
        cmd.Parameters.AddWithValue("$id",monitoredFolderId);
        cmd.Parameters.AddWithValue("$path",directory);
        cmd.Parameters.AddWithValue("$enabled",enabled ? 1 : 0);
        cmd.ExecuteNonQuery();

        var removed = PurgeDisabled(db,tx);
        tx.Commit();
        return removed;
    }

    // Used by catalog transactions which change path identity, without
    // opening a second writer connection. No original files are accessed.
    internal static int PurgeDisabled(SqliteConnection db, SqliteTransaction tx)
    {
        if(SelectedOnly(db,tx))return 0;
        var policy = ReadPolicy(db,tx);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        db.CreateFunction<string?,long>("face_directory_enabled", path =>
        {
            var parent = path is null ? null : Path.GetDirectoryName(path);
            return parent is not null && policy.IsEnabled(parent) ? 1L : 0L;
        });
        cmd.Parameters.Clear();
        cmd.CommandText = """
            DELETE FROM face_analysis WHERE image_id IN (
                SELECT a.image_id FROM face_analysis a JOIN images i ON i.id=a.image_id
                WHERE face_directory_enabled(i.local_path)=0
                  AND NOT EXISTS(SELECT 1 FROM face_manual_analysis m WHERE m.image_id=a.image_id));
            """;
        int removed=cmd.ExecuteNonQuery();
        cmd.CommandText="""
            DELETE FROM face_source_failures WHERE image_id IN
                (SELECT i.id FROM images i JOIN face_source_failures f ON f.image_id=i.id
                 WHERE face_directory_enabled(i.local_path)=0);
            """;
        cmd.ExecuteNonQuery();
        return removed;
    }

    internal static void FolderPathsChanged(SqliteConnection db, SqliteTransaction tx)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE face_policy_state SET revision=revision+1 WHERE id=1";
        cmd.ExecuteNonQuery();
        PurgeDisabled(db,tx);
    }

    internal static void ImageLocationChanged(SqliteConnection db, SqliteTransaction tx,
        long imageId, string destination)
    {
        if(SelectedOnly(db,tx))return;
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM face_analysis WHERE image_id=$id UNION ALL SELECT 1 FROM face_source_failures WHERE image_id=$id)";
        cmd.Parameters.AddWithValue("$id",imageId);
        if (Convert.ToInt64(cmd.ExecuteScalar()) == 0) return;
        var directory = Path.GetDirectoryName(destination);
        if (directory is not null && ReadPolicy(db,tx).IsEnabled(directory)) return;
        cmd.CommandText = "DELETE FROM face_analysis WHERE image_id=$id AND NOT EXISTS(SELECT 1 FROM face_manual_analysis WHERE image_id=$id); DELETE FROM face_source_failures WHERE image_id=$id;";
        cmd.ExecuteNonQuery();
    }

    // An analysis ticket binds work to the actual catalog source and the
    // policy revision at admission. Inference must occur OUTSIDE a write
    // transaction. Never store an analysis result based on a stale ticket.
    public sealed record AnalysisTicket(long ImageId, string LocalPath,
        long FileSize, long ModifiedUtcTicks, string IndexedUtc,
        long PolicyRevision, string? SourceSha256)
    {
        // A confirmed metadata-only write may preserve the timestamp and
        // leave the old full-file SHA in the catalog. It is not pixel identity.
        public bool HasMetadataWriteReceipt { get; init; }
        public long ReanalysisRevision { get; init; }
        // A selected manual job is fenced by its admission time. A receipt
        // committed after admission is sufficient to resume without repeats.
        public string? ManualRequestedUtc {get;init;}
        public bool AllowDisabledFolder {get;init;}
    }
    public sealed record Observation(double X,double Y,double Width,double Height,
        double DetectionScore, IReadOnlyList<float> Embedding);

    private static AnalysisTicket ReadTicket(SqliteDataReader row, long revision)
        => new(row.GetInt64(0),row.GetString(1),row.GetInt64(2),row.GetInt64(3),
            row.GetString(4),revision,row.IsDBNull(5) ? null : row.GetString(5))
        { HasMetadataWriteReceipt = row.GetInt64(6)!=0,
          ReanalysisRevision = row.GetInt64(7) };

    // Keyset paging, not one scheduler job per image. Empty policy returns
    // before touching the image table. A completed zero-face receipt counts.
    public IReadOnlyList<AnalysisTicket> Pending(long afterImageId, int limit,
        string? directory = null, bool recursive = true, bool includeFailed = true)
    {
        if (limit is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(limit));
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction(deferred:true);
        var policy = ReadPolicy(db,tx);
        if (!policy.HasEnabledRules) return Array.Empty<AnalysisTicket>();
        var scope = directory is null ? null : NormalizeCatalogPath(directory);
        db.CreateFunction<string,long>("face_pending_enabled", path =>
        {
            var parent=Path.GetDirectoryName(path);
            if (parent is null || !policy.IsEnabled(parent)) return 0L;
            if (scope is null) return 1L;
            return (recursive ? IsCatalogPathAtOrBelow(parent,scope)
                : string.Equals(NormalizeCatalogPath(parent),scope,
                    StringComparison.OrdinalIgnoreCase)) ? 1L : 0L;
        });
        using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="""
            SELECT i.id,i.local_path,i.file_size,i.modified_utc_ticks,i.indexed_utc,
                   CASE WHEN i.content_sha256 IS NOT NULL THEN hex(i.content_sha256) END,
                   EXISTS(SELECT 1 FROM metadata_write_receipts m
                          WHERE m.image_id=i.id AND m.file_size=i.file_size
                            AND m.modified_utc_ticks=i.modified_utc_ticks
                            AND m.created_utc_ticks=i.created_utc_ticks),
                   COALESCE((SELECT revision FROM face_reanalysis r WHERE r.image_id=i.id),0)
            FROM images i
            WHERE i.id>$after AND i.import_error IS NULL
              AND (NOT EXISTS(SELECT 1 FROM face_analysis a WHERE a.image_id=i.id)
                   OR EXISTS(SELECT 1 FROM face_reanalysis r WHERE r.image_id=i.id))
              AND lower(i.extension) IN ('.jpg','.jpeg','.png','.tif','.tiff','.bmp','.webp','.arw','.psd')
              AND ($includeFailed=1 OR NOT EXISTS(
                  SELECT 1 FROM face_source_failures f WHERE f.image_id=i.id
                    AND f.file_size=i.file_size AND f.modified_utc_ticks=i.modified_utc_ticks
                    AND f.indexed_utc=i.indexed_utc AND f.reanalysis_revision=
                      COALESCE((SELECT revision FROM face_reanalysis r WHERE r.image_id=i.id),0)))
              AND face_pending_enabled(i.local_path)=1
            ORDER BY i.id LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$includeFailed",includeFailed?1:0);
        cmd.Parameters.AddWithValue("$after",afterImageId);
        cmd.Parameters.AddWithValue("$limit",limit);
        var result=new List<AnalysisTicket>();
        using (var row=cmd.ExecuteReader())
            while(row.Read()) result.Add(ReadTicket(row,policy.Revision));
        tx.Commit();
        return result;
    }

    // Failure is not a completed zero-face result. Automatic admission
    // skips this exact catalog version; explicit manual requests can retry.
    public bool RecordSourceFailure(AnalysisTicket ticket,string message)
    {
        using var admission=database.EnterCatalogWrite(manual:false);
        using var db=database.OpenConnection();
        using var tx=db.BeginTransaction();
        if(ticket!=ReadCurrentTicket(db,tx,ticket.ImageId,ReadPolicy(db,tx),ticket.ManualRequestedUtc,ticket.AllowDisabledFolder))return false;
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            INSERT INTO face_source_failures VALUES($id,$size,$ticks,$indexed,$revision,$message)
            ON CONFLICT(image_id) DO UPDATE SET file_size=excluded.file_size,
                modified_utc_ticks=excluded.modified_utc_ticks,indexed_utc=excluded.indexed_utc,
                reanalysis_revision=excluded.reanalysis_revision,message=excluded.message;
            """;
        cmd.Parameters.AddWithValue("$id",ticket.ImageId);
        cmd.Parameters.AddWithValue("$size",ticket.FileSize);
        cmd.Parameters.AddWithValue("$ticks",ticket.ModifiedUtcTicks);
        cmd.Parameters.AddWithValue("$indexed",ticket.IndexedUtc);
        cmd.Parameters.AddWithValue("$revision",ticket.ReanalysisRevision);
        cmd.Parameters.AddWithValue("$message",message);
        cmd.ExecuteNonQuery();tx.Commit();return true;
    }

    // Called after confirmed source-root reconnect, not on every idle tick.
    public int ReleaseSourceFailures(string directory)
    {
        directory=NormalizeCatalogPath(directory);
        using var admission=database.EnterCatalogWrite(manual:false);
        using var db=database.OpenConnection();
        using var tx=db.BeginTransaction();
        db.CreateFunction<string,long>("face_retry_scope",path=>
            IsCatalogPathAtOrBelow(path,directory)?1L:0L);
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            DELETE FROM face_source_failures WHERE image_id IN
                (SELECT f.image_id FROM face_source_failures f JOIN images i ON i.id=f.image_id
                 WHERE face_retry_scope(i.local_path)=1);
            """;
        int count=cmd.ExecuteNonQuery();tx.Commit();return count;
    }

    // Also usable by the import path after its existing image commit,
    // while the scanner still owns the source snapshot.
    public bool HasEligibleSelection(IReadOnlyCollection<long> ids,CancellationToken token=default,bool allowDisabledFolder=false)
    {
        if(ids.Count==0)return false;
        using var db=database.OpenConnection();using var tx=db.BeginTransaction(deferred:true);
        var policy=ReadPolicy(db,tx);
        if(!allowDisabledFolder&&!policy.HasEnabledRules)return false;
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            SELECT local_path FROM images WHERE id IN (SELECT value FROM json_each($ids))
              AND import_error IS NULL AND lower(extension) IN ('.jpg','.jpeg','.png','.tif','.tiff','.bmp','.webp','.arw','.psd')
            """;
        cmd.Parameters.AddWithValue("$ids",System.Text.Json.JsonSerializer.Serialize(ids));
        using var rows=cmd.ExecuteReader();
        while(rows.Read())
        {
            token.ThrowIfCancellationRequested();
            var directory=Path.GetDirectoryName(rows.GetString(0));
            if(directory is not null&&(allowDisabledFolder||policy.IsEnabled(directory)))return true;
        }
        return false;
    }

    public IReadOnlyList<(long ImageId,string Path)> SelectedSources(IReadOnlyCollection<long> ids,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT id,local_path FROM images
            WHERE id IN (SELECT value FROM json_each($ids)) AND import_error IS NULL
              AND lower(extension) IN ('.jpg','.jpeg','.png','.tif','.tiff','.bmp','.webp','.arw','.psd')
            """;
        cmd.Parameters.AddWithValue("$ids",System.Text.Json.JsonSerializer.Serialize(ids));
        using var rows=cmd.ExecuteReader();var paths=new List<(long ImageId,string Path)>();
        while(rows.Read()){token.ThrowIfCancellationRequested();paths.Add((rows.GetInt64(0),rows.GetString(1)));}
        return paths;
    }

    public AnalysisTicket? TryBegin(long imageId,string? manualRequestedUtc=null,bool allowDisabledFolder=false)
    {
        using var db=database.OpenConnection();
        using var tx=db.BeginTransaction(deferred:true);
        var policy=ReadPolicy(db,tx);
        if (!policy.HasEnabledRules&&!(allowDisabledFolder&&manualRequestedUtc is not null)) return null;
        var ticket=ReadCurrentTicket(db,tx,imageId,policy,manualRequestedUtc,allowDisabledFolder);
        tx.Commit();
        return ticket;
    }

    private static AnalysisTicket? ReadCurrentTicket(SqliteConnection db,
        SqliteTransaction tx,long imageId,FolderPolicy policy,string? manualRequestedUtc,bool allowDisabledFolder=false)
    {
        using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="""
            SELECT i.id,i.local_path,i.file_size,i.modified_utc_ticks,i.indexed_utc,
                   CASE WHEN i.content_sha256 IS NOT NULL THEN hex(i.content_sha256) END,
                   EXISTS(SELECT 1 FROM metadata_write_receipts m
                          WHERE m.image_id=i.id AND m.file_size=i.file_size
                            AND m.modified_utc_ticks=i.modified_utc_ticks
                            AND m.created_utc_ticks=i.created_utc_ticks),
                   COALESCE((SELECT revision FROM face_reanalysis r WHERE r.image_id=i.id),0)
            FROM images i WHERE i.id=$id AND i.import_error IS NULL
              AND NOT EXISTS(SELECT 1 FROM face_manual_removals removed
                    WHERE removed.image_id=i.id AND ($request IS NULL OR removed.removed_utc >= $request))
              AND lower(i.extension) IN ('.jpg','.jpeg','.png','.tif','.tiff','.bmp','.webp','.arw','.psd')
              AND (($request IS NULL AND (NOT EXISTS(SELECT 1 FROM face_analysis a WHERE a.image_id=i.id)
                   OR EXISTS(SELECT 1 FROM face_reanalysis r WHERE r.image_id=i.id)))
                OR ($request IS NOT NULL AND NOT EXISTS(SELECT 1 FROM face_analysis a
                    WHERE a.image_id=i.id AND COALESCE((SELECT requested_utc FROM face_analysis_request o
                        WHERE o.image_id=a.image_id),a.completed_utc) >= $request)));
            """;
        cmd.Parameters.AddWithValue("$id",imageId);
        cmd.Parameters.AddWithValue("$request",(object?)manualRequestedUtc??DBNull.Value);
        using var row=cmd.ExecuteReader();
        if(!row.Read()) return null;
        var ticket=ReadTicket(row,policy.Revision) with {ManualRequestedUtc=manualRequestedUtc,AllowDisabledFolder=allowDisabledFolder&&manualRequestedUtc is not null};
        var directory=Path.GetDirectoryName(ticket.LocalPath);
        return directory is not null && (policy.IsEnabled(directory)||ticket.AllowDisabledFolder) ? ticket : null;
    }

    // Initial publication or explicitly marked reanalysis. Duplicate or
    // stale tickets cannot modify existing observations.
    // A successful scheduler task may contain a failed or skipped source.
    // The per-image analysis receipt, not its progress counter, proves that
    // every selected photo has actually been analyzed for this request.
    public bool AllSelectedAnalysisCompleted(IReadOnlyCollection<long> ids,string requestedUtc,
        CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT NOT EXISTS(SELECT 1 FROM json_each($ids) selected
                WHERE NOT EXISTS(SELECT 1 FROM face_analysis a
                    WHERE a.image_id=selected.value AND COALESCE((SELECT requested_utc FROM face_analysis_request o
                        WHERE o.image_id=a.image_id),a.completed_utc) >= $request
                    AND NOT EXISTS(SELECT 1 FROM face_reanalysis r WHERE r.image_id=a.image_id)));
            """;
        cmd.Parameters.AddWithValue("$ids",System.Text.Json.JsonSerializer.Serialize(ids));
        cmd.Parameters.AddWithValue("$request",requestedUtc);
        return Convert.ToInt64(cmd.ExecuteScalar())!=0;
    }

    public bool TryComplete(AnalysisTicket ticket,string modelKey,
        byte[] pixelFingerprint,IReadOnlyList<Observation> observations,
        CancellationToken token=default,string? resetScopeJson=null,string? requestKey=null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelKey);
        if(pixelFingerprint.Length!=32) throw new ArgumentException("Expected SHA-256 pixel fingerprint.",nameof(pixelFingerprint));
        foreach(var face in observations)
        {
            if(!double.IsFinite(face.X)||!double.IsFinite(face.Y)||
                !double.IsFinite(face.Width)||!double.IsFinite(face.Height)||
                !double.IsFinite(face.DetectionScore)||face.X<0||face.Y<0||
                face.Width<=0||face.Height<=0||face.X+face.Width>1.000001||
                face.Y+face.Height>1.000001||face.DetectionScore<0||face.DetectionScore>1||
                face.Embedding.Count==0||face.Embedding.Any(x=>!float.IsFinite(x)))
                throw new ArgumentException("Invalid face observation.",nameof(observations));
        }
        token.ThrowIfCancellationRequested();
        using var admission=database.EnterCatalogWrite(manual:false,token:token);
        using var db=database.OpenConnection();
        using var tx=db.BeginTransaction();
        var policy=ReadPolicy(db,tx);
        if(ticket!=ReadCurrentTicket(db,tx,ticket.ImageId,policy,ticket.ManualRequestedUtc,ticket.AllowDisabledFolder)) return false;
        using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        using(var clear=db.CreateCommand())
        {
            clear.Transaction=tx;
            clear.CommandText="DELETE FROM face_source_failures WHERE image_id=$id";
            clear.Parameters.AddWithValue("$id",ticket.ImageId);
            clear.ExecuteNonQuery();
        }
        var affectedPeople=new HashSet<long>();
        void ReadPeople()
        {
            using var people=db.CreateCommand();people.Transaction=tx;
            people.CommandText="SELECT DISTINCT person_id FROM face_observations WHERE image_id=$id AND person_id IS NOT NULL AND assignment_state!=3";
            people.Parameters.AddWithValue("$id",ticket.ImageId);
            using var rows=people.ExecuteReader();
            while(rows.Read())affectedPeople.Add(rows.GetInt64(0));
        }
        var preserved = new Dictionary<int,long>();
        bool manual=ticket.ManualRequestedUtc is not null;
        bool existing;
        using(var check=db.CreateCommand())
        {
            check.Transaction=tx;check.CommandText="SELECT EXISTS(SELECT 1 FROM face_analysis WHERE image_id=$id)";
            check.Parameters.AddWithValue("$id",ticket.ImageId);
            existing=Convert.ToInt32(check.ExecuteScalar())!=0;
        }
        int removedFaces=0;
        if(manual)
        {
            // Explicit recognition is a fresh start, not reconciliation.
            // Inference and source validation already succeeded. All old
            // observations, rejection/similarity receipts and vector buckets
            // are replaced in this SAME transaction. Tag projection, durable
            // tag intents and provenance are NOT changed by recognition.
            ReadPeople();
            using var reset=db.CreateCommand();reset.Transaction=tx;
            reset.CommandText="DELETE FROM face_observations WHERE image_id=$id";
            reset.Parameters.AddWithValue("$id",ticket.ImageId);
            removedFaces=reset.ExecuteNonQuery();
            // Keep exclusive/manual provenance for the later explicit decision.
        }
        else if(existing&&ticket.ReanalysisRevision!=0)
        {
            ReadPeople(); // previously assigned people may lose this image
            using var old=db.CreateCommand();
            old.Transaction=tx;
            old.CommandText="SELECT model_key,pixel_fingerprint FROM face_analysis WHERE image_id=$id";
            old.Parameters.AddWithValue("$id",ticket.ImageId);
            string previousModel;
            byte[] previousPixels;
            using(var row=old.ExecuteReader())
            {
                if(!row.Read())return false;
                previousModel=row.GetString(0);
                previousPixels=(byte[])row.GetValue(1);
            }
            if(previousModel==modelKey&&previousPixels.SequenceEqual(pixelFingerprint))
            {
                // Metadata-only or byte-level rewrite with identical pixels:
                // retain every existing face ID, correction and rejection.
                old.CommandText="DELETE FROM face_reanalysis WHERE image_id=$id";
                old.ExecuteNonQuery();
                FaceRegrouping.InvalidateSuggestions(db,tx);
                token.ThrowIfCancellationRequested();
                tx.Commit();
                admission.Dispose();
                database.NotifyFaceMembershipCommitted(affectedPeople.ToArray());
                return true;
            }
            preserved=FaceReconciliation.Prepare(db,tx,ticket.ImageId,
                previousModel==modelKey,observations,token);
        }
        cmd.CommandText="""
            INSERT INTO face_analysis VALUES($id,$model,$pixels,$now)
            ON CONFLICT(image_id) DO UPDATE SET model_key=excluded.model_key,
                pixel_fingerprint=excluded.pixel_fingerprint,completed_utc=excluded.completed_utc;
            """;
        cmd.Parameters.AddWithValue("$id",ticket.ImageId);
        cmd.Parameters.AddWithValue("$model",modelKey);
        cmd.Parameters.AddWithValue("$pixels",pixelFingerprint);
        cmd.Parameters.AddWithValue("$now",DateTime.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
        // Publish the exact request ownership with the same transaction
        // as the observations, never infer it from completion timestamps.
        using(var owner=db.CreateCommand())
        {
            owner.Transaction=tx;
            if(manual)
            {
                owner.CommandText="""
                    INSERT INTO face_analysis_request(image_id,package_key,requested_utc)
                    VALUES($id,$key,$requested)
                    ON CONFLICT(image_id) DO UPDATE SET package_key=excluded.package_key,requested_utc=excluded.requested_utc;
                    """;
                owner.Parameters.AddWithValue("$id",ticket.ImageId);
                owner.Parameters.AddWithValue("$key",(object?)requestKey??DBNull.Value);
                owner.Parameters.AddWithValue("$requested",ticket.ManualRequestedUtc!);
                owner.ExecuteNonQuery();
                if(requestKey is not null)
                {
                    owner.Parameters.Clear();
                    owner.CommandText="""
                        INSERT INTO face_request_results(package_key,image_id,detected_count) VALUES($key,$id,$count)
                        ON CONFLICT(package_key,image_id) DO UPDATE SET detected_count=excluded.detected_count;
                        """;
                    owner.Parameters.AddWithValue("$key",requestKey);
                    owner.Parameters.AddWithValue("$id",ticket.ImageId);
                    owner.Parameters.AddWithValue("$count",observations.Count);
                    owner.ExecuteNonQuery();
                }
            }
            else
            {
                // Pixel-changing automatic reconciliation is not owned by
                // the previous manual job. Identical pixels returned earlier.
                owner.CommandText="DELETE FROM face_analysis_request WHERE image_id=$id";
                owner.Parameters.AddWithValue("$id",ticket.ImageId);owner.ExecuteNonQuery();
            }
        }
        if(manual)
        {
            using var generation=db.CreateCommand();generation.Transaction=tx;
            generation.CommandText="""
                INSERT INTO face_explicit_reset_generation(image_id,generation) VALUES($id,$generation)
                ON CONFLICT(image_id) DO UPDATE SET generation=excluded.generation;
                """;
            generation.Parameters.AddWithValue("$id",ticket.ImageId);
            generation.Parameters.AddWithValue("$generation",Guid.NewGuid().ToString("N"));
            generation.ExecuteNonQuery();
        }
        // Only a manually requested exception to a disabled folder is
        // exempt from folder-policy cleanup. The rule itself never changes.
        if(ticket.AllowDisabledFolder&&!policy.IsEnabled(Path.GetDirectoryName(ticket.LocalPath)!))
        {
            cmd.Parameters.Clear();cmd.CommandText="INSERT OR IGNORE INTO face_manual_analysis(image_id) VALUES($id)";
            cmd.Parameters.AddWithValue("$id",ticket.ImageId);cmd.ExecuteNonQuery();
        }
        for(int index=0;index<observations.Count;index++)
        {
            var face=observations[index];
            token.ThrowIfCancellationRequested();
            // Fixed little-endian IEEE754 float representation on all hosts.
            var bytes=new byte[checked(face.Embedding.Count*4)];
            for(var n=0;n<face.Embedding.Count;n++)
                System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(n*4,4),face.Embedding[n]);
            cmd.Parameters.Clear();
            if(preserved.TryGetValue(index,out long existingFace))
            {
                FaceReconciliation.Refresh(db,tx,existingFace,modelKey,face,bytes);
                continue;
            }
            var personId=FaceVectorGrouping.ChooseOrCreate(db,tx,modelKey,ticket.ImageId,
                face.Embedding,token,resetScopeJson:manual?resetScopeJson:null,
                resetRequestedUtc:ticket.ManualRequestedUtc);
            cmd.CommandText="""
                INSERT INTO face_observations(image_id,person_id,x,y,width,height,detection_score,embedding)
                VALUES($id,$person,$x,$y,$w,$h,$score,$embedding) RETURNING id;
                """;
            cmd.Parameters.AddWithValue("$id",ticket.ImageId);
            cmd.Parameters.AddWithValue("$person",(object?)personId??DBNull.Value);
            cmd.Parameters.AddWithValue("$x",face.X);
            cmd.Parameters.AddWithValue("$y",face.Y);
            cmd.Parameters.AddWithValue("$w",face.Width);
            cmd.Parameters.AddWithValue("$h",face.Height);
            cmd.Parameters.AddWithValue("$score",face.DetectionScore);
            cmd.Parameters.AddWithValue("$embedding",bytes);
            var faceId=Convert.ToInt64(cmd.ExecuteScalar());
            if(personId is long person)
            {
                affectedPeople.Add(person);
                FaceVectorGrouping.Index(db,tx,faceId,modelKey,face.Embedding);
            }
        }
        cmd.Parameters.Clear();
        cmd.CommandText="DELETE FROM face_reanalysis WHERE image_id=$id";
        cmd.Parameters.AddWithValue("$id",ticket.ImageId);
        cmd.ExecuteNonQuery();
        FaceRegrouping.InvalidateSuggestions(db,tx);
        token.ThrowIfCancellationRequested();
        tx.Commit();
        admission.Dispose();
        if(manual)
        {
            PCasaDiagnostics.WriteMessage("Face.ExplicitReset",
                $"ImageId={ticket.ImageId}; removedFaces={removedFaces}; newFaces={observations.Count}; tagChanges=0; request={ticket.ManualRequestedUtc}");
            database.NotifyFaceAnalysisResultCommitted(ticket.ImageId,requestKey);
        }
        database.NotifyFaceMembershipCommitted(affectedPeople.ToArray());
        return true;
    }
}
