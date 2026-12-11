using System.IO;
using PCasa.App.Services;
using PCasa.App.Models;

namespace PCasa.App.Data;

/// <summary>
/// Read-only catalog provenance audit. The original-file correction is owned
/// exclusively by FolderScanner.ScanFile through the existing scheduler.
/// Never infer a coordinate from thumbnails, neighbours or another EXIF row.
/// </summary>
public sealed record GpsSourceAuditPage(
    long LastImageId, int Checked,
    IReadOnlyList<string> MismatchedPaths,
    int UnverifiedGpsRows = 0)
{
    public IReadOnlyList<string> CoordinateMismatchedPaths {get;init;}=Array.Empty<string>();
}

public sealed class GpsSourceIntegrityAudit(LocalDatabase database)
{
    public GpsSourceAuditPage ReadPage(
        long monitoredRootId, long afterImageId, int pageSize,
        CancellationToken cancellationToken = default)
    {
        if (pageSize is < 1 or > 2000)
            throw new ArgumentOutOfRangeException(nameof(pageSize));
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT i.id, i.local_path, x.exif_json,
                   CASE WHEN json_valid(x.exif_json)=1
                     THEN json_extract(x.exif_json,'$.SourceFile')
                     ELSE NULL END,
                   x.gps_latitude, x.gps_longitude,
                   EXISTS(SELECT 1 FROM raw_gps_overrides r WHERE r.image_id=i.id)
              FROM images i JOIN image_exif x ON x.image_id=i.id
             WHERE i.folder_id=$root AND i.id>$after
             ORDER BY i.id LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$root", monitoredRootId);
        command.Parameters.AddWithValue("$after", afterImageId);
        command.Parameters.AddWithValue("$limit", pageSize);
        var last = afterImageId;
        var checkedCount = 0;
        var mismatched = new List<string>();
        var coordinateMismatches=new List<string>();
        var unverifiedGpsRows = 0;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            last = reader.GetInt64(0);
            checkedCount++;
            var expectedPath=reader.GetString(1);
            var result=Evaluate(expectedPath,reader.IsDBNull(2)?null:reader.GetString(2),
                reader.IsDBNull(3)?null:reader.GetString(3),
                reader.IsDBNull(4)?null:reader.GetDouble(4),
                reader.IsDBNull(5)?null:reader.GetDouble(5),reader.GetBoolean(6));
            if(result is Evidence.SourceMismatch or Evidence.CoordinateMismatch)
                mismatched.Add(expectedPath);
            if(result==Evidence.CoordinateMismatch)coordinateMismatches.Add(expectedPath);
            if(result==Evidence.Unverified&& !reader.IsDBNull(4)&& !reader.IsDBNull(5))
                unverifiedGpsRows++;
        }
        return new GpsSourceAuditPage(last, checkedCount, mismatched,
            unverifiedGpsRows){CoordinateMismatchedPaths=coordinateMismatches};
    }

    private enum Evidence { Verified, Unverified, SourceMismatch, CoordinateMismatch }

    // Same provenance rule at discovery and before executing an old repair.
    // Unknown evidence is never permission to suppress a pending correction.
    private static Evidence Evaluate(string expectedPath,string? json,string? source,
        double? latitude,double? longitude,bool rawOverride)
    {
        if(source is null)return Evidence.Unverified;
        if(!ImageExifReader.IsSameSourcePath(source,expectedPath))return Evidence.SourceMismatch;
        if(rawOverride)return Evidence.Verified;
        if(json is null)return Evidence.Unverified;
        try
        {
            var native=ImageExifReader.Parse(json);
            if(native.GpsLatitude is not double lat||native.GpsLongitude is not double lon)
                return native.GpsLatitude is null&&native.GpsLongitude is null&&
                    latitude is null&&longitude is null?Evidence.Verified:Evidence.Unverified;
            return latitude is not double catalogLat||longitude is not double catalogLon||
                Math.Abs(catalogLat-lat)>0.000001||Math.Abs(catalogLon-lon)>0.000001
                ?Evidence.CoordinateMismatch:Evidence.Verified;
        }
        catch(System.Text.Json.JsonException){return Evidence.Unverified;}
        catch(InvalidDataException){return Evidence.Unverified;}
    }

    // Only historical repair-only receipts can be retired this way. Fresh
    // Watcher/Inventory changes, unknown provenance, mixed requests and
    // explicit reads retain the ordinary scanner. No source is decoded.
    internal bool IsRepairSatisfied(MonitoredFolder folder,string path,
        AutomaticChangeOrigin origins,CancellationToken token)
    {
        if(!AutomaticChangeAdmission.IsMaintenanceOnly(origins))return false;
        using var sourceLock=SourceFileLocks.Enter(path,token);
        token.ThrowIfCancellationRequested();
        using var db=database.OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT i.file_size,i.modified_utc_ticks,i.created_utc_ticks,
                   i.import_error, length(i.content_sha256),
                   EXISTS(SELECT 1 FROM metadata_hash_verification v WHERE v.image_id=i.id),
                   x.exif_json,CASE WHEN json_valid(x.exif_json)=1
                       THEN json_extract(x.exif_json,'$.SourceFile') ELSE NULL END,
                   x.gps_latitude,x.gps_longitude,
                   EXISTS(SELECT 1 FROM raw_gps_overrides r WHERE r.image_id=i.id),
                   x.source_file_size,x.source_modified_utc_ticks,i.import_decoder_revision
            FROM images i LEFT JOIN image_exif x ON x.image_id=i.id
            WHERE i.folder_id=$root AND i.local_path=$path COLLATE NOCASE;
            """;
        cmd.Parameters.AddWithValue("$root",folder.Id);
        cmd.Parameters.AddWithValue("$path",path);
        using var row=cmd.ExecuteReader();
        if(!row.Read())return false;
        // An unsuccessful but already attempted historical decoder repair
        // is not a new job on the same revision. A stale persistent receipt
        // must not reopen that original again. Actual changes and other
        // repair reasons still go through their normal evaluation.
        if(!row.IsDBNull(3))
        {
            if(origins!=AutomaticChangeOrigin.DecoderRetry||row.GetInt32(13)<1)
                return false;
        }
        else if(row.GetBoolean(5))return false;
        if((origins&AutomaticChangeOrigin.HashVerification)!=0&&
            (row.IsDBNull(4)||row.GetInt32(4)!=32))return false;
        long size=row.GetInt64(0),modified=row.GetInt64(1);
        long? created=row.IsDBNull(2)?null:row.GetInt64(2);
        if((origins&(AutomaticChangeOrigin.ExifSource|AutomaticChangeOrigin.ExifCoordinates))!=0)
        {
            if(row.IsDBNull(11)||row.IsDBNull(12)||row.GetInt64(11)!=size||row.GetInt64(12)!=modified||
                Evaluate(path,row.IsDBNull(6)?null:row.GetString(6),
                    row.IsDBNull(7)?null:row.GetString(7),
                    row.IsDBNull(8)?null:row.GetDouble(8),
                    row.IsDBNull(9)?null:row.GetDouble(9),row.GetBoolean(10))!=Evidence.Verified)return false;
        }
        // Close the SQLite read snapshot before potentially slow SMB I/O.
        row.Close();
        token.ThrowIfCancellationRequested();
        var file=new FileInfo(path);
        return SourceRevisionPolicy.Matches(folder.IsNetwork,size,modified,created,
            file.Length,file.LastWriteTimeUtc.Ticks,folder.IsNetwork?0:file.CreationTimeUtc.Ticks);
    }
}
