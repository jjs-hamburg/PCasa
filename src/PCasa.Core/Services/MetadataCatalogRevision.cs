using Microsoft.Data.Sqlite;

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
        if(after.LastWriteTimeUtc.Ticks!=ticks||
           !string.Equals(Path.GetFullPath(path),after.FullName,StringComparison.OrdinalIgnoreCase))
            return false;
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            UPDATE images SET file_size=$size,created_utc_ticks=$created
            WHERE id=$id AND local_path=$path COLLATE NOCASE
              AND file_size=$old AND modified_utc_ticks=$ticks;
            """;
        cmd.Parameters.AddWithValue("$size",after.Length);
        cmd.Parameters.AddWithValue("$created",after.CreationTimeUtc.Ticks);
        cmd.Parameters.AddWithValue("$id",imageId);
        cmd.Parameters.AddWithValue("$path",path);
        cmd.Parameters.AddWithValue("$old",oldSize);
        cmd.Parameters.AddWithValue("$ticks",ticks);
        return cmd.ExecuteNonQuery()==1;
    }

    // Only the already-current EXIF record may inherit the changed length.
    // A stale record must remain stale, not be made current by a tag edit.
    internal static void AdvanceExistingExifStamp(SqliteConnection db,SqliteTransaction tx,
        long imageId,long oldSize,long ticks,long newSize)
    {
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            UPDATE image_exif SET source_file_size=$size
            WHERE image_id=$id AND source_file_size=$old
              AND source_modified_utc_ticks=$ticks;
            """;
        cmd.Parameters.AddWithValue("$id",imageId);
        cmd.Parameters.AddWithValue("$size",newSize);
        cmd.Parameters.AddWithValue("$old",oldSize);
        cmd.Parameters.AddWithValue("$ticks",ticks);
        cmd.ExecuteNonQuery();
    }

    internal static void PublishExif(SqliteConnection db,SqliteTransaction tx,
        long imageId,FileInfo after,ImageExifData verified,string? captureDate)
    {
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            INSERT INTO image_exif(image_id,source_modified_utc_ticks,source_file_size,
                exif_json,camera_make,camera_model,date_time_original,gps_latitude,gps_longitude,gps_altitude)
            VALUES($id,$ticks,$size,$json,$make,$model,$date,$lat,$lon,$alt)
            ON CONFLICT(image_id) DO UPDATE SET
                source_modified_utc_ticks=excluded.source_modified_utc_ticks,
                source_file_size=excluded.source_file_size,
                exif_json=excluded.exif_json,
                camera_make=excluded.camera_make,camera_model=excluded.camera_model,
                date_time_original=excluded.date_time_original,gps_latitude=excluded.gps_latitude,
                gps_longitude=excluded.gps_longitude,gps_altitude=excluded.gps_altitude;
            """;
        cmd.Parameters.AddWithValue("$id",imageId);
        cmd.Parameters.AddWithValue("$ticks",after.LastWriteTimeUtc.Ticks);
        cmd.Parameters.AddWithValue("$size",after.Length);
        cmd.Parameters.AddWithValue("$json",verified.Json);
        cmd.Parameters.AddWithValue("$make",(object?)verified.CameraMake??DBNull.Value);
        cmd.Parameters.AddWithValue("$model",(object?)verified.CameraModel??DBNull.Value);
        cmd.Parameters.AddWithValue("$date",(object?)captureDate??DBNull.Value);
        cmd.Parameters.AddWithValue("$lat",(object?)verified.GpsLatitude??DBNull.Value);
        cmd.Parameters.AddWithValue("$lon",(object?)verified.GpsLongitude??DBNull.Value);
        cmd.Parameters.AddWithValue("$alt",(object?)verified.GpsAltitude??DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    internal static void RecordVerifiedWrite(SqliteConnection db,SqliteTransaction tx,
        long imageId,FileInfo after,OriginalFileMutationReceipts.MetadataHashProof? proof)
    {
        ContentHashService.RecordVerifiedHash(db,tx,imageId,after,proof);
        OriginalFileMutationReceipts.RecordConfirmed(db,tx,imageId,after);
    }
}
