using System.IO;
using Microsoft.Data.Sqlite;
using PCasa.App.Models;

namespace PCasa.App.Data;

public sealed class BrowseThumbnailProfileRepository
{
    private readonly LocalDatabase _database;

    public BrowseThumbnailProfileRepository(LocalDatabase database)
    {
        _database = database;
    }

    public BrowseThumbnailProfile Get()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT tiers_csv FROM browse_cache_settings WHERE id = 1;";

        var value = command.ExecuteScalar() as string;
        if (string.IsNullOrWhiteSpace(value))
        {
            return BrowseThumbnailProfile.Default;
        }

        var tiers = value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(text => int.TryParse(text, out var tier) ? tier : 0);

        return BrowseThumbnailProfile.LargestOnly(tiers);
    }

    public void Save(IEnumerable<int> tiers)
    {
        var profile = BrowseThumbnailProfile.LargestOnly(tiers);
        var csv = string.Join(',', profile.Tiers);

        using var admission=_database.EnterCatalogWrite(manual:true);
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var previous = connection.CreateCommand();
        previous.Transaction = transaction;
        previous.CommandText = "SELECT tiers_csv FROM browse_cache_settings WHERE id = 1;";
        var previousCsv = previous.ExecuteScalar() as string;

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO browse_cache_settings (id, tiers_csv, updated_utc)
            VALUES (1, $tiersCsv, $updatedUtc)
            ON CONFLICT(id) DO UPDATE SET
                tiers_csv = excluded.tiers_csv,
                updated_utc = excluded.updated_utc;
            """;
        command.Parameters.AddWithValue("$tiersCsv", csv);
        command.Parameters.AddWithValue("$updatedUtc", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();

        if (!string.Equals(previousCsv, csv, StringComparison.Ordinal))
        {
            using var enqueue = connection.CreateCommand();
            enqueue.Transaction = transaction;
            enqueue.CommandText = """
                INSERT OR IGNORE INTO browse_cache_jobs(image_id, state, updated_utc)
                SELECT i.id, 'PENDING', strftime('%Y-%m-%dT%H:%M:%fZ','now')
                FROM images i WHERE NOT EXISTS (SELECT 1 FROM thumbnail_entries te
                    WHERE te.image_id=i.id AND te.tier=$tier AND
                          te.source_modified_utc_ticks=i.modified_utc_ticks);
                """;
            enqueue.Parameters.AddWithValue("$tier", profile.LargestTier);
            enqueue.ExecuteNonQuery();
            using var tracking = connection.CreateCommand();
            tracking.Transaction = transaction;
            tracking.CommandText = """
                INSERT INTO browse_cache_tracking(id, tiers_csv) VALUES(1, $csv)
                ON CONFLICT(id) DO UPDATE SET tiers_csv=excluded.tiers_csv;
                """;
            tracking.Parameters.AddWithValue("$csv", csv);
            tracking.ExecuteNonQuery();
        }
        GalleryProjectionStore.SynchronizeTiers(connection, transaction, profile.Tiers);
        transaction.Commit();
    }

    // Alpha.196 transition. The existing maintenance worker owns physical
    // reclamation; this transaction only changes catalog-owned cache rows.
    internal static void UpgradeLargestTier(SqliteConnection connection, string databasePath)
    {
        using var tx = connection.BeginTransaction();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT tiers_csv FROM browse_cache_settings WHERE id=1;";
        var oldCsv = cmd.ExecuteScalar() as string;
        var tier = BrowseThumbnailProfile.Normalize((oldCsv ?? "384")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => int.TryParse(t, out var value) ? value : 0)).LargestTier;
        var csv = tier.ToString(System.Globalization.CultureInfo.InvariantCulture);
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM preview_cache_migrations WHERE name='largest-browse-tier-v1');";
        var migrated = Convert.ToInt32(cmd.ExecuteScalar()) != 0;
        if (migrated && oldCsv == csv)
        {
            GalleryProjectionStore.SynchronizeTiers(connection, tx, new[] { tier });
            tx.Commit();
            return;
        }

        cmd.Parameters.AddWithValue("$tier", tier);
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM thumbnail_entries WHERE tier<>$tier);";
        var obsolete = Convert.ToInt32(cmd.ExecuteScalar()) != 0;
        var retired = 0;
        GalleryProjectionStore.SynchronizeTiers(connection, tx, new[] { tier });
        if (obsolete)
        {
            // Validate actual local pack existence and bounds once per pack,
            // not by touching originals. The catalog being upgraded may be
            // an extracted backup, so use its adjacent cache directory.
            var cache = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(databasePath))!, "browse-cache");
            cmd.CommandText = "SELECT DISTINCT pack_file FROM thumbnail_entries WHERE tier=$tier;";
            var packs = new List<string>();
            using (var read = cmd.ExecuteReader())
                while (read.Read()) packs.Add(read.GetString(0));
            cmd.CommandText = "CREATE TEMP TABLE alpha196_pack_lengths(name TEXT PRIMARY KEY, bytes INTEGER NOT NULL);";
            cmd.ExecuteNonQuery();
            using (var add = connection.CreateCommand())
            {
                add.Transaction = tx;
                add.CommandText = "INSERT INTO alpha196_pack_lengths(name,bytes) VALUES($name,$bytes);";
                var name = add.Parameters.Add("$name", SqliteType.Text);
                var bytes = add.Parameters.Add("$bytes", SqliteType.Integer);
                foreach (var pack in packs)
                {
                    if (string.IsNullOrEmpty(pack) || Path.GetFileName(pack) != pack) continue;
                    var info = new FileInfo(Path.Combine(cache, pack));
                    if (!info.Exists) continue;
                    name.Value = pack;
                    bytes.Value = info.Length;
                    add.ExecuteNonQuery();
                }
            }
            // An invalid largest span must not hide a surviving smaller
            // preview. Drop only the invalid active row when another row
            // exists; the ordinary missing-cache builder will repair it.
            cmd.CommandText = """
                DELETE FROM thumbnail_entries AS active
                WHERE active.tier=$tier AND EXISTS(
                  SELECT 1 FROM thumbnail_entries other
                  WHERE other.image_id=active.image_id AND other.tier<>$tier)
                AND NOT EXISTS(SELECT 1 FROM alpha196_pack_lengths f
                    WHERE f.name=active.pack_file AND active.byte_offset>=0
                      AND active.byte_length>0 AND active.byte_offset<=f.bytes-active.byte_length);
                """;
            retired += cmd.ExecuteNonQuery();
            cmd.CommandText = """
                DELETE FROM thumbnail_entries AS old
                WHERE old.tier<>$tier AND EXISTS(
                    SELECT 1 FROM thumbnail_entries active
                    JOIN images i ON i.id=active.image_id
                    JOIN alpha196_pack_lengths f ON f.name=active.pack_file
                    WHERE active.image_id=old.image_id AND active.tier=$tier
                      AND active.source_modified_utc_ticks=i.modified_utc_ticks
                      AND active.byte_offset>=0 AND active.byte_length>0
                      AND active.byte_offset<=f.bytes-active.byte_length);
                """;
            retired += cmd.ExecuteNonQuery();
            cmd.CommandText = """
                DELETE FROM browse_cache_jobs WHERE EXISTS(
                    SELECT 1 FROM thumbnail_entries active
                    JOIN images i ON i.id=active.image_id
                    JOIN alpha196_pack_lengths f ON f.name=active.pack_file
                    WHERE active.image_id=browse_cache_jobs.image_id AND active.tier=$tier
                      AND active.source_modified_utc_ticks=i.modified_utc_ticks
                      AND active.byte_offset>=0 AND active.byte_length>0
                      AND active.byte_offset<=f.bytes-active.byte_length);
                DROP TABLE alpha196_pack_lengths;
                """;
            cmd.ExecuteNonQuery();
        }
        cmd.Parameters.AddWithValue("$csv", csv);
        cmd.CommandText = """
            UPDATE browse_cache_settings SET tiers_csv=$csv,
                updated_utc=strftime('%Y-%m-%dT%H:%M:%fZ','now') WHERE id=1 AND tiers_csv<>$csv;
            INSERT INTO browse_cache_tracking(id,tiers_csv) VALUES(1,$csv)
                ON CONFLICT(id) DO UPDATE SET tiers_csv=excluded.tiers_csv
                WHERE tiers_csv<>excluded.tiers_csv;
            INSERT OR IGNORE INTO preview_cache_migrations(name,completed_utc)
                VALUES('largest-browse-tier-v1',strftime('%Y-%m-%dT%H:%M:%fZ','now'));
            """;
        cmd.ExecuteNonQuery();
        if (retired != 0 || oldCsv != csv)
            RequestCacheCleanup(connection, tx);
        tx.Commit();
    }

    // General completion invariant: if a new current preview was committed,
    // retire obsolete local fallback rows only after that successful write.
    // No original, face, tag or image row is removed.
    internal static void RetireInactiveTiers(SqliteConnection connection,
        SqliteTransaction? tx, long imageId, long ticks, int activeTier)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            DELETE FROM thumbnail_entries
            WHERE image_id=$id AND tier<>$tier
              AND EXISTS(SELECT 1 FROM browse_cache_settings
                WHERE id=1 AND tiers_csv=CAST($tier AS TEXT))
              AND EXISTS(SELECT 1 FROM images i JOIN thumbnail_entries active ON active.image_id=i.id
                WHERE i.id=$id AND i.modified_utc_ticks=$ticks
                  AND active.tier=$tier AND active.source_modified_utc_ticks=$ticks
                  AND active.byte_length>0);
            """;
        cmd.Parameters.AddWithValue("$id", imageId);
        cmd.Parameters.AddWithValue("$ticks", ticks);
        cmd.Parameters.AddWithValue("$tier", activeTier);
        if (cmd.ExecuteNonQuery() != 0) RequestCacheCleanup(connection, tx);
    }

    private static void RequestCacheCleanup(SqliteConnection connection, SqliteTransaction? tx)
    {
        using var request = connection.CreateCommand();
        request.Transaction = tx;
        request.CommandText = """
            UPDATE cache_maintenance SET cleanup_pending=1,
              request_generation=request_generation+1 WHERE id=1;
            """;
        request.ExecuteNonQuery();
    }
}
