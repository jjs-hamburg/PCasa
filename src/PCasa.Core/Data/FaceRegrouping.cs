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
    public const string SuggestionsMarker="face-named-suggestions-alpha98-v3";
    // This durable intent is created only after explicit face work, never
    // by an ordinary background inventory. Matching itself is idle work.
    public const string FollowUpKey="face:matching:follow-up";
    private const string FollowUpMarker="face-matching-followup-pending-v1";
    public void RequestFollowUp()
    {
        using var admission=database.EnterCatalogWrite(manual:true);
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="INSERT OR IGNORE INTO catalog_migrations(migration_key) VALUES($key)";
        cmd.Parameters.AddWithValue("$key",FollowUpMarker);cmd.ExecuteNonQuery();
    }

    public bool FollowUpPending()
    {
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT EXISTS(SELECT 1 FROM catalog_migrations WHERE migration_key=$key)";
        cmd.Parameters.AddWithValue("$key",FollowUpMarker);
        return Convert.ToInt64(cmd.ExecuteScalar())!=0;
    }

    // Clear only when both durable results still exist. A new decision may
    // invalidate suggestions after the last batch, but before this commit.
    public bool TryCompleteFollowUp(CancellationToken token)
    {
        using var admission=database.EnterCatalogWrite(token:token);
        using var db=database.OpenConnection();using var tx=db.BeginTransaction();
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT COUNT(*) FROM catalog_migrations WHERE migration_key IN($group,$suggestions)";
        cmd.Parameters.AddWithValue("$group",Marker);cmd.Parameters.AddWithValue("$suggestions",SuggestionsMarker);
        if(Convert.ToInt32(cmd.ExecuteScalar())!=2)return false;
        cmd.Parameters.Clear();
        cmd.CommandText="DELETE FROM catalog_migrations WHERE migration_key=$key";
        cmd.Parameters.AddWithValue("$key",FollowUpMarker);cmd.ExecuteNonQuery();
        token.ThrowIfCancellationRequested();tx.Commit();return true;
    }

    private const string CursorPrefix=SuggestionsMarker+":resolve:";
    private const string LimitPrefix=SuggestionsMarker+":limit:";

    // Reference comparisons remain valid until either embedding changes.
    // Reconciliation retires precisely the affected receipts via a trigger.
    internal static void InvalidateSuggestions(SqliteConnection db,SqliteTransaction tx)
    {
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="DELETE FROM catalog_migrations WHERE migration_key=$done OR migration_key LIKE $prefix";
        cmd.Parameters.AddWithValue("$done",SuggestionsMarker);
        cmd.Parameters.AddWithValue("$prefix",SuggestionsMarker+":%");
        cmd.ExecuteNonQuery();
    }

    public bool SuggestionsNeeded()
    {
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT NOT EXISTS(SELECT 1 FROM catalog_migrations WHERE migration_key=$key)";
        cmd.Parameters.AddWithValue("$key",SuggestionsMarker);
        return Convert.ToInt64(cmd.ExecuteScalar())!=0;
    }

    // Only new (reference, observation) pairs receive a cosine calculation.
    // The sparse cache retains every value capable of affecting the .50/.03
    // decision. Ranking uses the CURRENT identities, rejection records and
    // visibility, not a potentially stale person ID cached with the vector.
    public int SuggestBatch(CancellationToken token=default)
    {
        const int compareBudget=256, resolveBudget=64;
        token.ThrowIfCancellationRequested();
        // One bounded comparison batch, then release admission. A waiting
        // manual transaction wins before the next batch can open SQLite.
        using var admission=database.EnterCatalogWrite(token:token);
        using var db=database.OpenConnection();using var tx=db.BeginTransaction();
        SqliteCommand Command(string sql,params (string Name,object Value)[] parameters)
        {
            var c=db.CreateCommand();c.Transaction=tx;c.CommandText=sql;
            foreach(var (name,value) in parameters)c.Parameters.AddWithValue(name,value);
            return c;
        }
        long ReadMarker(string prefix)
        {
            using var c=Command("SELECT migration_key FROM catalog_migrations WHERE migration_key LIKE $key LIMIT 1",("$key",prefix+"%"));
            return c.ExecuteScalar() is string key&&long.TryParse(key[prefix.Length..],out var value)?value:-1;
        }
        void StoreMarker(string prefix,long value)
        {
            using var c=Command("DELETE FROM catalog_migrations WHERE migration_key LIKE $prefix; INSERT INTO catalog_migrations(migration_key) VALUES($key)",
                ("$prefix",prefix+"%"),("$key",prefix+value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            c.ExecuteNonQuery();
        }
        using(var done=Command("SELECT EXISTS(SELECT 1 FROM catalog_migrations WHERE migration_key=$key)",("$key",SuggestionsMarker)))
            if(Convert.ToInt64(done.ExecuteScalar())!=0)return 0;
        long upper=ReadMarker(LimitPrefix);
        if(upper<0)
        {
            using var max=Command("SELECT COALESCE(MAX(id),0) FROM face_observations");
            upper=Convert.ToInt64(max.ExecuteScalar());StoreMarker(LimitPrefix,upper);
        }
        int compared=0,referenceBatches=0;
        // A preserved observation ID may have new pixels. Its pairs below
        // the per-reference high-water mark have their own bounded queue.
        var dirty=new List<(long Face,long Reference,byte[] Candidate,byte[] ReferenceBytes)>();
        using(var read=Command("""
            SELECT d.face_id,d.reference_face_id,f.embedding,r.embedding
            FROM face_named_dirty_pairs d
            JOIN face_observations f ON f.id=d.face_id
            JOIN face_observations r ON r.id=d.reference_face_id
            JOIN face_people p ON p.id=r.person_id
            JOIN face_analysis fa ON fa.image_id=f.image_id
            JOIN face_analysis ra ON ra.image_id=r.image_id
            WHERE r.assignment_state IN(1,2) AND p.tag_key IS NOT NULL
              AND (f.assignment_state=0 OR (f.assignment_state=2 AND EXISTS(
                    SELECT 1 FROM face_people candidate WHERE candidate.id=f.person_id AND candidate.tag_key IS NULL)))
              AND f.image_id!=r.image_id AND fa.model_key=ra.model_key
              AND NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=p.id)
              AND NOT EXISTS(SELECT 1 FROM face_reanalysis z WHERE z.image_id=r.image_id)
            ORDER BY d.reference_face_id,d.face_id LIMIT $limit
            """,("$limit",compareBudget)))
        using(var rows=read.ExecuteReader())
            while(rows.Read())dirty.Add((rows.GetInt64(0),rows.GetInt64(1),(byte[])rows.GetValue(2),(byte[])rows.GetValue(3)));
        foreach(var pair in dirty)
        {
            token.ThrowIfCancellationRequested();
            if(pair.ReferenceBytes.Length==1024)
            {
                var vector=new float[256];
                for(int i=0;i<256;i++)vector[i]=BinaryPrimitives.ReadSingleLittleEndian(pair.ReferenceBytes.AsSpan(i*4,4));
                double score=FaceVectorGrouping.Cosine(vector,pair.Candidate);
                if(score>=FaceVectorGrouping.SuggestionScoreFloor)
                {
                    using var save=Command("""
                        INSERT OR REPLACE INTO face_named_similarity(face_id,reference_face_id,score)
                        VALUES($face,$reference,$score)
                        """,("$face",pair.Face),("$reference",pair.Reference),("$score",score));
                    save.ExecuteNonQuery();
                }
            }
            using var retire=Command("DELETE FROM face_named_dirty_pairs WHERE face_id=$face AND reference_face_id=$reference",
                ("$face",pair.Face),("$reference",pair.Reference));
            retire.ExecuteNonQuery();compared++;
        }
        bool comparisonComplete=false;
        const int referenceBudget=32;
        // The reference frontier is stable within this one transaction.
        // Fetch its bounded batch once instead of repeatedly rescanning
        // every named reference for each empty/small candidate set.
        var references=new List<(long Reference,long Image,string Model,byte[] Bytes,long Cursor)>();
        if(compared<compareBudget)
        {
            using(var next=Command("""
                SELECT r.id,r.image_id,a.model_key,r.embedding,COALESCE(c.last_face_id,0)
                FROM face_people p CROSS JOIN face_observations r ON r.person_id=p.id
                JOIN face_analysis a ON a.image_id=r.image_id
                LEFT JOIN face_named_reference_progress c ON c.reference_face_id=r.id
                WHERE p.tag_key IS NOT NULL AND r.assignment_state IN(1,2)
                    AND COALESCE(c.last_face_id,0)<$upper
                    AND NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=p.id)
                    AND NOT EXISTS(SELECT 1 FROM face_reanalysis z WHERE z.image_id=r.image_id)
                ORDER BY r.id LIMIT $limit
                """,("$upper",upper),("$limit",referenceBudget)))
            using(var rows=next.ExecuteReader())
                while(rows.Read())
                {
                    token.ThrowIfCancellationRequested();
                    references.Add((rows.GetInt64(0),rows.GetInt64(1),rows.GetString(2),
                        (byte[])rows.GetValue(3),rows.GetInt64(4)));
                }
        }
        foreach(var (reference,image,model,bytes,cursor) in references)
        {
            token.ThrowIfCancellationRequested();
            if(compared>=compareBudget)break;
            referenceBatches++;
            int limit=compareBudget-compared;
            var work=new List<(long Id,byte[] Bytes)>();
            using(var read=Command("""
                SELECT f.id,f.embedding FROM face_observations f
                JOIN face_people p ON p.id=f.person_id JOIN face_analysis a ON a.image_id=f.image_id
                WHERE f.id>$cursor AND f.id<=$upper AND f.image_id!=$image
                    AND (f.assignment_state=0 OR (f.assignment_state=2 AND p.tag_key IS NULL)) AND a.model_key=$model
                ORDER BY f.id LIMIT $limit
                """,("$cursor",cursor),("$upper",upper),("$image",image),("$model",model),("$limit",limit)))
            using(var rows=read.ExecuteReader())
                while(rows.Read()){token.ThrowIfCancellationRequested();work.Add((rows.GetInt64(0),(byte[])rows.GetValue(1)));}
            if(bytes.Length==1024)
            {
                var vector=new float[256];
                for(int i=0;i<256;i++)vector[i]=BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i*4,4));
                using var score=Command("""
                    INSERT OR REPLACE INTO face_named_similarity(face_id,reference_face_id,score)
                    VALUES($id,$reference,$score)
                    """,("$reference",reference));
                var id=score.Parameters.Add("$id",SqliteType.Integer);
                var value=score.Parameters.Add("$score",SqliteType.Real);
                foreach(var item in work)
                {
                    token.ThrowIfCancellationRequested();
                    var cosine=FaceVectorGrouping.Cosine(vector,item.Bytes);
                    if(cosine>=FaceVectorGrouping.SuggestionScoreFloor)
                    {id.Value=item.Id;value.Value=cosine;score.ExecuteNonQuery();}
                }
            }
            compared+=work.Count;
            using(var save=Command("""
                INSERT INTO face_named_reference_progress(reference_face_id,last_face_id) VALUES($ref,$cursor)
                ON CONFLICT(reference_face_id) DO UPDATE SET last_face_id=excluded.last_face_id
                """,("$ref",reference),("$cursor",work.Count<limit?upper:work[^1].Id)))save.ExecuteNonQuery();
        }

        // A short reference batch is exhausted only if no comparison budget
        // was consumed before visiting its last reference. Full batches
        // keep the next persistent cursor for the following transaction.
        comparisonComplete=compared<compareBudget&&references.Count<referenceBudget&&
            referenceBatches==references.Count;

        // Do not publish a suggestion until ALL new references were compared;
        // otherwise the first reference could win before a better competitor.
        var changed=new HashSet<long>();int matched=0,resolved=0;
        if(comparisonComplete)
        {
            long cursor=Math.Max(0,ReadMarker(CursorPrefix));
            var candidates=new List<(long Id,long Image,long Person)>();
            using(var read=Command("""
                SELECT f.id,f.image_id,f.person_id FROM face_observations f JOIN face_people p ON p.id=f.person_id
                WHERE f.id>$cursor AND f.id<=$upper AND f.assignment_state IN(0,2) AND p.tag_key IS NULL
                    AND NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=p.id)
                    AND NOT EXISTS(SELECT 1 FROM face_reanalysis z WHERE z.image_id=f.image_id)
                    AND EXISTS(SELECT 1 FROM face_named_similarity s WHERE s.face_id=f.id AND s.score>=$minimum)
                ORDER BY f.id LIMIT $limit
                """,("$cursor",cursor),("$upper",upper),("$minimum",FaceVectorGrouping.MinimumCosine),("$limit",resolveBudget)))
            using(var rows=read.ExecuteReader())
                while(rows.Read())candidates.Add((rows.GetInt64(0),rows.GetInt64(1),rows.GetInt64(2)));
            foreach(var candidate in candidates)
            {
                token.ThrowIfCancellationRequested();resolved++;
                var ranked=new List<(long Person,double Score)>();
                using(var read=Command("""
                    SELECT r.person_id,MAX(s.score) FROM face_named_similarity s
                    JOIN face_observations r ON r.id=s.reference_face_id JOIN face_people p ON p.id=r.person_id
                    WHERE s.face_id=$id AND r.assignment_state IN(1,2) AND p.tag_key IS NOT NULL
                        AND r.image_id!=$image
                        AND NOT EXISTS(SELECT 1 FROM face_reanalysis z WHERE z.image_id=r.image_id)
                        AND NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=r.person_id)
                        AND NOT EXISTS(SELECT 1 FROM face_rejected_assignments z WHERE z.face_id=$id AND z.person_id=r.person_id)
                        AND NOT EXISTS(SELECT 1 FROM face_observations same WHERE same.image_id=$image
                            AND same.person_id=r.person_id AND same.assignment_state!=3)
                    GROUP BY r.person_id ORDER BY MAX(s.score) DESC,r.person_id LIMIT 2
                    """,("$id",candidate.Id),("$image",candidate.Image)))
                using(var rows=read.ExecuteReader())
                    while(rows.Read())ranked.Add((rows.GetInt64(0),rows.GetDouble(1)));
                if(ranked.Count==0||ranked[0].Score<FaceVectorGrouping.MinimumCosine||
                    (ranked.Count>1&&ranked[0].Score-ranked[1].Score<FaceVectorGrouping.MinimumMargin))continue;
                using var update=Command("UPDATE face_observations SET person_id=$person,assignment_state=0 WHERE id=$id AND assignment_state IN(0,2)",
                    ("$person",ranked[0].Person),("$id",candidate.Id));
                update.ExecuteNonQuery();changed.Add(candidate.Person);changed.Add(ranked[0].Person);matched++;
            }
            if(candidates.Count<resolveBudget)
            {
                using var done=Command("""
                    DELETE FROM catalog_migrations WHERE migration_key LIKE $prefix;
                    INSERT INTO catalog_migrations(migration_key) VALUES($key)
                    """,("$prefix",SuggestionsMarker+":%"),("$key",SuggestionsMarker));done.ExecuteNonQuery();
            }
            else StoreMarker(CursorPrefix,candidates[^1].Id);
        }
        if(matched>0)
        {
            using var clear=Command("""
                DELETE FROM face_people WHERE tag_key IS NULL
                AND NOT EXISTS(SELECT 1 FROM face_observations f WHERE f.person_id=face_people.id)
                AND NOT EXISTS(SELECT 1 FROM face_rejected_assignments r WHERE r.person_id=face_people.id)
                AND NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=face_people.id)
                """);clear.ExecuteNonQuery();
        }
        token.ThrowIfCancellationRequested();tx.Commit();
        admission.Dispose();
        if(changed.Count>0)database.NotifyFaceMembershipCommitted(changed.ToArray());
        PCasaDiagnostics.WriteMessage("Face.NamedSuggestions",$"compared={compared}; referenceBatches={referenceBatches}; resolved={resolved}; suggested={matched}; upper={upper}; comparisonsComplete={comparisonComplete}");
        return compared;
    }

    public bool Needed()
    {
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT NOT EXISTS(SELECT 1 FROM catalog_migrations WHERE migration_key=$key)";
        cmd.Parameters.AddWithValue("$key",Marker);
        return Convert.ToInt64(cmd.ExecuteScalar())!=0;
    }

    private sealed class ManualWriteWaitingException:Exception { }

    public int Replay(CancellationToken token,Action<int,int>? progress=null,Action? checkYield=null)
    {
        while(true)
        {
            try{return ReplayCore(token,progress,checkYield);}
            catch(ManualWriteWaitingException)
            {
                // A rare full regroup is atomic. Roll back rather than keep
                // the database occupied while a user decision is waiting.
                // Retry through the same gate, without publishing any
                // partial regroup or creating another scheduler identity.
                token.ThrowIfCancellationRequested();checkYield?.Invoke();
            }
        }
    }

    private int ReplayCore(CancellationToken token,Action<int,int>? progress,Action? checkYield)
    {
        token.ThrowIfCancellationRequested();checkYield?.Invoke();
        using var admission=database.EnterCatalogWrite(token:token);
        void Check()
        {
            token.ThrowIfCancellationRequested();checkYield?.Invoke();
            if(database.HasWaitingManualCatalogWrite)throw new ManualWriteWaitingException();
        }
        Check();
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
            Check();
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
            Check();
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
            Check();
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
        Check();tx.Commit();
        admission.Dispose();
        database.NotifyFaceMembershipCommitted(changed.ToArray());
        PCasaDiagnostics.WriteMessage("Face.Regroup",$"replayed={done}; affectedGroups={changed.Count}");
        return done;
    }
}
