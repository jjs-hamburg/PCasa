using Microsoft.Data.Sqlite;
using PCasa.App.Data;

namespace PCasa.App.Services;

/// <summary>One catalog publication policy for metadata-only original edits.
/// The caller owns the transaction and the per-source write lease. A
/// physical write is never acknowledged by this service outside that
/// transaction. Import and pixel-changing edits retain their own semantics.
/// </summary>
internal static class MetadataCatalogRevision
{
    internal static bool TryAdvanceStamp(SqliteConnection db,SqliteTransaction tx,
        long imageId,string path,long oldSize,long ticks,FileInfo after)
    {
        if(!string.Equals(Path.GetFullPath(path),after.FullName,StringComparison.OrdinalIgnoreCase))
            return false;
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.Parameters.AddWithValue("$id",imageId);
        // The general images-revision trigger queues a pixel-cache rebuild.
        // Metadata-only writes must preserve any *previous* repair request,
        // but must not manufacture a new one for already-verified pixels.
        string? pendingState=null,pendingUpdated=null;
        cmd.CommandText="SELECT state,updated_utc FROM browse_cache_jobs WHERE image_id=$id;";
        using(var pending=cmd.ExecuteReader())
        {
            if(pending.Read())
            {
                pendingState=pending.GetString(0);
                pendingUpdated=pending.GetString(1);
            }
        }
        cmd.CommandText="""
            UPDATE images SET file_size=$size,modified_utc_ticks=$newTicks,created_utc_ticks=$created
            WHERE id=$id AND local_path=$path COLLATE NOCASE
              AND file_size=$old AND modified_utc_ticks=$ticks;
            """;
        cmd.Parameters.AddWithValue("$size",after.Length);
        cmd.Parameters.AddWithValue("$newTicks",after.LastWriteTimeUtc.Ticks);
        cmd.Parameters.AddWithValue("$created",after.CreationTimeUtc.Ticks);
        cmd.Parameters.AddWithValue("$path",path);
        cmd.Parameters.AddWithValue("$old",oldSize);
        cmd.Parameters.AddWithValue("$ticks",ticks);
        if(cmd.ExecuteNonQuery()!=1)return false;
        // Pixels are unchanged; move only receipts belonging to the old revision.
        cmd.CommandText="""
            UPDATE thumbnail_entries SET source_modified_utc_ticks=$newTicks
            WHERE image_id=$id AND source_modified_utc_ticks=$ticks;
            UPDATE image_tags SET source_modified_utc_ticks=$newTicks
            WHERE image_id=$id AND source_modified_utc_ticks=$ticks;
            UPDATE image_exif SET source_file_size=$size,source_modified_utc_ticks=$newTicks
            WHERE image_id=$id AND source_file_size=$old AND source_modified_utc_ticks=$ticks;
            """;
        cmd.ExecuteNonQuery();
        if(after.LastWriteTimeUtc.Ticks!=ticks)
        {
            if(pendingState is null)
                cmd.CommandText="DELETE FROM browse_cache_jobs WHERE image_id=$id;";
            else
            {
                cmd.CommandText="UPDATE browse_cache_jobs SET state=$state,updated_utc=$updated WHERE image_id=$id;";
                cmd.Parameters.AddWithValue("$state",pendingState);
                cmd.Parameters.AddWithValue("$updated",pendingUpdated!);
            }
            cmd.ExecuteNonQuery();
        }
        // Missing/stale thumbnail tiers remain independently discoverable by
        // BrowseCacheRepository even if no explicit repair was pending.
        return true;
    }

    internal static void PublishExif(SqliteConnection db,SqliteTransaction tx,
        long imageId,FileInfo after,ImageExifData verified,string? captureDate)
        => PublishExifCore(db,tx,imageId,null,after.LastWriteTimeUtc.Ticks,after.Length,verified,captureDate);

    internal static long[] PublishImportedExif(SqliteConnection db,SqliteTransaction? tx,
        string canonicalPath,long ticks,long size,ImageExifData verified)
        => PublishExifCore(db,tx,null,canonicalPath,ticks,size,verified,verified.DateTimeOriginal);

    // One authoritative EXIF projection, with the appropriate identity
    // selector and revision guard. Callers still own transaction lifetime.
    private static long[] PublishExifCore(SqliteConnection db,SqliteTransaction? tx,
        long? imageId,string? canonicalPath,long ticks,long size,ImageExifData verified,string? captureDate)
    {
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        var identity=canonicalPath is null?"id=$id":"canonical_path=$path";
        cmd.CommandText=$"""
            INSERT INTO image_exif(image_id,source_modified_utc_ticks,source_file_size,
                exif_json,camera_make,camera_model,date_time_original,gps_latitude,gps_longitude,gps_altitude)
            SELECT id,$ticks,$size,$json,$make,$model,$date,$lat,$lon,$alt FROM images
            WHERE {identity} AND modified_utc_ticks=$ticks AND file_size=$size
            ON CONFLICT(image_id) DO UPDATE SET
                source_modified_utc_ticks=excluded.source_modified_utc_ticks,
                source_file_size=excluded.source_file_size,
                exif_json=excluded.exif_json,
                camera_make=excluded.camera_make,camera_model=excluded.camera_model,
                date_time_original=excluded.date_time_original,gps_latitude=excluded.gps_latitude,
                gps_longitude=excluded.gps_longitude,gps_altitude=excluded.gps_altitude;
            """;
        if(canonicalPath is null)cmd.Parameters.AddWithValue("$id",imageId!.Value);
        else cmd.Parameters.AddWithValue("$path",canonicalPath);
        cmd.Parameters.AddWithValue("$ticks",ticks);
        cmd.Parameters.AddWithValue("$size",size);
        cmd.Parameters.AddWithValue("$json",verified.Json);
        cmd.Parameters.AddWithValue("$make",(object?)verified.CameraMake??DBNull.Value);
        cmd.Parameters.AddWithValue("$model",(object?)verified.CameraModel??DBNull.Value);
        cmd.Parameters.AddWithValue("$date",(object?)captureDate??DBNull.Value);
        cmd.Parameters.AddWithValue("$lat",(object?)verified.GpsLatitude??DBNull.Value);
        cmd.Parameters.AddWithValue("$lon",(object?)verified.GpsLongitude??DBNull.Value);
        cmd.Parameters.AddWithValue("$alt",(object?)verified.GpsAltitude??DBNull.Value);
        var published=cmd.ExecuteNonQuery();
        if(imageId.HasValue&&published!=1)
            throw new IOException("EXIF-Katalogrevision wurde gleichzeitig verändert.");
        if(published==1 && verified.Json.Contains("urn:pcasa:",StringComparison.Ordinal))
        {
            cmd.CommandText=$"SELECT id FROM images WHERE {identity} AND modified_utc_ticks=$ticks AND file_size=$size;";
            if(cmd.ExecuteScalar() is long id)
                return MediaDerivationRepository.ObservePortable(db,tx,id,verified.Json);
        }
        return [];
    }

    internal static void RecordVerifiedWrite(SqliteConnection db,SqliteTransaction tx,
        long imageId,FileInfo after,OriginalFileMutationReceipts.MetadataHashProof? proof)
    {
        ContentHashService.RecordVerifiedHash(db,tx,imageId,after,proof);
        OriginalFileMutationReceipts.RecordConfirmed(db,tx,imageId,after);
    }
}
