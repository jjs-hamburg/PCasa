using System.Buffers.Binary;
using Microsoft.Data.Sqlite;
using PCasa.App.Services;

namespace PCasa.App.Data;

// Replay only unconfirmed observations, from existing vectors. One
// transaction publishes the entire new grouping or leaves the old one intact.
// The catalog marker is committed with the result, not at admission.
public sealed class FaceRegrouping(LocalDatabase database)
{
    public const string Marker="face-grouping-alpha90-v1";
    public const string SuggestionsMarker="face-named-suggestions-alpha95-v1";
    private const string CursorPrefix=SuggestionsMarker+":";
    // Invalidate in the same transaction as the manual reference change.
    internal static void InvalidateSuggestions(SqliteConnection db,SqliteTransaction tx)
    {
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="DELETE FROM catalog_migrations WHERE migration_key=$done OR migration_key LIKE $prefix";
        cmd.Parameters.AddWithValue("$done",SuggestionsMarker);
        cmd.Parameters.AddWithValue("$prefix",CursorPrefix+"%");
        cmd.ExecuteNonQuery();
    }

    public bool SuggestionsNeeded()
    {
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT NOT EXISTS(SELECT 1 FROM catalog_migrations WHERE migration_key=$key)";
        cmd.Parameters.AddWithValue("$key",SuggestionsMarker);
        return Convert.ToInt64(cmd.ExecuteScalar())!=0;
    }

    // One bounded transaction and durable cursor. No source-image access,
    // no regrouping of confirmed/rejected faces, no tag writes until confirmation.
    public int SuggestBatch(CancellationToken token=default)
    {
        const int batchSize=64;
        token.ThrowIfCancellationRequested();
        using var db=database.OpenConnection();using var tx=db.BeginTransaction();
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT EXISTS(SELECT 1 FROM catalog_migrations WHERE migration_key=$key)";
        cmd.Parameters.AddWithValue("$key",SuggestionsMarker);
        if(Convert.ToInt64(cmd.ExecuteScalar())!=0)return 0;
        cmd.Parameters.Clear();
        cmd.CommandText="SELECT migration_key FROM catalog_migrations WHERE migration_key LIKE $prefix LIMIT 1";
        cmd.Parameters.AddWithValue("$prefix",CursorPrefix+"%");
        var marker=cmd.ExecuteScalar() as string;
        long cursor=marker is not null&&long.TryParse(marker[CursorPrefix.Length..],out var position)?position:0;
        cmd.Parameters.Clear();
        cmd.CommandText="""
            SELECT f.id,f.image_id,f.person_id,a.model_key,f.embedding
              FROM face_observations f JOIN face_analysis a ON a.image_id=f.image_id
              JOIN face_people p ON p.id=f.person_id
             WHERE f.id>$cursor AND f.assignment_state=0 AND p.tag_key IS NULL
               AND NOT EXISTS(SELECT 1 FROM face_reanalysis r WHERE r.image_id=f.image_id)
               AND NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=f.person_id)
               AND a.model_key IN (SELECT DISTINCT ra.model_key
                   FROM face_people named
                   CROSS JOIN face_observations reference ON reference.person_id=named.id
                   JOIN face_analysis ra ON ra.image_id=reference.image_id
                   WHERE named.tag_key IS NOT NULL AND reference.assignment_state IN (1,2)
                     AND NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=named.id))
             ORDER BY f.id LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$cursor",cursor);cmd.Parameters.AddWithValue("$limit",batchSize);
        var work=new List<(long Id,long Image,long Person,string Model,byte[] Bytes)>();
        using(var rows=cmd.ExecuteReader())
            while(rows.Read())work.Add((rows.GetInt64(0),rows.GetInt64(1),rows.GetInt64(2),rows.GetString(3),(byte[])rows.GetValue(4)));
        var changed=new HashSet<long>();int matched=0;
        foreach(var item in work)
        {
            token.ThrowIfCancellationRequested();
            if(item.Bytes.Length!=1024)continue;
            var vector=new float[256];
            for(int i=0;i<256;i++)vector[i]=BinaryPrimitives.ReadSingleLittleEndian(item.Bytes.AsSpan(i*4,4));
            if(vector.Any(x=>!float.IsFinite(x))||vector.All(x=>x==0))continue;
            if(FaceVectorGrouping.ChooseOrCreate(db,tx,item.Model,item.Image,vector,token,item.Id,namedOnly:true) is not long target)continue;
            using var update=db.CreateCommand();update.Transaction=tx;
            update.CommandText="UPDATE face_observations SET person_id=$person WHERE id=$id AND assignment_state=0";
            update.Parameters.AddWithValue("$person",target);update.Parameters.AddWithValue("$id",item.Id);
            update.ExecuteNonQuery();changed.Add(item.Person);changed.Add(target);matched++;
        }
        cmd.Parameters.Clear();
        cmd.CommandText="DELETE FROM catalog_migrations WHERE migration_key LIKE $prefix";
        cmd.Parameters.AddWithValue("$prefix",CursorPrefix+"%");
        cmd.ExecuteNonQuery();cmd.Parameters.Clear();
        cmd.CommandText="INSERT INTO catalog_migrations(migration_key) VALUES($key)";
        cmd.Parameters.AddWithValue("$key",work.Count<batchSize?SuggestionsMarker:CursorPrefix+work[^1].Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();
        if(matched>0)
        {
            cmd.Parameters.Clear();
            cmd.CommandText="""
                DELETE FROM face_people WHERE tag_key IS NULL
                AND NOT EXISTS(SELECT 1 FROM face_observations f WHERE f.person_id=face_people.id)
                AND NOT EXISTS(SELECT 1 FROM face_rejected_assignments r WHERE r.person_id=face_people.id)
                AND NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=face_people.id)
                """;
            cmd.ExecuteNonQuery();
        }
        token.ThrowIfCancellationRequested();tx.Commit();
        if(changed.Count>0)database.NotifyFaceMembershipCommitted(changed.ToArray());
        PCasaDiagnostics.WriteMessage("Face.NamedSuggestions",$"examined={work.Count}; suggested={matched}; cursor={cursor}");
        return work.Count;
    }

    public bool Needed()
    {
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT NOT EXISTS(SELECT 1 FROM catalog_migrations WHERE migration_key=$key)";
        cmd.Parameters.AddWithValue("$key",Marker);
        return Convert.ToInt64(cmd.ExecuteScalar())!=0;
    }

    public int Replay(CancellationToken token,Action<int,int>? progress=null,Action? checkYield=null)
    {
        token.ThrowIfCancellationRequested();checkYield?.Invoke();
        using var db=database.OpenConnection();using var tx=db.BeginTransaction();
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT EXISTS(SELECT 1 FROM catalog_migrations WHERE migration_key=$key)";
        cmd.Parameters.AddWithValue("$key",Marker);
        if(Convert.ToInt64(cmd.ExecuteScalar())!=0)return 0;
        cmd.Parameters.Clear();
        cmd.CommandText="""
            SELECT f.id,f.image_id,f.person_id,a.model_key,f.embedding
              FROM face_observations f JOIN face_analysis a ON a.image_id=f.image_id
              LEFT JOIN face_people p ON p.id=f.person_id
             WHERE f.assignment_state=0
               AND NOT EXISTS(SELECT 1 FROM face_reanalysis r WHERE r.image_id=f.image_id)
               AND NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=f.person_id)
             ORDER BY f.id
            """;
        var work=new List<(long Id,long Image,long? Person,string Model,float[] Vector)>();
        using(var rows=cmd.ExecuteReader())
        while(rows.Read())
        {
            token.ThrowIfCancellationRequested();checkYield?.Invoke();
            var bytes=(byte[])rows.GetValue(4);
            if(bytes.Length!=1024)continue;
            var vector=new float[256];
            for(int i=0;i<256;i++)vector[i]=BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i*4,4));
            if(vector.Any(x=>!float.IsFinite(x))||vector.All(x=>x==0))continue;
            work.Add((rows.GetInt64(0),rows.GetInt64(1),rows.IsDBNull(2)?null:rows.GetInt64(2),rows.GetString(3),vector));
        }
        // Keep confirmed/corrected identities, ignored faces, and rejected
        // assignments intact. The old unknown IDs survive if referenced by
        // any durable rejection. No tag intents are emitted by this replay.
        var changed=new HashSet<long>();
        using var detach=db.CreateCommand();detach.Transaction=tx;
        detach.CommandText="UPDATE face_observations SET person_id=NULL WHERE id=$id";
        var detachId=detach.Parameters.Add("$id",SqliteType.Integer);
        foreach(var item in work)
        {
            token.ThrowIfCancellationRequested();checkYield?.Invoke();
            if(item.Person is long old)changed.Add(old);
            detachId.Value=item.Id;detach.ExecuteNonQuery();
        }
        using var attach=db.CreateCommand();attach.Transaction=tx;
        attach.CommandText="UPDATE face_observations SET person_id=$person WHERE id=$id";
        var id=attach.Parameters.Add("$id",SqliteType.Integer);
        var person=attach.Parameters.Add("$person",SqliteType.Integer);
        int done=0;progress?.Invoke(0,work.Count);
        foreach(var item in work)
        {
            token.ThrowIfCancellationRequested();checkYield?.Invoke();
            var next=FaceVectorGrouping.ChooseOrCreate(db,tx,item.Model,item.Image,item.Vector,token,item.Id);
            id.Value=item.Id;person.Value=(object?)next??DBNull.Value;attach.ExecuteNonQuery();
            if(next is long target)changed.Add(target);
            done++;
            progress?.Invoke(done,work.Count);
        }
        cmd.CommandText="""
            DELETE FROM face_people WHERE tag_key IS NULL
              AND NOT EXISTS(SELECT 1 FROM face_observations f WHERE f.person_id=face_people.id)
              AND NOT EXISTS(SELECT 1 FROM face_rejected_assignments r WHERE r.person_id=face_people.id)
              AND NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=face_people.id);
            """;
        cmd.ExecuteNonQuery();
        // Keep the completion receipt in a dedicated statement and verify
        // that it exists before publishing the regrouping transaction.
        using(var receipt=db.CreateCommand())
        {
            receipt.Transaction=tx;
            receipt.CommandText="INSERT INTO catalog_migrations(migration_key) VALUES($key) RETURNING migration_key";
            receipt.Parameters.AddWithValue("$key",Marker);
            if(!string.Equals(receipt.ExecuteScalar() as string,Marker,StringComparison.Ordinal))
                throw new InvalidOperationException("Face regroup completion receipt was not stored.");
        }
        token.ThrowIfCancellationRequested();checkYield?.Invoke();tx.Commit();
        database.NotifyFaceMembershipCommitted(changed.ToArray());
        PCasaDiagnostics.WriteMessage("Face.Regroup",$"replayed={done}; affectedGroups={changed.Count}");
        return done;
    }
}
