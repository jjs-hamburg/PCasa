using System.Diagnostics;
using System.IO;
using Microsoft.Data.Sqlite;
using PCasa.App.Services;

namespace PCasa.App.Data;

/// <summary>
/// One scheduled GPS edit step owns one original file. The source file is the
/// authority: re-read and verify native metadata before changing SQLite.
/// Idempotent on journal replay after a write succeeded but checkpoint failed.
/// </summary>
public class GpsCatalogOperations(LocalDatabase database,
    Func<string, double?, double?, ExifToolKeywordWriter.Session,
        CancellationToken, bool>? optimizedWrite = null)
{
    public enum EditMode { MissingOnly, Replace, Remove }

    public void Apply(long imageId, double? latitude, double? longitude,
        EditMode mode, CancellationToken token, Action<string>? starting = null,
        string? packageKey = null)
    {
        token.ThrowIfCancellationRequested();
        var elapsed = Stopwatch.StartNew();
        long readMilliseconds = 0, writeMilliseconds = 0, verifyMilliseconds = 0;
        using var db = database.OpenConnection();
        using var select = db.CreateCommand();
        select.CommandText = """
            SELECT local_path, file_size, modified_utc_ticks
              FROM images WHERE id=$id;
            """;
        select.Parameters.AddWithValue("$id", imageId);
        string path;
        long indexedSize, indexedTicks;
        using (var row = select.ExecuteReader())
        {
            if (!row.Read()) return; // Deleted image: no longer a valid target.
            path = row.GetString(0);
            indexedSize = row.GetInt64(1);
            indexedTicks = row.GetInt64(2);
        }
        starting?.Invoke(path);
        using (SourceFileLocks.Enter(path, token))
        {
            token.ThrowIfCancellationRequested();
            if (packageKey is not null)
            {
                // The durable journal sequence is the ONE P0 ordering
                // authority. Completed newer edits still supersede older
                // packages that resume after NAS disconnection or yield.
                using var superseded = db.CreateCommand();
                superseded.CommandText = """
                    SELECT EXISTS(
                      SELECT 1 FROM scheduler_packages newer
                      JOIN scheduler_packages original
                        ON original.package_key=$key
                     WHERE newer.package_type IN ('gps-edit-v1','gps-edit-v2','gpx-write-v1')
                       AND newer.sequence > original.sequence
                       AND newer.state NOT IN ('canceled','failed')
                       AND (
                         EXISTS (
                           SELECT 1 FROM json_each(newer.payload_json,'$.ImageIds')
                            WHERE CAST(value AS INTEGER)=$id
                         )
                         OR EXISTS (
                           SELECT 1 FROM json_each(newer.payload_json,'$.Items')
                            WHERE CAST(json_extract(value,'$.Id') AS INTEGER)=$id
                         )
                       )
                    );
                    """;
                superseded.Parameters.AddWithValue("$key", packageKey);
                superseded.Parameters.AddWithValue("$id", imageId);
                if (Convert.ToInt32(superseded.ExecuteScalar()) != 0)
                    return;
            }
            if (CatalogMediaFormats.IsRawPath(path))
            {
                ApplyRawGpsToCatalog(db, imageId, path, indexedSize,
                    indexedTicks, latitude, longitude, mode, token);
                return;
            }
            // Never edit a source which another process changed after indexing.
            var before = new FileInfo(path);
            if (!before.Exists)
                throw new FileNotFoundException("GPS-Originaldatei nicht verfügbar.", path);

            using var readerLease = MetadataWriteScope.RentReader();
            var reader = readerLease.Value;
            var source = reader.Read(path, token);
            readMilliseconds = elapsed.ElapsedMilliseconds;
            var alreadyHasGps = source.GpsLatitude.HasValue &&
                source.GpsLongitude.HasValue;
            // A journal replay may resume after ExifTool replaced the file
            // but before SQLite recorded its new byte length. In that exact
            // case the VERIFIED requested coordinates permit reconciliation.
            var alreadyApplied = mode switch
            {
                EditMode.MissingOnly => alreadyHasGps &&
                    Same(source.GpsLatitude, latitude) &&
                    Same(source.GpsLongitude, longitude),
                EditMode.Replace => Same(source.GpsLatitude, latitude) &&
                    Same(source.GpsLongitude, longitude),
                EditMode.Remove => !alreadyHasGps,
                _ => false
            };
            if (before.LastWriteTimeUtc.Ticks != indexedTicks ||
                (before.Length != indexedSize && !alreadyApplied))
                throw new IOException("Datei wurde außerhalb von PCasa verändert: " + path);
            var shouldWrite = mode switch
            {
                EditMode.MissingOnly => !alreadyHasGps,
                EditMode.Replace => !Same(source.GpsLatitude, latitude) ||
                    !Same(source.GpsLongitude, longitude),
                EditMode.Remove => alreadyHasGps,
                _ => throw new InvalidDataException("Unbekannter GPS-Auftrag.")
            };
            using var ownMutation = shouldWrite ? OriginalFileMutationReceipts.Begin(path) : null;
            ImageExifData? stagedExif = null;
            OriginalFileMutationReceipts.MetadataHashProof? hashProof=null;
            if (shouldWrite)
            {
                token.ThrowIfCancellationRequested();
                using var writerLease = MetadataWriteScope.RentWriter();
                var writer = writerLease.Value;
                var targetLatitude = mode == EditMode.Remove ? null : latitude;
                var targetLongitude = mode == EditMode.Remove ? null : longitude;
                writer.CaptureMetadataHash=true;
                var optimized=optimizedWrite?.Invoke(path,targetLatitude,targetLongitude,writer,token)==true;
                if(!optimized)
                {
                    writer.WriteGps(path,targetLatitude,targetLongitude,token,knownSourceLengthBytes:before.Length);
                    hashProof=writer.LastMetadataHash;
                    stagedExif=writer.LastVerifiedExif;
                }
                writeMilliseconds = elapsed.ElapsedMilliseconds - readMilliseconds;
                // Never cancel between the physical write and catalog commit.
                if (File.GetLastWriteTimeUtc(path).Ticks != indexedTicks)
                    File.SetLastWriteTimeUtc(path,
                        new DateTime(indexedTicks, DateTimeKind.Utc));
            }
            var after = new FileInfo(path);
            var verified = stagedExif ?? reader.Read(path, CancellationToken.None);
            verifyMilliseconds = elapsed.ElapsedMilliseconds -
                readMilliseconds - writeMilliseconds;
            if (shouldWrite && (mode == EditMode.Remove
                ? verified.GpsLatitude.HasValue || verified.GpsLongitude.HasValue
                : !Same(verified.GpsLatitude, latitude) ||
                  !Same(verified.GpsLongitude, longitude)))
                throw new IOException("GPS-Daten konnten nicht in der Originaldatei bestätigt werden: " + path);
            // Populate the FileInfo cache before admission; the original
            // may reside on an unavailable NAS. The verified native write
            // must commit its receipt even after a scheduler yield.
            _ = after.Length;
            using var admission=database.EnterCatalogWrite();
            using var tx = db.BeginTransaction();
            if(!MetadataCatalogRevision.TryAdvanceStamp(db,tx,imageId,path,indexedSize,indexedTicks,after))
                throw new IOException("GPS-Katalog wurde gleichzeitig verändert; Wiederholung nötig.");
            MetadataCatalogRevision.PublishExif(db,tx,imageId,after,verified,verified.DateTimeOriginal);
            if (shouldWrite || alreadyApplied)
            {
                MetadataCatalogRevision.RecordVerifiedWrite(db,tx,imageId,after,hashProof);
            }
            var changedFolders=CatalogChanges.AffectedPhotoFolders(db,tx,[imageId]);
            tx.Commit();
            admission.Dispose();
            CatalogChanges.PublishPhotoFoldersChanged(changedFolders);
            ownMutation?.Confirm(after.Length, after.LastWriteTimeUtc.Ticks);
            PCasaDiagnostics.WriteMessage("GPS.Edit.Timing",
                $"ImageId={imageId}; Changed={shouldWrite}; Bytes={after.Length}; " +
                $"ReadMs={readMilliseconds}; NativeWriteMs={writeMilliseconds}; " +
                $"VerifyMs={verifyMilliseconds}; TotalMs={elapsed.ElapsedMilliseconds}");
        }
    }

    // For camera RAW formats the catalog is intentionally the GPS authority:
    // no EXIF/XMP/sidecar write is permitted. The separate durable override
    // protects the selected coordinates from later scanner EXIF refreshes.
    private void ApplyRawGpsToCatalog(SqliteConnection db, long imageId,
        string path, long indexedSize, long indexedTicks, double? latitude,
        double? longitude, EditMode mode, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var source = new FileInfo(path);
        if (!source.Exists)
            throw new FileNotFoundException("RAW-Originaldatei nicht verfügbar.", path);
        if (source.Length != indexedSize ||
            source.LastWriteTimeUtc.Ticks != indexedTicks)
            throw new IOException("RAW-Datei wurde außerhalb von PCasa verändert: " + path);
        using var get = db.CreateCommand();
        get.CommandText =
            "SELECT gps_latitude,gps_longitude FROM image_exif WHERE image_id=$id";
        get.Parameters.AddWithValue("$id", imageId);
        double? oldLat, oldLon;
        using (var row = get.ExecuteReader())
        {
            if (!row.Read())
                throw new InvalidDataException(
                    "RAW-Foto hat noch keinen EXIF-Katalogeintrag.");
            oldLat = row.IsDBNull(0) ? null : row.GetDouble(0);
            oldLon = row.IsDBNull(1) ? null : row.GetDouble(1);
        }
        var hasGps = oldLat.HasValue && oldLon.HasValue;
        if (mode == EditMode.MissingOnly && hasGps) return;
        if (mode == EditMode.Remove && !hasGps) return;
        if (mode != EditMode.Remove &&
            (!latitude.HasValue || !longitude.HasValue ||
             !double.IsFinite(latitude.Value) || !double.IsFinite(longitude.Value) ||
             latitude.Value is < -90 or > 90 || longitude.Value is < -180 or > 180))
            throw new InvalidDataException("Ungültige RAW-GPS-Position.");

        var lat = mode == EditMode.Remove ? null : latitude;
        var lon = mode == EditMode.Remove ? null : longitude;
        if (Same(oldLat, lat) && Same(oldLon, lon)) return;
        token.ThrowIfCancellationRequested();
        using var admission=database.EnterCatalogWrite(manual:true,token:token);
        using var transaction = db.BeginTransaction();
        using (var overrideCommand = db.CreateCommand())
        {
            overrideCommand.Transaction = transaction;
            overrideCommand.CommandText = """
                INSERT INTO raw_gps_overrides (image_id,gps_latitude,gps_longitude)
                VALUES ($id,$lat,$lon)
                ON CONFLICT(image_id) DO UPDATE SET
                    gps_latitude=excluded.gps_latitude,
                    gps_longitude=excluded.gps_longitude;
                """;
            overrideCommand.Parameters.AddWithValue("$id", imageId);
            overrideCommand.Parameters.AddWithValue("$lat", (object?)lat ?? DBNull.Value);
            overrideCommand.Parameters.AddWithValue("$lon", (object?)lon ?? DBNull.Value);
            overrideCommand.ExecuteNonQuery();
        }
        using (var update = db.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE image_exif SET gps_latitude=$lat,gps_longitude=$lon
                WHERE image_id=$id;
                """;
            update.Parameters.AddWithValue("$id", imageId);
            update.Parameters.AddWithValue("$lat", (object?)lat ?? DBNull.Value);
            update.Parameters.AddWithValue("$lon", (object?)lon ?? DBNull.Value);
            if (update.ExecuteNonQuery() != 1)
                throw new IOException("RAW-GPS-Katalogeintrag wurde nicht aktualisiert.");
        }
        var changedFolders=CatalogChanges.AffectedPhotoFolders(db,transaction,[imageId]);
        transaction.Commit();
        admission.Dispose();
        CatalogChanges.PublishPhotoFoldersChanged(changedFolders);
        PCasaDiagnostics.WriteMessage("GPS.RawCatalog",
            $"ImageId={imageId}; Mode={mode}; OriginalUnchanged=true");
    }

    private static bool Same(double? a, double? b)
        => a is null && b is null ||
           a is double x && b is double y && Math.Abs(x - y) < 0.000001;
}
