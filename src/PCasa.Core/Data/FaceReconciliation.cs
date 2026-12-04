using Microsoft.Data.Sqlite;

namespace PCasa.App.Data;

// Match new observations to the old observations of THIS photograph, not
// to arbitrary people from the library. A mutual best and a safety margin
// in both directions are required before carrying a decision forward.
internal static class FaceReconciliation
{
    private const double Minimum=0.85,Margin=0.08;
    private sealed record Old(long Id,byte[] Embedding,double X,double Y,double W,double H);
    internal static Dictionary<int,long> Prepare(SqliteConnection db,SqliteTransaction tx,
        long imageId,bool sameModel,IReadOnlyList<FaceCatalogRepository.Observation> next,
        CancellationToken token,bool samePixels=false)
    {
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT id,embedding,x,y,width,height FROM face_observations WHERE image_id=$id ORDER BY id";
        cmd.Parameters.AddWithValue("$id",imageId);
        var old=new List<Old>();
        using(var row=cmd.ExecuteReader())
            while(row.Read())old.Add(new(row.GetInt64(0),(byte[])row.GetValue(1),row.GetDouble(2),row.GetDouble(3),row.GetDouble(4),row.GetDouble(5)));
        var result=new Dictionary<int,long>();
        // On identical upright pixels, a unique strongly overlapping
        // rectangle identifies the same observation even if two faces have
        // very similar embeddings. Never apply this to changed pixels.
        if(samePixels)
        {
            for(int i=0;i<old.Count;i++)
            {
                token.ThrowIfCancellationRequested();
                var candidates=Enumerable.Range(0,next.Count).Where(j=>Overlap(old[i],next[j])>=.75).ToArray();
                if(candidates.Length!=1)continue;
                int j=candidates[0];
                if(old.Count(o=>Overlap(o,next[j])>=.75)==1)result[j]=old[i].Id;
            }
        }
        if(sameModel&&old.Count>0&&next.Count>0)
        {
            var oldBest=new int[old.Count];Array.Fill(oldBest,-1);
            var newBest=new int[next.Count];Array.Fill(newBest,-1);
            var oldScore=new double[old.Count];Array.Fill(oldScore,-2);
            var newScore=new double[next.Count];Array.Fill(newScore,-2);
            var oldSecond=new double[old.Count];Array.Fill(oldSecond,-2);
            var newSecond=new double[next.Count];Array.Fill(newSecond,-2);
            var already=result.Values.ToHashSet();
            for(int i=0;i<old.Count;i++)
            for(int j=0;j<next.Count;j++)
            {
                token.ThrowIfCancellationRequested();
                if(already.Contains(old[i].Id)||result.ContainsKey(j)||next[j].Embedding.Count!=256)continue;
                double score=FaceVectorGrouping.Cosine(next[j].Embedding,old[i].Embedding);
                Update(score,j,ref oldBest[i],ref oldScore[i],ref oldSecond[i]);
                Update(score,i,ref newBest[j],ref newScore[j],ref newSecond[j]);
            }
            for(int i=0;i<old.Count;i++)
            {
                int j=oldBest[i];
                if(j>=0&&newBest[j]==i&&oldScore[i]>=Minimum&&
                    oldScore[i]-oldSecond[i]>=Margin&&newScore[j]-newSecond[j]>=Margin)
                    result.Add(j,old[i].Id);
            }
        }
        // Keep old face IDs for matched observations, including ignored
        // faces and rejected-person records. Removed/ambiguous faces do
        // not carry a potentially wrong identity into a different face.
        var keep=result.Values.ToHashSet();
        cmd.Parameters.Clear();
        cmd.CommandText="DELETE FROM face_observations WHERE id=$face";
        var parameter=cmd.Parameters.Add("$face",SqliteType.Integer);
        foreach(var item in old)
        {
            token.ThrowIfCancellationRequested();
            if(keep.Contains(item.Id))continue;
            parameter.Value=item.Id;cmd.ExecuteNonQuery();
        }
        return result;
    }
    private static double Overlap(Old a,FaceCatalogRepository.Observation b)
    {
        var w=Math.Max(0,Math.Min(a.X+a.W,b.X+b.Width)-Math.Max(a.X,b.X));
        var h=Math.Max(0,Math.Min(a.Y+a.H,b.Y+b.Height)-Math.Max(a.Y,b.Y));
        var intersection=w*h;
        return intersection/(a.W*a.H+b.Width*b.Height-intersection);
    }
    private static void Update(double score,int candidate,ref int best,ref double first,ref double second)
    {
        if(score>first){second=first;first=score;best=candidate;}
        else if(score>second)second=score;
    }

    internal static void Refresh(SqliteConnection db,SqliteTransaction tx,long faceId,
        string model,FaceCatalogRepository.Observation face,byte[] bytes)
    {
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            UPDATE face_observations SET x=$x,y=$y,width=$w,height=$h,
                detection_score=$score,embedding=$embedding WHERE id=$id;
            DELETE FROM face_vector_buckets WHERE face_id=$id;
            """;
        cmd.Parameters.AddWithValue("$id",faceId);
        cmd.Parameters.AddWithValue("$x",face.X);cmd.Parameters.AddWithValue("$y",face.Y);
        cmd.Parameters.AddWithValue("$w",face.Width);cmd.Parameters.AddWithValue("$h",face.Height);
        cmd.Parameters.AddWithValue("$score",face.DetectionScore);
        cmd.Parameters.AddWithValue("$embedding",bytes);
        cmd.ExecuteNonQuery();
        FaceVectorGrouping.Index(db,tx,faceId,model,face.Embedding);
    }
}
