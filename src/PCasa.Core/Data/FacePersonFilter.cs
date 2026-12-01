using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace PCasa.App.Data;

// Directory and membership queries for the gallery's ONE filter pipeline.
// Membership never joins image_tags and never loads embeddings or originals.
public sealed class FacePersonFilter(LocalDatabase database)
{
    public sealed record Tile(long PersonId,string? Tag,string DisplayName,
        long ImageId,double X,double Y,double Width,double Height,long ImageCount,
        long FaceId=0,FaceAssignmentState State=FaceAssignmentState.Automatic);
    public const int PageSize=48;

    private static string Name(string? tag,string? given,string? family,bool byFamily)
    {
        if(tag is null)return "";
        var first=given?.Trim()??"";
        var last=family?.Trim()??"";
        if(first.Length==0&&last.Length==0)return tag;
        return byFamily
            ? last.Length==0?first:first.Length==0?last:last+", "+first
            : string.Join(" ",new[]{first,last}.Where(x=>x.Length>0));
    }

    private static string Letter(string? tag,string? given,string? family,bool byFamily)
    {
        if(tag is null)return "?";
        var name=Name(tag,given,family,byFamily).Trim().Normalize(NormalizationForm.FormD);
        foreach(var c in name)
        {
            if(CharUnicodeInfo.GetUnicodeCategory(c)==UnicodeCategory.NonSpacingMark)continue;
            var upper=char.ToUpperInvariant(c);
            if(upper is >= 'A' and <= 'Z')return upper.ToString();
            if(upper=='ẞ'||c=='ß')return "S";
            return "#";
        }
        return "#";
    }

    private static void Configure(SqliteConnection db)
    {
        db.CreateFunction<string?,string?,string?,long,string>("face_filter_letter",
            (tag,given,family,sort)=>Letter(tag,given,family,sort!=0),isDeterministic:true);
        db.CreateFunction<string?,string?,string?,long,string>("face_filter_name",
            (tag,given,family,sort)=>Name(tag,given,family,sort!=0),isDeterministic:true);
        db.CreateCollation("face_filter_order",(a,b)=>
            StringComparer.CurrentCultureIgnoreCase.Compare(a,b));
    }

    private const string VisibleFace = """
        f.assignment_state!=3 AND NOT EXISTS(
            SELECT 1 FROM face_reanalysis r WHERE r.image_id=f.image_id)
        """;
    private const string VisiblePerson = """
        EXISTS(SELECT 1 FROM face_observations f WHERE f.person_id=p.id AND
        """+" "+VisibleFace+")";

    private const string PendingPerson = "p.tag_key IS NOT NULL AND EXISTS(SELECT 1 FROM face_observations f WHERE f.person_id=p.id AND f.assignment_state=0 AND NOT EXISTS(SELECT 1 FROM face_reanalysis r WHERE r.image_id=f.image_id))";
    private const string RegisterPerson = "(p.tag_key IS NULL OR NOT EXISTS(SELECT 1 FROM face_person_tag_opt_out o WHERE o.person_id=p.id))";

    public IReadOnlyDictionary<string,int> Letters(bool byFamily,CancellationToken token=default,
        bool includeRegisteredWithoutFaces=false,bool registryOnly=false,bool pendingOnly=false,bool ignoredPeopleOnly=false)
    {
        token.ThrowIfCancellationRequested();
        using var db=database.OpenConnection();
        Configure(db);
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT face_filter_letter(p.tag,p.given_name,p.family_name,$sort), COUNT(*) FROM face_people p WHERE "+
            "("+VisiblePerson+" OR ($include=1 AND p.tag_key IS NOT NULL))"+
            " AND ($registry=0 OR $ignored=1 OR "+RegisterPerson+") AND ($pending=0 OR ("+PendingPerson+")) AND $ignored=EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=p.id) GROUP BY 1";
        cmd.Parameters.AddWithValue("$registry",registryOnly?1:0);
        cmd.Parameters.AddWithValue("$pending",pendingOnly?1:0);
        cmd.Parameters.AddWithValue("$ignored",ignoredPeopleOnly?1:0);
        cmd.Parameters.AddWithValue("$include",includeRegisteredWithoutFaces?1:0);
        cmd.Parameters.AddWithValue("$sort",byFamily?1:0);
        using var rows=cmd.ExecuteReader();
        var result=new Dictionary<string,int>(StringComparer.Ordinal);
        while(rows.Read())
        {
            token.ThrowIfCancellationRequested();
            result.Add(rows.GetString(0),rows.GetInt32(1));
        }
        return result;
    }

    public IReadOnlyList<Tile> Page(string letter,bool byFamily,int offset,CancellationToken token=default,
        bool includeRegisteredWithoutFaces=false,bool registryOnly=false,bool pendingOnly=false,bool ignoredPeopleOnly=false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        token.ThrowIfCancellationRequested();
        using var db=database.OpenConnection();
        Configure(db);
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            WITH page AS (
                SELECT p.id,p.tag,face_filter_name(p.tag,p.given_name,p.family_name,$sort) AS display
                FROM face_people p
                WHERE face_filter_letter(p.tag,p.given_name,p.family_name,$sort)=$letter AND
            """+" ("+VisiblePerson+" OR ($include=1 AND p.tag_key IS NOT NULL))"+"""
            
                AND ($registry=0 OR $ignored=1 OR (p.tag_key IS NULL OR NOT EXISTS(
                    SELECT 1 FROM face_person_tag_opt_out o WHERE o.person_id=p.id)))
                AND ($pending=0 OR (p.tag_key IS NOT NULL AND EXISTS(SELECT 1 FROM face_observations f WHERE f.person_id=p.id AND f.assignment_state=0 AND NOT EXISTS(SELECT 1 FROM face_reanalysis r WHERE r.image_id=f.image_id))))
                AND $ignored=EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=p.id)
                ORDER BY display COLLATE face_filter_order,p.id
                LIMIT $limit OFFSET $offset
            )
            SELECT p.id,p.tag,p.display,COALESCE(f.image_id,0),COALESCE(f.x,0),COALESCE(f.y,0),
                COALESCE(f.width,0),COALESCE(f.height,0),
                   (SELECT COUNT(DISTINCT g.image_id) FROM face_observations g
                    WHERE g.person_id=p.id AND g.assignment_state!=3 AND ($pending=0 OR g.assignment_state=0) AND NOT EXISTS(
                        SELECT 1 FROM face_reanalysis r WHERE r.image_id=g.image_id)),
                COALESCE(f.id,0),COALESCE(f.assignment_state,0)
            FROM page p LEFT JOIN face_observations f ON f.id=(
                SELECT f.id FROM face_observations f WHERE f.person_id=p.id AND ($pending=0 OR f.assignment_state=0) AND
            """+" "+VisibleFace+"""
            
                ORDER BY (f.assignment_state IN (1,2)) DESC,f.detection_score DESC,f.id LIMIT 1)
            ORDER BY p.display COLLATE face_filter_order,p.id
            """;
        cmd.Parameters.AddWithValue("$sort",byFamily?1:0);
        cmd.Parameters.AddWithValue("$include",includeRegisteredWithoutFaces?1:0);
        cmd.Parameters.AddWithValue("$registry",registryOnly?1:0);
        cmd.Parameters.AddWithValue("$pending",pendingOnly?1:0);
        cmd.Parameters.AddWithValue("$ignored",ignoredPeopleOnly?1:0);
        cmd.Parameters.AddWithValue("$letter",letter);
        cmd.Parameters.AddWithValue("$limit",PageSize);
        cmd.Parameters.AddWithValue("$offset",offset);
        var result=new List<Tile>();
        using var rows=cmd.ExecuteReader();
        while(rows.Read())
        {
            token.ThrowIfCancellationRequested();
            result.Add(new(rows.GetInt64(0),rows.IsDBNull(1)?null:rows.GetString(1),
                rows.GetString(2),rows.GetInt64(3),rows.GetDouble(4),rows.GetDouble(5),
                rows.GetDouble(6),rows.GetDouble(7),rows.GetInt64(8),rows.GetInt64(9),(FaceAssignmentState)rows.GetInt32(10)));
        }
        return result;
    }

    // One bound JSON parameter avoids SQLite's host parameter limit for
    // large selections. UNION semantics: an image appears only once.
    public HashSet<long> ImageIds(IReadOnlyCollection<long> people,CancellationToken token=default,bool pendingOnly=false,bool ignoredPeopleOnly=false)
    {
        token.ThrowIfCancellationRequested();
        if(people.Count==0)return new();
        using var db=database.OpenConnection();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT DISTINCT f.image_id FROM json_each($people) p
            JOIN face_observations f ON f.person_id=p.value WHERE
            $ignored=EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=f.person_id) AND
            ($pending=0 OR f.assignment_state=0) AND
            """+" "+VisibleFace;
        cmd.Parameters.AddWithValue("$people",JsonSerializer.Serialize(people));
        cmd.Parameters.AddWithValue("$pending",pendingOnly?1:0);
        cmd.Parameters.AddWithValue("$ignored",ignoredPeopleOnly?1:0);
        using var rows=cmd.ExecuteReader();
        var result=new HashSet<long>();
        while(rows.Read())
        {
            token.ThrowIfCancellationRequested();
            result.Add(rows.GetInt64(0));
        }
        return result;
    }
}
