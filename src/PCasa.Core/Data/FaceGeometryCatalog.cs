using PCasa.App.Services;

namespace PCasa.App.Data;

// A durable edit receipt identifies each original observation and its exact
// resulting rectangle. No new schema or detector run is needed. The receipt
// is persisted with the candidate hash before the atomic file publication.
public static class FaceGeometryCatalog
{
    public sealed record Face(long Id,long? PersonId,string? Name,int State,XmpFaceRegions.Region Box);
    public sealed record Snapshot(long ImageId,byte[]? Fingerprint,Face[] Faces)
    {
        public XmpFaceRegions.Region[] Confirmed()=>Faces.Where(f=>(f.State is 1 or 2)&&f.Name is not null)
            .Select(f=>f.Box with{Name=f.Name!}).ToArray();
    }
    public sealed record Transition(Snapshot Before,Face[] After,byte[] Fingerprint);

    public static Snapshot Read(LocalDatabase database,long imageId)
    {
        using var db=database.OpenConnection();using var tx=db.BeginTransaction(deferred:true);
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT pixel_fingerprint FROM face_analysis WHERE image_id=$id";
        cmd.Parameters.AddWithValue("$id",imageId);
        var fingerprint=cmd.ExecuteScalar() as byte[];
        cmd.CommandText="""
            SELECT f.id,f.person_id,p.tag,f.assignment_state,f.x,f.y,f.width,f.height
            FROM face_observations f LEFT JOIN face_people p ON p.id=f.person_id
            WHERE f.image_id=$id ORDER BY f.id
            """;
        var faces=new List<Face>();
        using(var rd=cmd.ExecuteReader())while(rd.Read())
        {
            var name=rd.IsDBNull(2)?null:rd.GetString(2);
            faces.Add(new(rd.GetInt64(0),rd.IsDBNull(1)?null:rd.GetInt64(1),name,rd.GetInt32(3),
                new(name??"",rd.GetDouble(4),rd.GetDouble(5),rd.GetDouble(6),rd.GetDouble(7))));
        }
        tx.Commit();return new(imageId,fingerprint,faces.ToArray());
    }

    public static string? EarlierRegionWrite(LocalDatabase database,string key,long imageId)
    {
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT p.package_key FROM scheduler_packages p JOIN scheduler_packages self ON self.package_key=$key
            JOIN json_each(CASE WHEN json_valid(p.payload_json) THEN p.payload_json ELSE '{}' END,'$.Changes') j
            WHERE p.sequence<self.sequence AND p.package_type=$type
              AND p.state IN ('queued','running','deferred','paused') AND json_extract(j.value,'$.ImageId')=$image
            ORDER BY p.sequence LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$key",key);cmd.Parameters.AddWithValue("$type",FaceRegionJournal.RecipeType);
        cmd.Parameters.AddWithValue("$image",imageId);return cmd.ExecuteScalar() as string;
    }

    public static Transition Map(Snapshot source,ImageGeometry geometry,byte[] fingerprint)
        =>new(source,source.Faces.Select(f=>geometry.Map(f.Box) is { } mapped?f with{Box=mapped}:null)
            .OfType<Face>().ToArray(),fingerprint);

    public static Transition Restore(Snapshot current,Snapshot archived,byte[] fingerprint)
    {
        if(current.ImageId!=archived.ImageId)throw new InvalidDataException("Undo face geometry belongs to another image.");
        var positions=archived.Faces.ToDictionary(f=>f.Id);
        // Never undo a subsequent person decision. Only coordinates of the
        // same still-existing observation can be restored. Fully cropped
        // confirmed faces survive independently via the archived XMP boxes.
        var after=current.Faces.Where(f=>positions.ContainsKey(f.Id))
            .Select(f=>f with{Box=positions[f.Id].Box with{Name=f.Box.Name}}).ToArray();
        return new(current,after,fingerprint);
    }

    // Idempotent after crash/replay. Tags, person identities, embeddings and
    // any surviving observation IDs remain intact. A rectangle with no
    // surviving pixels is no longer an observation, but its person tag stays.
    public static void Apply(LocalDatabase database,Transition receipt)
    {
        using var admission=database.EnterCatalogWrite(manual:true);
        using var db=database.OpenConnection();using var tx=db.BeginTransaction();
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.Parameters.AddWithValue("$image",receipt.Before.ImageId);
        cmd.CommandText="SELECT pixel_fingerprint FROM face_analysis WHERE image_id=$image";
        var current=cmd.ExecuteScalar() as byte[];
        if(current is null)
        {
            if(receipt.Before.Faces.Length!=0)throw new IOException("Face analysis changed during the image edit.");
            return;
        }
        cmd.CommandText="SELECT id,x,y,width,height FROM face_observations WHERE image_id=$image ORDER BY id";
        var positions=new List<(long,double,double,double,double)>();
        using(var rd=cmd.ExecuteReader())while(rd.Read())positions.Add((rd.GetInt64(0),rd.GetDouble(1),rd.GetDouble(2),rd.GetDouble(3),rd.GetDouble(4)));
        bool Matches(Face[] faces)=>positions.SequenceEqual(faces.Select(f=>(f.Id,f.Box.X,f.Box.Y,f.Box.Width,f.Box.Height)));
        if(current.AsSpan().SequenceEqual(receipt.Fingerprint)&&Matches(receipt.After))return;
        if(receipt.Before.Fingerprint is null||!current.AsSpan().SequenceEqual(receipt.Before.Fingerprint)||!Matches(receipt.Before.Faces))
            throw new IOException("Face analysis changed during the image edit.");
        var after=receipt.After.ToDictionary(f=>f.Id);
        foreach(var face in receipt.Before.Faces)
        {
            cmd.Parameters.Clear();cmd.Parameters.AddWithValue("$image",receipt.Before.ImageId);
            cmd.Parameters.AddWithValue("$id",face.Id);
            cmd.Parameters.AddWithValue("$x",face.Box.X);cmd.Parameters.AddWithValue("$y",face.Box.Y);
            cmd.Parameters.AddWithValue("$w",face.Box.Width);cmd.Parameters.AddWithValue("$h",face.Box.Height);
            const string match=" WHERE id=$id AND image_id=$image AND x=$x AND y=$y AND width=$w AND height=$h";
            if(after.TryGetValue(face.Id,out var next))
            {
                cmd.CommandText="UPDATE face_observations SET x=$nx,y=$ny,width=$nw,height=$nh"+match;
                cmd.Parameters.AddWithValue("$nx",next.Box.X);cmd.Parameters.AddWithValue("$ny",next.Box.Y);
                cmd.Parameters.AddWithValue("$nw",next.Box.Width);cmd.Parameters.AddWithValue("$nh",next.Box.Height);
            }
            else cmd.CommandText="DELETE FROM face_observations"+match;
            if(cmd.ExecuteNonQuery()!=1)throw new IOException("Face position changed during the image edit.");
        }
        // A geometry edit is not consent to remove the person keyword. When
        // the last named observation was cropped away, retain its existing
        // keyword as an independent/manual association for future reviews.
        foreach(var name in receipt.Before.Faces.Where(f=>!after.ContainsKey(f.Id)&&(f.State is 1 or 2)&&f.Name is not null)
            .Select(f=>f.Name!).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cmd.Parameters.Clear();cmd.Parameters.AddWithValue("$image",receipt.Before.ImageId);
            cmd.Parameters.AddWithValue("$tag",name.Trim().ToUpperInvariant());
            cmd.CommandText="""
                INSERT OR IGNORE INTO face_manual_tags(image_id,tag_key)
                SELECT g.image_id,g.tag_key FROM face_generated_tags g WHERE g.image_id=$image AND g.tag_key=$tag
                AND NOT EXISTS(SELECT 1 FROM face_observations f JOIN face_people p ON p.id=f.person_id
                    WHERE f.image_id=$image AND p.tag_key=$tag AND f.assignment_state IN(1,2));
                DELETE FROM face_generated_tags WHERE image_id=$image AND tag_key=$tag
                AND EXISTS(SELECT 1 FROM face_manual_tags m WHERE m.image_id=$image AND m.tag_key=$tag);
                """;
            cmd.ExecuteNonQuery();
        }
        cmd.Parameters.Clear();cmd.Parameters.AddWithValue("$image",receipt.Before.ImageId);
        cmd.Parameters.AddWithValue("$fingerprint",receipt.Fingerprint);
        cmd.CommandText="UPDATE face_analysis SET pixel_fingerprint=$fingerprint WHERE image_id=$image";
        cmd.ExecuteNonQuery();tx.Commit();admission.Dispose();
        database.NotifyFaceMembershipCommitted(receipt.Before.Faces.Where(f=>f.PersonId.HasValue).Select(f=>f.PersonId!.Value).Distinct().ToArray());
    }
}
