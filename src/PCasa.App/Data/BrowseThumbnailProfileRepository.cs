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
