using PCasa.App.Data;

namespace PCasa.App.Data;

// Favorites are catalog-only, keyed by stable image identity, never paths.
public sealed class FavoriteRepository(LocalDatabase database)
{
    public HashSet<long> ReadIds()
    {
        using var c=database.OpenConnection();
        using var cmd=c.CreateCommand();
        cmd.CommandText="SELECT image_id FROM image_favorites";
        using var reader=cmd.ExecuteReader();
        var ids=new HashSet<long>();
        while(reader.Read())ids.Add(reader.GetInt64(0));
        return ids;
    }

    public void Set(IEnumerable<long> ids,bool favorite)
    {
        using var gate=database.EnterCatalogWrite(manual:true);
        using var c=database.OpenConnection();
        using var tx=c.BeginTransaction();
        using var cmd=c.CreateCommand();
        cmd.Transaction=tx;
        // A catalog entry might disappear while the gesture is queued.
        // Never create a dangling favorite for a deleted image.
        cmd.CommandText=favorite
            ?"INSERT OR IGNORE INTO image_favorites(image_id) SELECT id FROM images WHERE id=$id"
            :"DELETE FROM image_favorites WHERE image_id=$id";
        var id=cmd.Parameters.Add("$id",Microsoft.Data.Sqlite.SqliteType.Integer);
        foreach(long value in ids.Distinct())
        {id.Value=value;cmd.ExecuteNonQuery();}
        tx.Commit();
    }
}
