using System.Globalization;
using System.Text.Json;

namespace PCasa.App.Services;

public sealed record ContactValue(string Prefix,string[] Parts);
public static class ContactProfile
{
    public static readonly string[] Groups={"ORG","TITLE","EMAIL","TEL","ADR","URL","BDAY","NOTE","PHOTO"};
    // Local biographical fields are not vCard groups and must never leak
    // into the server upload or be lost during synchronization.
    public static readonly string[] LocalOnlyGroups={"DEATHDATE"};
    public static ContactValue[] Get(IReadOnlyDictionary<string,ContactValue[]> values,string key)=>values.TryGetValue(key,out var v)?v:Array.Empty<ContactValue>();
    public static string Scalar(IReadOnlyDictionary<string,ContactValue[]> values,string key)=>Get(values,key).FirstOrDefault()?.Parts.FirstOrDefault()??"";
    public static void SetScalar(Dictionary<string,ContactValue[]> values,string key,string text)
    {
        if(string.IsNullOrWhiteSpace(text))values.Remove(key);
        else values[key]=new[]{new ContactValue(Get(values,key).FirstOrDefault()?.Prefix??key,new[]{text.Trim()})};
    }
    public static bool Equal(ContactValue[] a,ContactValue[] b)
        =>a.Length==b.Length&&a.Zip(b).All(p=>p.First.Prefix==p.Second.Prefix&&p.First.Parts.SequenceEqual(p.Second.Parts,StringComparer.Ordinal));
    public static bool Equal(IReadOnlyDictionary<string,ContactValue[]> a,IReadOnlyDictionary<string,ContactValue[]> b)
        =>Groups.Concat(LocalOnlyGroups).All(k=>Equal(Get(a,k),Get(b,k)));
    public static string? ExactGedcomDate(string value)
        =>DateTime.TryParseExact(value.Trim(),"d MMM yyyy",CultureInfo.InvariantCulture,DateTimeStyles.AllowWhiteSpaces,out var d)?d.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture):null;
    // Keep the source precision, including GEDCOM qualifiers, calendar
    // dates and ranges. An unknown day/month is not a full calendar date.
    public static string GenealogyDate(string value)=>ExactGedcomDate(value)??value.Trim();
    public static bool IsFullCalendarDate(string value)
        =>DateTime.TryParseExact(value,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out _);
    public static string NormalizeDate(string value)
    {
        if(DateTime.TryParseExact(value.Trim(),new[]{"yyyy-MM-dd","yyyyMMdd","d.M.yyyy","dd.MM.yyyy","d MMM yyyy"},CultureInfo.InvariantCulture,DateTimeStyles.None,out var d))
            return d.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
        return value.Trim();
    }
    // Per-property three-way merge. Never discard concurrent edits; only
    // conflicting groups are held back, unrelated groups still synchronize.
    public sealed record MergeResult(Dictionary<string,ContactValue[]> Local,Dictionary<string,ContactValue[]> Upload,string[] Conflicts);
    public static MergeResult Merge(IReadOnlyDictionary<string,ContactValue[]> local,IReadOnlyDictionary<string,ContactValue[]> baseline,
        IReadOnlyDictionary<string,ContactValue[]> remote,bool initial,bool localRebase=false)
    {
        var next=new Dictionary<string,ContactValue[]>();var upload=new Dictionary<string,ContactValue[]>();var conflicts=new List<string>();
        foreach(var key in localRebase?Groups.Concat(LocalOnlyGroups):Groups)
        {
            var l=Get(local,key);var b=Get(baseline,key);var r=Get(remote,key);
            ContactValue[] chosen;
            // A local genealogy expression is not an ordinary vCard BDAY.
            // Retain it independently and never replace/delete a remote
            // birthday with an approximate date or invented day. An
            // independently changed remote value remains a conflict.
            if(!localRebase&&key=="BDAY"&&l.Length>0&&!IsFullCalendarDate(Scalar(local,key)))
            {
                next[key]=l;
                if(r.Length>0&&!Equal(l,r)&&(initial||!Equal(r,b)))conflicts.Add(key);
                continue;
            }
            if(initial)
            {
                // Initial link never overwrites populated remote data. A
                // local-only value fills a missing remote field.
                chosen=r.Length>0?r:l;
                if(r.Length==0&&l.Length>0)upload[key]=l;
                if(l.Length>0&&r.Length>0&&!Equal(l,r)){chosen=l;conflicts.Add(key);}
            }
            else if(Equal(l,r))chosen=r;
            else if(Equal(l,b))chosen=r;
            else if(Equal(r,b)){chosen=l;upload[key]=l;}
            else {chosen=l;conflicts.Add(key);}
            if(chosen.Length>0)next[key]=chosen;
        }
        if(!localRebase)
            foreach(var key in LocalOnlyGroups)
                if(local.TryGetValue(key,out var value))next[key]=value;
        return new(next,upload,conflicts.ToArray());
    }
    // A type edit must preserve the property group, VALUE, PREF and
    // unrelated TYPE tokens (including custom labels).
    private static string[] TypeParts(string prefix)=>prefix.Split(';').Skip(1)
        .Where(p=>p.StartsWith("TYPE=",StringComparison.OrdinalIgnoreCase))
        .SelectMany(p=>p[5..].Trim('"').Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries)).ToArray();
    private static bool IsKind(string type)=>type.Equals("HOME",StringComparison.OrdinalIgnoreCase)||
        type.Equals("WORK",StringComparison.OrdinalIgnoreCase)||type.Equals("CELL",StringComparison.OrdinalIgnoreCase)||
        type.Equals("MOBILE",StringComparison.OrdinalIgnoreCase);
    public static string ContactKind(string prefix)
    {
        var kinds=TypeParts(prefix).Concat(prefix.Split(';').Skip(1).Where(IsKind)).Select(x=>x.ToUpperInvariant()).ToArray();
        if(kinds.Contains("CELL")||kinds.Contains("MOBILE"))return "CELL";
        if(kinds.Contains("HOME"))return "HOME";
        return kinds.Contains("WORK")?"WORK":"";
    }
    public static string ChangeContactKind(string prefix,string kind)
    {
        var parts=prefix.Split(';');
        var result=new List<string>{parts[0]};
        var types=TypeParts(prefix).Where(x=>!IsKind(x)).ToList();
        if(kind.Length>0)types.Add(kind);
        result.AddRange(parts.Skip(1).Where(p=>!p.StartsWith("TYPE=",StringComparison.OrdinalIgnoreCase)&&!IsKind(p)));
        if(types.Count>0)result.Add("TYPE="+string.Join(",",types));
        return string.Join(";",result);
    }
    // Server normalization may reorder properties or TYPE parameters.
    // Compare the actual value/classification multiset, not prefix spelling.
    public static bool SameClassifications(ContactValue[] requested,ContactValue[] returned)
    {
        if(requested.Length!=returned.Length)return false;
        var remaining=returned.ToList();
        foreach(var item in requested)
        {
            var index=remaining.FindIndex(x=>ContactKind(x.Prefix)==ContactKind(item.Prefix)&&
                x.Parts.SequenceEqual(item.Parts,StringComparer.Ordinal));
            if(index<0)return false;
            remaining.RemoveAt(index);
        }
        return true;
    }
    // Keep distinct names as an explicit per-contact receipt. If either
    // side changes, do not silently propagate the change to the other.
    public static bool SeparateNamesNeedReview(string local,string remote,string acceptedLocal,string acceptedRemote)
        =>local!=remote&&(local!=acceptedLocal||remote!=acceptedRemote);

    public sealed record NameReceipt(string LocalName,string RemoteName,bool KeepDistinctNames);
    public static NameReceipt ResolveName(string desiredLocal,string serverName,bool keepBoth)
        // Choosing the local name must leave a pending local change even
        // when the local name had not changed since the previous sync.
        =>new(keepBoth?desiredLocal:serverName,serverName,keepBoth&&desiredLocal!=serverName);

    public static string GedcomReceipt(string local,string genealogy)=>JsonSerializer.Serialize(new[]{local,genealogy});
}
