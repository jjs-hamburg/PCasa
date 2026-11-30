using PCasa.App.Data;

internal static class FaceReanalysisTests
{
    public static void Run(string parent)
    {
        var db=new LocalDatabase(Path.Combine(parent,"face-reanalysis.db"));
        db.Initialize();
        var root=Path.Combine(parent,"face-reanalysis");Directory.CreateDirectory(root);
        var folders=new FolderRepository(db);folders.Add(root);
        var catalog=new FaceCatalogRepository(db);
        catalog.SetFolderEnabled(folders.GetAll().Single().Id,root,true);
        using(var c=db.OpenConnection())
        using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="""
                INSERT INTO images(id,folder_id,local_path,canonical_path,file_name,extension,
                  file_size,modified_utc_ticks,width,height,thumbnail_path,indexed_utc,content_sha256)
                VALUES(1,$owner,$path,$path,'a.jpg','.jpg',1,1,100,100,'','now',X'01');
                """;
            cmd.Parameters.AddWithValue("$owner",folders.GetAll().Single().Id);
            cmd.Parameters.AddWithValue("$path",Path.Combine(root,"a.jpg"));
            cmd.ExecuteNonQuery();
        }
        void Exec(string sql)
        {
            using var c=db.OpenConnection();using var cmd=c.CreateCommand();
            cmd.CommandText=sql;cmd.ExecuteNonQuery();
        }
        long Scalar(string sql)
        {
            using var c=db.OpenConnection();using var cmd=c.CreateCommand();
            cmd.CommandText=sql;return Convert.ToInt64(cmd.ExecuteScalar());
        }
        var a=Enumerable.Repeat(1f/16,256).ToArray();
        var b=a.Select(x=>-x).ToArray();
        FaceCatalogRepository.Observation Obs(float[] v,double x)=>new(x,0.1,0.2,0.2,0.9,v);
        var oldPixels=new byte[32];
        var nextPixels=Enumerable.Repeat((byte)1,32).ToArray();
        var people=new FacePersonOperations(db);
        Check(catalog.TryComplete(catalog.TryBegin(1)!,"test",oldPixels,new[]{Obs(a,0.1),Obs(b,0.6)}),"initial");
        var first=people.ImageFaces(1)[0];var second=people.ImageFaces(1)[1];
        people.Register("Anna",unknownGroupId:first.PersonId);
        people.Confirm(new[]{new FacePersonOperations.Selection(first.Id,first.PersonId,first.State)});
        people.Ignore(new[]{new FacePersonOperations.Selection(second.Id,second.PersonId,second.State)});
        Exec("UPDATE images SET file_size=2 WHERE id=1");
        Check(catalog.TryBegin(1) is null,"Metadata-only write must not trigger analysis");
        Exec("UPDATE images SET content_sha256=X'02',indexed_utc='next' WHERE id=1");
        var stale=catalog.TryBegin(1)!;
        Check(stale.ReanalysisRevision>0&&people.ImageFaces(1).Count==0&&people.ImageIds(first.PersonId!.Value).Count==0,"Hide stale results");
        Exec("UPDATE images SET content_sha256=X'03',indexed_utc='next2' WHERE id=1");
        Check(!catalog.TryComplete(stale,"test",oldPixels,Array.Empty<FaceCatalogRepository.Observation>()),"Reject stale ticket");
        Check(catalog.TryComplete(catalog.TryBegin(1)!,"test",oldPixels,Array.Empty<FaceCatalogRepository.Observation>()),"Identical pixels");
        Check(people.ImageFaces(1).Count==2&&people.ImageFaces(1)[0].Id==first.Id,"Identical pixels preserve all decisions");
        Exec("UPDATE images SET content_sha256=X'04' WHERE id=1");
        Check(catalog.TryComplete(catalog.TryBegin(1)!,"test",nextPixels,new[]{Obs(b,0.1),Obs(a,0.6)}),"Reordered changed pixels");
        var updated=people.ImageFaces(1);
        Check(updated.Single(x=>x.Id==first.Id).State==FaceAssignmentState.Confirmed&&
              updated.Single(x=>x.Id==first.Id).X==0.6&&
              updated.Single(x=>x.Id==second.Id).State==FaceAssignmentState.Ignored,"Preserve matched corrections");
        Exec("UPDATE images SET content_sha256=X'05' WHERE id=1");
        Check(catalog.TryComplete(catalog.TryBegin(1)!,"test",oldPixels,new[]{Obs(a,0.1),Obs(a,0.6)}),"Ambiguous reanalysis");
        Check(people.ImageFaces(1).All(x=>x.State==FaceAssignmentState.Automatic)&&
              people.ImageFaces(1).All(x=>x.Id!=first.Id&&x.Id!=second.Id),"Do not transfer ambiguous corrections");
        Check(Scalar("SELECT COUNT(*) FROM face_reanalysis")==0,"Completed receipt");
        Exec("UPDATE images SET content_sha256=X'06' WHERE id=1");
        catalog.SetFolderEnabled(folders.GetAll().Single().Id,root,false);
        Check(Scalar("SELECT COUNT(*) FROM face_reanalysis")==0&&Scalar("SELECT COUNT(*) FROM face_vector_buckets")==0,"Disable cascades dirty state");
    }
    private static void Check(bool condition,string reason)
    {
        if(!condition)throw new Exception("Face reanalysis: "+reason);
    }
}
