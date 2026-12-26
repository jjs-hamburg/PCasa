using System.Text.Json;

namespace PCasa.App.Services;

// Dublin Core Relation remains a normal XMP list; only PCasa URNs are owned here.
internal static class PortableMediaRelations
{
    internal const string Prefix="urn:pcasa:";
    internal const string Panorama=Prefix+"panorama";
    internal static string[] Values(string json)
    {
        if(!json.Contains("XMP-dc:Relation",StringComparison.Ordinal))return [];
        try
        {
            using var doc=JsonDocument.Parse(json);
            var obj=doc.RootElement;
            if(obj.ValueKind==JsonValueKind.Array && obj.GetArrayLength()>0)obj=obj[0];
            if(obj.ValueKind!=JsonValueKind.Object || !obj.TryGetProperty("XMP-dc:Relation",out var field))return [];
            return field.ValueKind==JsonValueKind.Array
                ?field.EnumerateArray().Where(x=>x.ValueKind==JsonValueKind.String).Select(x=>x.GetString()!).ToArray()
                :field.ValueKind==JsonValueKind.String?[field.GetString()!]:[];
        }
        catch(JsonException){return [];}
    }
    internal static string? Identity(IEnumerable<string> values)
    {
        var ids=values.Where(x=>x.StartsWith(Prefix+"asset:",StringComparison.Ordinal))
            .Select(x=>x[(Prefix.Length+6)..]).Where(x=>Guid.TryParseExact(x,"N",out _))
            .Select(x=>Guid.Parse(x).ToString("N")).Distinct().ToArray();
        return ids.Length==1?"uuid:"+ids[0]:null;
    }
    internal static string Asset(string identity)=>Prefix+"asset:"+identity[5..];
    internal static string NewIdentity()=>"uuid:"+Guid.NewGuid().ToString("N");
    internal static string? HashIdentity(string? hash)=>hash is {Length:64} && hash.All(Uri.IsHexDigit)
        ?"sha256:"+hash.ToUpperInvariant():null;
    internal static bool ValidKey(string key)=>key.StartsWith("uuid:",StringComparison.Ordinal)
        ?Guid.TryParseExact(key[5..],"N",out _)
        :key.StartsWith("sha256:",StringComparison.Ordinal)&&HashIdentity(key[7..]) is not null;
    internal static string Relation(string key,bool panorama)=>Prefix+(panorama?"panorama:":"raw:")+key;
    internal static IEnumerable<(string Key,bool Panorama)> Sources(IEnumerable<string> values)
    {
        foreach(var value in values)
        {
            var pan=value.StartsWith(Prefix+"panorama:",StringComparison.Ordinal);
            var raw=value.StartsWith(Prefix+"raw:",StringComparison.Ordinal);
            if(!pan&&!raw)continue;
            var key=value[(Prefix.Length+(pan?9:4))..];
            if(!ValidKey(key))continue;
            yield return (key.StartsWith("uuid:",StringComparison.Ordinal)
                ?"uuid:"+Guid.Parse(key[5..]).ToString("N"):HashIdentity(key[7..])!,pan);
        }
    }
}
