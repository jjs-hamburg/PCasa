using Microsoft.Data.Sqlite;
using System.Text.Json;
using PCasa.App.Services;

namespace PCasa.App.Data;

// Explicit decisions alone create immutable, ordered region-write recipes.
// Capturing a scoped before/after set inside the decision transaction avoids
// inference, job cleanup and automatic grouping accidentally deleting XMP.
public static class FaceRegionJournal
{
    public const string RecipeType="face-region-write-v1";
    public const string KeyPrefix="faces:xmp:";
    public sealed record Recorded(string Key,string Payload);
    private sealed record ImageRegions(byte[] Fingerprint,XmpFaceRegions.Region[] Regions);

    internal sealed class Capture
    {
        private readonly long[] _ids;
        private readonly Dictionary<long,ImageRegions> _before;
        internal Capture(SqliteConnection db,SqliteTransaction tx,long[] ids)
        {
            _ids=ids;
            _before=Read(db,tx,ids);
        }

        internal Recorded? Record(SqliteConnection db,SqliteTransaction tx,long[]? ensureFaces=null)
        {
            var next=Read(db,tx,_ids);
            var ensured=ensureFaces is {Length:>0}?Read(db,tx,_ids,ensureFaces):new Dictionary<long,ImageRegions>();
            var changes=new List<XmpFaceRegions.Change>();
            foreach(var id in _before.Keys.Concat(next.Keys).Distinct().Order())
            {
                _before.TryGetValue(id,out var old);next.TryGetValue(id,out var current);
                if(old is not null&&current is not null&&!old.Fingerprint.AsSpan().SequenceEqual(current.Fingerprint))
                    throw new InvalidDataException("Face source revision changed inside decision.");
                var before=old?.Regions??[];var after=current?.Regions??[];
                var removed=before.Where(a=>!after.Any(b=>XmpFaceRegions.Same(a,b))).ToArray();
                var added=after.Where(a=>!before.Any(b=>XmpFaceRegions.Same(a,b))).ToList();
                if(ensured.TryGetValue(id,out var explicitFaces))
                    foreach(var region in explicitFaces.Regions)
                        if(!added.Any(a=>XmpFaceRegions.Same(a,region)))added.Add(region);
                if(removed.Length!=0||added.Count!=0)
                    changes.Add(new(id,(current??old)!.Fingerprint,removed,added.ToArray()));
            }
            if(changes.Count==0)return null;
            var key=KeyPrefix+Guid.NewGuid().ToString("N");
            var payload=JsonSerializer.Serialize(new XmpFaceRegions.Recipe(changes.ToArray()));
            DurablePackageJournal.PutInTransaction(db,tx,key,RecipeType,payload,
                SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
            return new(key,payload);
        }
    }

    internal static Capture Images(SqliteConnection db,SqliteTransaction tx,IEnumerable<long> ids)
        =>new(db,tx,ids.Distinct().ToArray());

    internal static Capture People(SqliteConnection db,SqliteTransaction tx,IEnumerable<long> ids)
        =>Images(db,tx,ImageIds(db,tx,ids,"person_id"));

    internal static Capture Faces(SqliteConnection db,SqliteTransaction tx,IEnumerable<long> ids)
        =>Images(db,tx,ImageIds(db,tx,ids,"id"));

    private static long[] ImageIds(SqliteConnection db,SqliteTransaction tx,IEnumerable<long> ids,string column)
    {
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        // The column comes only from the two fixed entry points above.
        cmd.CommandText="SELECT DISTINCT image_id FROM face_observations WHERE "+column+
            " IN (SELECT value FROM json_each($ids))";
        cmd.Parameters.AddWithValue("$ids",JsonSerializer.Serialize(ids));
        using var rows=cmd.ExecuteReader();var result=new List<long>();
        while(rows.Read())result.Add(rows.GetInt64(0));
        return result.ToArray();
    }

    private static Dictionary<long,ImageRegions> Read(SqliteConnection db,SqliteTransaction tx,long[] ids,long[]? faceIds=null)
    {
        var regions=new Dictionary<long,(byte[] Fingerprint,List<XmpFaceRegions.Region> Regions)>();
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            SELECT f.image_id,i.local_path,a.pixel_fingerprint,p.tag,f.x,f.y,f.width,f.height
            FROM json_each($ids) j JOIN face_observations f ON f.image_id=j.value
            JOIN images i ON i.id=f.image_id JOIN face_analysis a ON a.image_id=f.image_id
            JOIN face_people p ON p.id=f.person_id
            WHERE f.assignment_state IN(1,2) AND p.tag IS NOT NULL
              AND ($faces IS NULL OR f.id IN(SELECT value FROM json_each($faces)))
            ORDER BY f.image_id,f.id
            """;
        cmd.Parameters.AddWithValue("$ids",JsonSerializer.Serialize(ids));
        cmd.Parameters.AddWithValue("$faces",faceIds is null?DBNull.Value:JsonSerializer.Serialize(faceIds));
        using var rows=cmd.ExecuteReader();
        while(rows.Read())
        {
            if(!XmpFaceRegions.SupportsPath(rows.GetString(1)))continue;
            long id=rows.GetInt64(0);
            if(!regions.TryGetValue(id,out var entry))
                regions[id]=entry=((byte[])rows.GetValue(2),new());
            var region=new XmpFaceRegions.Region(rows.GetString(3),rows.GetDouble(4),rows.GetDouble(5),rows.GetDouble(6),rows.GetDouble(7));
            if(!entry.Regions.Any(r=>XmpFaceRegions.Same(r,region)))entry.Regions.Add(region);
        }
        return regions.ToDictionary(x=>x.Key,x=>new ImageRegions(x.Value.Fingerprint,x.Value.Regions.ToArray()));
    }

    // Scheduler P0 is LIFO. A later explicit edit supersedes an earlier
    // operation on the exact same named rectangle, even if the later job
    // already completed or was deliberately canceled. An old reactivated
    // job must not resurrect a person the user subsequently removed.
    public static XmpFaceRegions.Change RemoveSuperseded(LocalDatabase database,string key,XmpFaceRegions.Change change)
    {
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            WITH current AS (SELECT sequence FROM scheduler_packages WHERE package_key=$key),
            candidates AS MATERIALIZED(
                SELECT p.sequence,p.state,p.payload_json,p.sequence>current.sequence AS newer
                FROM current JOIN scheduler_packages p ON p.package_type=$type AND p.sequence<>current.sequence
                WHERE p.sequence>current.sequence OR p.state IN ('queued','running','deferred','paused'))
            SELECT p.newer,p.state,j.value
            FROM candidates p JOIN json_each(CASE WHEN json_valid(p.payload_json) THEN p.payload_json ELSE '{}' END,'$.Changes') j
            WHERE json_extract(j.value,'$.ImageId')=$id ORDER BY p.sequence
            """;
        cmd.Parameters.AddWithValue("$type",RecipeType);
        cmd.Parameters.AddWithValue("$key",key);
        cmd.Parameters.AddWithValue("$id",change.ImageId);
        using var rows=cmd.ExecuteReader();
        var later=new List<XmpFaceRegions.Region>();
        var earlierRemovals=new List<XmpFaceRegions.Region>();
        while(rows.Read())
        {
            var next=JsonSerializer.Deserialize<XmpFaceRegions.Change>(rows.GetString(2))
                ??throw new InvalidDataException("Invalid XMP region receipt.");
            if(rows.GetBoolean(0))
            {later.AddRange(next.Removed);later.AddRange(next.Added);}
            else if(next.PixelFingerprint.AsSpan().SequenceEqual(change.PixelFingerprint))
                earlierRemovals.AddRange(next.Removed);
        }
        bool Keep(XmpFaceRegions.Region region)=>!later.Any(r=>XmpFaceRegions.Same(r,region));
        var added=change.Added.Where(Keep).ToArray();
        // LIFO can run B->C before A->B. The earlier explicit A removal is
        // also authorized for that very box; apply it before adding C.
        var removed=change.Removed.Where(Keep).ToList();
        foreach(var old in earlierRemovals)
            if(Keep(old)&&added.Any(a=>XmpFaceRegions.SameBox(a,old)&&!XmpFaceRegions.Same(a,old))&&
               !removed.Any(r=>XmpFaceRegions.Same(r,old)))removed.Add(old);
        return change with {Removed=removed.ToArray(),Added=added};
    }
}
