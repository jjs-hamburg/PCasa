using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PCasa.App.Services;

// MWG region areas are normalized centre coordinates on the stored (not
// EXIF-oriented) picture. Catalog observations are upright left/top boxes.
// No detector data, embeddings or rejected/ignored observations enter XMP.
public static class XmpFaceRegions
{
    public const string Tag = "XMP-mwg-rs:RegionInfo";
    public const string HistoryTag = "XMP-xmpMM:History";
    private const string ArchivePrefix = "PCasa unverified MWG RegionInfo (base64 JSON): ";
    private const string Owner = "PCasa confirmed face";
    public sealed record Region(string Name,double X,double Y,double Width,double Height);
    public sealed record Change(long ImageId,byte[] PixelFingerprint,Region[] Removed,Region[] Added);
    public sealed record Recipe(Change[] Changes);

    public static bool SupportsPath(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".gif";

    public static bool Same(Region a,Region b) =>
        string.Equals(a.Name,b.Name,StringComparison.Ordinal)&&SameBox(a,b);
    internal static bool SameBox(Region a,Region b) =>
        Math.Abs(a.X-b.X)<.000001&&Math.Abs(a.Y-b.Y)<.000001&&
        Math.Abs(a.Width-b.Width)<.000001&&Math.Abs(a.Height-b.Height)<.000001;

    private static bool Valid(Region r) => !string.IsNullOrWhiteSpace(r.Name)&&
        !r.Name.Contains('\r')&&!r.Name.Contains('\n')&&
        double.IsFinite(r.X)&&double.IsFinite(r.Y)&&double.IsFinite(r.Width)&&double.IsFinite(r.Height)&&
        r.X>=-.000001&&r.Y>=-.000001&&r.Width>0&&r.Height>0&&
        r.X+r.Width<=1.000001&&r.Y+r.Height<=1.000001;

    // EXIF orientations 5 through 8 swap axes. The inverse of 6 is 8;
    // all other operations are involutions. Transform all rectangle corners.
    public static Region Orient(Region r,int orientation,bool toStored=false)
    {
        if(toStored)orientation=orientation switch{6=>8,8=>6,_=>orientation};
        (double X,double Y) Point(double x,double y)=>orientation switch
        {
            1=>(x,y),2=>(1-x,y),3=>(1-x,1-y),4=>(x,1-y),
            5=>(y,x),6=>(1-y,x),7=>(1-y,1-x),8=>(y,1-x),
            _=>throw new InvalidDataException("Invalid EXIF orientation.")
        };
        var a=Point(r.X,r.Y);var b=Point(r.X+r.Width,r.Y+r.Height);
        static double Clamp(double x)=>Math.Clamp(x,0,1);
        double x=Clamp(Math.Min(a.X,b.X)),y=Clamp(Math.Min(a.Y,b.Y));
        return r with {X=x,Y=y,Width=Clamp(Math.Max(a.X,b.X))-x,Height=Clamp(Math.Max(a.Y,b.Y))-y};
    }

    private static string? Scalar(JsonNode? n) => n is JsonValue v?
        v.TryGetValue<string>(out var text)?text:v.ToJsonString():null;
    private static double Number(JsonNode? n) =>
        double.TryParse(Scalar(n),NumberStyles.Float,CultureInfo.InvariantCulture,out var d)&&double.IsFinite(d)
            ?d:double.NaN;
    private static int Orientation(JsonObject obj)
    {
        if(obj["IFD0:Orientation"] is null)return 1;
        double n=Number(obj["IFD0:Orientation"]);
        // The pixel decoder (ExifOrientation.Read/Apply) and native
        // orientation writer already treat absent/undefined EXIF values
        // as no transform. Use the same stored coordinate space; a bad
        // flag must not prevent a verified pixel edit from being saved.
        return n>=1&&n<=8&&n==Math.Truncate(n)?(int)n:1;
    }

    private static (int Width,int Height) Dimensions(JsonObject obj)
    {
        // Only native container dimensions, never thumbnail/EXIF dimensions.
        foreach(string group in new[]{"File","PNG","GIF"})
        {
            double w=Number(obj[group+":ImageWidth"]),h=Number(obj[group+":ImageHeight"]);
            if(w>0&&h>0&&w<=int.MaxValue&&h<=int.MaxValue&&w==Math.Truncate(w)&&h==Math.Truncate(h))
                return ((int)w,(int)h);
        }
        throw new InvalidDataException("Unknown stored image dimensions.");
    }

    private static JsonObject Object(string json)=>JsonNode.Parse(json) as JsonObject??
        throw new InvalidDataException("Invalid EXIF record.");

    private static Region? Decode(JsonNode? node)
    {
        if(node is not JsonObject item||Scalar(item["Type"])!="Face"||
            item["Area"] is not JsonObject area||Scalar(area["Unit"])!="normalized")return null;
        // A rotated region is not the axis-aligned rectangle of our viewer.
        if(item["Rotation"] is not null&&Number(item["Rotation"])!=0)return null;
        var name=Scalar(item["Name"]);
        var w=Number(area["W"]);var h=Number(area["H"]);
        var r=new Region(name??"",Number(area["X"])-w/2,Number(area["Y"])-h/2,w,h);
        return Valid(r)?r:null;
    }

    private static bool DimensionsMatch(JsonObject obj,JsonObject info)
    {
        var (w,h)=Dimensions(obj);
        return info["AppliedToDimensions"] is JsonObject dims&&Scalar(dims["Unit"])=="pixel"&&
            Number(dims["W"])==w&&Number(dims["H"])==h;
    }

    private static void CheckDimensions(JsonObject obj,JsonObject info)
    {
        if(!DimensionsMatch(obj,info))
            throw new InvalidDataException("XMP region dimensions do not match the stored picture.");
    }

    public static bool HasMismatchedDimensions(string json)
    {
        var obj=Object(json);
        return obj[Tag] is JsonObject info&&!DimensionsMatch(obj,info);
    }

    // A stale coordinate space cannot be repaired by scaling or relabeling
    // dimensions. Preserve its complete original structure in the XMP edit
    // history, and publish only independently verified current-pixel regions.
    // The archive is non-active data, so it cannot become a false face import
    // even if the cropped output happens to match the old AppliedToDimensions.
    public sealed record PreparedRegions(JsonObject? Regions,JsonArray? History);
    public static PreparedRegions PrepareTransform(string json,ImageGeometry geometry,int width,int height,
        IReadOnlyList<Region>? verifiedConfirmed=null)
    {
        var obj=Object(json);
        if(obj[Tag] is not JsonObject info||DimensionsMatch(obj,info))
            return new(Transform(json,geometry,width,height,verifiedConfirmed),null);
        var history=ArchiveInvalidRegions(obj);
        return new(Transform(obj.ToJsonString(),geometry,width,height,verifiedConfirmed),history);
    }

    // An external render has no reliable coordinate transform. Preserve
    // the original region structure as history, never as active rectangles.
    public static PreparedRegions PrepareUnmapped(string json)
    {
        var obj=Object(json);
        return new(null,obj[Tag] is null?null:ArchiveInvalidRegions(obj));
    }

    public static PreparedRegions PrepareApply(string json,IReadOnlyList<Region> removed,IReadOnlyList<Region> verifiedAdded)
    {
        var obj=Object(json);
        if(obj[Tag] is not JsonObject info||DimensionsMatch(obj,info))
            return new(Apply(json,removed,verifiedAdded),null);
        var history=ArchiveInvalidRegions(obj);
        return new(Apply(obj.ToJsonString(),[],verifiedAdded),history);
    }

    private static JsonArray ArchiveInvalidRegions(JsonObject obj)
    {
        var original=obj[Tag]!.DeepClone();
        var history=obj[HistoryTag] switch
        {
            null=>new JsonArray(),
            JsonArray existing=>existing.DeepClone().AsArray(),
            _=>throw new InvalidDataException("Unsupported XMP edit history.")
        };
        var parameters=ArchivePrefix+Convert.ToBase64String(Encoding.UTF8.GetBytes(original.ToJsonString()));
        history.Add(new JsonObject{["Action"]="edited",["SoftwareAgent"]="PCasa",["Parameters"]=parameters});
        obj.Remove(Tag);
        return history;
    }

    public static string HistoryCommand(JsonArray history)=>"-"+HistoryTag+"="+Serialize(history);
    public static JsonNode? HistoryStructure(string json)=>Object(json)[HistoryTag]?.DeepClone();
    public static JsonNode? ArchivedRegion(JsonNode? historyEntry)
    {
        if(historyEntry is not JsonObject entry||Scalar(entry["SoftwareAgent"])!="PCasa"||
            Scalar(entry["Parameters"]) is not string parameters||!parameters.StartsWith(ArchivePrefix,StringComparison.Ordinal))return null;
        return JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(parameters[ArchivePrefix.Length..])));
    }

    public static Region[] Read(string? json)
    {
        if(string.IsNullOrEmpty(json))return [];
        try
        {
            var obj=Object(json);
            if(obj[Tag] is not JsonObject info||info["RegionList"] is not JsonArray list)return [];
            CheckDimensions(obj,info);
            int orientation=Orientation(obj);
            return list.Select(Decode).Where(x=>x is not null).Select(x=>Orient(x!,orientation)).ToArray();
        }
        catch(Exception ex) when(ex is JsonException or InvalidDataException or InvalidOperationException)
        {return [];} // unsupported external regions are kept, but never guessed
    }

    private static string Real(double value)=>Math.Round(value,9).ToString("0.#########",CultureInfo.InvariantCulture);
    private static JsonObject Encode(Region r) => new()
    {
        ["Name"]=r.Name,["Type"]="Face",["Description"]=Owner,
        ["Area"]=new JsonObject{["Unit"]="normalized",["X"]=Real(r.X+r.Width/2),
            ["Y"]=Real(r.Y+r.Height/2),["W"]=Real(r.Width),["H"]=Real(r.Height)}
    };

    // Return the entire desired structure, preserving all other existing
    // regions and fields. Only exact, PCasa-owned confirmed regions can be
    // removed by a later explicit correction. No full-catalog overwrite.
    public static JsonObject? Apply(string json,IReadOnlyList<Region> removed,IReadOnlyList<Region> added)
    {
        var obj=Object(json);
        var original=obj[Tag];
        if(original is not null&&original is not JsonObject)
            throw new InvalidDataException("Unsupported XMP region structure.");
        if(original is null&&added.Count==0)return null;
        int orientation=Orientation(obj);
        var info=original?.DeepClone().AsObject();
        if(info is null)
        {
            var (w,h)=Dimensions(obj);
            info=new JsonObject{["AppliedToDimensions"]=new JsonObject{
                ["W"]=w.ToString(CultureInfo.InvariantCulture),["H"]=h.ToString(CultureInfo.InvariantCulture),["Unit"]="pixel"},
                ["RegionList"]=new JsonArray()};
        }
        CheckDimensions(obj,info);
        if(info["RegionList"] is not JsonArray list)
            throw new InvalidDataException("Unsupported XMP region list.");
        foreach(var r in removed)
        {
            if(!Valid(r))throw new InvalidDataException("Invalid removed face region.");
            var stored=Orient(r,orientation,true);
            for(int i=list.Count-1;i>=0;i--)
                if(list[i] is JsonObject e&&Scalar(e["Description"])==Owner&&Decode(e) is { } known&&Same(known,stored))
                    list.RemoveAt(i);
        }
        foreach(var r in added)
        {
            if(!Valid(r))throw new InvalidDataException("Invalid confirmed face region.");
            var stored=Orient(r,orientation,true);
            if(list.Any(n=>Decode(n) is { } existing&&Same(existing,stored)))continue;
            // Do not silently rename a third-party face on the same area.
            if(list.Any(n=>Decode(n) is { } existing&&SameBox(existing,stored)))
                throw new InvalidDataException("Conflicting existing XMP face region.");
            list.Add(Encode(stored));
        }
        return list.Count==0&&info.Count==2?null:info;
    }

    // Geometry belongs to the actual pixel recipe, not to thumbnail sizes or
    // nominal percentages. Keep all other region fields (including external
    // owners and non-face regions) intact when their normalized rectangle is
    // understood. An unknown shape blocks publication rather than corrupting it.
    public static JsonObject? Transform(string json,ImageGeometry geometry,int width,int height,
        IReadOnlyList<Region>? confirmed=null)
    {
        var obj=Object(json);
        var info=confirmed is {Count:>0}?Apply(json,[],confirmed):obj[Tag]?.DeepClone().AsObject();
        if(info is null)return null;
        CheckDimensions(obj,info);
        int orientation=Orientation(obj);
        if(info["RegionList"] is not JsonArray list)throw new InvalidDataException("Unsupported XMP region list.");
        if(geometry.Unknown)throw new InvalidDataException("Cannot transform XMP regions through unknown external image geometry.");
        for(int i=list.Count-1;i>=0;i--)
        {
            if(list[i] is not JsonObject item||item["Area"] is not JsonObject area||Scalar(area["Unit"])!="normalized"||
                item["Rotation"] is not null&&Number(item["Rotation"])!=0)
                throw new InvalidDataException("Unsupported XMP region geometry.");
            double w=Number(area["W"]),h=Number(area["H"]);
            var old=new Region("geometry",Number(area["X"])-w/2,Number(area["Y"])-h/2,w,h);
            if(!Valid(old))throw new InvalidDataException("Invalid XMP region bounds.");
            var mapped=geometry.Map(Orient(old,orientation));
            if(mapped is null){list.RemoveAt(i);continue;}
            area["X"]=Real(mapped.X+mapped.Width/2);area["Y"]=Real(mapped.Y+mapped.Height/2);
            area["W"]=Real(mapped.Width);area["H"]=Real(mapped.Height);
        }
        if(list.Count==0&&info.Count==2)return null;
        var dims=info["AppliedToDimensions"]!.AsObject();
        dims["W"]=width.ToString(CultureInfo.InvariantCulture);dims["H"]=height.ToString(CultureInfo.InvariantCulture);
        return info;
    }

    public static JsonNode? Structure(string json)=>Object(json)[Tag]?.DeepClone();

    // ExifTool's structured assignment syntax; its pipe escape is required
    // for commas, braces, brackets, pipe and leading whitespace.
    public static string Command(JsonObject? regionInfo)=>"-"+Tag+"="+
        (regionInfo is null?"":Serialize(regionInfo));
    private static string Serialize(JsonNode? node)=>node switch
    {
        JsonObject obj=>"{"+string.Join(",",obj.Select(x=>Escape(x.Key)+"="+Serialize(x.Value)))+"}",
        JsonArray array=>"["+string.Join(",",array.Select(Serialize))+"]",
        JsonValue value=>Escape(Scalar(value)??throw new InvalidDataException("Invalid structured XMP scalar.")),
        _=>throw new InvalidDataException("Unsupported null structured XMP field.")
    };
    private static string Escape(string value)
    {
        if(value.Contains('\r')||value.Contains('\n'))throw new InvalidDataException("Line break in structured XMP.");
        var result=new StringBuilder();
        for(int i=0;i<value.Length;i++)
        {
            char c=value[i];
            if(c is '|' or ',' or '{' or '}' or '[' or ']' or '='||i==0&&char.IsWhiteSpace(c))result.Append('|');
            result.Append(c);
        }
        return result.ToString();
    }

    // JSONQ keeps numeric-looking names exact. Only known numeric fields
    // may round to an equivalent numeric representation on native readback.
    // Report the structural path, never the person's name or metadata value.
    public static string? Difference(JsonNode? expected,JsonNode? actual,string path="RegionInfo",string? field=null)
    {
        if(Equivalent(expected,actual,field))return null;
        if(expected is JsonObject a&&actual is JsonObject b)
        {
            foreach(var key in a.Select(p=>p.Key).Union(b.Select(p=>p.Key)))
            {
                if(!a.ContainsKey(key)||!b.ContainsKey(key))return path+"."+key+" (missing or unexpected field)";
                if(Difference(a[key],b[key],path+"."+key,key) is { } difference)return difference;
            }
        }
        if(expected is JsonArray aa&&actual is JsonArray ba)
        {
            if(aa.Count!=ba.Count)return path+" (count "+aa.Count+" / "+ba.Count+")";
            for(int i=0;i<aa.Count;i++)
                if(Difference(aa[i],ba[i],path+"["+i+"]",field) is { } difference)return difference;
        }
        return path+" (value or type differs)";
    }

    public static bool Equivalent(JsonNode? a,JsonNode? b,string? field=null)
    {
        if(a is null||b is null)return a is null&&b is null;
        if(a is JsonObject ao&&b is JsonObject bo)
            return ao.Count==bo.Count&&ao.All(p=>bo.ContainsKey(p.Key)&&Equivalent(p.Value,bo[p.Key],p.Key));
        if(a is JsonArray aa&&b is JsonArray ba)
            return aa.Count==ba.Count&&aa.Zip(ba).All(p=>Equivalent(p.First,p.Second,field));
        if(a is not JsonValue||b is not JsonValue)return false;
        if(field is "X" or "Y" or "W" or "H" or "D" or "Rotation")
        {
            var x=Number(a);var y=Number(b);
            if(double.IsFinite(x)&&double.IsFinite(y))return Math.Abs(x-y)<.0000001;
        }
        return string.Equals(Scalar(a),Scalar(b),StringComparison.Ordinal);
    }
}
