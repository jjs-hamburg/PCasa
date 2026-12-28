using Microsoft.Data.Sqlite;
using PCasa.App.Services;

namespace PCasa.App.Data;

public enum FaceAssignmentState { Automatic=0, Confirmed=1, Corrected=2, Ignored=3 }

// All manual decisions operate on face IDs, never entire photos, and are
// catalog transactions. The regular tag service remains the sole writer of
// image tags. A registered person may exist without a single detected face.
public sealed class FacePersonOperations(LocalDatabase database,bool tagConfirmed=false,
    string? tagOwnerKey=null,Action<SqliteConnection,SqliteTransaction>? beforeCommit=null,bool recordFaceRegions=false)
{
    public sealed record Person(long Id,string? Tag,string? GivenName,string? FamilyName,
        long FaceCount,long ImageCount,long? RepresentativeFaceId);
    public sealed record Face(long Id,long ImageId,long? PersonId,FaceAssignmentState State,
        double X,double Y,double Width,double Height);
    public sealed record Selection(long FaceId,long? ExpectedPersonId,FaceAssignmentState ExpectedState);

    public List<FaceRegionJournal.Recorded> RegionWrites {get;}=new();
    private void CommitRegions(SqliteConnection db,SqliteTransaction tx,FaceRegionJournal.Capture? capture,long[]? ensureFaces=null)
    {
        if(capture?.Record(db,tx,ensureFaces) is { } recorded)RegionWrites.Add(recorded);
    }

    // Name an unknown group or register a person without photos. The same
    // case-insensitive tag always maps to one registered identity. Naming
    // never implicitly merges an unrelated existing group.
    public long Register(string tag,string? givenName=null,string? familyName=null,
        long? unknownGroupId=null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        var canonical=PersonName.Validate(tag,givenName,familyName);
        tag=canonical.Tag;givenName=canonical.Given;familyName=canonical.Family;
        var key=tag.ToUpperInvariant();
        using var admission=database.EnterCatalogWrite(manual:true);
        using var db=database.OpenConnection();
        using var tx=db.BeginTransaction();
        var regionCapture=recordFaceRegions?FaceRegionJournal.People(db,tx,unknownGroupId is long regionGroup?new[]{regionGroup}:Array.Empty<long>()):null;
        using var cmd=Command(db,tx,"SELECT id FROM face_people WHERE tag_key=$key",("$key",key));
        var existing=cmd.ExecuteScalar();
        if(existing is not null)
        {
            var id=Convert.ToInt64(existing);
            if(unknownGroupId is not null&&unknownGroupId!=id)
                throw new InvalidOperationException("Person already exists; use explicit merge.");
            PersonTagOperations.Set(db,tx,tag,true);
            CommitRegions(db,tx,regionCapture);beforeCommit?.Invoke(db,tx);tx.Commit();return id;
        }
        cmd.Parameters.Clear();
        cmd.CommandText=unknownGroupId is null
            ? "INSERT INTO face_people(tag_key,tag,given_name,family_name) VALUES($key,$tag,$given,$family) RETURNING id"
            : "UPDATE face_people SET tag_key=$key,tag=$tag,given_name=$given,family_name=$family WHERE id=$id AND tag_key IS NULL RETURNING id";
        cmd.Parameters.AddWithValue("$key",key);
        cmd.Parameters.AddWithValue("$tag",tag);
        cmd.Parameters.AddWithValue("$given",Clean(givenName));
        cmd.Parameters.AddWithValue("$family",Clean(familyName));
        if(unknownGroupId is long group)cmd.Parameters.AddWithValue("$id",group);
        var result=cmd.ExecuteScalar()??throw new InvalidOperationException("Unknown group no longer exists.");
        var personId=Convert.ToInt64(result);
        if(tagConfirmed&&unknownGroupId is not null)
        {
            using var confirm=Command(db,tx,"UPDATE face_observations SET assignment_state=1 WHERE person_id=$id AND assignment_state=0",("$id",personId));
            confirm.ExecuteNonQuery();
            QueueConfirmedTags(db,tx,personId,null);
            FaceRegrouping.InvalidateSuggestions(db,tx);
        }
        CommitRegions(db,tx,regionCapture);beforeCommit?.Invoke(db,tx);tx.Commit();return personId;
    }

    public bool SetNameParts(long personId,string? givenName,string? familyName)
    {
        var tag=PersonName.Compose(givenName,familyName);
        if(tag.Length==0)return false;
        RenamePerson(personId,tag,givenName,familyName);return true;
    }

    // Global rename and merge keep identities, external links and the
    // normal durable tag intents in one transaction. No source I/O.
    public void RenamePerson(long personId,string tag,string? given,string? family,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        using var admission=database.EnterCatalogWrite(manual:true,token:token);
        using var db=database.OpenConnection();using var tx=db.BeginTransaction();
        var regionCapture=recordFaceRegions?FaceRegionJournal.People(db,tx,new[]{personId}):null;
        RenameInTransaction(db,tx,personId,tag,given,family,token,tagOwnerKey);
        token.ThrowIfCancellationRequested();CommitRegions(db,tx,regionCapture);beforeCommit?.Invoke(db,tx);tx.Commit();
        admission.Dispose();
        database.NotifyFaceMembershipCommitted(new[]{personId});
    }

    internal static void RenameInTransaction(SqliteConnection db,SqliteTransaction tx,long personId,string tag,string? given,string? family,CancellationToken token,string? tagOwnerKey=null)
    {
        var canonical=PersonName.Validate(tag,given,family);
        tag=canonical.Tag;given=canonical.Given;family=canonical.Family;
        RequirePerson(db,tx,personId);
        using var old=Command(db,tx,"SELECT tag FROM face_people WHERE id=$id",("$id",personId));
        var previous=old.ExecuteScalar() as string;
        using var exists=Command(db,tx,"SELECT EXISTS(SELECT 1 FROM face_people WHERE tag_key=$key AND id!=$id)",("$key",tag.ToUpperInvariant()),("$id",personId));
        if(Convert.ToInt64(exists.ExecuteScalar())!=0)
            throw new InvalidOperationException("Eine Person mit diesem Namen existiert bereits.");
        if(previous is not null&&!string.Equals(previous,tag,StringComparison.Ordinal))
            ReplacePersonTags(db,tx,previous,tag,token,tagOwnerKey);
        using var update=Command(db,tx,"UPDATE face_people SET tag_key=$key,tag=$tag,given_name=$given,family_name=$family WHERE id=$id",
            ("$key",tag.ToUpperInvariant()),("$tag",tag),("$given",Clean(given)),("$family",Clean(family)),("$id",personId));
        update.ExecuteNonQuery();
        token.ThrowIfCancellationRequested();
    }

    // Remove the named identity, without deleting photos or independent
    // keywords. The observations move to a new unnamed, manually corrected
    // group; links, local contact data and portrait cascade with the old ID.
    public void DeletePerson(long personId,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        using var admission=database.EnterCatalogWrite(manual:true,token:token);
        using var db=database.OpenConnection();using var tx=db.BeginTransaction();
        var regionCapture=recordFaceRegions?FaceRegionJournal.People(db,tx,new[]{personId}):null;
        using var read=Command(db,tx,"SELECT tag_key FROM face_people WHERE id=$id AND tag_key IS NOT NULL",("$id",personId));
        if(read.ExecuteScalar() is not string key)throw new InvalidOperationException("Person no longer exists.");
        long? unknown=null;
        using(var hasFaces=Command(db,tx,"SELECT EXISTS(SELECT 1 FROM face_observations WHERE person_id=$id AND assignment_state!=3)",("$id",personId)))
        {
            if(Convert.ToInt32(hasFaces.ExecuteScalar())!=0)
            {
                using var create=Command(db,tx,"INSERT INTO face_people(tag_key,tag) VALUES(NULL,NULL) RETURNING id");
                unknown=Convert.ToInt64(create.ExecuteScalar());
                using var move=Command(db,tx,"UPDATE face_observations SET person_id=$new,assignment_state=2 WHERE person_id=$id AND assignment_state!=3",
                    ("$id",personId),("$new",unknown.Value));
                move.ExecuteNonQuery();
            }
        }
        // Face-created keywords are intentionally retained as ordinary
        // keywords. Relinquish their automatic ownership so a later face
        // review cannot remove them as obsolete person assignments.
        using(var delete=Command(db,tx,"""
            INSERT OR IGNORE INTO face_manual_tags(image_id,tag_key)
                SELECT image_id,tag_key FROM face_generated_tags WHERE tag_key=$key;
            DELETE FROM face_generated_tags WHERE tag_key=$key;
            DELETE FROM face_people WHERE id=$id;
            """,("$key",key),("$id",personId)))delete.ExecuteNonQuery();
        FaceRegrouping.InvalidateSuggestions(db,tx);
        token.ThrowIfCancellationRequested();CommitRegions(db,tx,regionCapture);beforeCommit?.Invoke(db,tx);tx.Commit();
        admission.Dispose();
        database.NotifyFaceMembershipCommitted(unknown is long id?new[]{personId,id}:new[]{personId});
    }

    public void MergePeople(IReadOnlyCollection<long> sources,long target,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        using var admission=database.EnterCatalogWrite(manual:true,token:token);
        using var db=database.OpenConnection();using var tx=db.BeginTransaction();
        var regionCapture=recordFaceRegions?FaceRegionJournal.People(db,tx,sources.Append(target)):null;
        RequirePerson(db,tx,target);
        using var targetName=Command(db,tx,"SELECT tag FROM face_people WHERE id=$id",("$id",target));
        var tag=targetName.ExecuteScalar() as string;
        if(tag is null)throw new InvalidOperationException("Bitte eine benannte Zielperson auswählen.");
        foreach(var source in sources.Distinct().Where(id=>id!=target))
        {
            token.ThrowIfCancellationRequested();RequirePerson(db,tx,source);
            using var sourceName=Command(db,tx,"SELECT tag FROM face_people WHERE id=$id",("$id",source));
            var previous=sourceName.ExecuteScalar() as string;
            using(var conflict=Command(db,tx,"""
                SELECT EXISTS(SELECT 1 FROM face_external_links a JOIN face_external_links b
                    ON a.provider=b.provider AND a.source_key=b.source_key AND a.external_id<>b.external_id
                    WHERE a.person_id=$source AND b.person_id=$target)
                OR EXISTS(SELECT 1 FROM person_contact_data a JOIN person_contact_data b
                    ON a.data<>b.data WHERE a.person_id=$source AND b.person_id=$target)
                """,("$source",source),("$target",target)))
                if(Convert.ToInt64(conflict.ExecuteScalar())!=0)
                    throw new InvalidOperationException("Personen haben unterschiedliche Kontaktdaten oder Verknüpfungen.");
            if(previous is not null)ReplacePersonTags(db,tx,previous,tag,token,tagOwnerKey);
            using var move=Command(db,tx,"""
                UPDATE person_contact_data SET person_id=$target WHERE person_id=$source AND
                    NOT EXISTS(SELECT 1 FROM person_contact_data WHERE person_id=$target);
                INSERT OR IGNORE INTO face_person_portraits(person_id,image_id)
                    SELECT $target,image_id FROM face_person_portraits WHERE person_id=$source;
                INSERT OR IGNORE INTO face_external_links(person_id,provider,source_key,external_id)
                    SELECT $target,provider,source_key,external_id FROM face_external_links WHERE person_id=$source;
                INSERT OR IGNORE INTO face_rejected_assignments(face_id,person_id)
                    SELECT face_id,$target FROM face_rejected_assignments WHERE person_id=$source;
                UPDATE face_observations SET person_id=$target,
                    assignment_state=assignment_state
                    WHERE person_id=$source;
                DELETE FROM face_rejected_assignments WHERE person_id=$target AND face_id IN
                    (SELECT id FROM face_observations WHERE person_id=$target);
                DELETE FROM face_people WHERE id=$source;
                """,("$target",target),("$source",source));
            move.ExecuteNonQuery();
        }
        if(tagConfirmed)QueueConfirmedTags(db,tx,target,null);
        FaceRegrouping.InvalidateSuggestions(db,tx);
        token.ThrowIfCancellationRequested();CommitRegions(db,tx,regionCapture);beforeCommit?.Invoke(db,tx);tx.Commit();
        admission.Dispose();
        database.NotifyFaceMembershipCommitted(sources.Append(target).Distinct().ToArray());
    }

    private static void ReplacePersonTags(SqliteConnection db,SqliteTransaction tx,string previous,string tag,CancellationToken token,string? tagOwnerKey=null)
    {
        using var read=Command(db,tx,"SELECT t.image_id,t.keywords,i.extension FROM image_tags t JOIN images i ON i.id=t.image_id WHERE t.keywords<>''");
        var edits=new List<(long ImageId,IReadOnlyList<(string Tag,bool Remove)> Edits)>();
        using(var rows=read.ExecuteReader())
        while(rows.Read())
        {
            token.ThrowIfCancellationRequested();
            if(rows.GetString(1).Split(new[]{'\n','\r'},StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries)
                .Contains(previous,StringComparer.OrdinalIgnoreCase))
            {
                if(!TagCatalogOperations.SupportsOriginalTagWrite(rows.GetString(2)))
                    throw new InvalidOperationException("Personentag kann nicht in allen Originaldateien geändert werden.");
                edits.Add((rows.GetInt64(0),new[]{(previous,true),(tag,false)}));
            }
        }
        // A global rename also transfers exclusive provenance only if
        // the destination was not an independent existing keyword.
        foreach(var (image,_) in edits)
        {
            var oldKey=previous.ToUpperInvariant();var newKey=tag.ToUpperInvariant();
            if(oldKey!=newKey)
            {
                using var manual=Command(db,tx,"""
                    INSERT OR IGNORE INTO face_manual_tags(image_id,tag_key)
                      SELECT image_id,$new FROM face_manual_tags WHERE image_id=$id AND tag_key=$old;
                    DELETE FROM face_manual_tags WHERE image_id=$id AND tag_key=$old;
                    """,("$id",image),("$new",newKey),("$old",oldKey));
                manual.ExecuteNonQuery();
            }
            if(oldKey==newKey)
            {
                using var rename=Command(db,tx,"UPDATE face_generated_tags SET tag=$tag WHERE image_id=$id AND tag_key=$old",
                    ("$tag",tag),("$id",image),("$old",oldKey));rename.ExecuteNonQuery();
            }
            else
            {
                if(!KeywordPresent(db,tx,image,tag))
                {
                    using var copy=Command(db,tx,"INSERT OR IGNORE INTO face_generated_tags(image_id,tag_key,tag) SELECT image_id,$new,$tag FROM face_generated_tags WHERE image_id=$id AND tag_key=$old",
                        ("$new",newKey),("$tag",tag),("$id",image),("$old",oldKey));copy.ExecuteNonQuery();
                }
                using var remove=Command(db,tx,"DELETE FROM face_generated_tags WHERE image_id=$id AND tag_key=$old",
                    ("$id",image),("$old",oldKey));remove.ExecuteNonQuery();
            }
        }
        TagCatalogOperations.QueueTagEdits(db,tx,edits,ownerKey:tagOwnerKey);
    }

    // Pages for the gallery person filter. No embeddings or original images
    // are loaded. Unnamed groups and registered people use the same IDs.
    public IReadOnlyList<Person> People(long afterId=0,int limit=128,bool? known=null)
    {
        CheckLimit(limit);
        using var db=database.OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT p.id,p.tag,p.given_name,p.family_name,
                   (SELECT COUNT(*) FROM face_observations f WHERE f.person_id=p.id AND f.assignment_state!=3),
                   (SELECT COUNT(DISTINCT image_id) FROM face_observations f WHERE f.person_id=p.id AND f.assignment_state!=3),
                   (SELECT f.id FROM face_observations f WHERE f.person_id=p.id AND f.assignment_state!=3
                    ORDER BY (f.assignment_state IN (1,2)) DESC,f.detection_score DESC,f.id LIMIT 1)
            FROM face_people p WHERE p.id>$after AND
                ($known IS NULL OR (p.tag_key IS NOT NULL)=$known)
            ORDER BY p.id LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$after",afterId);
        cmd.Parameters.AddWithValue("$limit",limit);
        cmd.Parameters.AddWithValue("$known",known is null?DBNull.Value:(object)(known.Value?1:0));
        var result=new List<Person>();
        using var row=cmd.ExecuteReader();
        while(row.Read())result.Add(new(row.GetInt64(0),OptionalString(row,1),
            OptionalString(row,2),OptionalString(row,3),row.GetInt64(4),row.GetInt64(5),
            row.IsDBNull(6)?null:row.GetInt64(6)));
        return result;
    }

    public IReadOnlyList<Face> Faces(long personId,long afterFaceId=0,int limit=128)
    {
        CheckLimit(limit);
        using var db=database.OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT id,image_id,person_id,assignment_state,x,y,width,height
            FROM face_observations WHERE person_id=$id AND id>$after AND assignment_state!=3
            ORDER BY id LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$id",personId);
        cmd.Parameters.AddWithValue("$after",afterFaceId);
        cmd.Parameters.AddWithValue("$limit",limit);
        var result=new List<Face>();
        using var row=cmd.ExecuteReader();
        while(row.Read())result.Add(ReadFace(row));
        return result;
    }

    public IReadOnlyList<Face> ImageFaces(long imageId)
    {
        using var db=database.OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT id,image_id,person_id,assignment_state,x,y,width,height
            FROM face_observations WHERE image_id=$id ORDER BY id
            """;
        cmd.Parameters.AddWithValue("$id",imageId);
        var result=new List<Face>();
        using var row=cmd.ExecuteReader();
        while(row.Read())result.Add(ReadFace(row));
        return result;
    }

    public IReadOnlyList<long> ImageIds(long personId,long afterImageId=0,int limit=256)
    {
        CheckLimit(limit);
        using var db=database.OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT DISTINCT image_id FROM face_observations
            WHERE person_id=$id AND image_id>$after AND assignment_state!=3
            ORDER BY image_id LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$id",personId);
        cmd.Parameters.AddWithValue("$after",afterImageId);
        cmd.Parameters.AddWithValue("$limit",limit);
        var result=new List<long>();
        using var row=cmd.ExecuteReader();
        while(row.Read())result.Add(row.GetInt64(0));
        return result;
    }

    // Read a bounded page of the faces relevant to a captured gallery
    // selection. An active person filter restricts the faces, not merely
    // the images; a second person in the same picture is not preselected.
    public IReadOnlyList<Face> SelectedFaces(IReadOnlyCollection<long> imageIds,
        IReadOnlyCollection<long> people,long afterFaceId=0,int limit=48,
        CancellationToken token=default,bool ignoredOnly=false,bool pendingOnly=false,bool allImages=false,bool reviewOnly=false,bool allPhotoFaces=false,string? galleryFaceFilter=null,string? minimumCompletedUtc=null,string? requestKey=null,bool allowLegacyRequestResults=false)
    {
        CheckLimit(limit);
        token.ThrowIfCancellationRequested();
        using var db=database.OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText=galleryFaceFilter is null?"""
            SELECT f.id,f.image_id,f.person_id,f.assignment_state,f.x,f.y,f.width,f.height
            FROM face_observations f
            WHERE f.id>$after AND ($allImages=1 OR f.image_id IN (SELECT value FROM json_each($images)))
              AND ($minimum IS NULL OR EXISTS(SELECT 1 FROM face_analysis a
                LEFT JOIN face_analysis_request o ON o.image_id=a.image_id
                WHERE a.image_id=f.image_id AND
                  ((o.requested_utc=$minimum AND ($requestKey IS NULL OR o.package_key=$requestKey))
                    OR ($legacy=1 AND o.image_id IS NULL AND a.completed_utc >= $minimum))))
              AND ($photo=1 OR (
                ($pending=0 OR (f.assignment_state=0 AND EXISTS(SELECT 1 FROM face_people p WHERE p.id=f.person_id AND p.tag_key IS NOT NULL)))
                AND ($review=0 OR f.assignment_state=0 OR EXISTS(SELECT 1 FROM face_people p WHERE p.id=f.person_id AND p.tag_key IS NULL))
                AND NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=f.person_id)
                AND (($ignored=1 AND f.assignment_state=3) OR
                     ($ignored=0 AND f.assignment_state!=3 AND ($all=1 OR f.person_id IN
                      (SELECT value FROM json_each($people)))))))
            ORDER BY f.id LIMIT $limit
            """:"""
            SELECT f.id,f.image_id,f.person_id,f.assignment_state,f.x,f.y,f.width,f.height
            FROM face_observations f
            WHERE f.id>$after AND ($allImages=1 OR f.image_id IN (SELECT value FROM json_each($images)))
            AND ($minimum IS NULL OR EXISTS(SELECT 1 FROM face_analysis a
                LEFT JOIN face_analysis_request o ON o.image_id=a.image_id
                WHERE a.image_id=f.image_id AND
                  ((o.requested_utc=$minimum AND ($requestKey IS NULL OR o.package_key=$requestKey))
                    OR ($legacy=1 AND o.image_id IS NULL AND a.completed_utc >= $minimum))))
            AND
            """+" "+FacePersonFilter.GalleryFacePredicate(galleryFaceFilter)+" ORDER BY f.id LIMIT $limit";
        cmd.Parameters.AddWithValue("$images",System.Text.Json.JsonSerializer.Serialize(imageIds.Distinct()));
        if(galleryFaceFilter is null)
        {
        cmd.Parameters.AddWithValue("$people",System.Text.Json.JsonSerializer.Serialize(people));
        cmd.Parameters.AddWithValue("$all",people.Count==0?1:0);
        cmd.Parameters.AddWithValue("$ignored",ignoredOnly?1:0);
        cmd.Parameters.AddWithValue("$pending",pendingOnly?1:0);
        cmd.Parameters.AddWithValue("$photo",allPhotoFaces&&!allImages?1:0);
        cmd.Parameters.AddWithValue("$review",reviewOnly?1:0);
        }
        cmd.Parameters.AddWithValue("$allImages",allImages?1:0);
        cmd.Parameters.AddWithValue("$minimum",(object?)minimumCompletedUtc??DBNull.Value);
        cmd.Parameters.AddWithValue("$requestKey",(object?)requestKey??DBNull.Value);
        cmd.Parameters.AddWithValue("$legacy",allowLegacyRequestResults?1:0);
        cmd.Parameters.AddWithValue("$after",afterFaceId);
        cmd.Parameters.AddWithValue("$limit",limit);
        var result=new List<Face>();
        using var row=cmd.ExecuteReader();
        while(row.Read()){token.ThrowIfCancellationRequested();result.Add(ReadFace(row));}
        return result;
    }

    // Exact tag lookup includes registered people without detected faces.
    // No implicit creation or merge occurs while the dialog is being edited.
    public long? FindRegistered(string tag)
    {
        if(string.IsNullOrWhiteSpace(tag))return null;
        using var db=database.OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT id FROM face_people WHERE tag_key=$key";
        cmd.Parameters.AddWithValue("$key",tag.Trim().ToUpperInvariant());
        var result=cmd.ExecuteScalar();
        return result is null?null:Convert.ToInt64(result);
    }

    public void SetPersonIgnored(long personId,bool ignored,CancellationToken token=default)
        =>SetPeopleIgnored(new[]{personId},ignored,token);

    public void SetPeopleIgnored(IReadOnlyCollection<long> people,bool ignored,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        var ids=people.Distinct().ToArray();
        if(ids.Length==0)return;
        using var admission=database.EnterCatalogWrite(manual:true,token:token);
        using var db=database.OpenConnection();
        using var tx=db.BeginTransaction();
        using var cmd=Command(db,tx,ignored?"INSERT OR IGNORE INTO face_ignored_people(person_id) VALUES($id)":"DELETE FROM face_ignored_people WHERE person_id=$id",("$id",0L));
        foreach(var id in ids)
        {
            token.ThrowIfCancellationRequested();
            RequirePerson(db,tx,id);
            cmd.Parameters["$id"].Value=id;
            cmd.ExecuteNonQuery();
        }
        FaceRegrouping.InvalidateSuggestions(db,tx);
        token.ThrowIfCancellationRequested();beforeCommit?.Invoke(db,tx);tx.Commit();
        admission.Dispose();
        database.NotifyFaceMembershipCommitted(ids);
    }

    public int ConfirmAs(IReadOnlyCollection<Selection> selection,IReadOnlyDictionary<long,long> targets,CancellationToken token=default)
    {
        if(targets.Count!=selection.Count||selection.Any(x=>!targets.ContainsKey(x.FaceId)))
            throw new ArgumentException("Confirmation targets do not match selection.",nameof(targets));
        return Change(selection,Mode.Confirm,null,token,confirmTargets:targets);
    }

    public int Confirm(IReadOnlyCollection<Selection> selection,CancellationToken token=default)
        => Change(selection,Mode.Confirm,null,token);
    public int Assign(IReadOnlyCollection<Selection> selection,long personId,CancellationToken token=default)
        => Change(selection,Mode.Assign,personId,token);
    // Each rejected observation becomes an independent unknown identity:
    // rejecting several faces does not assert that they depict one person.
    // Resolve only the review observations belonging to the captured
    // groups and photos. Reject creates an independent unknown and records
    // a negative membership, instead of deleting a photo or ignoring it.
    public int RemoveReviewMembership(IReadOnlyCollection<long> people,IReadOnlyCollection<long> images,CancellationToken token=default)
    {
        if(people.Count==0||images.Count==0)return 0;
        token.ThrowIfCancellationRequested();
        using var admission=database.EnterCatalogWrite(manual:true,token:token);
        using var db=database.OpenConnection();using var tx=db.BeginTransaction();
        // These review observations never own a confirmed named tag.
        // Preserve the embedding/index and every unrelated face and tag.
        using var read=Command(db,tx,"""
            SELECT DISTINCT f.id,f.person_id FROM face_observations f
            JOIN face_people p ON p.id=f.person_id
            JOIN json_each($people) j ON j.value=p.id
            JOIN json_each($images) i ON i.value=f.image_id
            WHERE f.assignment_state!=3 AND (p.tag_key IS NULL OR f.assignment_state=0)
                AND NOT EXISTS(SELECT 1 FROM face_ignored_people z WHERE z.person_id=p.id)
            """,("$people",System.Text.Json.JsonSerializer.Serialize(people)),
            ("$images",System.Text.Json.JsonSerializer.Serialize(images)));
        var rows=new List<(long Face,long Person)>();
        using(var reader=read.ExecuteReader())
            while(reader.Read()){token.ThrowIfCancellationRequested();rows.Add((reader.GetInt64(0),reader.GetInt64(1)));}
        var changed=new HashSet<long>();
        using var create=Command(db,tx,"INSERT INTO face_people(tag_key,tag) VALUES(NULL,NULL) RETURNING id");
        using var reject=Command(db,tx,"INSERT OR IGNORE INTO face_rejected_assignments VALUES($face,$person)",("$face",0L),("$person",0L));
        using var update=Command(db,tx,"UPDATE face_observations SET person_id=$person,assignment_state=2 WHERE id=$face",("$face",0L),("$person",0L));
        foreach(var (face,person) in rows)
        {
            token.ThrowIfCancellationRequested();
            long unknown=Convert.ToInt64(create.ExecuteScalar());
            reject.Parameters["$face"].Value=face;reject.Parameters["$person"].Value=person;reject.ExecuteNonQuery();
            update.Parameters["$face"].Value=face;update.Parameters["$person"].Value=unknown;update.ExecuteNonQuery();
            changed.Add(person);changed.Add(unknown);
        }
        foreach(var person in people.Distinct())DeleteEmptyUnknown(db,tx,person);
        if(rows.Count>0)FaceRegrouping.InvalidateSuggestions(db,tx);
        token.ThrowIfCancellationRequested();beforeCommit?.Invoke(db,tx);tx.Commit();
        admission.Dispose();
        if(changed.Count>0)database.NotifyFaceMembershipCommitted(changed.ToArray());
        return rows.Count;
    }

    public int Reject(IReadOnlyCollection<Selection> selection,CancellationToken token=default)
        => Change(selection,Mode.Reject,null,token);
    public int Ignore(IReadOnlyCollection<Selection> selection,CancellationToken token=default)
        => Change(selection,Mode.Ignore,null,token);

    public int RestoreIgnored(IReadOnlyCollection<Selection> selection,CancellationToken token=default)
        => Change(selection,Mode.Restore,null,token);

    // One atomic partial naming operation. Only the faces of the selected
    // review identity in explicitly selected photos are touched.
    public long NameSelected(long source,IReadOnlyCollection<long> images,string tag,
        string? given,string? family,CancellationToken token=default)
    {
        return NameSelected(new[]{source},images,tag,given,family,token);
    }

    public long NameSelected(IReadOnlyCollection<long> sources,IReadOnlyCollection<long> images,string tag,
        string? given,string? family,CancellationToken token=default,bool ignoreOthers=false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        if(images.Count==0||sources.Count==0)throw new InvalidOperationException("No photos selected.");
        var canonical=PersonName.Validate(tag,given,family);
        tag=canonical.Tag;given=canonical.Given;family=canonical.Family;
        using var admission=database.EnterCatalogWrite(manual:true,token:token);
        using var db=database.OpenConnection();using var tx=db.BeginTransaction();
        var regionCapture=recordFaceRegions?FaceRegionJournal.Images(db,tx,images):null;
        using var read=Command(db,tx,"""
            SELECT DISTINCT f.id,f.person_id,f.image_id FROM face_observations f JOIN face_people p ON p.id=f.person_id
            JOIN json_each($images) j ON j.value=f.image_id
            JOIN json_each($sources) s ON s.value=p.id
            WHERE f.assignment_state!=3
                AND (p.tag_key IS NULL OR f.assignment_state=0)
                AND NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=p.id)
            """,("$sources",System.Text.Json.JsonSerializer.Serialize(sources)),("$images",System.Text.Json.JsonSerializer.Serialize(images)));
        var faces=new List<(long Id,long Source,long Image)>();
        using(var rows=read.ExecuteReader())
            while(rows.Read()){token.ThrowIfCancellationRequested();faces.Add((rows.GetInt64(0),rows.GetInt64(1),rows.GetInt64(2)));}
        if(faces.Count==0)throw new InvalidOperationException("Face selection is stale.");
        // Explicit people and image selection identifies observations,
        // including multiple appearances of the same person in one photo.
        PersonTagOperations.Set(db,tx,tag,true);
        using var identity=Command(db,tx,"SELECT id FROM face_people WHERE tag_key=$key",("$key",tag.ToUpperInvariant()));
        long target=Convert.ToInt64(identity.ExecuteScalar());
        using(var restore=Command(db,tx,"DELETE FROM face_ignored_people WHERE person_id=$id",("$id",target)))restore.ExecuteNonQuery();
        using(var name=Command(db,tx,"UPDATE face_people SET given_name=$given,family_name=$family WHERE id=$id AND given_name IS NULL AND family_name IS NULL",
            ("$given",Clean(given)),("$family",Clean(family)),("$id",target)))name.ExecuteNonQuery();
        foreach(var (face,source,_) in faces)
        {
            token.ThrowIfCancellationRequested();
            if(source!=target)
            {
                using var rejection=Command(db,tx,"INSERT OR IGNORE INTO face_rejected_assignments VALUES($face,$source)",("$face",face),("$source",source));
                rejection.ExecuteNonQuery();
            }
            using(var clear=Command(db,tx,"DELETE FROM face_rejected_assignments WHERE face_id=$face AND person_id=$person",("$face",face),("$person",target)))clear.ExecuteNonQuery();
            using(var update=Command(db,tx,"UPDATE face_observations SET person_id=$person,assignment_state=1 WHERE id=$face",("$person",target),("$face",face)))update.ExecuteNonQuery();
            EnsureIndexed(db,tx,face);
        }
        if(ignoreOthers)IgnoreOtherUnknownFaces(db,tx,faces.Select(f=>f.Id).ToArray());
        if(tagConfirmed)QueueConfirmedTags(db,tx,null,faces.Select(f=>f.Id).ToArray());
        foreach(var source in sources.Distinct())
            if(source!=target)DeleteEmptyUnknown(db,tx,source);
        FaceRegrouping.InvalidateSuggestions(db,tx);
        token.ThrowIfCancellationRequested();CommitRegions(db,tx,regionCapture);beforeCommit?.Invoke(db,tx);tx.Commit();
        admission.Dispose();
        database.NotifyFaceMembershipCommitted(sources.Append(target).Distinct().ToArray());
        return target;
    }

    // Explicit face-ID assignment, including registration of a new name,
    // uses the same transaction as correction and optional ignore.
    public int AssignNamed(IReadOnlyCollection<Selection> selection,string tag,string? given,string? family,
        bool ignoreOthers,CancellationToken token=default)
        => Change(selection,Mode.Assign,null,token,tag,given,family,ignoreOthers);

    private static void IgnoreOtherUnknownFaces(SqliteConnection db,SqliteTransaction tx,long[] ids)
    {
        using var cmd=Command(db,tx,"""
            UPDATE face_observations SET person_id=NULL,assignment_state=3
            WHERE image_id IN (SELECT image_id FROM face_observations WHERE id IN (SELECT value FROM json_each($ids)))
              AND id NOT IN (SELECT value FROM json_each($ids))
              AND assignment_state=0;
            DELETE FROM face_people WHERE tag_key IS NULL
              AND NOT EXISTS(SELECT 1 FROM face_observations WHERE person_id=face_people.id);
            """,("$ids",System.Text.Json.JsonSerializer.Serialize(ids)));
        cmd.ExecuteNonQuery();
    }

    // Remove only the selected observations; the analysis receipt and
    // original photo remain. Foreign-key cascades retire vector evidence.
    public int DeleteObservations(IReadOnlyCollection<Selection> selection,CancellationToken token=default)
        =>Change(selection,Mode.Delete,null,token);

    private enum Mode { Confirm,Assign,Reject,Ignore,Restore,Delete }
    private int Change(IReadOnlyCollection<Selection> selection,Mode mode,long? target,
        CancellationToken token,string? tag=null,string? given=null,string? family=null,bool ignoreOthers=false,IReadOnlyDictionary<long,long>? confirmTargets=null)
    {
        token.ThrowIfCancellationRequested();
        if(selection.Count==0)return 0;
        if(selection.Select(x=>x.FaceId).Distinct().Count()!=selection.Count)
            throw new ArgumentException("Duplicate selected face.",nameof(selection));
        using var admission=database.EnterCatalogWrite(manual:true,token:token);
        using var db=database.OpenConnection();
        using var tx=db.BeginTransaction();
        var regionCapture=recordFaceRegions?FaceRegionJournal.Faces(db,tx,selection.Select(f=>f.FaceId)):null;
        if(confirmTargets is not null)
            foreach(var confirmationPersonId in confirmTargets.Values.Distinct())
            {
                using var registered=Command(db,tx,"SELECT 1 FROM face_people WHERE id=$id AND tag_key IS NOT NULL",("$id",confirmationPersonId));
                if(registered.ExecuteScalar() is null)throw new InvalidOperationException("Confirmation target is no longer registered.");
            }
        if(tag is not null)
        {
            var canonical=PersonName.Validate(tag,given,family);
            tag=canonical.Tag;given=canonical.Given;family=canonical.Family;
            PersonTagOperations.Set(db,tx,tag,true);
            using var lookup=Command(db,tx,"SELECT id FROM face_people WHERE tag_key=$key",("$key",tag.Trim().ToUpperInvariant()));
            target=Convert.ToInt64(lookup.ExecuteScalar());
            using var names=Command(db,tx,"UPDATE face_people SET given_name=$given,family_name=$family WHERE id=$id AND given_name IS NULL AND family_name IS NULL",
                ("$given",Clean(given)),("$family",Clean(family)),("$id",target.Value));
            names.ExecuteNonQuery();
        }
        if(target is long person)
        {
            RequirePerson(db,tx,person);
            // A deliberate assignment takes precedence over an old ignore flag.
            using var restore=Command(db,tx,"DELETE FROM face_ignored_people WHERE person_id=$person",("$person",person));
            restore.ExecuteNonQuery();
        }
        // Capture the OLD confirmed identities before changing any observation.
        // Legacy provenance is unknown: explicit correction authorizes removal
        // of the formerly assigned keyword, unless a manual intent is recorded.
        var previousTags=new HashSet<(long Image,string Key,string Tag)>();
        // Capture the image scope before a delete can erase the final face.
        var decisionImages=new HashSet<long>();
        if(tagConfirmed)
        {
            using var images=Command(db,tx,"SELECT DISTINCT image_id FROM face_observations WHERE id IN (SELECT value FROM json_each($ids))",
                ("$ids",System.Text.Json.JsonSerializer.Serialize(selection.Select(s=>s.FaceId))));
            using var rows=images.ExecuteReader();
            while(rows.Read())decisionImages.Add(rows.GetInt64(0));
        }
        if(tagConfirmed&&(confirmTargets is not null||mode is Mode.Assign or Mode.Reject or Mode.Ignore or Mode.Delete))
        {
            using var old=Command(db,tx,"""
                SELECT DISTINCT f.image_id,p.tag_key,p.tag FROM face_observations f
                JOIN face_people p ON p.id=f.person_id
                WHERE f.id IN (SELECT value FROM json_each($ids))
                  AND f.assignment_state IN(1,2) AND p.tag_key IS NOT NULL
                """,("$ids",System.Text.Json.JsonSerializer.Serialize(selection.Select(x=>x.FaceId))));
            using var rows=old.ExecuteReader();
            while(rows.Read())previousTags.Add((rows.GetInt64(0),rows.GetString(1),rows.GetString(2)));
        }
        foreach(var item in selection)
        {
            token.ThrowIfCancellationRequested();
            using var read=Command(db,tx,
                "SELECT person_id,assignment_state FROM face_observations WHERE id=$id",("$id",item.FaceId));
            using(var row=read.ExecuteReader())
            {
                if(!row.Read()||(row.IsDBNull(0)?(long?)null:row.GetInt64(0))!=item.ExpectedPersonId||
                    row.GetInt64(1)!=(long)item.ExpectedState)
                    throw new InvalidOperationException("Face selection is stale.");
            }
            if(mode==Mode.Delete)
            {
                using var delete=Command(db,tx,"DELETE FROM face_observations WHERE id=$id",("$id",item.FaceId));
                delete.ExecuteNonQuery();
                if(item.ExpectedPersonId is long personId)DeleteEmptyUnknown(db,tx,personId);
                continue;
            }
            long? next=target;
            var state=FaceAssignmentState.Corrected;
            switch(mode)
            {
                case Mode.Confirm:
                    if((confirmTargets is null&&item.ExpectedPersonId is null)||item.ExpectedState==FaceAssignmentState.Ignored)
                        throw new InvalidOperationException("No assigned face to confirm.");
                    next=confirmTargets is null?item.ExpectedPersonId:confirmTargets[item.FaceId];
                    using(var restore=Command(db,tx,"DELETE FROM face_ignored_people WHERE person_id=$id",("$id",next.Value)))restore.ExecuteNonQuery();
                    state=FaceAssignmentState.Confirmed;
                    break;
                case Mode.Reject:
                    if(item.ExpectedPersonId is null)
                        throw new InvalidOperationException("No assigned face to reject.");
                    goto case Mode.Restore;
                case Mode.Restore:
                    if(mode==Mode.Restore && (item.ExpectedState!=FaceAssignmentState.Ignored ||
                        item.ExpectedPersonId is not null))
                        throw new InvalidOperationException("Face is no longer ignored.");
                    using(var create=Command(db,tx,"INSERT INTO face_people(tag_key,tag) VALUES(NULL,NULL) RETURNING id"))
                        next=Convert.ToInt64(create.ExecuteScalar());
                    break;
                case Mode.Ignore:
                    next=null;state=FaceAssignmentState.Ignored;break;
            }
            if(item.ExpectedPersonId is long old&&old!=next)
            {
                using var rejected=Command(db,tx,
                    "INSERT OR IGNORE INTO face_rejected_assignments VALUES($face,$person)",
                    ("$face",item.FaceId),("$person",old));
                rejected.ExecuteNonQuery();
            }
            if(next is long assigned)
            {
                using var clear=Command(db,tx,
                    "DELETE FROM face_rejected_assignments WHERE face_id=$face AND person_id=$person",
                    ("$face",item.FaceId),("$person",assigned));
                clear.ExecuteNonQuery();
            }
            using var update=Command(db,tx,
                "UPDATE face_observations SET person_id=$person,assignment_state=$state WHERE id=$face",
                ("$person",(object?)next??DBNull.Value),("$state",(int)state),("$face",item.FaceId));
            update.ExecuteNonQuery();
            // Index buckets describe the embedding, not the group. Ignored
            // observations are excluded by the vector query's state guard.
            if(next is not null)
                EnsureIndexed(db,tx,item.FaceId);
            if(item.ExpectedPersonId is long previous&&previous!=next)
                DeleteEmptyUnknown(db,tx,previous);
        }
        if(ignoreOthers)IgnoreOtherUnknownFaces(db,tx,selection.Select(s=>s.FaceId).ToArray());
        if(tagConfirmed)
        {
            var ids=selection.Select(s=>s.FaceId).ToArray();
            // Existing non-reset correction behavior is retained. Reset
            // images require a conservative, whole-photo difference.
            ReconcileGeneratedTags(db,tx,ids,previousTags);
            if(mode is Mode.Confirm or Mode.Assign)QueueConfirmedTags(db,tx,null,ids);
            if(mode is Mode.Confirm or Mode.Assign or Mode.Ignore or Mode.Delete)
                ReconcileReviewedResetImages(db,tx,decisionImages);
        }
        // Ignoring a confirmed reference can also change the margin.
        FaceRegrouping.InvalidateSuggestions(db,tx);
        token.ThrowIfCancellationRequested();
        CommitRegions(db,tx,regionCapture,mode is Mode.Confirm or Mode.Assign?selection.Select(f=>f.FaceId).ToArray():null);beforeCommit?.Invoke(db,tx);tx.Commit();
        admission.Dispose();
        database.NotifyFaceMembershipCommitted(selection.Where(x=>x.ExpectedPersonId.HasValue)
            .Select(x=>x.ExpectedPersonId!.Value).Concat(target is long id?new[]{id}:Array.Empty<long>()).Concat(confirmTargets?.Values??Array.Empty<long>()).Distinct().ToArray());
        return selection.Count;
    }

    // Only an unknown source may be merged here. A registered source may
    // carry a distinct tag and external identity, so never silently discard it.
    // A deliberate manual assignment may represent a collage/reflection.
    public int MergeUnknown(long sourceId,long targetId,CancellationToken token=default)
    {
        if(sourceId==targetId)return 0;
        token.ThrowIfCancellationRequested();
        using var admission=database.EnterCatalogWrite(manual:true,token:token);
        using var db=database.OpenConnection();
        using var tx=db.BeginTransaction();
        var regionCapture=recordFaceRegions?FaceRegionJournal.People(db,tx,new[]{sourceId,targetId}):null;
        RequirePerson(db,tx,targetId);
        using(var source=Command(db,tx,
            "SELECT EXISTS(SELECT 1 FROM face_people WHERE id=$id AND tag_key IS NULL)",("$id",sourceId)))
            if(Convert.ToInt64(source.ExecuteScalar())==0)
                throw new InvalidOperationException("Source must be an unknown person.");
        // Preserve rejections of the source as rejections of the merged
        // identity except where an explicit assignment now takes precedence.
        using(var reject=Command(db,tx,"""
            INSERT OR IGNORE INTO face_rejected_assignments(face_id,person_id)
            SELECT face_id,$target FROM face_rejected_assignments WHERE person_id=$source;
            """,("$source",sourceId),("$target",targetId)))reject.ExecuteNonQuery();
        var movedFaces=new List<long>();
        if(tagConfirmed)
        {
            using var moved=Command(db,tx,"SELECT id FROM face_observations WHERE person_id=$source AND assignment_state!=3",("$source",sourceId));
            using var rows=moved.ExecuteReader();while(rows.Read())movedFaces.Add(rows.GetInt64(0));
        }
        // A whole-group merge is explicit, but confirmed observations
        // remain confirmed. Preserve external links if a legacy unknown
        // group happens to carry them.
        using(var links=Command(db,tx,"""
            INSERT OR IGNORE INTO face_external_links(person_id,provider,source_key,external_id)
            SELECT $target,provider,source_key,external_id FROM face_external_links WHERE person_id=$source;
            """,("$source",sourceId),("$target",targetId)))links.ExecuteNonQuery();
        using(var update=Command(db,tx,"""
            UPDATE face_observations SET person_id=$target,
                assignment_state=CASE WHEN assignment_state=1 THEN 1 ELSE 2 END
            WHERE person_id=$source AND assignment_state!=3;
            """,("$source",sourceId),("$target",targetId)))
        {
            int count=update.ExecuteNonQuery();
            using(var clear=Command(db,tx,"""
                DELETE FROM face_rejected_assignments WHERE person_id=$target AND face_id IN
                    (SELECT id FROM face_observations WHERE person_id=$target);
                """,("$target",targetId)))clear.ExecuteNonQuery();
            DeleteEmptyUnknown(db,tx,sourceId);
            if(tagConfirmed)QueueConfirmedTags(db,tx,null,movedFaces.ToArray());
            FaceRegrouping.InvalidateSuggestions(db,tx);
            token.ThrowIfCancellationRequested();
            CommitRegions(db,tx,regionCapture);beforeCommit?.Invoke(db,tx);tx.Commit();return count;
        }
    }

    // The face decision and existing durable metadata intent commit together.
    // Record ownership only for a newly inserted keyword. A pre-existing
    // keyword is independent of the face assignment and is never claimed.
    private void QueueConfirmedTags(SqliteConnection db,SqliteTransaction tx,long? personId,long[]? faceIds)
    {
        using var cmd=Command(db,tx,"""
            SELECT DISTINCT f.image_id,p.tag FROM face_observations f JOIN face_people p ON p.id=f.person_id
            WHERE f.assignment_state IN(1,2) AND p.tag_key IS NOT NULL
              AND NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=p.id)
              AND (($person IS NOT NULL AND f.person_id=$person) OR f.id IN (SELECT value FROM json_each($faces)))
            """,("$person",(object?)personId??DBNull.Value),("$faces",System.Text.Json.JsonSerializer.Serialize(faceIds??Array.Empty<long>())));
        var edits=new Dictionary<long,List<(string Tag,bool Remove)>>();
        using(var rows=cmd.ExecuteReader())while(rows.Read())
        {
            var image=rows.GetInt64(0);
            if(!edits.TryGetValue(image,out var list))edits[image]=list=new();
            list.Add((rows.GetString(1),false));
        }
        foreach(var (image,list) in edits)
        foreach(var (tag,_) in list)
        {
            var present=KeywordPresent(db,tx,image,tag);
            if(TagCatalogOperations.QueueTagEdits(db,tx,new[]{(ImageId:image,Edits:(IReadOnlyList<(string Tag,bool Remove)>)new[]{(tag,false)})},ownerKey:tagOwnerKey)>0&&!present)
            {
                using var owner=Command(db,tx,"INSERT OR IGNORE INTO face_generated_tags(image_id,tag_key,tag) VALUES($id,$key,$tag)",
                    ("$id",image),("$key",tag.ToUpperInvariant()),("$tag",tag));
                owner.ExecuteNonQuery();
            }
        }
        // Also covers explicit group assignments/merges using this path.
        ReconcileReviewedResetImages(db,tx,edits.Keys);
    }

    private static bool KeywordPresent(SqliteConnection db,SqliteTransaction tx,long image,string tag)
    {
        using var cmd=Command(db,tx,"SELECT keywords FROM image_tags WHERE image_id=$id",("$id",image));
        return (cmd.ExecuteScalar() as string??"").Split(new[]{'\n','\r'},StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries)
            .Contains(tag,StringComparer.OrdinalIgnoreCase);
    }

    // Only an explicit review decision may reconcile old face-owned tags.
    // Wait for ALL faces on the image to be resolved, not merely the
    // selected face. In particular a rejected/unnamed face is unresolved.
    // Zero-face inference alone never authorizes keyword removal.
    private void ReconcileReviewedResetImages(SqliteConnection db,
        SqliteTransaction tx,IEnumerable<long> images)
    {
        foreach(var image in images.Distinct())
        {
            using var find=Command(db,tx,"""
                SELECT g.tag_key,g.tag FROM face_generated_tags g WHERE g.image_id=$id
                  AND EXISTS(SELECT 1 FROM face_explicit_reset_generation e WHERE e.image_id=g.image_id)
                  AND NOT EXISTS(SELECT 1 FROM face_manual_tags m
                      WHERE m.image_id=g.image_id AND m.tag_key=g.tag_key)
                  AND NOT EXISTS(SELECT 1 FROM face_observations f
                    LEFT JOIN face_people p ON p.id=f.person_id
                    WHERE f.image_id=g.image_id AND f.assignment_state!=3
                      AND (f.assignment_state=0 OR p.tag_key IS NULL))
                  AND NOT EXISTS(SELECT 1 FROM face_observations f JOIN face_people p ON p.id=f.person_id
                      WHERE f.image_id=g.image_id AND p.tag_key=g.tag_key AND f.assignment_state IN(1,2))
                """,("$id",image));
            var obsolete=new List<(string Key,string Tag)>();
            using(var rows=find.ExecuteReader())while(rows.Read())obsolete.Add((rows.GetString(0),rows.GetString(1)));
            if(obsolete.Count==0)continue;
            TagCatalogOperations.QueueTagEdits(db,tx,new[]{(ImageId:image,
                Edits:(IReadOnlyList<(string Tag,bool Remove)>)obsolete.Select(x=>(x.Tag,true)).ToArray())},ownerKey:tagOwnerKey);
            foreach(var (key,_) in obsolete)
            {
                using var remove=Command(db,tx,"DELETE FROM face_generated_tags WHERE image_id=$id AND tag_key=$key",
                    ("$id",image),("$key",key));remove.ExecuteNonQuery();
            }
        }
    }

    private void ReconcileGeneratedTags(SqliteConnection db,SqliteTransaction tx,long[] faceIds,
        IEnumerable<(long Image,string Key,string Tag)> previousTags)
    {
        using var find=Command(db,tx,"""
            SELECT g.image_id,g.tag_key,g.tag FROM face_generated_tags g
            WHERE g.image_id IN (SELECT image_id FROM face_observations WHERE id IN (SELECT value FROM json_each($faces)))
              AND NOT EXISTS(SELECT 1 FROM face_explicit_reset_generation e WHERE e.image_id=g.image_id)
              AND NOT EXISTS(SELECT 1 FROM face_observations f JOIN face_people p ON p.id=f.person_id
                  WHERE f.image_id=g.image_id AND p.tag_key=g.tag_key AND f.assignment_state IN(1,2))
            """,("$faces",System.Text.Json.JsonSerializer.Serialize(faceIds)));
        var obsolete=new HashSet<(long Image,string Key,string Tag)>(previousTags);
        using(var rows=find.ExecuteReader())while(rows.Read())obsolete.Add((rows.GetInt64(0),rows.GetString(1),rows.GetString(2)));
        foreach(var (image,key,tag) in obsolete)
        {
            using var keep=Command(db,tx,"""
                SELECT EXISTS(SELECT 1 FROM face_manual_tags WHERE image_id=$id AND tag_key=$key)
                    OR EXISTS(SELECT 1 FROM face_observations f JOIN face_people p ON p.id=f.person_id
                      WHERE f.image_id=$id AND p.tag_key=$key AND f.assignment_state IN(1,2))
                    OR EXISTS(SELECT 1 FROM face_explicit_reset_generation WHERE image_id=$id)
                """,("$id",image),("$key",key));
            if(Convert.ToInt32(keep.ExecuteScalar())!=0)continue;
            TagCatalogOperations.QueueTagEdits(db,tx,new[]{(ImageId:image,Edits:(IReadOnlyList<(string Tag,bool Remove)>)new[]{(tag,true)})},ownerKey:tagOwnerKey);
            using var remove=Command(db,tx,"DELETE FROM face_generated_tags WHERE image_id=$id AND tag_key=$key",("$id",image),("$key",key));
            remove.ExecuteNonQuery();
        }
    }

    // Explicit deletion in the tag editor revokes the corresponding face
    // assignments in the SAME transaction as the local tag projection.
    // Other people in the photo are untouched and rejected references are
    // retained so regrouping cannot immediately restore the same assignment.
    internal static void RemoveTagAssignments(SqliteConnection db,SqliteTransaction tx,long image,string tag,HashSet<long> affected)
    {
        using var find=Command(db,tx,"""
            SELECT f.id,f.person_id FROM face_observations f JOIN face_people p ON p.id=f.person_id
            WHERE f.image_id=$id AND p.tag_key=$key AND f.assignment_state!=3
            """,("$id",image),("$key",tag.ToUpperInvariant()));
        var rows=new List<(long Face,long Person)>();
        using(var reader=find.ExecuteReader())while(reader.Read())rows.Add((reader.GetInt64(0),reader.GetInt64(1)));
        foreach(var (face,person) in rows)
        {
            using var create=Command(db,tx,"INSERT INTO face_people(tag_key,tag) VALUES(NULL,NULL) RETURNING id");
            var unknown=Convert.ToInt64(create.ExecuteScalar());
            using var reject=Command(db,tx,"INSERT OR IGNORE INTO face_rejected_assignments VALUES($face,$person)",
                ("$face",face),("$person",person));
            reject.ExecuteNonQuery();
            using var update=Command(db,tx,"UPDATE face_observations SET person_id=$person,assignment_state=2 WHERE id=$face",
                ("$person",unknown),("$face",face));
            update.ExecuteNonQuery();
            EnsureIndexed(db,tx,face);
            affected.Add(person);affected.Add(unknown);
        }
    }

    private static void EnsureIndexed(SqliteConnection db,SqliteTransaction tx,long faceId)
    {
        using var cmd=Command(db,tx,"""
            SELECT a.model_key,f.embedding FROM face_observations f
            JOIN face_analysis a ON a.image_id=f.image_id
            WHERE f.id=$id AND NOT EXISTS(SELECT 1 FROM face_vector_buckets b WHERE b.face_id=f.id)
            """,("$id",faceId));
        string model;byte[] embedding;
        using(var row=cmd.ExecuteReader())
        {
            if(!row.Read())return;
            model=row.GetString(0);embedding=(byte[])row.GetValue(1);
        }
        if(embedding.Length!=256*4)return;
        var vector=new float[256];
        for(int i=0;i<vector.Length;i++)
            vector[i]=System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(embedding.AsSpan(i*4,4));
        FaceVectorGrouping.Index(db,tx,faceId,model,vector);
    }

    private static void DeleteEmptyUnknown(SqliteConnection db,SqliteTransaction tx,long id)
    {
        using var cmd=Command(db,tx,"""
            DELETE FROM face_people WHERE id=$id AND tag_key IS NULL
              AND NOT EXISTS(SELECT 1 FROM face_observations WHERE person_id=$id);
            """,("$id",id));
        cmd.ExecuteNonQuery();
    }
    private static void RequirePerson(SqliteConnection db,SqliteTransaction tx,long id)
    {
        using var cmd=Command(db,tx,"SELECT EXISTS(SELECT 1 FROM face_people WHERE id=$id)",("$id",id));
        if(Convert.ToInt64(cmd.ExecuteScalar())==0)
            throw new InvalidOperationException("Person no longer exists.");
    }
    private static SqliteCommand Command(SqliteConnection db,SqliteTransaction tx,string sql,
        params (string Key,object Value)[] parameters)
    {
        var cmd=db.CreateCommand();cmd.Transaction=tx;cmd.CommandText=sql;
        foreach(var p in parameters)cmd.Parameters.AddWithValue(p.Key,p.Value);
        return cmd;
    }
    private static Face ReadFace(SqliteDataReader r)=>new(r.GetInt64(0),r.GetInt64(1),
        r.IsDBNull(2)?null:r.GetInt64(2),(FaceAssignmentState)r.GetInt32(3),
        r.GetDouble(4),r.GetDouble(5),r.GetDouble(6),r.GetDouble(7));
    private static string? OptionalString(SqliteDataReader r,int i)=>r.IsDBNull(i)?null:r.GetString(i);
    private static object Clean(string? value)=>string.IsNullOrWhiteSpace(value)?DBNull.Value:value.Trim();
    private static void CheckLimit(int limit)
    {
        if(limit is <1 or >1024)throw new ArgumentOutOfRangeException(nameof(limit));
    }
}

