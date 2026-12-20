using Microsoft.Data.Sqlite;
using PCasa.App.Data;
using PCasa.App.Services;

internal static class FaceGroupingTests
{
    public static void Run(string parent)
    {
        var db=new LocalDatabase(Path.Combine(parent,"face-grouping.db"));
        db.Initialize();db.Initialize();
        var root=Path.Combine(parent,"face-grouping");
        Directory.CreateDirectory(root);
        var folders=new FolderRepository(db);
        folders.Add(root);
        var owner=folders.GetAll().Single().Id;
        var faces=new FaceCatalogRepository(db);
        faces.SetFolderEnabled(owner,root,true);
        for(int i=1;i<=11;i++)
        {
            using var c=db.OpenConnection();
            using var cmd=c.CreateCommand();
            cmd.CommandText="""
                INSERT INTO images(id,folder_id,local_path,canonical_path,file_name,extension,
                  file_size,modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
                VALUES($id,$owner,$path,$path,$name,'.jpg',1,1,100,100,'','now')
                """;
            cmd.Parameters.AddWithValue("$id",i);
            cmd.Parameters.AddWithValue("$owner",owner);
            cmd.Parameters.AddWithValue("$path",Path.Combine(root,i+".jpg"));
            cmd.Parameters.AddWithValue("$name",i+".jpg");
            cmd.ExecuteNonQuery();
        }
        var a=Enumerable.Repeat(1f/16,256).ToArray();
        var b=a.Select(x=>-x).ToArray();
        FaceCatalogRepository.Observation Obs(float[] v,double x=0.1)
            =>new(x,0.1,0.3,0.3,0.9,v);
        void Complete(long id,string model,params FaceCatalogRepository.Observation[] observations)
        {
            if(!faces.TryComplete(faces.TryBegin(id)!,model,new byte[32],observations))
                throw new Exception("Grouping publication.");
        }
        long Person(long id)
        {
            using var c=db.OpenConnection();
            using var cmd=c.CreateCommand();
            cmd.CommandText="SELECT person_id FROM face_observations WHERE image_id=$id ORDER BY id LIMIT 1";
            cmd.Parameters.AddWithValue("$id",id);
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
        void Exec(string sql)
        {
            using var c=db.OpenConnection();using var cmd=c.CreateCommand();
            cmd.CommandText=sql;cmd.ExecuteNonQuery();
        }
        long Count(string sql)
        {
            using var c=db.OpenConnection();using var cmd=c.CreateCommand();
            cmd.CommandText=sql;return Convert.ToInt64(cmd.ExecuteScalar());
        }
        const string model="synthetic-model";
        var notifications=new List<long[]>();
        db.FaceMembershipCommitted+=people=>
        {
            // A second connection must already see the committed group.
            foreach(var person in people)
                if(new FacePersonOperations(db).ImageIds(person).Count==0)
                    throw new Exception("Notification preceded commit.");
            notifications.Add(people.ToArray());
        };
        Complete(1,model,Obs(a));
        if(notifications.Count!=1||notifications[0].Single()!=Person(1))
            throw new Exception("Initial membership notification missing.");
        // Scanner and scheduler own separate repository instances.
        var secondRepository=new FaceCatalogRepository(db);
        var secondTicket=secondRepository.TryBegin(2)!;
        if(!secondRepository.TryComplete(secondTicket,model,new byte[32],new[]{Obs(a)})||
            notifications.Count!=2||notifications[1].Single()!=Person(1))
            throw new Exception("Shared catalog membership notification missing.");
        if(secondRepository.TryComplete(secondTicket,model,new byte[32],new[]{Obs(a)})||notifications.Count!=2)
            throw new Exception("Rejected ticket emitted a notification.");
        Complete(8,model);
        if(notifications.Count!=2)throw new Exception("Zero-face result refreshed people.");
        if(Person(1)!=Person(2))throw new Exception("Identical vectors not grouped.");
        Complete(3,model,Obs(b));
        if(Person(1)==Person(3))throw new Exception("Opposite vectors grouped.");
        // Named but not confirmed: automatic matches must not become reference data.
        Exec($"UPDATE face_people SET tag_key='ANNA',tag='Anna' WHERE id={Person(1)}");
        Complete(4,model,Obs(a));
        if(Person(4)==Person(1))throw new Exception("Unconfirmed named reference used.");
        Exec($"DELETE FROM images WHERE id=4");
        Exec("UPDATE face_observations SET assignment_state=1 WHERE image_id=1");
        Complete(5,model,Obs(a),Obs(a,0.6));
        if(Person(5)!=Person(1)||Count("SELECT COUNT(DISTINCT person_id) FROM face_observations WHERE image_id=5")!=2)
            throw new Exception("Confirmed reference or same-image guard failed.");
        Complete(6,"other-model",Obs(a));
        if(Person(6)==Person(1))throw new Exception("Model versions mixed.");
        // An unknown cluster must not defeat an equally good confirmed name.
        Complete(7,model,Obs(a));
        if(Person(7)!=Person(1))
            throw new Exception("Confirmed name must take precedence over an unnamed cluster.");
        if(Count("SELECT COUNT(*) FROM face_vector_buckets")!=7*12)
            throw new Exception("Persistent vector index missing.");
        float[] Angle(double degree)
        {
            var vector=new float[256];var radians=degree*Math.PI/180;
            vector[0]=(float)Math.Cos(radians);vector[1]=(float)Math.Sin(radians);return vector;
        }
        Complete(9,"multi-reference",Obs(Angle(0)));
        Complete(10,"multi-reference",Obs(Angle(35)));
        Complete(11,"multi-reference",Obs(Angle(70)));
        if(Person(9)!=Person(10)||Person(10)!=Person(11))
            throw new Exception("A valid second reference was not considered in exact small-library search.");
        faces.SetFolderEnabled(owner,root,false);
        if(Count("SELECT COUNT(*) FROM face_vector_buckets")!=0||
            Count("SELECT COUNT(*) FROM face_observations")!=0||
            Count("SELECT COUNT(*) FROM face_people")!=1)
            throw new Exception("Disable did not purge index and unknowns.");
        NamedSuggestions(parent);
        ConcurrentPublicationAndUpgrade(parent).GetAwaiter().GetResult();
    }

    private sealed class BlockingVector(float[] values,ManualResetEventSlim entered,ManualResetEventSlim release)
        : IReadOnlyList<float>
    {
        private int _blocked;
        public int Count=>values.Length;
        public float this[int index]
        {
            get
            {
                if(Interlocked.Exchange(ref _blocked,1)==0)
                {
                    entered.Set();
                    if(!release.Wait(TimeSpan.FromSeconds(30)))throw new TimeoutException("Face comparison gate was not released.");
                }
                return values[index];
            }
        }
        // Observation validation enumerates before the read phase. Block
        // only the indexed cosine/bucket calculation in the real matcher.
        public IEnumerator<float> GetEnumerator()=>((IEnumerable<float>)values).GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()=>GetEnumerator();
    }

    private static async Task ConcurrentPublicationAndUpgrade(string parent)
    {
        var path=Path.Combine(parent,"face-concurrent-publication.db");
        var db=new LocalDatabase(path);db.Initialize();
        var root=Path.Combine(parent,"face-concurrent-publication");Directory.CreateDirectory(root);
        var folders=new FolderRepository(db);folders.Add(root);
        var owner=folders.GetAll().Single().Id;
        var catalog=new FaceCatalogRepository(db);catalog.SetFolderEnabled(owner,root,true);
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
        for(int i=1;i<=3;i++)
        {
            using var c=db.OpenConnection();using var cmd=c.CreateCommand();
            cmd.CommandText="""
                INSERT INTO images(id,folder_id,local_path,canonical_path,file_name,extension,
                    file_size,modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
                VALUES($id,$owner,$path,$path,$name,'.jpg',1,1,100,100,'','now')
                """;
            cmd.Parameters.AddWithValue("$id",i);cmd.Parameters.AddWithValue("$owner",owner);
            cmd.Parameters.AddWithValue("$path",Path.Combine(root,i+".jpg"));
            cmd.Parameters.AddWithValue("$name",i+".jpg");cmd.ExecuteNonQuery();
        }
        const string model="concurrent-model";
        var pixels=new byte[32];var vector=Enumerable.Repeat(1f/16,256).ToArray();
        FaceCatalogRepository.Observation Obs(IReadOnlyList<float> v)=>new(.1,.1,.3,.3,.9,v);
        if(!catalog.TryComplete(catalog.TryBegin(1)!,model,pixels,new[]{Obs(vector)}))
            throw new Exception("Seed recognition failed.");
        var ops=new FacePersonOperations(db);
        var face=ops.ImageFaces(1).Single();
        var named=ops.Register("Manual Reference",unknownGroupId:face.PersonId);
        face=ops.ImageFaces(1).Single();
        ops.Confirm(new[]{new FacePersonOperations.Selection(face.Id,face.PersonId,face.State)});
        face=ops.ImageFaces(1).Single();
        if(face.State!=FaceAssignmentState.Confirmed)throw new Exception("Reference not confirmed.");
        const string key="208-migration-durable";
        new DurablePackageJournal(db).Put(key,"test-face","{}",SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
        // Existing v29 catalog, then a falsely stamped v30 with one
        // required trigger missing. Both must recover additively.
        for(int attempt=0;attempt<2;attempt++)
        {
            var triggers=new List<string>();
            using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
            {
                cmd.CommandText="SELECT name FROM sqlite_master WHERE type='trigger' AND name LIKE 'face_grouping_revision_%' ORDER BY name";
                using var rows=cmd.ExecuteReader();while(rows.Read())triggers.Add(rows.GetString(0));
            }
            if(triggers.Count==0)throw new Exception("No reference-version triggers.");
            foreach(var trigger in attempt==0?triggers:triggers.Take(1))Exec($"DROP TRIGGER {trigger}");
            if(attempt==0)Exec("DROP TABLE face_grouping_revision");
            var schema=Scalar("PRAGMA schema_version");
            Exec($"INSERT OR REPLACE INTO catalog_migrations(migration_key) VALUES('catalog-schema-ready-v{(attempt==0?29:30)}:{schema}')");
            db=new LocalDatabase(path);db.Initialize();db.Initialize();
            if(Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND name LIKE 'face_grouping_revision_%'")!=triggers.Count||
                Scalar("SELECT COUNT(*) FROM face_grouping_revision WHERE id=1")!=1||
                new FacePersonOperations(db).ImageFaces(1).Single().Id!=face.Id||
                !new DurablePackageJournal(db).Pending().Any(row=>row.Key==key))
                throw new Exception("Face revision migration lost a reference, trigger or job identity.");
        }
        catalog=new FaceCatalogRepository(db);ops=new FacePersonOperations(db);
        await using var scheduler=new PCasaScheduler();
        using var entered=new ManualResetEventSlim();
        using var release=new ManualResetEventSlim();
        var ticket=catalog.TryBegin(2)!;
        var blocking=new BlockingVector(vector,entered,release);
        bool committed=false;
        int executions=0;
        var scan=scheduler.EnqueueAsync("face:analysis:208-concurrent",SchedulerPriority.ManualAction,token=>
        {
            Interlocked.Increment(ref executions);
            committed=catalog.TryComplete(ticket,model,pixels,new[]{Obs(blocking)},token);
            return Task.CompletedTask;
        },workKind:SchedulerWorkKind.CatalogScan);
        try
        {
            if(!entered.Wait(TimeSpan.FromSeconds(10)))throw new Exception("Real face comparison was not reached.");
            var revision=Scalar("SELECT revision FROM face_grouping_revision WHERE id=1");
            // A real UI-style scheduler decision has to commit while the
            // reference comparison is still blocked inside its WAL snapshot.
            await FaceDecisionCommitter.CommitForReviewAsync(scheduler,db,(writer,token)=>
                writer.Ignore(new[]{new FacePersonOperations.Selection(face.Id,face.PersonId,face.State)},token))
                .WaitAsync(TimeSpan.FromSeconds(5));
            if(scan.IsCompleted||ops.ImageFaces(1).Single().State!=FaceAssignmentState.Ignored||
                Scalar("SELECT revision FROM face_grouping_revision WHERE id=1")<=revision)
                throw new Exception("Manual decision did not commit during comparison.");
        }
        finally{release.Set();}
        await scan.WaitAsync(TimeSpan.FromSeconds(15));
        if(!committed||executions!=1)
            throw new Exception("Recognition did not retry only its stale match plan without replaying inference.");
        if(ops.ImageFaces(1).Single().State!=FaceAssignmentState.Ignored||
            ops.ImageFaces(2).Single().PersonId==named)
            throw new Exception("Obsolete match overwrote or reused the ignored manual reference.");
        var group=ops.ImageFaces(2).Single().PersonId;
        var before=Scalar("SELECT revision FROM face_grouping_revision WHERE id=1");
        Exec("INSERT OR IGNORE INTO catalog_migrations(migration_key) VALUES('208-unrelated-write')");
        if(Scalar("SELECT revision FROM face_grouping_revision WHERE id=1")!=before)
            throw new Exception("Unrelated catalog write invalidated face comparison.");
        if(!catalog.TryComplete(catalog.TryBegin(3)!,model,pixels,new[]{Obs(vector),new FaceCatalogRepository.Observation(.6,.1,.3,.3,.9,vector)})||
            ops.ImageFaces(3).Single(f=>f.X==.1).PersonId!=group||
            ops.ImageFaces(3).Select(f=>f.PersonId).Distinct().Count()!=2)
            throw new Exception("New faces did not join the current group or violated same-image separation.");
        Console.WriteLine("PASS: Face comparison releases all write admission; manual decision wins, stale plans retry, migration preserves IDs.");
    }

    private static void NamedSuggestions(string parent)
    {
        var db=new LocalDatabase(Path.Combine(parent,"face-named-suggestions.db"));
        db.Initialize();
        var root=Path.Combine(parent,"face-named-suggestions");Directory.CreateDirectory(root);
        var folders=new FolderRepository(db);folders.Add(root);
        var owner=folders.GetAll().Single().Id;
        var catalog=new FaceCatalogRepository(db);catalog.SetFolderEnabled(owner,root,true);
        var ops=new FacePersonOperations(db);
        var vector=Enumerable.Repeat(1f/16,256).ToArray();
        for(int i=1;i<=4;i++)
        {
            using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
            {
                cmd.CommandText="""
                    INSERT INTO images(id,folder_id,local_path,canonical_path,file_name,extension,
                        file_size,modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
                    VALUES($id,$owner,$path,$path,$name,'.jpg',1,1,100,100,'','now')
                    """;
                cmd.Parameters.AddWithValue("$id",i);cmd.Parameters.AddWithValue("$owner",owner);
                cmd.Parameters.AddWithValue("$path",Path.Combine(root,i+".jpg"));cmd.Parameters.AddWithValue("$name",i+".jpg");cmd.ExecuteNonQuery();
            }
            if(!catalog.TryComplete(catalog.TryBegin(i)!,"test",new byte[32],
                new[]{new FaceCatalogRepository.Observation(.1,.1,.3,.3,.9,i==4?vector.Select(x=>-x).ToArray():vector)}))
                throw new Exception("Failed to seed named suggestion fixture.");
            if(i==1)ops.Register("Anna","Anna",null,ops.ImageFaces(1).Single().PersonId);
        }
        var original=ops.ImageFaces(1).Single();long known=original.PersonId!.Value;
        var unknown=ops.ImageFaces(2).Single();
        var rejected=ops.ImageFaces(3).Single();
        if(unknown.PersonId==known)throw new Exception("Unconfirmed reference must not generate a suggestion.");
        ops.Assign(new[]{new FacePersonOperations.Selection(rejected.Id,rejected.PersonId,rejected.State)},known);
        rejected=ops.ImageFaces(3).Single();
        ops.Reject(new[]{new FacePersonOperations.Selection(rejected.Id,rejected.PersonId,rejected.State)});
        var regrouping=new FaceRegrouping(db);
        regrouping.SuggestBatch();
        if(regrouping.SuggestionsNeeded())throw new Exception("Suggestion completion receipt missing.");
        ops.Confirm(new[]{new FacePersonOperations.Selection(original.Id,original.PersonId,original.State)});
        if(!regrouping.SuggestionsNeeded())throw new Exception("New reference did not invalidate suggestion pass.");
        regrouping.SuggestBatch();
        var proposed=ops.ImageFaces(2).Single();
        if(proposed.PersonId!=known||proposed.State!=FaceAssignmentState.Automatic)
            throw new Exception("Previously unknown stored face was not proposed for the confirmed reference.");
        if(ops.ImageFaces(3).Single().PersonId==known)
            throw new Exception("Previously rejected name was proposed again.");
        var queue=new FacePersonFilter(db).Page("?",false,0,reviewQueue:true,limit:100);
        if(queue.Count<2||queue[0].PersonId!=known||queue[0].Tag!="Anna")
            throw new Exception("Named proposals must precede unnamed groups.");
        var confirmed=ops.ImageFaces(1).Single();
        ops.Confirm(new[]{new FacePersonOperations.Selection(confirmed.Id,confirmed.PersonId,confirmed.State)});
        if(regrouping.SuggestBatch()!=0||regrouping.SuggestionsNeeded())
            throw new Exception("Unchanged reference repeated a stored comparison.");
        ops.Confirm(new[]{new FacePersonOperations.Selection(proposed.Id,proposed.PersonId,proposed.State)});
        if(regrouping.SuggestBatch()!=2||regrouping.SuggestionsNeeded())
            throw new Exception("New reference did not compare its missing pairs including the rejected unknown.");
        if(ops.ImageFaces(4).Single().PersonId==known)
            throw new Exception("Opposite unmatched face became a suggestion.");
        // A preserved ID may get new pixels; only the affected pairs
        // below both per-reference frontiers must be recomputed.
        var changed=ops.ImageFaces(4).Single();
        using(var dbConnection=db.OpenConnection())using(var cmd=dbConnection.CreateCommand())
        {
            cmd.CommandText="UPDATE face_observations SET embedding=$bytes WHERE id=$id";
            cmd.Parameters.AddWithValue("$id",changed.Id);
            var bytes=new byte[1024];
            for(int i=0;i<256;i++)
                System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i*4,4),vector[i]);
            cmd.Parameters.AddWithValue("$bytes",bytes);cmd.ExecuteNonQuery();
        }
        if(!regrouping.SuggestionsNeeded()||regrouping.SuggestBatch()!=2||
            regrouping.SuggestionsNeeded()||ops.ImageFaces(4).Single().PersonId!=known)
            throw new Exception("Changed candidate vector did not invalidate just its two stored reference pairs.");
        // Rejecting Anna must not permanently exclude every other name.
        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="""
                INSERT INTO images(id,folder_id,local_path,canonical_path,file_name,extension,
                    file_size,modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
                VALUES(5,$owner,$path,$path,'5.jpg','.jpg',1,1,100,100,'','now')
                """;
            cmd.Parameters.AddWithValue("$owner",owner);cmd.Parameters.AddWithValue("$path",Path.Combine(root,"5.jpg"));cmd.ExecuteNonQuery();
        }
        if(!catalog.TryComplete(catalog.TryBegin(5)!,"test",new byte[32],
            new[]{new FaceCatalogRepository.Observation(.1,.1,.3,.3,.9,vector)}))
            throw new Exception("Second named reference fixture.");
        long other=ops.Register("Berta");
        var reference=ops.ImageFaces(5).Single();
        ops.Assign(new[]{new FacePersonOperations.Selection(reference.Id,reference.PersonId,reference.State)},other);
        while(regrouping.SuggestionsNeeded())regrouping.SuggestBatch();
        var corrected=ops.ImageFaces(3).Single();
        if(corrected.PersonId!=other||corrected.State!=FaceAssignmentState.Automatic)
            throw new Exception("Rejection must exclude only the rejected name, and a new suggestion must remain unconfirmed.");
    }
}
