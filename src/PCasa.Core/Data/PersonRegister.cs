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
    public void SetLink(long id,Link link,CancellationToken token=default)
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

    public Details? Read(long id,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        using var db=database.OpenConnection();
        using var tx=db.BeginTransaction(deferred:true);
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            SELECT p.tag,p.given_name,p.family_name,
                (SELECT COUNT(DISTINCT image_id) FROM face_observations f
                    WHERE f.person_id=p.id AND f.assignment_state!=3 AND NOT EXISTS(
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
        var tagged=TaggedImageIds(db,tx,tag,token).Count;
        cmd.CommandText="SELECT provider,source_key,external_id FROM face_external_links WHERE person_id=$id ORDER BY provider,source_key,external_id";
        var links=new List<Link>();
        using(var rows=cmd.ExecuteReader())
            while(rows.Read()){token.ThrowIfCancellationRequested();links.Add(new(rows.GetString(0),rows.GetString(1),rows.GetString(2)));}
        tx.Commit();
        return new(id,tag,given,family,tagged,recognized,confirmed,links);
    }
}
