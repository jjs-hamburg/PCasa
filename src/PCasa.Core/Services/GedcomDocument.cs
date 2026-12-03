using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PCasa.App.Services;

// Read-only GEDCOM 5.5.1/7 projection. No referenced media or external
// documents are opened. Dates retain the original GEDCOM expression.
public sealed class GedcomDocument
{
    public sealed record Name(string Display,string Given,string Family,string Nickname);
    public sealed record Event(string Date,string Place);
    public sealed record Person(string Xref,string ExternalId,IReadOnlyList<Name> Names,Event Birth,Event Death)
    {
        public string Display=>Names.FirstOrDefault()?.Display??Xref;
    }
    public sealed record Relation(string Role,Person Person,Event? Marriage=null);
    public sealed record Match(Person Person,int Score);
    private sealed record Family(string[] Parents,string[] Children,Event Marriage);
    private sealed class Node(string tag,string value,string? xref)
    {
        public string Tag=tag,Value=value;
        public string? Xref=xref;
        public List<Node> Children=new();
        public Node? First(string name)=>Children.FirstOrDefault(n=>n.Tag==name);
        public string Get(string name)=>First(name)?.Value??"";
    }
    private readonly Dictionary<string,Person> _byXref;
    private readonly Dictionary<string,Person> _byIdentity;
    private readonly Dictionary<string,List<Family>> _families=new(StringComparer.Ordinal);
    public string Version{get;}
    public IReadOnlyList<Person> People{get;}
    private GedcomDocument(string version,IReadOnlyList<Person> people,IEnumerable<Family> families)
    {
        Version=version;People=people;
        _byXref=people.ToDictionary(p=>p.Xref,StringComparer.Ordinal);
        // Ambiguous persistent identifiers are deliberately not linkable.
        _byIdentity=people.GroupBy(p=>p.ExternalId,StringComparer.Ordinal)
            .Where(g=>g.Count()==1).ToDictionary(g=>g.Key,g=>g.Single(),StringComparer.Ordinal);
        foreach(var f in families)
            foreach(var id in f.Parents.Concat(f.Children).Distinct(StringComparer.Ordinal))
            {
                if(!_families.TryGetValue(id,out var list))_families[id]=list=new();
                list.Add(f);
            }
    }

    public Person? Find(string externalId)=>_byIdentity.GetValueOrDefault(externalId);

    public sealed record FamilyView(bool ParentFamily,IReadOnlyList<Person> Parents,IReadOnlyList<Person> Children,Event Marriage);
    public IReadOnlyList<FamilyView> ImmediateFamilies(Person person)
    {
        if(!_families.TryGetValue(person.Xref,out var families))return Array.Empty<FamilyView>();
        Person[] Resolve(IEnumerable<string> ids)=>ids.Distinct().Where(_byXref.ContainsKey).Select(id=>_byXref[id]).ToArray();
        return families.Select(f=>new FamilyView(f.Children.Contains(person.Xref,StringComparer.Ordinal),
            Resolve(f.Parents),Resolve(f.Children),f.Marriage)).ToArray();
    }

    public IReadOnlyList<Relation> Relations(Person person)
    {
        var result=new List<Relation>();
        if(!_families.TryGetValue(person.Xref,out var families))return result;
        foreach(var family in families)
        {
            void Add(IEnumerable<string> ids,string role,Event? marriage=null)
            {
                foreach(var id in ids)
                    if(id!=person.Xref&&_byXref.TryGetValue(id,out var related))
                        result.Add(new(role,related,marriage));
            }
            if(family.Children.Contains(person.Xref,StringComparer.Ordinal))
            {
                Add(family.Parents,"parent");
                Add(family.Children,"sibling");
            }
            if(family.Parents.Contains(person.Xref,StringComparer.Ordinal))
            {
                Add(family.Parents,"partner",family.Marriage);
                Add(family.Children,"child");
            }
        }
        return result.Distinct().OrderBy(r=>r.Role,StringComparer.Ordinal)
            .ThenBy(r=>r.Person.Display,StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    // Prefer a stable UID/_UID when present. Xrefs alone are not stable
    // across exports; bind a fallback to the identity evidence as well.
    private static string Identity(Node node,IReadOnlyList<Name> names,Event birth,Event death)
    {
        var uid=node.Get("UID");
        if(uid.Length==0)uid=node.Get("_UID");
        if(uid.Length>0)return "uid:"+uid.Trim();
        var evidence=JsonSerializer.Serialize(new[]{node.Xref??"",names.FirstOrDefault()?.Display??"",
            birth.Date,birth.Place,death.Date});
        return "xref:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(evidence)));
    }

    public static GedcomDocument ReadFile(string path,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(stream.Length>128L*1024*1024)throw new InvalidDataException("GEDCOM file exceeds 128 MB.");
        // BOM-aware UTF-8/UTF-16; unsupported legacy encodings fail explicitly.
        using var reader=new StreamReader(stream,new UTF8Encoding(false,true),true);
        return Read(reader,token);
    }

    public static GedcomDocument Read(TextReader reader,CancellationToken token=default)
    {
        var roots=new List<Node>();var stack=new List<Node>();
        int lines=0;
        while(reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            if(++lines>2_000_000||line.Length>1_000_000)throw new InvalidDataException("GEDCOM limit exceeded.");
            if(string.IsNullOrWhiteSpace(line))continue;
            line=line.TrimStart('\uFEFF');
            int split=line.IndexOf(' ');
            if(split<=0||!int.TryParse(line.AsSpan(0,split),NumberStyles.None,CultureInfo.InvariantCulture,out int level)
                ||level<0||level>99||level>stack.Count)
                throw new FormatException("Invalid GEDCOM level at line "+lines);
            var rest=line[(split+1)..].TrimStart();
            int end=rest.IndexOf(' ');
            string first=end<0?rest:rest[..end];
            rest=end<0?"":rest[(end+1)..];
            string? xref=null;
            if(first.Length>=2&&first.StartsWith('@')&&first.EndsWith('@'))
            {
                xref=first;
                rest=rest.TrimStart();end=rest.IndexOf(' ');
                first=end<0?rest:rest[..end];rest=end<0?"":rest[(end+1)..];
            }
            if(first.Length==0)throw new FormatException("Missing GEDCOM tag.");
            if(stack.Count>level)stack.RemoveRange(level,stack.Count-level);
            var node=new Node(first,rest,xref);
            if(level==0)roots.Add(node);else stack[^1].Children.Add(node);
            stack.Add(node);
        }
        if(roots.FirstOrDefault()?.Tag!="HEAD"||roots.LastOrDefault()?.Tag!="TRLR")
            throw new FormatException("Incomplete GEDCOM document.");
        var header=roots[0];
        var version=header.First("GEDC")?.Get("VERS")??"";
        if(version!="5.5.1"&&!version.StartsWith("7.",StringComparison.Ordinal))
            throw new FormatException("Supported GEDCOM versions: 5.5.1 and 7.");
        var charset=header.Get("CHAR");
        if(charset.Length>0&&charset is not ("UTF-8" or "UNICODE" or "ASCII"))
            throw new FormatException("Unsupported GEDCOM character encoding: "+charset);
        static Event GetEvent(Node n,string tag)
        {
            var e=n.First(tag);
            return new(e?.Get("DATE")??"",e?.Get("PLAC")??"");
        }
        static Name ParseName(Node n)
        {
            var value=n.Value;int slash=value.IndexOf('/');
            int last=slash>=0?value.IndexOf('/',slash+1):-1;
            var given=n.Get("GIVN");var family=n.Get("SURN");
            if(given.Length==0)given=(slash>=0?value[..slash]:value).Trim();
            if(family.Length==0&&last>slash)family=value[(slash+1)..last].Trim();
            var display=value.Replace("/","").Trim();
            if(display.Length==0)display=(given+" "+family).Trim();
            return new(display,given,family,n.Get("NICK"));
        }
        var people=new List<Person>();var families=new List<Family>();
        foreach(var node in roots)
        {
            token.ThrowIfCancellationRequested();
            if(node.Tag=="INDI"&&node.Xref is { } id)
            {
                var names=node.Children.Where(n=>n.Tag=="NAME").Select(ParseName).ToArray();
                var birth=GetEvent(node,"BIRT");var death=GetEvent(node,"DEAT");
                people.Add(new(id,Identity(node,names,birth,death),names,birth,death));
            }
            else if(node.Tag=="FAM")
                families.Add(new(node.Children.Where(n=>n.Tag is "HUSB" or "WIFE").Select(n=>n.Value.Trim()).ToArray(),
                    node.Children.Where(n=>n.Tag=="CHIL").Select(n=>n.Value.Trim()).ToArray(),GetEvent(node,"MARR")));
        }
        return new(version,people,families);
    }

    private static string[] Words(string value)
    {
        var result=new StringBuilder();
        foreach(var c in value.Normalize(NormalizationForm.FormD))
        {
            if(CharUnicodeInfo.GetUnicodeCategory(c)==UnicodeCategory.NonSpacingMark)continue;
            if(c=='ß'||c=='ẞ'){result.Append("SS");continue;}
            result.Append(char.IsLetterOrDigit(c)?char.ToUpperInvariant(c):' ');
        }
        return result.ToString().Split(' ',StringSplitOptions.RemoveEmptyEntries);
    }

    private static bool ContainsAll(string[] actual,string[] desired)=>
        desired.Length>0&&desired.All(d=>actual.Contains(d,StringComparer.Ordinal));

    public IReadOnlyList<Match> Suggest(string tag,string? given,string? family,CancellationToken token=default)
    {
        var qGiven=Words(given??"");var qFamily=Words(family??"");var qTag=Words(tag);
        var results=new List<Match>();
        foreach(var person in People)
        {
            token.ThrowIfCancellationRequested();
            int score=0;
            foreach(var name in person.Names)
            {
                var first=Words(name.Given);var last=Words(name.Family);
                var nick=Words(name.Nickname);var full=Words(name.Display);
                int candidate=0;
                if(qTag.Length>0&&full.SequenceEqual(qTag))candidate=100;
                if(qGiven.Length>0&&qFamily.Length>0&&ContainsAll(last,qFamily))
                {
                    if(first.SequenceEqual(qGiven)&&last.SequenceEqual(qFamily))candidate=Math.Max(candidate,100);
                    else if(ContainsAll(first,qGiven))candidate=Math.Max(candidate,first.FirstOrDefault()==qGiven[0]?92:85);
                    else if(ContainsAll(nick,qGiven))candidate=Math.Max(candidate,88);
                }
                // Unstructured PCasa tag: match every word against a
                // single name, requiring a surname token for high ranking.
                if(ContainsAll(full.Concat(nick).ToArray(),qTag)&&qTag.Any(w=>last.Contains(w)))
                    candidate=Math.Max(candidate,qTag.Length>1?82:55);
                else if(qTag.Length>0&&qTag.Any(w=>first.Contains(w)||last.Contains(w)||nick.Contains(w)))
                    candidate=Math.Max(candidate,35);
                // German transliteration variants are weaker evidence, never
                // exact matches (Mueller/Müller, Schroeder/Schröder).
                static string Variant(string word)=>word.Replace("AE","A",StringComparison.Ordinal)
                    .Replace("OE","O",StringComparison.Ordinal).Replace("UE","U",StringComparison.Ordinal);
                var variantFirst=first.Select(Variant).ToArray();
                var variantLast=last.Select(Variant).ToArray();
                var variantTag=qTag.Select(Variant).ToArray();
                if(ContainsAll(variantLast,qFamily.Select(Variant).ToArray())&&
                    ContainsAll(variantFirst.Concat(nick.Select(Variant)).ToArray(),qGiven.Select(Variant).ToArray()))
                    candidate=Math.Max(candidate,75);
                if(variantTag.Length>1&&ContainsAll(full.Concat(nick).Select(Variant).ToArray(),variantTag)&&
                    variantTag.Any(w=>variantLast.Contains(w)))
                    candidate=Math.Max(candidate,70);
                score=Math.Max(score,candidate);
            }
            if(score>0&&Find(person.ExternalId)==person)results.Add(new(person,score));
        }
        return results.OrderByDescending(m=>m.Score).ThenBy(m=>m.Person.Display,StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(m=>m.Person.Birth.Date,StringComparer.Ordinal).ToArray();
    }
}
