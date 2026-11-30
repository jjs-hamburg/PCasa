using System.Buffers.Binary;
using Microsoft.Data.Sqlite;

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

    // Conservative initial values, not measured recognition accuracy.
    private const double MinimumCosine=0.75;
    private const double MinimumMargin=0.08;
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
            band.Value=i;bucket.Value=buckets[i];cmd.ExecuteNonQuery();
        }
    }

    internal static long? ChooseOrCreate(SqliteConnection db,SqliteTransaction tx,
        string model,long imageId,IReadOnlyList<float> vector,CancellationToken token)
    {
        var buckets=Buckets(vector);
        if(buckets is null)return null;
        using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        // Unknown clusters only match their oldest non-ignored representative;
        // this prevents transitive chains of merely similar faces. Named people
        // require manually confirmed/corrected reference faces. Never merge
        // two existing person identities or assign one person twice in a photo.
        // Exact bucket and one-bit neighbors improve candidate recall.
        var values=new List<string>();
        for(int i=0;i<Bands;i++)
        {
            for(int flip=-1;flip<Bits;flip++)
            {
                int key=flip<0?buckets[i]:buckets[i]^(1<<flip);
                values.Add($"({i},{key})");
            }
        }
        cmd.CommandText=$"""
            WITH probes(band,bucket) AS (VALUES {string.Join(",",values)}),
            candidates AS (
                SELECT b.face_id,COUNT(*) AS hits
                  FROM probes q JOIN face_vector_buckets b
                    ON b.model_key=$model AND b.band=q.band AND b.bucket=q.bucket
                  JOIN face_observations f ON f.id=b.face_id
                  JOIN face_people p ON p.id=f.person_id
                 WHERE f.image_id!=$image AND f.assignment_state!=3
                   AND NOT EXISTS(SELECT 1 FROM face_reanalysis r WHERE r.image_id=f.image_id)
                   AND (f.assignment_state IN (1,2)
                     OR (p.tag_key IS NULL AND f.id=(
                        SELECT MIN(s.id) FROM face_observations s
                         JOIN face_analysis a ON a.image_id=s.image_id
                         WHERE s.person_id=f.person_id AND s.assignment_state!=3
                           AND a.model_key=$model
                           AND NOT EXISTS(SELECT 1 FROM face_reanalysis r WHERE r.image_id=s.image_id))))
                 GROUP BY b.face_id
                 ORDER BY hits DESC,b.face_id LIMIT $limit
            )
            SELECT f.person_id,f.embedding FROM candidates c
              JOIN face_observations f ON f.id=c.face_id
            """;
        cmd.Parameters.AddWithValue("$model",model);
        cmd.Parameters.AddWithValue("$image",imageId);
        cmd.Parameters.AddWithValue("$limit",CandidateLimit+1);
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
        // A truncated candidate set cannot establish a safe margin.
        if(count<=CandidateLimit&&scores.Count>0)
        {
            var ordered=scores.OrderByDescending(x=>x.Value).ThenBy(x=>x.Key).Take(2).ToArray();
            var best=ordered[0];
            if(best.Value>=MinimumCosine&&
                (ordered.Length==1||best.Value-ordered[1].Value>=MinimumMargin))
            {
                cmd.Parameters.Clear();
                cmd.CommandText="SELECT EXISTS(SELECT 1 FROM face_observations WHERE image_id=$image AND person_id=$person)";
                cmd.Parameters.AddWithValue("$image",imageId);
                cmd.Parameters.AddWithValue("$person",best.Key);
                if(Convert.ToInt64(cmd.ExecuteScalar())==0)return best.Key;
            }
        }
        token.ThrowIfCancellationRequested();
        cmd.Parameters.Clear();
        cmd.CommandText="INSERT INTO face_people(tag_key,tag) VALUES(NULL,NULL) RETURNING id";
        return Convert.ToInt64(cmd.ExecuteScalar());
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
