using System.Buffers.Binary;
using Microsoft.Data.Sqlite;
using PCasa.App.Services;

namespace PCasa.App.Data;

// Persistent locality-sensitive hash index; no full-library embedding load
// at startup, no new native dependency and no approximate score used as
// the actual match decision. SQLite cascades remove index rows with faces.
internal static class FaceVectorGrouping
{
    private const int Dimensions=256;
    private const int Bands=12;
    private const int Bits=10;
    private const int CandidateLimit=256;
    private const int ExactSearchLibraryLimit=10000;
    private static int _diagnosticCount;

    // Conservative initial values, not measured recognition accuracy.
    internal const double MinimumCosine=0.50;
    internal const double MinimumMargin=0.03;
    internal const double SuggestionScoreFloor=MinimumCosine-MinimumMargin;
    private static readonly sbyte[] Planes=CreatePlanes();

    private static sbyte[] CreatePlanes()
    {
        var result=new sbyte[Bands*Bits*Dimensions];
        uint state=0x6d2b79f5;
        for(int i=0;i<result.Length;i++)
        {
            state^=state<<13;state^=state>>17;state^=state<<5;
            result[i]=(state&1)==0 ? (sbyte)-1 : (sbyte)1;
        }
        return result;
    }

    private static int[]? Buckets(IReadOnlyList<float> vector)
    {
        if(vector.Count!=Dimensions)return null;
        double norm=0;
        for(int i=0;i<Dimensions;i++)norm+=(double)vector[i]*vector[i];
        if(!double.IsFinite(norm)||norm<1e-12)return null;
        var result=new int[Bands];
        for(int band=0;band<Bands;band++)
        for(int bit=0;bit<Bits;bit++)
        {
            double dot=0;
            int start=(band*Bits+bit)*Dimensions;
            for(int i=0;i<Dimensions;i++)dot+=Planes[start+i]*vector[i];
            if(dot>=0)result[band]|=1<<bit;
        }
        return result;
    }

    internal static void Index(SqliteConnection db,SqliteTransaction tx,long faceId,
        string model,IReadOnlyList<float> vector)
    {
        var buckets=Buckets(vector);
        if(buckets is null)return;
        using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="INSERT INTO face_vector_buckets VALUES($face,$model,$band,$bucket)";
        cmd.Parameters.AddWithValue("$face",faceId);
        cmd.Parameters.AddWithValue("$model",model);
        var band=cmd.Parameters.Add("$band",SqliteType.Integer);
        var bucket=cmd.Parameters.Add("$bucket",SqliteType.Integer);
        for(int i=0;i<Bands;i++)
        {
            band.Value=i;bucket.Value=buckets![i];cmd.ExecuteNonQuery();
        }
    }

    internal readonly record struct Choice(long? PersonId,bool CreatePerson=false);

    // Every reference-changing transaction advances the same revision,
    // including cascades and edits made by other repository instances.
    // Unrelated catalog writes do not invalidate a face matching plan.
    private static readonly string[] RevisionTables =
        ["face_people","face_observations","face_analysis","face_analysis_request",
         "face_ignored_people","face_rejected_assignments","face_vector_buckets"];
    private static readonly string[] RevisionEvents=["INSERT","UPDATE","DELETE"];
    private static string RevisionTrigger(string table,string operation)
        => $"face_grouping_revision_{table}_{operation.ToLowerInvariant()}";

    internal static void InitializeRevision(SqliteConnection db,SqliteTransaction tx)
    {
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            CREATE TABLE IF NOT EXISTS face_grouping_revision(
                id INTEGER PRIMARY KEY CHECK(id=1), revision INTEGER NOT NULL);
            INSERT OR IGNORE INTO face_grouping_revision VALUES(1,0);
            """;
        cmd.ExecuteNonQuery();
        foreach(var table in RevisionTables)
        foreach(var operation in RevisionEvents)
        {
            cmd.CommandText=$"""
                CREATE TRIGGER IF NOT EXISTS {RevisionTrigger(table,operation)}
                AFTER {operation} ON {table}
                BEGIN UPDATE face_grouping_revision SET revision=revision+1 WHERE id=1; END;
                """;
            cmd.ExecuteNonQuery();
        }
    }

    internal static bool RevisionSchemaReady(SqliteConnection db)
    {
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT COUNT(*) FROM pragma_table_info('face_grouping_revision') WHERE name IN ('id','revision')";
        if(Convert.ToInt32(cmd.ExecuteScalar())!=2)return false;
        cmd.CommandText="SELECT COUNT(*) FROM face_grouping_revision WHERE id=1";
        if(Convert.ToInt32(cmd.ExecuteScalar())!=1)return false;
        cmd.CommandText="SELECT name,tbl_name FROM sqlite_master WHERE type='trigger' AND name LIKE 'face_grouping_revision_%'";
        var actual=new HashSet<(string,string)>();
        using(var reader=cmd.ExecuteReader())
            while(reader.Read())actual.Add((reader.GetString(0),reader.GetString(1)));
        return RevisionTables.All(table=>RevisionEvents.All(operation=>actual.Contains((RevisionTrigger(table,operation),table))));
    }

    internal static long ReadRevision(SqliteConnection db,SqliteTransaction tx)
    {
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT revision FROM face_grouping_revision WHERE id=1";
        return (long)(cmd.ExecuteScalar()??throw new InvalidDataException("Missing face grouping revision."));
    }

    internal static long? MaterializeChoice(SqliteConnection db,SqliteTransaction tx,Choice choice)
    {
        if(!choice.CreatePerson)return choice.PersonId;
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="INSERT INTO face_people(tag_key,tag) VALUES(NULL,NULL) RETURNING id";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    internal static long? ChooseOrCreate(SqliteConnection db,SqliteTransaction tx,
        string model,long imageId,IReadOnlyList<float> vector,CancellationToken token,long? existingFaceId=null,bool namedOnly=false,
        string? resetScopeJson=null,string? resetRequestedUtc=null)
        =>MaterializeChoice(db,tx,Choose(db,tx,model,imageId,vector,token,existingFaceId,namedOnly,resetScopeJson,resetRequestedUtc));

    // Pure read. During an explicit reset the old observations of this
    // image will be deleted; reserved people represent the choices already
    // made for earlier faces of THIS image, not old assignments.
    internal static Choice Choose(SqliteConnection db,SqliteTransaction tx,
        string model,long imageId,IReadOnlyList<float> vector,CancellationToken token,long? existingFaceId=null,
        bool namedOnly=false,string? resetScopeJson=null,string? resetRequestedUtc=null,
        string? reservedPeopleJson=null,bool replacingImage=false,int observationCountDelta=0)
    {
        // A confirmed name is evaluated against other confirmed names.
        if(!namedOnly&&Choose(db,tx,model,imageId,vector,token,existingFaceId,true,
            resetScopeJson,resetRequestedUtc,reservedPeopleJson,replacingImage,observationCountDelta).PersonId is long known)
            return new Choice(known);
        var buckets=namedOnly?null:Buckets(vector);
        if(vector.Count!=Dimensions||(!namedOnly&&buckets is null))return default;
        using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        // Exact search for small/medium libraries. For bigger catalogs the
        // bucket index narrows candidates, but final ranking is exact.
        cmd.CommandText=$"SELECT COUNT(*) FROM (SELECT id FROM face_observations LIMIT {ExactSearchLibraryLimit+1+Math.Max(0,-observationCountDelta)})";
        bool exact=namedOnly||Convert.ToInt64(cmd.ExecuteScalar())+observationCountDelta<=ExactSearchLibraryLimit;
        string referencePredicate="""
            f.image_id!=$image AND f.assignment_state!=3
            AND (f.assignment_state IN (1,2) OR p.tag_key IS NULL)
            AND NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=p.id)
            AND NOT EXISTS(SELECT 1 FROM face_rejected_assignments rejected
                WHERE rejected.face_id=$existing AND rejected.person_id=f.person_id)
            """;
        if(!replacingImage)referencePredicate+="""
            AND NOT EXISTS(SELECT 1 FROM face_observations same
                WHERE same.image_id=$image AND same.person_id=f.person_id AND same.assignment_state!=3)
            """;
        if(reservedPeopleJson is not null)referencePredicate+="""
            AND f.person_id NOT IN (SELECT value FROM json_each($reservedPeople))
            """;
        // Other images already reset by this request are fresh references.
        // Old observations of the rest of the selected batch are not.
        string excluded="";
        if(resetScopeJson is not null&&resetRequestedUtc is not null)
        {
            // Materialize the selected batch's pending IDs once per query,
            // not a correlated scan of JSON and analysis rows per reference.
            excluded="""
                excluded AS MATERIALIZED (
                    SELECT pending.image_id FROM json_each($resetScope) selected
                    JOIN face_analysis pending ON pending.image_id=selected.value
                    LEFT JOIN face_analysis_request o ON o.image_id=pending.image_id
                    WHERE COALESCE(o.requested_utc,pending.completed_utc)<$resetRequested
                )
                """;
            referencePredicate+=" AND f.image_id NOT IN (SELECT image_id FROM excluded)";
        }
        referencePredicate+=namedOnly?" AND p.tag_key IS NOT NULL AND f.assignment_state IN (1,2)":" AND p.tag_key IS NULL";
        var values=new List<string>();
        if(!exact)for(int i=0;i<Bands;i++)
        {
            for(int flip=-1;flip<Bits;flip++)
            {
                int key=flip<0?buckets![i]:buckets![i]^(1<<flip);
                values.Add($"({i},{key})");
            }
        }
        cmd.CommandText=exact?$"""
            {(excluded.Length==0?"":"WITH "+excluded)}
            SELECT f.person_id,f.embedding FROM face_people p
            CROSS JOIN face_observations f ON p.id=f.person_id
            JOIN face_analysis a ON a.image_id=f.image_id
            WHERE a.model_key=$model AND {referencePredicate}
            """:$"""
            WITH {(excluded.Length==0?"":excluded+",")} probes(band,bucket) AS (VALUES {string.Join(",",values)}),
            candidates AS (
                SELECT b.face_id,COUNT(*) AS hits
                  FROM probes q JOIN face_vector_buckets b
                    ON b.model_key=$model AND b.band=q.band AND b.bucket=q.bucket
                  JOIN face_observations f ON f.id=b.face_id
                  JOIN face_people p ON p.id=f.person_id
                 WHERE {referencePredicate}
                 GROUP BY b.face_id
                 ORDER BY hits DESC,b.face_id LIMIT $limit
            )
            SELECT f.person_id,f.embedding FROM candidates c
              JOIN face_observations f ON f.id=c.face_id
            """;
        cmd.Parameters.AddWithValue("$model",model);
        cmd.Parameters.AddWithValue("$image",imageId);
        cmd.Parameters.AddWithValue("$existing",(object?)existingFaceId??DBNull.Value);
        if(!exact)cmd.Parameters.AddWithValue("$limit",CandidateLimit+1);
        if(reservedPeopleJson is not null)cmd.Parameters.AddWithValue("$reservedPeople",reservedPeopleJson);
        if(resetScopeJson is not null&&resetRequestedUtc is not null)
        {
            cmd.Parameters.AddWithValue("$resetScope",resetScopeJson);
            cmd.Parameters.AddWithValue("$resetRequested",resetRequestedUtc);
        }
        var scores=new Dictionary<long,double>();
        int count=0;
        using(var row=cmd.ExecuteReader())
        {
            while(row.Read())
            {
                token.ThrowIfCancellationRequested();
                count++;
                var score=Cosine(vector,(byte[])row.GetValue(1));
                var person=row.GetInt64(0);
                if(!scores.TryGetValue(person,out var old)||score>old)scores[person]=score;
            }
        }
        // A truncated approximate candidate set cannot establish a safe margin.
        var ranked=scores.OrderByDescending(x=>x.Value).ThenBy(x=>x.Key).Take(2).ToArray();
        void Diagnose(string decision)
        {
            // Limited diagnostic sample per process; no image paths, names,
            // pixel data or embeddings in the log.
            if(Interlocked.Increment(ref _diagnosticCount)>250)return;
            string best=ranked.Length>0?ranked[0].Value.ToString("F4",System.Globalization.CultureInfo.InvariantCulture):"none";
            string second=ranked.Length>1?ranked[1].Value.ToString("F4",System.Globalization.CultureInfo.InvariantCulture):"none";
            PCasaDiagnostics.WriteMessage("Face.Grouping",$"image={imageId}; search={(exact?"exact":"index")}; references={count}; people={scores.Count}; best={best}; second={second}; decision={decision}");
        }
        if((exact||count<=CandidateLimit)&&scores.Count>0)
        {
            var ordered=ranked;
            var best=ordered[0];
            if(best.Value>=MinimumCosine&&
                (ordered.Length==1||best.Value-ordered[1].Value>=MinimumMargin))
            {
                Diagnose(namedOnly?"named-suggestion":"matched");return new Choice(best.Key);
            }
        }
        Diagnose(!exact&&count>CandidateLimit?"candidate-limit":ranked.Length==0?"no-candidate":ranked[0].Value<MinimumCosine?"low-similarity":"ambiguous-or-duplicate");
        token.ThrowIfCancellationRequested();
        return namedOnly?default:new Choice(null,true);
    }

    internal static double Cosine(IReadOnlyList<float> query,byte[] stored)
    {
        if(stored.Length!=Dimensions*4)return -1;
        double dot=0,a=0,b=0;
        for(int i=0;i<Dimensions;i++)
        {
            double x=query[i],y=BinaryPrimitives.ReadSingleLittleEndian(stored.AsSpan(i*4,4));
            dot+=x*y;a+=x*x;b+=y*y;
        }
        double score=dot/Math.Sqrt(a*b);
        return double.IsFinite(score)?Math.Clamp(score,-1,1):-1;
    }
}
