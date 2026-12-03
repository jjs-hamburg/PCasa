using Microsoft.Data.Sqlite;

namespace PCasa.App.Data;

// Register is a local information projection, not a contact or image editor.
public sealed class PersonRegister(LocalDatabase database)
{
    public sealed record Link(string Provider,string SourceKey,string ExternalId);
    public sealed record Details(long Id,string Tag,string? GivenName,string? FamilyName,
        long TaggedImages,long RecognizedImages,long ConfirmedImages,IReadOnlyList<Link> Links);

    // Compare complete ordinary keywords using the same case-insensitive
    // semantics as the tag editor. No prefix, token or punctuation ambiguity.
    public HashSet<long> TaggedImageIds(string tag,CancellationToken token=default)
    {
        using var db=database.OpenConnection();
        return TaggedImageIds(db,null,tag,token);
    }

    private static HashSet<long> TaggedImageIds(SqliteConnection db,SqliteTransaction? tx,
        string tag,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        tag=tag.Trim();
        var result=new HashSet<long>();
        if(tag.Length==0)return result;
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        // A single local scan on explicit detail access. Not a startup,
        // per-person directory, or original-file scan.
        cmd.CommandText="SELECT image_id,keywords FROM image_tags WHERE keywords<>''";
        using var rows=cmd.ExecuteReader();
        while(rows.Read())
        {
            token.ThrowIfCancellationRequested();
            if(rows.GetString(1).Split(new[]{'\n','\r'},StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries)
                .Contains(tag,StringComparer.OrdinalIgnoreCase))
                result.Add(rows.GetInt64(0));
        }
        return result;
    }

    // One explicit link per configured provider/source; prevent assigning
    // the same external identity to two unrelated PCasa persons.
    public void SetLink(long id,Link link,CancellationToken token=default)=>SetLink(id,link,token,false);
    public void SetLink(long id,Link link,CancellationToken token,bool requireUnlinked)
    {
        token.ThrowIfCancellationRequested();
        if(link.Provider is not ("carddav" or "gedcom")||
            string.IsNullOrWhiteSpace(link.SourceKey)||string.IsNullOrWhiteSpace(link.ExternalId))
            throw new ArgumentException("Invalid person link.");
        using var db=database.OpenConnection();
        using var tx=db.BeginTransaction();
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT EXISTS(SELECT 1 FROM face_people WHERE id=$id AND tag_key IS NOT NULL)";
        cmd.Parameters.AddWithValue("$id",id);
        if(Convert.ToInt64(cmd.ExecuteScalar())==0)throw new InvalidOperationException("Person no longer exists.");
        cmd.Parameters.AddWithValue("$provider",link.Provider);
        cmd.Parameters.AddWithValue("$source",link.SourceKey);
        cmd.Parameters.AddWithValue("$external",link.ExternalId);
        cmd.CommandText="""
            SELECT EXISTS(SELECT 1 FROM face_external_links WHERE provider=$provider AND
                source_key=$source AND external_id=$external AND person_id<>$id)
            """;
        if(Convert.ToInt64(cmd.ExecuteScalar())!=0)
            throw new InvalidOperationException("External identity already linked to another person.");
        if(requireUnlinked)
        {
            cmd.CommandText="SELECT EXISTS(SELECT 1 FROM face_external_links WHERE person_id=$id AND provider=$provider AND source_key=$source AND external_id<>$external)";
            if(Convert.ToInt64(cmd.ExecuteScalar())!=0)throw new InvalidOperationException("Person already linked.");
        }
        cmd.CommandText="""
            DELETE FROM face_external_links WHERE person_id=$id AND provider=$provider AND source_key=$source;
            INSERT INTO face_external_links(person_id,provider,source_key,external_id)
                VALUES($id,$provider,$source,$external);
            """;
        cmd.ExecuteNonQuery();token.ThrowIfCancellationRequested();tx.Commit();
    }

    public void RemoveLink(long id,Link link,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        using var db=database.OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText="DELETE FROM face_external_links WHERE person_id=$id AND provider=$provider AND source_key=$source AND external_id=$external";
        cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$provider",link.Provider);
        cmd.Parameters.AddWithValue("$source",link.SourceKey);cmd.Parameters.AddWithValue("$external",link.ExternalId);
        cmd.ExecuteNonQuery();
    }

    public sealed record Portrait(long ImageId,double X,double Y,double Width,double Height);
    public Portrait? ReadPortrait(long id,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT f.image_id,f.x,f.y,f.width,f.height FROM face_observations f
            WHERE f.person_id=$id AND f.assignment_state IN(1,2)
            AND NOT EXISTS(SELECT 1 FROM face_reanalysis r WHERE r.image_id=f.image_id)
            ORDER BY EXISTS(SELECT 1 FROM face_person_portraits p WHERE p.person_id=$id AND p.image_id=f.image_id) DESC,
                f.detection_score DESC,f.id LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$id",id);
        using var rows=cmd.ExecuteReader();
        return rows.Read()?new(rows.GetInt64(0),rows.GetDouble(1),rows.GetDouble(2),rows.GetDouble(3),rows.GetDouble(4)):null;
    }

    // Confirmed/corrected face crops only, one representative per image.
    // Keyset paging avoids decoding or materializing an entire collection.
    public IReadOnlyList<Portrait> PortraitChoices(long id,long afterImageId,int limit,CancellationToken token=default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        token.ThrowIfCancellationRequested();
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            WITH ranked AS (
                SELECT f.image_id,f.x,f.y,f.width,f.height,
                    ROW_NUMBER() OVER(PARTITION BY f.image_id ORDER BY f.detection_score DESC,f.id) AS position
                FROM face_observations f
                WHERE f.person_id=$id AND f.image_id>$after AND f.assignment_state IN(1,2)
                    AND NOT EXISTS(SELECT 1 FROM face_reanalysis r WHERE r.image_id=f.image_id))
            SELECT image_id,x,y,width,height FROM ranked WHERE position=1 ORDER BY image_id LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$after",afterImageId);
        cmd.Parameters.AddWithValue("$limit",limit);
        var result=new List<Portrait>();using var rows=cmd.ExecuteReader();
        while(rows.Read())
        {
            token.ThrowIfCancellationRequested();
            result.Add(new(rows.GetInt64(0),rows.GetDouble(1),rows.GetDouble(2),rows.GetDouble(3),rows.GetDouble(4)));
        }
        return result;
    }

    public bool CanSetPortrait(long id,long imageId,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT EXISTS(SELECT 1 FROM face_observations f WHERE f.person_id=$id AND f.image_id=$image AND f.assignment_state IN(1,2) AND NOT EXISTS(SELECT 1 FROM face_reanalysis r WHERE r.image_id=f.image_id))";
        cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$image",imageId);
        return Convert.ToInt64(cmd.ExecuteScalar())!=0;
    }

    public bool SetPortrait(long id,long imageId,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        using var db=database.OpenConnection();using var tx=db.BeginTransaction();using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="""
            INSERT INTO face_person_portraits(person_id,image_id)
                SELECT $id,$image WHERE EXISTS(SELECT 1 FROM face_observations f WHERE f.person_id=$id AND f.image_id=$image
                    AND f.assignment_state IN(1,2) AND NOT EXISTS(SELECT 1 FROM face_reanalysis r WHERE r.image_id=f.image_id))
                ON CONFLICT(person_id) DO UPDATE SET image_id=excluded.image_id
            """;
        cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$image",imageId);
        bool changed=cmd.ExecuteNonQuery()>0;token.ThrowIfCancellationRequested();tx.Commit();return changed;
    }

    public IReadOnlyDictionary<string,long> LinkedPeople(string sourceKey,CancellationToken token=default)
    {
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT l.external_id, l.person_id FROM face_external_links l JOIN face_people p ON p.id=l.person_id
            WHERE l.provider='gedcom' AND l.source_key=$source AND p.tag_key IS NOT NULL
                AND NOT EXISTS(SELECT 1 FROM face_person_tag_opt_out o WHERE o.person_id=p.id)
            """;
        cmd.Parameters.AddWithValue("$source",sourceKey);
        using var rows=cmd.ExecuteReader();var result=new Dictionary<string,long>(StringComparer.Ordinal);
        while(rows.Read()){token.ThrowIfCancellationRequested();result.TryAdd(rows.GetString(0),rows.GetInt64(1));}
        return result;
    }

    public sealed record LinkCandidate(long Id,string Name,string Given,string Family);
    public IReadOnlyList<LinkCandidate> UnlinkedGedcomPeople(string sourceKey,CancellationToken token=default)
    {
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT p.id,p.tag,COALESCE(p.given_name,''),COALESCE(p.family_name,'')
            FROM face_people p WHERE p.tag_key IS NOT NULL AND NOT EXISTS(
                SELECT 1 FROM face_person_tag_opt_out o WHERE o.person_id=p.id)
            AND NOT EXISTS(SELECT 1 FROM face_external_links l WHERE l.person_id=p.id AND l.provider='gedcom' AND l.source_key=$source)
            ORDER BY p.tag COLLATE NOCASE,p.id
            """;
        cmd.Parameters.AddWithValue("$source",sourceKey);
        using var rows=cmd.ExecuteReader();var result=new List<LinkCandidate>();
        while(rows.Read()){token.ThrowIfCancellationRequested();result.Add(new(rows.GetInt64(0),rows.GetString(1),rows.GetString(2),rows.GetString(3)));}
        return result;
    }

    public Details? Read(long id,CancellationToken token=default,bool includeTagCount=true)
    {
        token.ThrowIfCancellationRequested();
        using var db=database.OpenConnection();
        using var tx=db.BeginTransaction(deferred:true);
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            SELECT p.tag,p.given_name,p.family_name,
                (SELECT COUNT(DISTINCT image_id) FROM face_observations f
                    WHERE f.person_id=p.id AND f.assignment_state IN(1,2) AND NOT EXISTS(
                        SELECT 1 FROM face_reanalysis r WHERE r.image_id=f.image_id)),
                (SELECT COUNT(DISTINCT image_id) FROM face_observations f
                    WHERE f.person_id=p.id AND f.assignment_state IN(1,2) AND NOT EXISTS(
                        SELECT 1 FROM face_reanalysis r WHERE r.image_id=f.image_id))
            FROM face_people p WHERE p.id=$id AND p.tag_key IS NOT NULL AND NOT EXISTS(
                SELECT 1 FROM face_person_tag_opt_out o WHERE o.person_id=p.id)
            """;
        cmd.Parameters.AddWithValue("$id",id);
        string tag;string? given,family;long recognized,confirmed;
        using(var rows=cmd.ExecuteReader())
        {
            if(!rows.Read())return null;
            tag=rows.GetString(0);given=rows.IsDBNull(1)?null:rows.GetString(1);
            family=rows.IsDBNull(2)?null:rows.GetString(2);
            recognized=rows.GetInt64(3);confirmed=rows.GetInt64(4);
        }
        var tagged=includeTagCount?TaggedImageIds(db,tx,tag,token).Count:0;
        cmd.CommandText="SELECT provider,source_key,external_id FROM face_external_links WHERE person_id=$id ORDER BY provider,source_key,external_id";
        var links=new List<Link>();
        using(var rows=cmd.ExecuteReader())
            while(rows.Read()){token.ThrowIfCancellationRequested();links.Add(new(rows.GetString(0),rows.GetString(1),rows.GetString(2)));}
        tx.Commit();
        return new(id,tag,given,family,tagged,recognized,confirmed,links);
    }
}
