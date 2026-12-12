using Microsoft.Data.Sqlite;

namespace PCasa.App.Data;

// Classifies existing ordinary keywords. Does not read/write image files,
// change their keyword projection, or delete a named recognition identity.
public sealed class PersonTagOperations(LocalDatabase database)
{
    public IReadOnlySet<string> ReadTags()
    {
        using var db=database.OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT p.tag FROM face_people p WHERE p.tag_key IS NOT NULL
            AND NOT EXISTS(SELECT 1 FROM face_person_tag_opt_out o WHERE o.person_id=p.id);
            """;
        using var rows=cmd.ExecuteReader();
        var result=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while(rows.Read())result.Add(rows.GetString(0));
        return result;
    }

    public void Set(string tag,bool enabled)
    {
        using var admission=database.EnterCatalogWrite(manual:true);
        using var db=database.OpenConnection();
        using var tx=db.BeginTransaction();
        Set(db,tx,tag,enabled);
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT id FROM face_people WHERE tag_key=$key";
        cmd.Parameters.AddWithValue("$key",tag.Trim().ToUpperInvariant());
        var id=cmd.ExecuteScalar();
        tx.Commit();
        admission.Dispose();
        if(id is long person)database.NotifyFaceMembershipCommitted(new[]{person});
    }

    internal static void Set(SqliteConnection db,SqliteTransaction tx,string tag,bool enabled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        tag=tag.Trim();
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.Parameters.AddWithValue("$key",tag.ToUpperInvariant());
        cmd.Parameters.AddWithValue("$tag",tag);
        if(enabled)
        {
            cmd.CommandText="""
                INSERT INTO face_people(tag_key,tag) VALUES($key,$tag)
                    ON CONFLICT(tag_key) DO NOTHING;
                DELETE FROM face_person_tag_opt_out WHERE person_id=
                    (SELECT id FROM face_people WHERE tag_key=$key);
                """;
        }
        else
        {
            cmd.CommandText="""
                INSERT OR IGNORE INTO face_person_tag_opt_out(person_id)
                    SELECT id FROM face_people WHERE tag_key=$key;
                """;
        }
        cmd.ExecuteNonQuery();
    }
}
