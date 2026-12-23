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
        tag=tag.Trim();
        if(tag.Length==0)return new();
        return ReadExactTagMembership(db,tx,new[]{tag},token)[tag];
    }

    // One implementation of exact keyword membership, shared by ordinary
    // person searches, register counts and title-image selection. The FTS
    // accelerator is only a candidate prefilter, never the match criterion.
    internal static Dictionary<string,HashSet<long>> ReadExactTagMembership(SqliteConnection db,SqliteTransaction? tx,
        IEnumerable<string> tags,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result=tags.Select(t=>t.Trim()).Where(t=>t.Length>0).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(t=>t,_=>new HashSet<long>(),StringComparer.OrdinalIgnoreCase);
        if(result.Count==0)return result;
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        var terms=result.Keys.Select(tag=>System.Text.RegularExpressions.Regex.Match(tag,@"^[A-Za-z0-9]+(?= |$)")).ToArray();
        if(terms.Length<=256&&terms.All(m=>m.Success))
        {
            cmd.CommandText="SELECT t.image_id,t.keywords FROM image_tags_fts f JOIN image_tags t ON t.image_id=f.rowid WHERE image_tags_fts MATCH $terms";
            cmd.Parameters.AddWithValue("$terms",string.Join(" OR ",terms.Select(m=>"\""+m.Value+"\"").Distinct(StringComparer.OrdinalIgnoreCase)));
        }
        else cmd.CommandText="SELECT image_id,keywords FROM image_tags WHERE keywords<>''";
        using var rows=cmd.ExecuteReader();
        while(rows.Read())
        {
            token.ThrowIfCancellationRequested();
            long id=rows.GetInt64(0);
            foreach(var tag in rows.GetString(1).Split(new[]{'\n','\r'},StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries))
                if(result.TryGetValue(tag,out var ids))ids.Add(id);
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
        using var admission=database.EnterCatalogWrite(manual:true,token:token);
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
        using var admission=database.EnterCatalogWrite(manual:true,token:token);
        using var db=database.OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText="DELETE FROM face_external_links WHERE person_id=$id AND provider=$provider AND source_key=$source AND external_id=$external";
        cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$provider",link.Provider);
        cmd.Parameters.AddWithValue("$source",link.SourceKey);cmd.Parameters.AddWithValue("$external",link.ExternalId);
        cmd.ExecuteNonQuery();
    }

    public sealed record Portrait(long ImageId,double X,double Y,double Width,double Height)
    {
        public long? FaceId{get;init;}
    }
    private static HashSet<long> TaggedPersonImages(SqliteConnection db,SqliteTransaction? tx,long id,CancellationToken token)
    {
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT tag FROM face_people WHERE id=$id AND tag_key IS NOT NULL AND NOT EXISTS(SELECT 1 FROM face_person_tag_opt_out o WHERE o.person_id=$id)";
        cmd.Parameters.AddWithValue("$id",id);
        return cmd.ExecuteScalar() is string tag?TaggedImageIds(db,tx,tag,token):new HashSet<long>();
    }

    private static IReadOnlyList<Portrait> Portraits(SqliteConnection db,SqliteTransaction? tx,long id,long[] images,CancellationToken token)
    {
        if(images.Length==0)return Array.Empty<Portrait>();
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            SELECT j.value,COALESCE(f.x,0),COALESCE(f.y,0),COALESCE(f.width,1),COALESCE(f.height,1),f.id
            FROM json_each($images) j
            LEFT JOIN face_observations f ON f.id=(
                SELECT x.id FROM face_observations x WHERE x.person_id=$id AND x.image_id=j.value
                AND x.assignment_state IN(1,2)
                ORDER BY x.detection_score DESC,x.id LIMIT 1)
            ORDER BY CAST(j.value AS INTEGER)
            """;
        cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$images",System.Text.Json.JsonSerializer.Serialize(images));
        var result=new List<Portrait>();using var rows=cmd.ExecuteReader();
        while(rows.Read()){token.ThrowIfCancellationRequested();result.Add(new(rows.GetInt64(0),rows.GetDouble(1),rows.GetDouble(2),rows.GetDouble(3),rows.GetDouble(4)){FaceId=rows.IsDBNull(5)?null:rows.GetInt64(5)});}
        return result;
    }

    public Portrait? ReadSelectedPortrait(long id,CancellationToken token=default)
    {
        using var db=database.OpenConnection();using var tx=db.BeginTransaction(deferred:true);
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT image_id FROM face_person_portraits WHERE person_id=$id";
        cmd.Parameters.AddWithValue("$id",id);
        if(cmd.ExecuteScalar() is not long image||!TaggedPersonImages(db,tx,id,token).Contains(image))return null;
        return Portraits(db,tx,id,new[]{image},token).SingleOrDefault();
    }

    public Portrait? ReadPortrait(long id,CancellationToken token=default)
    {
        using var db=database.OpenConnection();using var tx=db.BeginTransaction(deferred:true);
        var ids=TaggedPersonImages(db,tx,id,token);
        if(ids.Count==0)return null;
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT image_id FROM face_person_portraits WHERE person_id=$id";
        cmd.Parameters.AddWithValue("$id",id);
        var selected=cmd.ExecuteScalar();
        if(selected is long image&&ids.Contains(image))return Portraits(db,tx,id,new[]{image},token).SingleOrDefault();
        cmd.CommandText="""
            SELECT f.image_id FROM face_observations f JOIN json_each($images) j ON f.image_id=j.value
            WHERE f.person_id=$id AND f.assignment_state IN(1,2)
            ORDER BY f.detection_score DESC,f.id LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$images",System.Text.Json.JsonSerializer.Serialize(ids));
        var preferred=cmd.ExecuteScalar() is long crop?crop:ids.Min();
        return Portraits(db,tx,id,new[]{preferred},token).SingleOrDefault();
    }

    // All tagged images, using a confirmed crop only if one is available.
    public IReadOnlyList<Portrait> PortraitChoices(long id,long afterImageId,int limit,CancellationToken token=default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        using var db=database.OpenConnection();using var tx=db.BeginTransaction(deferred:true);
        var ids=TaggedPersonImages(db,tx,id,token).Where(x=>x>afterImageId).OrderBy(x=>x).Take(limit).ToArray();
        return Portraits(db,tx,id,ids,token);
    }

    public bool CanSetPortrait(long id,long imageId,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT p.tag,t.keywords FROM face_people p JOIN image_tags t ON t.image_id=$image
            WHERE p.id=$person AND p.tag_key IS NOT NULL AND
                NOT EXISTS(SELECT 1 FROM face_person_tag_opt_out o WHERE o.person_id=p.id)
            """;
        cmd.Parameters.AddWithValue("$image",imageId);cmd.Parameters.AddWithValue("$person",id);
        using var rows=cmd.ExecuteReader();
        if(!rows.Read())return false;
        string tag=rows.GetString(0);
        return rows.GetString(1).Split(new[]{'\n','\r'},StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries)
            .Any(value=>string.Equals(value,tag,StringComparison.OrdinalIgnoreCase));
    }

    public bool SetPortrait(long id,long imageId,CancellationToken token=default)
    {
        using var admission=database.EnterCatalogWrite(manual:true,token:token);
        using var db=database.OpenConnection();using var tx=db.BeginTransaction();
        if(!TaggedPersonImages(db,tx,id,token).Contains(imageId))return false;
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            INSERT INTO face_person_portraits(person_id,image_id) VALUES($id,$image)
            ON CONFLICT(person_id) DO UPDATE SET image_id=excluded.image_id
            """;
        cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$image",imageId);
        cmd.ExecuteNonQuery();token.ThrowIfCancellationRequested();tx.Commit();return true;
    }

    public sealed record GedcomSource(string Key,string[] ExternalIds,string[] ExampleNames);
    public IReadOnlyList<GedcomSource> GedcomSources(CancellationToken token=default)
    {
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT l.source_key,l.external_id,COALESCE(p.tag,'')
            FROM face_external_links l JOIN face_people p ON p.id=l.person_id
            WHERE l.provider='gedcom'
            ORDER BY l.source_key,p.tag COLLATE NOCASE,l.person_id
            """;
        using var rows=cmd.ExecuteReader();
        var links=new List<(string Key,string ExternalId,string Name)>();
        while(rows.Read())
        {
            token.ThrowIfCancellationRequested();
            links.Add((rows.GetString(0),rows.GetString(1),rows.GetString(2)));
        }
        return links.GroupBy(x=>x.Key,StringComparer.Ordinal).Select(group=>new GedcomSource(
            group.Key,group.Select(x=>x.ExternalId).Distinct(StringComparer.Ordinal).ToArray(),
            group.Select(x=>x.Name).Where(x=>x.Length>0).Distinct().Take(3).ToArray())).ToArray();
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
                    WHERE f.person_id=p.id AND f.assignment_state IN(1,2)),
                (SELECT COUNT(DISTINCT image_id) FROM face_observations f
                    WHERE f.person_id=p.id AND f.assignment_state IN(1,2))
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
