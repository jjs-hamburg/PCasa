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

            CREATE TABLE IF NOT EXISTS face_people (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                tag_key TEXT UNIQUE,
                tag TEXT,
                given_name TEXT,
                family_name TEXT,
                CHECK((tag_key IS NULL) = (tag IS NULL)));
            CREATE TABLE IF NOT EXISTS face_analysis (
                image_id INTEGER PRIMARY KEY REFERENCES images(id) ON DELETE CASCADE,
                model_key TEXT NOT NULL,
                pixel_fingerprint BLOB NOT NULL,
                completed_utc TEXT NOT NULL);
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
            CREATE TABLE IF NOT EXISTS face_rejected_assignments (
                face_id INTEGER NOT NULL REFERENCES face_observations(id) ON DELETE CASCADE,
                person_id INTEGER NOT NULL REFERENCES face_people(id) ON DELETE CASCADE,
                PRIMARY KEY(face_id,person_id));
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

    // Immutable-by-interface snapshot for a directory walk: no database
    // query per image and no file-system enumeration.
    public sealed class FolderPolicy
    {
        private readonly Dictionary<string, bool> _rules;
        public long Revision { get; }
        internal FolderPolicy(long revision, Dictionary<string,bool> rules)
        {
            Revision = revision;
            _rules = rules;
        }

        public bool IsEnabled(string directory)
        {
            string? current = FolderExclusionRules.Normalize(directory);
            while (current is not null)
            {
                if (_rules.TryGetValue(current, out var enabled)) return enabled;
                var parent = Path.GetDirectoryName(current);
                if (parent is null || string.Equals(parent,current,StringComparison.OrdinalIgnoreCase)) break;
                current = FolderExclusionRules.Normalize(parent);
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
            rules[FolderExclusionRules.Normalize(reader.GetString(0))] = reader.GetInt64(1)!=0;
        return new FolderPolicy(revision,rules);
    }

    // The deepest explicit rule wins. Changing a parent never overwrites
    // explicit child exceptions. Publication and cleanup share a transaction.
    public int SetFolderEnabled(long monitoredFolderId, string directory, bool enabled)
    {
        directory = FolderExclusionRules.Normalize(directory);
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT id,local_path FROM monitored_folders";
        var owner = -1L;
        var depth = -1;
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                var root = FolderExclusionRules.Normalize(reader.GetString(1));
                if (root.Length > depth && FolderExclusionRules.IsAtOrBelow(directory,root))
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

        // Only already analysed images are examined, not all catalog images.
        // The same policy evaluator is used by the scanner and cleanup.
        var policy = ReadPolicy(db,tx);
        db.CreateFunction<string?,long>("face_directory_enabled", path =>
        {
            var parent = path is null ? null : Path.GetDirectoryName(path);
            return parent is not null && policy.IsEnabled(parent) ? 1L : 0L;
        });
        cmd.Parameters.Clear();
        cmd.CommandText = """
            DELETE FROM face_analysis WHERE image_id IN (
                SELECT a.image_id FROM face_analysis a JOIN images i ON i.id=a.image_id
                WHERE face_directory_enabled(i.local_path)=0);
            """;
        var removed = cmd.ExecuteNonQuery();
        tx.Commit();
        return removed;
    }
}
