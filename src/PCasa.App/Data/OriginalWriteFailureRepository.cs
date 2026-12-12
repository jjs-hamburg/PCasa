using Microsoft.Data.Sqlite;
using System.IO;
using PCasa.App.Services;

namespace PCasa.App.Data;

/// <summary>
/// One durable error ledger for original-file writes (GPS and tags).
/// NEVER a job queue: the Scheduler still owns retries, ordering and steps,
/// and pending_tag_edits remains the sole authoritative tag intent table.
/// </summary>
public sealed class OriginalWriteFailureRepository
{
    private readonly LocalDatabase database;

    public OriginalWriteFailureRepository(LocalDatabase database)
    {
        this.database = database;
        using (var admission = database.EnterCatalogWrite())
        using (var connection = database.OpenConnection())
            EnsureSchema(connection); // one migration on service creation, never per photo
        RetryNewlySupportedTagFormats();
        ParkUnsupportedPendingTags();
    }

    public const string Gps = "gps";
    public const string Tags = "tags";
    public const string CaptureDate = "capture-date";
    public const int MaximumAttempts = 3;

    public sealed record FailedFile(string Kind, string PackageKey, long ImageId,
        string Path, int Attempts, string Error, string LastAttemptUtc)
    {
        // Permanent errors use MaximumAttempts as the scheduler's parked
        // sentinel, not a count of physical write attempts.
        public string AttemptDisplay => Attempts >= MaximumAttempts &&
            OriginalWriteFailurePolicy.IsRecordedPermanent(Error)
            ? "—" : Attempts.ToString(System.Globalization.CultureInfo.CurrentCulture);
    }

    private static void EnsureSchema(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS original_write_failures (
                kind TEXT NOT NULL,
                image_id INTEGER NOT NULL,
                package_key TEXT NOT NULL,
                file_path TEXT NOT NULL,
                attempts INTEGER NOT NULL CHECK(attempts >= 0),
                last_error TEXT NOT NULL,
                last_attempt_utc TEXT NOT NULL,
                resolved INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (kind,image_id)
            );
            CREATE INDEX IF NOT EXISTS idx_original_write_failures_open
                ON original_write_failures(resolved,kind,attempts);
            """;
        cmd.ExecuteNonQuery();
        // Migration of the previously shipped GPS-only ledger is repeatable.
        // A newer active shared record must never be overwritten by an old one.
        using var table = db.CreateCommand();
        table.CommandText = """
            SELECT EXISTS(SELECT 1 FROM sqlite_master
                WHERE type='table' AND name='gps_write_failures');
            """;
        if (Convert.ToInt32(table.ExecuteScalar()) == 0) return;
        using var migrate = db.CreateCommand();
        migrate.CommandText = """
            INSERT OR IGNORE INTO original_write_failures
                (kind,image_id,package_key,file_path,attempts,
                 last_error,last_attempt_utc,resolved)
            SELECT 'gps',image_id,package_key,file_path,attempts,
                   last_error,last_attempt_utc,resolved
            FROM gps_write_failures;
            """;
        migrate.ExecuteNonQuery();
        // Once copied, retire legacy unresolved rows so a later intentional
        // Clear/Discard does not resurrect them during the next schema check.
        using var retire = db.CreateCommand();
        retire.CommandText = "UPDATE gps_write_failures SET resolved=1 WHERE resolved=0;";
        retire.ExecuteNonQuery();
    }

    public int RecordFailure(string kind, string packageKey, long imageId, Exception exception,
        bool permanent = false)
    {
        using var admission = database.EnterCatalogWrite();
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO original_write_failures
                (kind,image_id,package_key,file_path,attempts,
                 last_error,last_attempt_utc,resolved)
            VALUES ($kind,$id,$key,
                COALESCE((SELECT local_path FROM images WHERE id=$id),'(missing file)'),
                $first,$error,$at,0)
            ON CONFLICT(kind,image_id) DO UPDATE SET
                package_key=excluded.package_key,
                file_path=excluded.file_path,
                attempts=CASE
                    WHEN $first=$max THEN $max
                    WHEN original_write_failures.package_key=excluded.package_key
                      THEN MIN(original_write_failures.attempts+1,$max)
                    ELSE $first END,
                last_error=excluded.last_error,
                last_attempt_utc=excluded.last_attempt_utc,
                resolved=0
            RETURNING attempts;
            """;
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$id", imageId);
        cmd.Parameters.AddWithValue("$key", packageKey);
        cmd.Parameters.AddWithValue("$max", MaximumAttempts);
        cmd.Parameters.AddWithValue("$first", permanent || OriginalWriteFailurePolicy.IsPermanent(exception) ? MaximumAttempts : 1);
        cmd.Parameters.AddWithValue("$error", exception.GetType().Name + ": " +
            (exception.Message.Length > 1500 ? exception.Message[..1500] : exception.Message));
        cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    // Alpha.91 only: revive pending tag edits blocked by the old JPEG
    // suffix assumption. Other failure records and discarded edits stay put.
    public int RetryLegacyJpegSignatureFailures()
    {
        using var admission = database.EnterCatalogWrite();
        using var db=database.OpenConnection();using var tx=db.BeginTransaction();
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="INSERT OR IGNORE INTO catalog_migrations(migration_key) VALUES('alpha91-jpeg-signature-retry')";
        if(cmd.ExecuteNonQuery()==0){tx.Commit();return 0;}
        cmd.CommandText="""
            DELETE FROM original_write_failures
            WHERE kind='tags' AND resolved=0 AND last_error LIKE '%Missing JPEG SOI.%'
              AND EXISTS(SELECT 1 FROM pending_tag_edits e WHERE e.image_id=original_write_failures.image_id)
            """;
        int count=cmd.ExecuteNonQuery();tx.Commit();return count;
    }

    // Older accepted intents can refer to a currently unsupported writer.
    // Keep their desired tags and show the existing write-error entry, but
    // do not reopen the original or repeatedly schedule a hopeless retry.
    private void RetryNewlySupportedTagFormats()
    {
        using var admission = database.EnterCatalogWrite();
        using var db=database.OpenConnection();using var tx=db.BeginTransaction();
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="INSERT OR IGNORE INTO catalog_migrations(migration_key) VALUES('alpha102-gif-png-tag-retry')";
        if(cmd.ExecuteNonQuery()==0){tx.Commit();return;}
        cmd.CommandText="""
            DELETE FROM original_write_failures
            WHERE kind='tags' AND resolved=0
              AND last_error LIKE 'NotSupportedException: Schreiben von Tags in % wird nicht unterstützt.%'
              AND EXISTS(SELECT 1 FROM images i JOIN pending_tag_edits p ON p.image_id=i.id
                  WHERE i.id=original_write_failures.image_id AND lower(i.extension) IN('.png','.gif'));
            """;
        cmd.ExecuteNonQuery();tx.Commit();
    }

    public int ParkUnsupportedPendingTags()
    {
        using var admission = database.EnterCatalogWrite();
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            INSERT INTO original_write_failures(kind,image_id,package_key,file_path,
                attempts,last_error,last_attempt_utc,resolved)
            SELECT 'tags',i.id,COALESCE(MIN(p.owner_key),'tags:unsupported-format'),i.local_path,
                $max,'NotSupportedException: Schreiben von Tags in '||lower(i.extension)||' wird nicht unterstützt.',
                $now,0
            FROM pending_tag_edits p JOIN images i ON i.id=p.image_id
            WHERE lower(i.extension) NOT IN('.jpg','.jpeg','.tif','.tiff','.arw','.png','.gif')
            GROUP BY i.id
            ON CONFLICT(kind,image_id) DO UPDATE SET
                attempts=excluded.attempts,last_error=excluded.last_error,
                last_attempt_utc=excluded.last_attempt_utc,resolved=0
            WHERE original_write_failures.resolved!=0 OR original_write_failures.attempts<$max;
            """;
        cmd.Parameters.AddWithValue("$max",MaximumAttempts);
        cmd.Parameters.AddWithValue("$now",DateTimeOffset.UtcNow.ToString("O"));
        return cmd.ExecuteNonQuery();
    }

    public bool IsParked(string kind, long imageId, string? packageKey = null)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT EXISTS(SELECT 1 FROM original_write_failures
                WHERE kind=$kind AND image_id=$id AND resolved=0
                  AND attempts >= $maximum
                  AND ($key IS NULL OR package_key=$key));
            """;
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$id", imageId);
        cmd.Parameters.AddWithValue("$maximum", MaximumAttempts);
        cmd.Parameters.AddWithValue("$key", (object?)packageKey ?? DBNull.Value);
        return Convert.ToInt32(cmd.ExecuteScalar()) != 0;
    }

    public void Clear(string kind, long imageId)
    {
        using var admission = database.EnterCatalogWrite();
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            DELETE FROM original_write_failures
             WHERE kind=$kind AND image_id=$id;
            """;
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$id", imageId);
        cmd.ExecuteNonQuery();
    }

    // The accepted GPS package owns this cleanup, never the UI click.
    // Clear all affected old failures atomically in bounded SQLite batches,
    // rather than opening one connection per selected image on the WPF thread.
    public void ClearMany(string kind, IReadOnlyList<long> imageIds,
        CancellationToken token = default, string? acceptedBeforeUtc = null)
    {
        if (imageIds.Count == 0) return;
        using var admission = database.EnterCatalogWrite(manual:true, token:token);
        using var db = database.OpenConnection();
        using var tx = db.BeginTransaction();
        foreach (var batch in imageIds.Distinct().Chunk(400))
        {
            token.ThrowIfCancellationRequested();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            var parameters = batch.Select((_, i) => "$id" + i).ToArray();
            cmd.CommandText = "DELETE FROM original_write_failures " +
                "WHERE kind=$kind AND image_id IN (" +
                string.Join(",", parameters) + ")" +
                " AND ($before IS NULL OR last_attempt_utc <= $before)";
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$before",
                (object?)acceptedBeforeUtc ?? DBNull.Value);
            for (var i = 0; i < batch.Length; i++)
                cmd.Parameters.AddWithValue(parameters[i], batch[i]);
            cmd.ExecuteNonQuery();
        }
        token.ThrowIfCancellationRequested();
        tx.Commit();
    }

    // A superseded older GPS package may finish AFTER a newer package
    // already failed. It must never clear the newer package's error.
    public void ClearIfOwned(string kind, long imageId, string packageKey)
    {
        using var admission = database.EnterCatalogWrite();
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            DELETE FROM original_write_failures
             WHERE kind=$kind AND image_id=$id AND package_key=$key;
            """;
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$id", imageId);
        cmd.Parameters.AddWithValue("$key", packageKey);
        cmd.ExecuteNonQuery();
    }

    // Normal scheduling only sees exhausted (parked) failures. The explicit
    // error-review dialog can also display the FIRST failed attempt, before
    // the central scheduler's automatic retries finish.
    public IReadOnlyList<FailedFile> Unresolved(bool includeRetrying = false)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT kind,package_key,image_id,file_path,attempts,
                   last_error,last_attempt_utc
              FROM original_write_failures
             WHERE resolved=0 AND (attempts >= $max OR $showRetrying = 1)
             ORDER BY last_attempt_utc DESC;
            """;
        cmd.Parameters.AddWithValue("$max", MaximumAttempts);
        cmd.Parameters.AddWithValue("$showRetrying", includeRetrying ? 1 : 0);
        var result = new List<FailedFile>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            result.Add(new FailedFile(reader.GetString(0),reader.GetString(1),
                reader.GetInt64(2),reader.GetString(3),reader.GetInt32(4),
                reader.GetString(5),reader.GetString(6)));
        return result;
    }

    // Read-only projection of CURRENT deferred GPS steps. Exception types
    // outside the original writer catch path used to leave only a deferred
    // scheduler record. Show its exact image/path under Extras -> Schreibfehler
    // without creating a second job queue or falsely consuming attempts.
    public IReadOnlyList<FailedFile> DeferredGpsSteps()
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT p.package_key,p.payload_json,p.completed_steps,p.error,
                   p.updated_utc,p.package_type
            FROM scheduler_packages p
            WHERE p.package_type IN ('gps-edit-v1','gps-edit-v2')
              AND p.state='deferred' AND p.error IS NOT NULL;
            """;
        using var reader = cmd.ExecuteReader();
        var deferred = new List<(string Key, long ImageId, string Error, string When)>();
        while (reader.Read())
        {
            var error = reader.GetString(3);
            if (error.Contains("Quelle vorübergehend", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("Source not reachable", StringComparison.OrdinalIgnoreCase))
                continue; // NAS/VPN outage is not a bad original.
            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(reader.GetString(1));
                var ids = json.RootElement.GetProperty("ImageIds");
                // v2 step zero is validation/transactional error cleanup,
                // whereas v1 starts at the first original file. Never
                // associate a failed v2 preparation step with the wrong
                // photograph; show file-specific errors only once writing
                // has actually begun.
                var cursor = reader.GetInt32(2) -
                    (reader.GetString(5) == "gps-edit-v2" ? 1 : 0);
                if (cursor < 0 || cursor >= ids.GetArrayLength()) continue;
                deferred.Add((reader.GetString(0), ids[cursor].GetInt64(),
                    error, reader.GetString(4)));
            }
            catch (System.Text.Json.JsonException) { }
            catch (InvalidOperationException) { }
            catch (KeyNotFoundException) { }
        }
        reader.Close();
        var result = new List<FailedFile>();
        foreach (var step in deferred)
        {
            using var path = db.CreateCommand();
            path.CommandText = "SELECT local_path FROM images WHERE id=$id;";
            path.Parameters.AddWithValue("$id", step.ImageId);
            result.Add(new FailedFile(Gps, step.Key, step.ImageId,
                path.ExecuteScalar() as string ?? "(missing file)",
                0, step.Error, step.When));
        }
        return result;
    }

    // The immutable GPS intent is still owned by the existing scheduler
    // journal. No duplicate recipe is stored in the error ledger.
    public (string Type, string Payload, long Sequence)? OriginalRecipe(string packageKey)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT package_type,payload_json,sequence
              FROM scheduler_packages WHERE package_key=$key;
            """;
        cmd.Parameters.AddWithValue("$key", packageKey);
        using var reader = cmd.ExecuteReader();
        return reader.Read()
            ? (reader.GetString(0),reader.GetString(1),reader.GetInt64(2))
            : null;
    }

    // A newer GPS write for this same image invalidates earlier failed work.
    // Earlier coordinates must never overwrite an intentional newer position.
    public bool HasNewerGpsIntent(string packageKey, long imageId)
    {
        using var db = database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM scheduler_packages newer
                JOIN scheduler_packages original ON original.package_key=$key
                WHERE newer.package_type='gps-edit-v1'
                  AND newer.sequence > original.sequence
                  AND newer.state NOT IN ('canceled','failed')
                  AND EXISTS (SELECT 1 FROM json_each(newer.payload_json,'$.ImageIds')
                              WHERE CAST(value AS INTEGER)=$id));
            """;
        cmd.Parameters.AddWithValue("$key", packageKey);
        cmd.Parameters.AddWithValue("$id", imageId);
        return Convert.ToInt32(cmd.ExecuteScalar()) != 0;
    }
}
