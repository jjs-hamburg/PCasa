using PCasa.App.Data;

internal static class FacePersonOperationsTests
{
    public static void Run(string parent)
    {
        var db=new LocalDatabase(Path.Combine(parent,"face-people.db"));
        db.Initialize();
        var root=Path.Combine(parent,"person-photos");Directory.CreateDirectory(root);
        var folders=new FolderRepository(db);folders.Add(root);
        var owner=folders.GetAll().Single().Id;
        var catalog=new FaceCatalogRepository(db);
        catalog.SetFolderEnabled(owner,root,true);
        using(var c=db.OpenConnection())
        {
            for(int i=1;i<=4;i++)
            {
                using var cmd=c.CreateCommand();
                cmd.CommandText="""
                    INSERT INTO images(id,folder_id,local_path,canonical_path,file_name,extension,
                        file_size,modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
                    VALUES($id,$owner,$path,$path,$name,'.jpg',1,1,100,100,'','now');
                    """;
                cmd.Parameters.AddWithValue("$id",i);
                cmd.Parameters.AddWithValue("$owner",owner);
                cmd.Parameters.AddWithValue("$path",Path.Combine(root,i+".jpg"));
                cmd.Parameters.AddWithValue("$name",i+".jpg");
                cmd.ExecuteNonQuery();
            }
            using var tags=c.CreateCommand();
            tags.CommandText="INSERT INTO image_tags VALUES(1,'Existing',1)";
            tags.ExecuteNonQuery();
        }
        var a=Enumerable.Repeat(1f/16,256).ToArray();
        var b=a.Select(x=>-x).ToArray();
        for(int i=1;i<=4;i++)
        {
            var vector=i==3?b:a;
            var observation=new FaceCatalogRepository.Observation(0.1,0.1,0.5,0.5,0.9,vector);
            Check(catalog.TryComplete(catalog.TryBegin(i)!,"test",new byte[32],new[]{observation}),"Analyze");
        }
        var ops=new FacePersonOperations(db);
        var groups=ops.People(known:false);
        Check(groups.Count==2,"Unknown groups");
        var group=groups.Single(x=>x.ImageCount==3);
        var other=groups.Single(x=>x.ImageCount==1);
        var initialFilter=new FacePersonFilter(db);
        Check(initialFilter.Letters(false,registryOnly:true)["?"]==2&&initialFilter.Page("?",false,0,registryOnly:true).Count==2,"Unknown people visible in register");
        Check(initialFilter.ImagesWithFaces().SetEquals(new[]{1L,2L,3L,4L}),"Recognized-face filter includes unknown observations");
        Check(initialFilter.Page("?",false,0,reviewQueue:true,reviewSort:"Count",descending:true).Select(t=>t.PersonId)
            .SequenceEqual(new[]{group.Id,other.Id}),"Sort review by group size descending");
        Check(initialFilter.Page("?",false,0,reviewQueue:true,reviewSort:"Count",descending:false).Select(t=>t.PersonId)
            .SequenceEqual(new[]{other.Id,group.Id}),"Sort review by group size ascending");
        Check(initialFilter.Page("?",false,0,reviewQueue:true,reviewSort:"Recent",descending:true).Select(t=>t.PersonId)
            .SequenceEqual(new[]{group.Id,other.Id}),"Sort by most recent added observation, not group creation");
        Check(initialFilter.Page("?",false,0,reviewQueue:true,reviewSort:"Recent",descending:false).Select(t=>t.PersonId)
            .SequenceEqual(new[]{other.Id,group.Id}),"Reverse recent observation order");
        var ignoredGroup=groups.Single(x=>x.ImageCount==1);
        var notifiedAfterRelease=false;
        void ObserveMembership(IReadOnlyCollection<long> ids)
        {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var lease=db.EnterCatalogWrite(token:timeout.Token);
            notifiedAfterRelease=ids.Contains(ignoredGroup.Id);
        }
        db.FaceMembershipCommitted+=ObserveMembership;
        try{ops.SetPersonIgnored(ignoredGroup.Id,true);}
        finally{db.FaceMembershipCommitted-=ObserveMembership;}
        Check(notifiedAfterRelease,"Membership notification occurs after releasing the catalog write gate");
        Check(initialFilter.ImagesWithFaces().SetEquals(new[]{1L,2L,4L}),"Face filter excludes ignored identities");
        Check(initialFilter.Page("?",false,0,registryOnly:true).Count==1&&initialFilter.ImageIds(new[]{ignoredGroup.Id}).Count==0,"Ignored person hidden from register and filter");
        Check(initialFilter.Page("?",false,0,registryOnly:true,ignoredPeopleOnly:true).Single().PersonId==ignoredGroup.Id,"Ignored identity remains in recovery register");
        new FacePersonOperations(db).SetPersonIgnored(ignoredGroup.Id,false);
        Check(initialFilter.Page("?",false,0,registryOnly:true).Count==2,"Restore same identity");
        ops.SetPeopleIgnored(new[]{group.Id,other.Id,group.Id},true);
        Check(initialFilter.Page("?",false,0,registryOnly:true).Count==0&&
            initialFilter.ImageIds(new[]{group.Id,other.Id}).Count==0,
            "Multi-selection ignore hides every selected identity and all its images");
        Check(initialFilter.Page("?",false,0,registryOnly:true,ignoredPeopleOnly:true).Count==2,
            "All ignored identities remain individually recoverable");
        ops.SetPeopleIgnored(new[]{group.Id,other.Id},false);
        Check(initialFilter.Page("?",false,0,registryOnly:true).Count==2,"Multi-selection restore");
        var named=ops.Register(" Anna ","Anna",null,group.Id);
        Check(named==group.Id&&ops.Register("anna")==named&&ops.People(known:true).Single().Tag=="Anna","Naming and tag identity");
        var classifications=new PersonTagOperations(db);
        Check(classifications.ReadTags().Contains("anna"),"Named group is a person tag");
        classifications.Set(" ANNA ",false);
        Check(!classifications.ReadTags().Contains("Anna")&&ops.ImageIds(named).Count==3,
            "Unmarking a tag preserves named identity and observations");
        classifications.Set("anna",true);
        Check(classifications.ReadTags().Contains("Anna")&&ops.People(known:true).Single().Id==named,
            "Reclassifying reuses the same identity");
        classifications.Set("Unused",false);
        Check(ops.People(known:true).Count==1,"Unmarking ordinary tag creates no person");
        var tagService=new TagCatalogOperations(db,_=>null);
        tagService.QueueTagEdits(new[]{(ImageId:1L,Edits:(IReadOnlyList<(string Tag,bool Remove)>)new[]{("Existing",false)})},
            personTags:new[]{"Existing","Not added"});
        Check(classifications.ReadTags().Contains("Existing")&&!classifications.ReadTags().Contains("Not added"),
            "Accepted existing tag classification without duplicate metadata job");
        using(var c=db.OpenConnection())
        using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="SELECT COUNT(*) FROM pending_tag_edits";
            Check(Convert.ToInt32(cmd.ExecuteScalar())==0,"Classification alone never queues original write");
            cmd.CommandText="DELETE FROM face_people WHERE tag_key='EXISTING'";
            cmd.ExecuteNonQuery();
        }
        var faces=ops.Faces(named);
        Check(faces.All(x=>x.State==FaceAssignmentState.Automatic),"Naming does not confirm all faces");
        FacePersonOperations.Selection Sel(FacePersonOperations.Face f)=>new(f.Id,f.PersonId,f.State);
        Check(initialFilter.Page("A",false,0,registryOnly:true,pendingOnly:true).Single().ImageCount==3,"Pending register shows automatic matches");
        // A correctly tagged image of the father, with a mistaken automatic
        // proposal of the son, must never appear in the son's normal gallery.
        classifications.Set("Father",true);
        var father=ops.FindRegistered("Father")!.Value;
        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="UPDATE image_tags SET keywords='Existing\\nFather' WHERE image_id=1";
            cmd.CommandText="UPDATE image_tags SET keywords=$tags WHERE image_id=1";
            cmd.Parameters.AddWithValue("$tags","Existing\nFather");cmd.ExecuteNonQuery();
        }
        Check(initialFilter.ImageIds(new[]{named},includePersonTags:true).Count==0,
            "Unconfirmed proposals never enter named gallery");
        Check(initialFilter.ImageIds(new[]{father},includePersonTags:true).SetEquals(new[]{1L}),
            "Existing father tag remains visible");
        Check(initialFilter.ImageIds(new[]{named},reviewOnly:true).Contains(1),
            "Wrong suggestion remains in review");
        Check(initialFilter.Page("A",false,0,includeRegisteredWithoutFaces:true,registryOnly:true).Single().ImageCount==0,
            "Suggestions never inflate normal person count");
        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="DELETE FROM face_people WHERE tag_key='FATHER'; UPDATE image_tags SET keywords='Existing' WHERE image_id=1";
            cmd.ExecuteNonQuery();
        }
        var mergeSource=ops.Register("Temporary name");
        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="UPDATE face_observations SET person_id=$source WHERE id=$face";
            cmd.Parameters.AddWithValue("$source",mergeSource);cmd.Parameters.AddWithValue("$face",faces[2].Id);
            cmd.ExecuteNonQuery();
        }
        new FacePersonOperations(db,tagConfirmed:true).MergePeople(new[]{mergeSource},named);
        Check(ops.ImageFaces(faces[2].ImageId).Single().State==FaceAssignmentState.Automatic&&
            initialFilter.ImageIds(new[]{named}).Count==0,
            "Merging named identities does not confirm unreviewed suggestions");
        Check(new PersonRegister(db).ReadPortrait(named) is null&&new PersonRegister(db).PortraitChoices(named,0,24).Count==0,
            "Unconfirmed suggestions cannot become a title portrait or appear in the picker");
        new FacePersonOperations(db,tagConfirmed:true).Confirm(new[]{Sel(faces[0])});
        Check(initialFilter.Page("A",false,0,registryOnly:true,pendingOnly:true).Single().ImageCount==2,"Confirmed face leaves pending review");
        Check(initialFilter.ImageIds(new[]{named},pendingOnly:true).SetEquals(faces.Skip(1).Select(f=>f.ImageId)),
            "Pending gallery excludes confirmed photos");
        Check(ops.SelectedFaces(new[]{1L,2L,4L},new[]{named},reviewOnly:true).Count==2&&
            ops.SelectedFaces(new[]{1L},new[]{named},reviewOnly:true).Count==0,
            "Direct photo assignment from review cannot target a confirmed face");
        var manualScope=ops.SelectedFaces(new[]{1L,2L,3L,4L},Array.Empty<long>(),reviewOnly:true);
        Check(manualScope.Count==3&&manualScope.All(f=>f.State==FaceAssignmentState.Automatic)&&
            manualScope.Any(f=>f.PersonId==other.Id)&&manualScope.Count(f=>f.PersonId==named)==2,
            "Manual selected-photo review contains only unresolved named and unknown faces");
        Check(initialFilter.ImagesWithFaces(filter:"FacesUnknown").SetEquals(new[]{3L})&&
            initialFilter.ImagesWithFaces(filter:"FacesPending").SetEquals(faces.Skip(1).Select(f=>f.ImageId)),
            "Gallery discovers unknown and pending separately");
        foreach(var mode in new[]{"FacesUnknown","FacesPending","FacesIgnored"})
            Check(ops.SelectedFaces(new[]{1L,2L,3L,4L},Array.Empty<long>(),galleryFaceFilter:mode)
                .Select(f=>f.ImageId).ToHashSet().SetEquals(initialFilter.ImagesWithFaces(filter:mode)),
                "Gallery filter and resumed manual review share the same face predicate: "+mode);
        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="SELECT COUNT(*) FROM pending_tag_edits WHERE image_id=1 AND tag='Anna' AND desired_present=1";
            Check(Convert.ToInt32(cmd.ExecuteScalar())==1,"Confirmed face queues durable tag");
            // Isolate remaining legacy operations assertions.
            cmd.CommandText="DELETE FROM pending_tag_edits; DELETE FROM face_generated_tags; UPDATE image_tags SET keywords='Existing' WHERE image_id=1";
            cmd.ExecuteNonQuery();
        }
        Check(ops.RemoveReviewMembership(new[]{named},new[]{faces[1].ImageId})==1,
            "Removing a review photo detaches only the requested review membership");
        var rejected=ops.ImageFaces(faces[1].ImageId).Single();
        Check(rejected.PersonId!=named&&rejected.State==FaceAssignmentState.Corrected,"Rejected face separate");
        Check(initialFilter.ImagesWithFaces().Contains(rejected.ImageId),"Removed review photo remains cataloged and face remains visible");
        Check(!initialFilter.ReviewBounds(new[]{named}).ContainsKey(rejected.ImageId),"Removed face is no longer in the old review group");
        Check(ops.SelectedFaces(new[]{rejected.ImageId},new[]{named},allPhotoFaces:true).Single()==rejected,
            "Frozen photo correction retains rejected observation independently of old person filter");
        var fresh=new FacePersonOperations(db);
        Check(fresh.ImageIds(named).SequenceEqual(new long[]{1,4}),"Recognition filter independent of tags");
        bool stale=false;
        try { fresh.Assign(new[]{Sel(rejected),Sel(faces[0])},other.Id); }
        catch(InvalidOperationException){stale=true;}
        Check(stale&&fresh.ImageFaces(rejected.ImageId).Single()==rejected,"Stale multi-edit rolls back");
        fresh.Assign(new[]{Sel(rejected)},other.Id);
        Check(fresh.People(known:false).Count==1,"Orphan unknown removed");
        Check(fresh.MergeUnknown(other.Id,named)==2&&fresh.ImageIds(named).Count==4,"Explicit merge");
        var ignored=fresh.ImageFaces(3).Single();
        fresh.Ignore(new[]{Sel(ignored)});
        ignored=fresh.ImageFaces(3).Single();
        Check(ignored.PersonId is null&&ignored.State==FaceAssignmentState.Ignored&&fresh.ImageIds(named).Count==3,"Ignore persists");
        Check(!initialFilter.ImagesWithFaces().Contains(3),"Face filter excludes ignored observations");
        Check(fresh.SelectedFaces(new[]{1L,3L},Array.Empty<long>(),ignoredOnly:true).Single()==ignored,
            "Ignored face recovery query is exact");
        fresh.RestoreIgnored(new[]{Sel(ignored)});
        var restored=fresh.ImageFaces(3).Single();
        Check(restored.PersonId is not null&&restored.PersonId!=named&&restored.State==FaceAssignmentState.Corrected,
            "Restore creates an independent unknown, not a guessed assignment");
        Check(fresh.SelectedFaces(new[]{3L},Array.Empty<long>(),ignoredOnly:true).Count==0,
            "Restored face is no longer ignored");
        bool restoreStale=false;
        try{fresh.RestoreIgnored(new[]{Sel(ignored)});}
        catch(InvalidOperationException){restoreStale=true;}
        Check(restoreStale,"Stale restore rejected");
        fresh.Assign(new[]{Sel(restored)},named);
        Check(fresh.ImageIds(named).Count==4,"Explicit correction overrides ignore");
        Check(fresh.SetNameParts(named,"Anna","Meyer")&&fresh.People(known:true).Single().FamilyName=="Meyer"&&fresh.People(known:true).Single().Tag=="Anna Meyer","Structured name change also renames tag");
        bool mismatch=false;try{fresh.RenamePerson(named,"Anna Meyer","Other","Name");}catch(InvalidOperationException){mismatch=true;}
        Check(mismatch&&fresh.People(known:true).Single().Tag=="Anna Meyer","Inconsistent name cannot enter catalog");
        using(var c=db.OpenConnection())
        using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="SELECT keywords FROM image_tags WHERE image_id=1";
            Check((string?)cmd.ExecuteScalar()=="Existing","Original tag projection untouched");
        }
        Check(fresh.FindRegistered(" anna meyer ")==named&&fresh.FindRegistered("missing") is null,
            "Exact registered identity lookup");
        Check(fresh.SelectedFaces(new[]{1L,2L,2L},new[]{named},limit:1).Count==1,
            "Bounded gallery face selection");
        var firstPage=fresh.SelectedFaces(new[]{1L,2L},new[]{named},limit:1);
        Check(fresh.SelectedFaces(new[]{1L,2L},new[]{named},firstPage[0].Id).Single().Id>firstPage[0].Id,
            "Face selection keyset pagination");
        Check(fresh.SelectedFaces(new[]{1L,2L},new[]{long.MaxValue}).Count==0,
            "Face correction respects person scope");
        // Image 4 was still an automatic proposal; confirm it explicitly before checking normal membership.
        fresh.Confirm(new[]{Sel(fresh.ImageFaces(4).Single())});
        var filter=new FacePersonFilter(db);
        Check(filter.Letters(false).ContainsKey("A")&&filter.Letters(true).ContainsKey("M"),
            "Given/family name directory");
        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="INSERT INTO image_tags VALUES(1,'Anna Meyer',1),(2,'Anna Meyer',1),(3,'Anna Meyer',1),(4,'Anna Meyer',1) ON CONFLICT(image_id) DO UPDATE SET keywords=excluded.keywords";
            cmd.ExecuteNonQuery();
        }
        var portraitRegister=new PersonRegister(db);
        var portraitPage=portraitRegister.PortraitChoices(named,0,2);
        Check(portraitPage.Count==2&&portraitRegister.PortraitChoices(named,portraitPage[^1].ImageId,24).Count==2,
            "Title picker pages all tagged images without duplicates");
        var chosen=portraitRegister.PortraitChoices(named,0,24).Last().ImageId;
        Check(portraitRegister.SetPortrait(named,chosen)&&portraitRegister.ReadPortrait(named)?.ImageId==chosen,
            "Title picker persists the explicitly chosen portrait");
        var tile=filter.Page("M",true,0).Single();
        Check(tile.PersonId==named&&tile.ImageCount==4&&tile.DisplayName=="Meyer, Anna",
            "Representative and count for recognized images");
        Check(filter.ImageIds(new[]{named,named}).SetEquals(new long[]{1,2,3,4}),
            "Distinct recognition membership");
        fresh.Reject(new[]{Sel(fresh.ImageFaces(3).Single())});
        var unknown=filter.Page("?",false,0).Single();
        Check(unknown.Tag is null&&unknown.ImageId==3&&unknown.Width>0&&
            filter.ImageIds(new[]{named,unknown.PersonId}).SetEquals(new long[]{1,2,4})&&filter.ImageIds(new[]{unknown.PersonId},reviewOnly:true).SetEquals(new[]{3L}),
            "Unknown groups remain review-only and never enter a normal filter");
        bool duplicateName=false;
        try{fresh.Register("anna meyer",unknownGroupId:unknown.PersonId);}
        catch(InvalidOperationException){duplicateName=true;}
        Check(duplicateName&&fresh.ImageIds(unknown.PersonId).Single()==3,
            "Naming does not silently merge an existing identity");
        classifications.Set("Anna Meyer",false);
        Check(filter.ImageIds(new[]{named}).Count==3&&filter.Page("A",false,0).Single().PersonId==named,
            "Recognition filtering ignores person tag classification");
        var register=new PersonRegister(db);
        Check(register.Read(named) is null&&!filter.Letters(false,includeRegisteredWithoutFaces:true,registryOnly:true).ContainsKey("A"),
            "Opted-out tag excluded from register but not recognition");
        classifications.Set("Anna Meyer",true);
        using(var c=db.OpenConnection())
        using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="DELETE FROM image_tags WHERE image_id IN (2,3,4); UPDATE image_tags SET keywords='Anna Meyer Maria' WHERE image_id=1; INSERT INTO image_tags VALUES(2,' anna meyer ',1);";
            cmd.ExecuteNonQuery();
        }
        var link=new PersonRegister.Link("carddav","book","https://contacts.example/a.vcf");
        register.SetLink(named,link);
        Check(register.Read(named)!.Links.Single()==link,"Persist explicit contact link");
        var second=fresh.Register("Second person");
        bool duplicateLink=false;
        try{register.SetLink(second,link);}catch(InvalidOperationException){duplicateLink=true;}
        Check(duplicateLink&&register.Read(second)!.Links.Count==0,"No duplicate external identity");
        var gedLink=new PersonRegister.Link("gedcom","test-source","uid:person");
        register.SetLink(named,gedLink);
        Check(!register.UnlinkedGedcomPeople("test-source").Any(c=>c.Id==named)&&register.UnlinkedGedcomPeople("test-source").Any(c=>c.Id==second),"Reverse link picker excludes already linked people");
        bool replacementBlocked=false;
        try{register.SetLink(named,gedLink with {ExternalId="uid:other"},default,true);}catch(InvalidOperationException){replacementBlocked=true;}
        Check(replacementBlocked&&register.Read(named)!.Links.Contains(gedLink),"Reverse linking never silently replaces existing link");
        register.RemoveLink(named,gedLink);
        register.RemoveLink(named,link);
        Check(register.Read(named)!.Links.Count==0,"Unlink only local relationship");
        using(var c=db.OpenConnection())
        using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="DELETE FROM face_people WHERE tag_key='SECOND PERSON'";
            cmd.ExecuteNonQuery();
        }
        var details=register.Read(named)!;
        Check(details.TaggedImages==1&&details.RecognizedImages==3&&register.TaggedImageIds("Anna Meyer").SetEquals(new[]{2L}),
            "Exact ordinary tag statistics independent of recognition");
        Check(filter.Page("A",false,0,includeRegisteredWithoutFaces:true,registryOnly:true).Single().PersonId==named,
            "Register uses same alphabetical directory");
        // Legacy confirmed assignments must remove the old keyword on
        // correction, except where an explicit manual intent exists.
        var generated=fresh.Register("Generated person");
        var corrected=new FacePersonOperations(db,tagConfirmed:true);
        corrected.Assign(new[]{Sel(fresh.ImageFaces(4).Single())},generated);
        Check(tagService.GetKeywordsForSelection(new[]{4L})[4].Contains("Generated person"),"Face adds keyword");
        corrected.Assign(new[]{Sel(fresh.ImageFaces(4).Single())},named);
        Check(!tagService.GetKeywordsForSelection(new[]{4L})[4].Contains("Generated person"),"Correction removes exclusively face-generated keyword");
        tagService.QueueTagEdits(new[]{2L},new[]{("Anna Meyer",false)});
        corrected.Assign(new[]{Sel(fresh.ImageFaces(2).Single())},generated);
        Check(tagService.GetKeywordsForSelection(new[]{2L})[2].Contains("Anna Meyer"),"Explicit manual keyword preserved during correction");
        // The legacy case has no ownership row and no independent manual
        // intent: reject then reassign must remove the old tag immediately.
        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="DELETE FROM face_generated_tags WHERE image_id=4; UPDATE image_tags SET keywords='Anna Meyer' WHERE image_id=4";
            cmd.ExecuteNonQuery();
        }
        corrected.Reject(new[]{Sel(fresh.ImageFaces(4).Single())});
        Check(!tagService.GetKeywordsForSelection(new[]{4L})[4].Contains("Anna Meyer"),"Reject removes legacy confirmed keyword");
        corrected.SetPersonIgnored(generated,true);
        corrected.AssignNamed(new[]{Sel(fresh.ImageFaces(4).Single())},"Generated person","Generated","person",false,default);
        var reopened=new FacePersonOperations(new LocalDatabase(Path.Combine(parent,"face-people.db")));
        Check(reopened.SelectedFaces(new[]{4L},Array.Empty<long>(),allPhotoFaces:true).Single().PersonId==generated&&
            tagService.GetKeywordsForSelection(new[]{4L})[4].Contains("Generated person"),"Explicit assignment to formerly ignored person publishes both face and tag");
        corrected.Ignore(new[]{Sel(fresh.ImageFaces(4).Single())});
        Check(reopened.SelectedFaces(new[]{4L},Array.Empty<long>(),allPhotoFaces:true).Single().State==FaceAssignmentState.Ignored,
            "Photo correction can display ignored faces");
        fresh.Assign(new[]{Sel(fresh.ImageFaces(4).Single())},named);
        // Keep one confirmed occurrence when a second face is corrected.
        long additional;
        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="""
                INSERT INTO face_observations(image_id,person_id,x,y,width,height,detection_score,embedding,assignment_state)
                SELECT image_id,person_id,.65,.1,.25,.25,detection_score,embedding,1 FROM face_observations WHERE image_id=4 RETURNING id
                """;
            additional=Convert.ToInt64(cmd.ExecuteScalar());
            cmd.CommandText="UPDATE image_tags SET keywords='Anna Meyer' WHERE image_id=4";
            cmd.ExecuteNonQuery();
        }
        var originalFace=reopened.SelectedFaces(new[]{4L},Array.Empty<long>(),allPhotoFaces:true).Single(f=>f.Id!=additional);
        corrected.Assign(new[]{Sel(originalFace)},generated);
        var both=reopened.SelectedFaces(new[]{4L},Array.Empty<long>(),allPhotoFaces:true);
        Check(both.Count==2&&both.Any(f=>f.Id==originalFace.Id&&f.PersonId==generated)&&
            both.Any(f=>f.Id==additional&&f.PersonId==named)&&
            tagService.GetKeywordsForSelection(new[]{4L})[4].SetEquals(new[]{"Anna Meyer","Generated person"}),
            "Correction preserves the second person occurrence and both tags");
        corrected.Assign(new[]{Sel(both.Single(f=>f.Id==additional))},generated);
        Check(tagService.GetKeywordsForSelection(new[]{4L})[4].SetEquals(new[]{"Generated person"}),
            "Last former assignment removes old tag");
        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="UPDATE images SET content_sha256=X'0102',indexed_utc='edited' WHERE id=4";
            cmd.ExecuteNonQuery();
            Check(reopened.SelectedFaces(new[]{4L},new[]{named},pendingOnly:true,reviewOnly:true,allPhotoFaces:true).Count==2,
                "Photo correction displays stored faces after an image change");
            cmd.CommandText="DELETE FROM face_observations WHERE id=$id";
            cmd.Parameters.AddWithValue("$id",additional);cmd.ExecuteNonQuery();
        }
        fresh.Assign(new[]{Sel(fresh.ImageFaces(4).Single())},named);
        tagService.QueueTagEdits(new[]{2L},new[]{("Generated person",true)});
        Check(!filter.ImageIds(new[]{generated},includePersonTags:true).Contains(2)&&fresh.ImageFaces(2).Single().PersonId!=generated,
            "Explicit tag removal revokes recognized membership");
        fresh.Assign(new[]{Sel(fresh.ImageFaces(2).Single())},named);
        var deletion=new FacePersonOperations(db,tagConfirmed:true);
        var falsePositive=deletion.ImageFaces(4).Single();
        deletion.Ignore(new[]{Sel(falsePositive)});
        var ignoredForDeletion=deletion.ImageFaces(4).Single();
        deletion.DeleteObservations(new[]{Sel(ignoredForDeletion)});
        Check(deletion.ImageFaces(4).Count==0&&new FacePersonFilter(db).AnalyzedImages().Contains(4),
            "Delete ignored observation preserves analyzed photo receipt");

        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="DELETE FROM face_people WHERE tag_key='GENERATED PERSON'; DELETE FROM face_generated_tags; DELETE FROM pending_tag_edits; DELETE FROM image_tags WHERE image_id=4;";
            cmd.ExecuteNonQuery();
        }
        catalog.SetFolderEnabled(owner,root,false);
        Check(register.Read(named)!.TaggedImages==1&&register.Read(named)!.RecognizedImages==0,
            "Register and tagged photos survive face exclusion");
        var noFacePortrait=register.PortraitChoices(named,0,24).Single();
        Check(noFacePortrait.ImageId==2&&noFacePortrait.Width==1&&noFacePortrait.Height==1&&register.SetPortrait(named,2),"Tagged photo remains available as full portrait with face recognition disabled");
        Check(filter.ImageIds(new[]{named},includePersonTags:true).SetEquals(new[]{2L}),"Person-tag gallery independent of face recognition");
        Check(filter.TaggedImages(new[]{named}).SetEquals(register.TaggedImageIds(register.Read(named)!.Tag)),
            "Person filter and title picker use identical exact tag membership");
        Check(register.ReadSelectedPortrait(named)?.ImageId==2,"Legacy explicit title remains discoverable");
        Check(filter.Letters(false).Count==0&&filter.ImageIds(new[]{named}).Count==0,
            "Disabled results disappear from filter");
        Check(fresh.People().Single().Id==named&&fresh.ImageIds(named).Count==0,"Named person survives disable");
        VerifyPersonDeletion(parent);
    }

    private static void VerifyPersonDeletion(string parent)
    {
        var db=new LocalDatabase(Path.Combine(parent,"face-person-delete.db"));
        db.Initialize();
        var root=Path.Combine(parent,"delete-person-photos");Directory.CreateDirectory(root);
        var folders=new FolderRepository(db);folders.Add(root);
        var owner=folders.GetAll().Single().Id;
        var catalog=new FaceCatalogRepository(db);
        catalog.SetFolderEnabled(owner,root,true);
        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="""
                INSERT INTO images(id,folder_id,local_path,canonical_path,file_name,extension,
                    file_size,modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
                VALUES(1,$owner,$path,$path,'1.jpg','.jpg',1,1,100,100,'','now')
                """;
            cmd.Parameters.AddWithValue("$owner",owner);
            cmd.Parameters.AddWithValue("$path",Path.Combine(root,"1.jpg"));
            cmd.ExecuteNonQuery();
        }
        var vector=Enumerable.Repeat(1f/16,256).ToArray();
        Check(catalog.TryComplete(catalog.TryBegin(1)!,"test",new byte[32],
            new[]{new FaceCatalogRepository.Observation(.1,.1,.5,.5,.9,vector)}),"Deletion fixture analyzed");
        var ops=new FacePersonOperations(db,tagConfirmed:true);
        var face=ops.ImageFaces(1).Single();
        var person=ops.Register("Remove me");
        var other=ops.Register("Keep me");
        ops.Assign(new[]{new FacePersonOperations.Selection(face.Id,face.PersonId,face.State)},person);
        var register=new PersonRegister(db);
        var link=new PersonRegister.Link("carddav","book","https://contacts.example/delete.vcf");
        register.SetLink(person,link);
        Check(register.SetPortrait(person,1),"Deletion fixture portrait");
        Check(register.TaggedImageIds("Remove me").Contains(1),"Deletion fixture keyword");
        ops.DeletePerson(person);
        var retained=ops.ImageFaces(1).Single();
        Check(ops.FindRegistered("Remove me") is null&&register.Read(person) is null&&
            ops.FindRegistered("Keep me")==other,"Only deleted identity removed");
        Check(retained.Id==face.Id&&retained.PersonId is long unknown&&unknown!=person&&
            retained.State==FaceAssignmentState.Corrected&&ops.People(known:false).Any(p=>p.Id==unknown),
            "Face observation preserved in manually corrected unknown group");
        Check(register.TaggedImageIds("Remove me").Contains(1)&&
            !new PersonTagOperations(db).ReadTags().Contains("Remove me"),"Keyword preserved without person classification");
        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="SELECT (SELECT COUNT(*) FROM face_generated_tags WHERE tag_key='REMOVE ME'), (SELECT COUNT(*) FROM face_manual_tags WHERE tag_key='REMOVE ME'), (SELECT COUNT(*) FROM face_person_portraits WHERE person_id=$id)";
            cmd.Parameters.AddWithValue("$id",person);
            using var row=cmd.ExecuteReader();
            Check(row.Read()&&row.GetInt64(0)==0&&row.GetInt64(1)==1&&row.GetInt64(2)==0,
                "Generated ownership converted and local portrait removed");
        }
        register.SetLink(other,link);
        Check(register.Read(other)!.Links.Single()==link,"Deleted link available for explicit reassignment");
        ops.DeletePerson(other);
        Check(ops.FindRegistered("Keep me") is null&&ops.ImageFaces(1).Single().Id==face.Id,
            "Deleting a person without faces does not modify observations");
    }
    private static void Check(bool condition,string message)
    {
        if(!condition)throw new Exception("Face person operations: "+message);
    }
}
