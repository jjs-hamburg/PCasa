using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PCasa.App.Services;

namespace PCasa.App.Data;

// Directory and membership queries for the gallery's ONE filter pipeline.
// Recognition and classified ordinary tags share one person identity.
 // All membership reads use the local catalog, never embeddings or originals.
public sealed class FacePersonFilter(LocalDatabase database)
{
    public sealed record Tile(long PersonId,string? Tag,string DisplayName,
        long ImageId,double X,double Y,double Width,double Height,long ImageCount,
        long FaceId=0,FaceAssignmentState State=FaceAssignmentState.Automatic,string? PreviewRevision=null);
    public const int PageSize=48;

    private static string Name(string? tag,string? given,string? family,bool byFamily)
    {
        if(tag is null)return "";
        if(!byFamily)return tag;
        var (first,last)=PersonName.PartsForTag(tag,given,family);
        return last.Length==0?first:first.Length==0?last:last+", "+first;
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

    public string? LetterForPerson(long personId,bool byFamily,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        using var db=database.OpenConnection();Configure(db);using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT face_filter_letter(tag,given_name,family_name,$sort) FROM face_people WHERE id=$id AND tag_key IS NOT NULL";
        cmd.Parameters.AddWithValue("$id",personId);cmd.Parameters.AddWithValue("$sort",byFamily?1:0);
        return cmd.ExecuteScalar() as string;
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
        f.assignment_state!=3
        """;
    private const string VisiblePerson = """
        EXISTS(SELECT 1 FROM face_observations f WHERE f.person_id=p.id AND
        """+" "+VisibleFace+" AND (p.tag_key IS NULL OR $pending=1 OR f.assignment_state IN(1,2)))";

    private const string PendingPerson = "p.tag_key IS NOT NULL AND EXISTS(SELECT 1 FROM face_observations f WHERE f.person_id=p.id AND f.assignment_state=0)";
    private const string ClassifiedTag = "p.tag_key IS NOT NULL AND NOT EXISTS(SELECT 1 FROM face_person_tag_opt_out o WHERE o.person_id=p.id)";
    private const string RegisterPerson = "(p.tag_key IS NULL OR NOT EXISTS(SELECT 1 FROM face_person_tag_opt_out o WHERE o.person_id=p.id))";

    public IReadOnlyDictionary<string,int> Letters(bool byFamily,CancellationToken token=default,
        bool includeRegisteredWithoutFaces=false,bool registryOnly=false,bool pendingOnly=false,bool ignoredPeopleOnly=false,bool reviewQueue=false)
    {
        token.ThrowIfCancellationRequested();
        using var db=database.OpenConnection();
        Configure(db);
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT face_filter_letter(p.tag,p.given_name,p.family_name,$sort), COUNT(*) FROM face_people p WHERE "+
            "("+VisiblePerson+" OR ($include=1 AND "+ClassifiedTag+"))"+
            " AND (($registry=0 AND $include=0) OR $ignored=1 OR "+RegisterPerson+") AND ($pending=0 OR ("+PendingPerson+")) AND ($ignored=EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=p.id) OR ($include=1 AND $ignored=0 AND $pending=0 AND "+ClassifiedTag+")) GROUP BY 1";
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
        rows.Close();
        if(reviewQueue&&!ignoredPeopleOnly)
        {
            using var pending=db.CreateCommand();
            pending.CommandText="SELECT COUNT(*) FROM face_people p WHERE "+PendingPerson+
                " AND NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=p.id)";
            var count=Convert.ToInt32(pending.ExecuteScalar());
            if(count>0)result["?"]=result.GetValueOrDefault("?")+count;
        }
        return result;
    }

    public IReadOnlyList<Tile> Page(string letter,bool byFamily,int offset,CancellationToken token=default,
        bool includeRegisteredWithoutFaces=false,bool registryOnly=false,bool pendingOnly=false,bool ignoredPeopleOnly=false,bool reviewQueue=false,int limit=PageSize,string reviewSort="Default",bool descending=true)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        if(reviewQueue&&letter=="?"&&!ignoredPeopleOnly)
            return ReviewPage(offset,token,limit,reviewSort,descending);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        token.ThrowIfCancellationRequested();
        using var db=database.OpenConnection();
        Configure(db);
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            WITH page AS (
                SELECT p.id,p.tag,face_filter_name(p.tag,p.given_name,p.family_name,$sort) AS display
                FROM face_people p
                WHERE (($letter='*' AND p.tag_key IS NOT NULL AND NOT EXISTS(SELECT 1 FROM face_person_tag_opt_out o WHERE o.person_id=p.id)) OR face_filter_letter(p.tag,p.given_name,p.family_name,$sort)=$letter) AND
            """+" ("+VisiblePerson+" OR ($include=1 AND "+ClassifiedTag+"))"+"""
            
                AND (($registry=0 AND $include=0) OR $ignored=1 OR (p.tag_key IS NULL OR NOT EXISTS(
                    SELECT 1 FROM face_person_tag_opt_out o WHERE o.person_id=p.id)))
                AND ($pending=0 OR (p.tag_key IS NOT NULL AND EXISTS(SELECT 1 FROM face_observations f WHERE f.person_id=p.id AND f.assignment_state=0)))
                AND ($ignored=EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=p.id) OR ($include=1 AND $ignored=0 AND $pending=0 AND p.tag_key IS NOT NULL AND NOT EXISTS(SELECT 1 FROM face_person_tag_opt_out o WHERE o.person_id=p.id)))
                ORDER BY display COLLATE face_filter_order,p.id
                LIMIT $limit OFFSET $offset
            )
            SELECT p.id,p.tag,p.display,COALESCE(f.image_id,0),COALESCE(f.x,0),COALESCE(f.y,0),
                COALESCE(f.width,0),COALESCE(f.height,0),
                   (SELECT COUNT(DISTINCT g.image_id) FROM face_observations g
                    WHERE g.person_id=p.id AND g.assignment_state!=3 AND (($pending=1 AND g.assignment_state=0) OR ($pending=0 AND (p.tag IS NULL OR g.assignment_state IN(1,2))))),
                COALESCE(f.id,0),COALESCE(f.assignment_state,0),
                (SELECT hex(a.pixel_fingerprint) FROM face_analysis a WHERE a.image_id=f.image_id)
            FROM page p LEFT JOIN face_observations f ON f.id=(
                SELECT f.id FROM face_observations f WHERE f.person_id=p.id AND (($pending=1 AND f.assignment_state=0) OR ($pending=0 AND (p.tag IS NULL OR f.assignment_state IN(1,2)))) AND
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
        cmd.Parameters.AddWithValue("$limit",limit);
        cmd.Parameters.AddWithValue("$offset",offset);
        var result=new List<Tile>();
        using var rows=cmd.ExecuteReader();
        while(rows.Read())
        {
            token.ThrowIfCancellationRequested();
            result.Add(new(rows.GetInt64(0),rows.IsDBNull(1)?null:rows.GetString(1),
                rows.GetString(2),rows.GetInt64(3),rows.GetDouble(4),rows.GetDouble(5),
                rows.GetDouble(6),rows.GetDouble(7),rows.GetInt64(8),rows.GetInt64(9),(FaceAssignmentState)rows.GetInt32(10),
                rows.IsDBNull(11)?null:rows.GetString(11)));
        }
        // Counts in the normal and ignored-person directory refer to the
        // union of exact tags and face memberships, not a sum of duplicates.
        rows.Close();
        if(includeRegisteredWithoutFaces&&!pendingOnly&&result.Count>0)
        {
            var tagged=ReadTaggedMembership(db,result.Select(x=>x.PersonId).ToArray(),ignoredPeopleOnly,token,!ignoredPeopleOnly);
            for(int i=0;i<result.Count;i++)
                if(result[i].Tag is not null)
                    result[i]=result[i] with {ImageCount=tagged.TryGetValue(result[i].PersonId,out var ids)?ids.Count:0};
        }
        return result;
    }

    // The question-mark work queue contains both unnamed identities and
    // pending suggestions for named identities. Known name rows remain
    // available for ordinary filtering, but review never includes tag-only photos.
    private IReadOnlyList<Tile> ReviewPage(int offset,CancellationToken token,int limit,string sort,bool descending)
    {
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            WITH grouped AS (
                SELECT p.id,p.tag,p.tag_key,COUNT(*) AS face_count,MAX(f.id) AS latest_face
                FROM face_people p JOIN face_observations f ON f.person_id=p.id
                WHERE NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=p.id)
                    AND (p.tag_key IS NULL OR f.assignment_state=0) AND
            """+" "+VisibleFace+"""
                GROUP BY p.id,p.tag,p.tag_key
            ), page AS (
                SELECT * FROM grouped p
                ORDER BY $order LIMIT $limit OFFSET $offset
            )
            SELECT p.id,p.tag,COALESCE(p.tag,''),f.image_id,f.x,f.y,f.width,f.height,
                p.face_count,f.id,f.assignment_state,
                (SELECT hex(a.pixel_fingerprint) FROM face_analysis a WHERE a.image_id=f.image_id)
            FROM page p JOIN face_observations f ON f.id=(
                SELECT f.id FROM face_observations f WHERE f.person_id=p.id
                    AND (p.tag_key IS NULL OR f.assignment_state=0) AND
            """+" "+VisibleFace+"""
                ORDER BY f.detection_score DESC,f.id LIMIT 1)
            ORDER BY $order
            """;
        // AUTOINCREMENT observation IDs represent insertion order, not
        // image capture time or a later metadata-only update.
        string direction=descending?" DESC":" ASC";
        string order=sort switch
        {
            "Count"=>"p.face_count"+direction+",p.id",
            "Recent"=>"p.latest_face"+direction+",p.id",
            _=>"(p.tag_key IS NULL),p.id"
        };
        cmd.CommandText=cmd.CommandText.Replace("$order",order,StringComparison.Ordinal);
        cmd.Parameters.AddWithValue("$limit",limit);cmd.Parameters.AddWithValue("$offset",offset);
        var result=new List<Tile>();using var rows=cmd.ExecuteReader();
        while(rows.Read())
        {
            token.ThrowIfCancellationRequested();
            result.Add(new(rows.GetInt64(0),rows.IsDBNull(1)?null:rows.GetString(1),
                rows.GetString(2),rows.GetInt64(3),rows.GetDouble(4),rows.GetDouble(5),
                rows.GetDouble(6),rows.GetDouble(7),rows.GetInt64(8),rows.GetInt64(9),(FaceAssignmentState)rows.GetInt32(10),
                rows.IsDBNull(11)?null:rows.GetString(11)));
        }
        return result;
    }

    public IReadOnlyDictionary<long,long> ReviewCounts(IReadOnlyCollection<long> people,CancellationToken token=default)
    {
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT f.person_id,COUNT(*) FROM json_each($people) j
            JOIN face_people p ON p.id=j.value JOIN face_observations f ON f.person_id=p.id
            WHERE (p.tag_key IS NULL OR f.assignment_state=0)
              AND NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=p.id)
              AND
            """+" "+VisibleFace+" GROUP BY f.person_id";
        cmd.Parameters.AddWithValue("$people",JsonSerializer.Serialize(people.Distinct()));
        using var rows=cmd.ExecuteReader();var result=new Dictionary<long,long>();
        while(rows.Read()){token.ThrowIfCancellationRequested();result[rows.GetInt64(0)]=rows.GetInt64(1);}
        return result;
    }

    public sealed record Bounds(double X,double Y,double Width,double Height,bool ShowInGallery=true)
    {
        public long FaceId {get;init;}
    }

    public Bounds[] ConfirmedBounds(long imageId,string tag,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT e.exif_json FROM image_exif e JOIN images i ON i.id=e.image_id
            WHERE e.image_id=$id AND e.source_file_size=i.file_size AND e.source_modified_utc_ticks=i.modified_utc_ticks
            """;
        cmd.Parameters.AddWithValue("$id",imageId);
        var portable=XmpFaceRegions.Read(cmd.ExecuteScalar() as string)
            .Where(x=>string.Equals(x.Name,tag,StringComparison.OrdinalIgnoreCase)).ToArray();
        // Embedded coordinates are authoritative after an EXIF orientation
        // change or catalog rebuild. Do not draw stale detector rectangles
        // alongside the already-confirmed portable projection.
        if(portable.Length>0)return DistinctPersonBounds(portable.Select(x=>new Bounds(x.X,x.Y,x.Width,x.Height)));
        cmd.Parameters.Clear();
        cmd.CommandText="""
            SELECT f.x,f.y,f.width,f.height FROM face_observations f
            JOIN face_people p ON p.id=f.person_id
            WHERE f.image_id=$id AND p.tag_key=$key AND f.assignment_state IN(1,2)
            ORDER BY f.id
            """;
        cmd.Parameters.AddWithValue("$id",imageId);
        cmd.Parameters.AddWithValue("$key",tag.Trim().ToUpperInvariant());
        using var rows=cmd.ExecuteReader();
        var result=new List<Bounds>();
        while(rows.Read())
        {token.ThrowIfCancellationRequested();result.Add(new(rows.GetDouble(0),rows.GetDouble(1),rows.GetDouble(2),rows.GetDouble(3)));}
        return DistinctPersonBounds(result);
    }

    internal static Bounds[] DistinctPersonBounds(IEnumerable<Bounds> values)
    {
        // A legacy MWG region and a later confirmed detector region can
        // describe the same face at different sizes. Keep the tighter box
        // only for near-coincident, substantially overlapping observations.
        var result=new List<Bounds>();
        foreach(var box in values.OrderBy(b=>b.Width*b.Height))
        {
            bool SameFace(Bounds other)
            {
                double intersection=Math.Max(0,Math.Min(box.X+box.Width,other.X+other.Width)-Math.Max(box.X,other.X))*
                    Math.Max(0,Math.Min(box.Y+box.Height,other.Y+other.Height)-Math.Max(box.Y,other.Y));
                double area=box.Width*box.Height,otherArea=other.Width*other.Height;
                if(area<=0||otherArea<=0)return false;
                return intersection/(area+otherArea-intersection)>=.75||
                    (intersection/Math.Min(area,otherArea)>=.9&&Math.Abs(box.X+box.Width/2-other.X-other.Width/2)<=Math.Min(box.Width,other.Width)*.25&&
                     Math.Abs(box.Y+box.Height/2-other.Y-other.Height/2)<=Math.Min(box.Height,other.Height)*.25);
            }
            if(!result.Any(SameFace))result.Add(box);
        }
        return result.ToArray();
    }

    public IReadOnlyDictionary<long,Bounds[]> ReviewBounds(IReadOnlyCollection<long> people,CancellationToken token=default)
    {
        if(people.Count==0)return new Dictionary<long,Bounds[]>();
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT f.image_id,f.x,f.y,f.width,f.height,
                EXISTS(SELECT 1 FROM face_observations g WHERE g.image_id=f.image_id AND g.id!=f.id AND g.assignment_state!=3)
            FROM json_each($people) j JOIN face_observations f ON f.person_id=j.value
            JOIN face_people p ON p.id=f.person_id
            WHERE (p.tag_key IS NULL OR f.assignment_state=0)
              AND NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=p.id)
              AND
            """+" "+VisibleFace;
        cmd.Parameters.AddWithValue("$people",JsonSerializer.Serialize(people));
        using var rows=cmd.ExecuteReader();
        var result=new Dictionary<long,List<Bounds>>();
        while(rows.Read())
        {
            token.ThrowIfCancellationRequested();long image=rows.GetInt64(0);
            if(!result.TryGetValue(image,out var list))result[image]=list=new();
            list.Add(new(rows.GetDouble(1),rows.GetDouble(2),rows.GetDouble(3),rows.GetDouble(4),rows.GetInt64(5)!=0));
        }
        return result.ToDictionary(p=>p.Key,p=>p.Value.ToArray());
    }

    // One predicate for gallery discovery and the selected-photo review.
    // Unknown groups are not registered people. A rejected face can have
    // state Corrected but still belong to an unnamed group.
    internal static string GalleryFacePredicate(string filter)
    {
        const string notIgnored="NOT EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=f.person_id)";
        const string named="EXISTS(SELECT 1 FROM face_people p WHERE p.id=f.person_id AND p.tag_key IS NOT NULL)";
        return filter switch
        {
            "FacesUnknown"=>VisibleFace+" AND "+notIgnored+" AND NOT "+named,
            "FacesPending"=>VisibleFace+" AND "+notIgnored+" AND f.assignment_state=0 AND "+named,
            "FacesIgnored"=>"(f.assignment_state=3 OR NOT "+notIgnored+")",
            "Faces"=>VisibleFace+" AND "+notIgnored,
            _=>throw new ArgumentOutOfRangeException(nameof(filter))
        };
    }

    public HashSet<long> ImagesWithFaces(CancellationToken token=default,string filter="Faces")
    {
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT DISTINCT f.image_id FROM face_observations f WHERE "+GalleryFacePredicate(filter);
        using var rows=cmd.ExecuteReader();var ids=new HashSet<long>();
        while(rows.Read()){token.ThrowIfCancellationRequested();ids.Add(rows.GetInt64(0));}
        return ids;
    }

    public HashSet<long> AnalyzedImages(CancellationToken token=default)
    {
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT a.image_id FROM face_analysis a";
        using var rows=cmd.ExecuteReader();var ids=new HashSet<long>();
        while(rows.Read()){token.ThrowIfCancellationRequested();ids.Add(rows.GetInt64(0));}
        return ids;
    }

    // The folder sidebar mirrors the selected identities, including ones
    // whose row is not materialized in the virtualized register.
    public IReadOnlyList<Tile> SelectedTiles(IReadOnlyCollection<long> people,bool byFamily,int tab,bool review,CancellationToken token=default)
    {
        if(people.Count==0)return Array.Empty<Tile>();
        var identities=new List<(long Id,string? Tag,string Name)>();
        using(var db=database.OpenConnection())using(var cmd=db.CreateCommand())
        {
            cmd.CommandText="SELECT p.id,p.tag,p.given_name,p.family_name FROM face_people p JOIN json_each($ids) j ON p.id=j.value";
            cmd.Parameters.AddWithValue("$ids",JsonSerializer.Serialize(people.Distinct()));
            using var rows=cmd.ExecuteReader();
            while(rows.Read())
            {
                token.ThrowIfCancellationRequested();
                string? At(int i)=>rows.IsDBNull(i)?null:rows.GetString(i);
                var tag=At(1);
                identities.Add((rows.GetInt64(0),tag,tag is null?"?":Name(tag,At(2),At(3),byFamily)));
            }
        }
        return identities.OrderBy(x=>x.Name,StringComparer.CurrentCultureIgnoreCase)
            .Select(x=>new Tile(x.Id,x.Tag,x.Name,0,0,0,0,0,
                ImageIds(new[]{x.Id},token,pendingOnly:tab==1,ignoredPeopleOnly:tab==2,
                    includePersonTags:true,reviewOnly:review,registryDirectory:!review).Count)).ToArray();
    }

    public IReadOnlyDictionary<long,string> Names(IReadOnlyCollection<long> people,CancellationToken token=default)
    {
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT p.id,COALESCE(p.tag,'?') FROM face_people p JOIN json_each($people) j ON p.id=j.value";
        cmd.Parameters.AddWithValue("$people",JsonSerializer.Serialize(people));
        using var rows=cmd.ExecuteReader();var result=new Dictionary<long,string>();
        while(rows.Read()){token.ThrowIfCancellationRequested();result[rows.GetInt64(0)]=rows.GetString(1);}
        return result;
    }

    // Exact tag comparison uses the same OrdinalIgnoreCase/trim/newline
    // semantics as the tag editor and PersonRegister. Scan the local tag
    // projection at most once for the requested page/selection, not once
    // per person. Restrict common names via the existing FTS index, then
    // verify the complete tag to reject prefixes and unrelated words.
    private static Dictionary<long,HashSet<long>> ReadTaggedMembership(
        SqliteConnection db,IReadOnlyCollection<long> people,bool ignored,CancellationToken token,bool includeIgnored=false)
    {
        var byTag=new Dictionary<string,long>(StringComparer.OrdinalIgnoreCase);
        using(var identities=db.CreateCommand())
        {
            identities.CommandText="""
                SELECT p.id,p.tag FROM face_people p JOIN json_each($people) j ON p.id=j.value
                WHERE
                """+" "+ClassifiedTag+
                " AND ($ignored=EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=p.id) OR $includeIgnored=1)";
            identities.Parameters.AddWithValue("$people",JsonSerializer.Serialize(people));
            identities.Parameters.AddWithValue("$ignored",ignored?1:0);
            identities.Parameters.AddWithValue("$includeIgnored",includeIgnored?1:0);
            using var rows=identities.ExecuteReader();
            while(rows.Read())
            {
                token.ThrowIfCancellationRequested();
                byTag[rows.GetString(1).Trim()]=rows.GetInt64(0);
            }
        }
        return PersonRegister.ReadExactTagMembership(db,null,byTag.Keys,token)
            .ToDictionary(pair=>byTag[pair.Key],pair=>pair.Value);
    }

    public HashSet<long> TaggedImages(IReadOnlyCollection<long> people,CancellationToken token=default)
    {
        using var db=database.OpenConnection();
        return ReadTaggedMembership(db,people,false,token,true).Values.SelectMany(x=>x).ToHashSet();
    }

    // One bound JSON parameter avoids SQLite's host parameter limit for
    // large selections. UNION semantics: an image appears only once.
    public HashSet<long> ImageIds(IReadOnlyCollection<long> people,CancellationToken token=default,bool pendingOnly=false,bool ignoredPeopleOnly=false,bool includePersonTags=false,bool reviewOnly=false,bool registryDirectory=false)
    {
        token.ThrowIfCancellationRequested();
        if(people.Count==0)return new();
        using var db=database.OpenConnection();
        if(includePersonTags&&!pendingOnly&&!reviewOnly&&!ignoredPeopleOnly)
            return ReadTaggedMembership(db,people,false,token,true).Values.SelectMany(x=>x).ToHashSet();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT DISTINCT f.image_id FROM json_each($people) p
            JOIN face_observations f ON f.person_id=p.value
            JOIN face_people identity ON identity.id=f.person_id WHERE
            ($ignored=EXISTS(SELECT 1 FROM face_ignored_people i WHERE i.person_id=f.person_id) OR
              ($directory=1 AND $ignored=0 AND $pending=0 AND $review=0 AND identity.tag_key IS NOT NULL AND
                NOT EXISTS(SELECT 1 FROM face_person_tag_opt_out o WHERE o.person_id=identity.id))) AND
            (($review=1 AND (identity.tag_key IS NULL OR f.assignment_state=0)) OR
             ($review=0 AND (($pending=1 AND identity.tag_key IS NOT NULL AND f.assignment_state=0) OR
                             ($pending=0 AND identity.tag_key IS NOT NULL AND f.assignment_state IN(1,2))))) AND
            """+" "+VisibleFace;
        cmd.Parameters.AddWithValue("$people",JsonSerializer.Serialize(people));
        cmd.Parameters.AddWithValue("$review",reviewOnly?1:0);
        cmd.Parameters.AddWithValue("$directory",registryDirectory?1:0);
        cmd.Parameters.AddWithValue("$pending",pendingOnly?1:0);
        cmd.Parameters.AddWithValue("$ignored",ignoredPeopleOnly?1:0);
        using var rows=cmd.ExecuteReader();
        var result=new HashSet<long>();
        while(rows.Read())
        {
            token.ThrowIfCancellationRequested();
            result.Add(rows.GetInt64(0));
        }
        rows.Close();
        if(includePersonTags&&!pendingOnly&&!reviewOnly)
            foreach(var ids in ReadTaggedMembership(db,people,ignoredPeopleOnly,token,registryDirectory&&!ignoredPeopleOnly).Values)
                result.UnionWith(ids);
        return result;
    }
}
