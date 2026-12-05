using System.Text;

namespace PCasa.App.Services;

// A deliberately small loss-preserving vCard 3/4 editor. Unknown fields,
// parameters, groups, photos, and folded lines are carried through verbatim.
// Only explicitly edited, supported properties are reconstructed.
public sealed class CardDavVCard
{
    private sealed record Line(string Raw,string Logical,string Name,string Prefix,string Value);
    public sealed record Field(int Index,string Name,string Label,string Value,bool Editable);
    private readonly List<Line> _lines;
    private readonly string _version;
    private CardDavVCard(List<Line> lines,string version){_lines=lines;_version=version;}

    public static CardDavVCard Parse(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var lines=new List<Line>();
        var physical=text.Replace("\r\n","\n").Replace('\r','\n').Split('\n');
        var logical=new List<(string Raw,string Text)>();
        foreach(var line in physical)
        {
            if(line.Length==0)continue;
            if(line[0] is ' ' or '\t')
            {
                if(logical.Count==0)throw new FormatException("Invalid vCard folding.");
                var previous=logical[^1];
                logical[^1]=(previous.Raw+"\r\n"+line,previous.Text+line[1..]);
            }
            else logical.Add((line,line));
        }
        foreach(var line in logical)
        {
            int colon=Separator(line.Text);
            if(colon<=0)throw new FormatException("Invalid vCard property.");
            var prefix=line.Text[..colon];
            var name=prefix.Split(';')[0].Split('.').Last().ToUpperInvariant();
            lines.Add(new(line.Raw,line.Text,name,prefix,line.Text[(colon+1)..]));
        }
        if(lines.Count<3||lines[0].Name!="BEGIN"||lines[0].Value.ToUpperInvariant()!="VCARD"||
            lines[^1].Name!="END"||lines[^1].Value.ToUpperInvariant()!="VCARD"||
            lines.Skip(1).SkipLast(1).Any(l=>l.Name is "BEGIN" or "END"))
            throw new FormatException("Expected a single vCard.");
        var version=lines.SingleOrDefault(l=>l.Name=="VERSION")?.Value;
        if(version is not ("3.0" or "4.0"))throw new FormatException("Unsupported vCard version.");
        return new(lines,version);
    }

    private static int Separator(string line)
    {
        bool quoted=false;
        for(int i=0;i<line.Length;i++)
        {
            if(line[i]=='"')quoted=!quoted;
            if(line[i]==':'&&!quoted)return i;
        }
        return -1;
    }

    private static string Unescape(string text)
    {
        var b=new StringBuilder();
        for(int i=0;i<text.Length;i++)
        {
            if(text[i]=='\\'&&i+1<text.Length)
            {
                var c=text[++i];
                if(c is 'n' or 'N')b.Append('\n');
                else if(c is '\\' or ',' or ';')b.Append(c);
                else {b.Append('\\');b.Append(c);}
            }
            else b.Append(text[i]);
        }
        return b.ToString();
    }

    private static string Escape(string text)=>text.Replace("\\","\\\\").Replace("\r\n","\n")
        .Replace('\r','\n').Replace("\n","\\n").Replace(";","\\;").Replace(",","\\,");

    private static bool ReadableCharset(Line l)
    {
        var charset=l.Prefix.Split(';').FirstOrDefault(p=>p.StartsWith("CHARSET=",StringComparison.OrdinalIgnoreCase));
        return charset is null||charset[8..].Trim('"').Equals("UTF-8",StringComparison.OrdinalIgnoreCase);
    }
    private static bool Plain(Line l)=>!l.Prefix.Contains("ENCODING=",StringComparison.OrdinalIgnoreCase)
        &&ReadableCharset(l)
        &&!l.Prefix.Contains("VALUE=URI",StringComparison.OrdinalIgnoreCase);

    public string? Uid=>_lines.FirstOrDefault(l=>l.Name=="UID") is { } uid?Unescape(uid.Value):null;
    public string DisplayName=>_lines.FirstOrDefault(l=>l.Name=="FN") is { } fn?Unescape(fn.Value):"";
    public IReadOnlyList<Field> Fields=>_lines.Select((l,i)=>(l,i))
        .Where(x=>x.l.Name is "FN" or "N" or "EMAIL" or "TEL" or "ORG" or "ADR" or "BDAY" or "NOTE")
        .Select(x=>new Field(x.i,x.l.Name,x.l.Prefix,Unescape(x.l.Value),
            Plain(x.l)&&(x.l.Name is "FN" or "EMAIL" or "NOTE" ||
                x.l.Name=="TEL"&&!x.l.Value.StartsWith("tel:",StringComparison.OrdinalIgnoreCase))))
        .ToArray();

    // Structured name is changed only via the family/given components,
    // preserving the raw additional names, prefix, suffix and parameters.
    private static List<string> Components(string text)
    {
        var parts=new List<string>();int start=0;
        for(int i=0;i<text.Length;i++)
        {
            if(text[i]=='\\'&&i+1<text.Length){i++;continue;}
            if(text[i]==';'){parts.Add(text[start..i]);start=i+1;}
        }
        parts.Add(text[start..]);return parts;
    }

    // Split the original escaped structure, not the already unescaped value.
    public string DisplayValue(Field field,string language)
    {
        if(field.Index<0||field.Index>=_lines.Count)return field.Value;
        var line=_lines[field.Index];
        if(!Plain(line))return field.Value;
        var parts=Components(line.Value).Select(Unescape).Select(x=>x.Trim()).ToArray();
        if(line.Name=="ADR")
        {
            string Part(int i)=>i<parts.Length?parts[i]:"";
            var country=Part(6);
            bool postalFirst=country.Equals("Germany",StringComparison.OrdinalIgnoreCase)||
                country.Equals("Deutschland",StringComparison.OrdinalIgnoreCase)||
                country.Equals("DE",StringComparison.OrdinalIgnoreCase)||
                country.Equals("Austria",StringComparison.OrdinalIgnoreCase)||
                country.Equals("Österreich",StringComparison.OrdinalIgnoreCase)||
                country.Equals("Switzerland",StringComparison.OrdinalIgnoreCase)||
                country.Equals("Schweiz",StringComparison.OrdinalIgnoreCase)||
                country.Equals("France",StringComparison.OrdinalIgnoreCase)||
                country.Equals("Portugal",StringComparison.OrdinalIgnoreCase)||
                country.Equals("Spain",StringComparison.OrdinalIgnoreCase)||
                country.Length==0&&language=="de";
            var postal=postalFirst
                ?string.Join(" ",new[]{Part(5),Part(3)}.Where(x=>x.Length>0))
                :string.Join(" ",new[]{Part(3),Part(4),Part(5)}.Where(x=>x.Length>0));
            return string.Join("\n",new[]{Part(0),Part(1),Part(2),postal,postalFirst?Part(4):"",country}.Where(x=>x.Length>0));
        }
        if(line.Name is "ORG" or "N")return string.Join("\n",parts.Where(x=>x.Length>0));
        return field.Value;
    }

    public (string Given,string Family)? NameParts
    {
        get
        {
            var n=_lines.FirstOrDefault(l=>l.Name=="N");
            if(n is null||!Plain(n))return null;
            var parts=Components(n.Value);
            return (parts.Count>1?Unescape(parts[1]):"",Unescape(parts[0]));
        }
    }

    private static string ProfileKey(string name)=>name switch {"X-BIRTHPLACE"=>"BIRTHPLACE","X-DEATHDATE"=>"DEATHDATE","X-DEATHPLACE"=>"DEATHPLACE",_=>name};
    private static bool UriValue(Line l)=>l.Name=="URL"||l.Prefix.Contains("VALUE=URI",StringComparison.OrdinalIgnoreCase)||l.Name=="TEL"&&l.Value.StartsWith("tel:",StringComparison.OrdinalIgnoreCase);
    private static bool ProfilePlain(Line l)=>Plain(l)||((l.Name is "TEL" or "URL")&&UriValue(l)&&!l.Prefix.Contains("ENCODING=",StringComparison.OrdinalIgnoreCase)&&ReadableCharset(l));
    // Import an explicitly provided full date of death as a local life
    // date. Do not invent exact dates or write this vendor-specific field.
    public string? DeathDate
    {
        get
        {
            var values=_lines.Where(l=>ProfileKey(l.Name)=="DEATHDATE"&&ProfilePlain(l))
                .Select(l=>ContactProfile.NormalizeDate(Unescape(l.Value))).Distinct().ToArray();
            return values.Length==1&&DateTime.TryParseExact(values[0],"yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.None,out _)
                ?values[0]:null;
        }
    }

    public Dictionary<string,ContactValue[]> ContactFields()
    {
        var result=_lines.Where(l=>l.Name!="PHOTO"&&ProfilePlain(l)&&ContactProfile.Groups.Contains(ProfileKey(l.Name),StringComparer.Ordinal))
            .GroupBy(l=>ProfileKey(l.Name),StringComparer.Ordinal)
            .ToDictionary(g=>g.Key,g=>g.Select(l=>new ContactValue(l.Prefix,
                l.Name is "ADR" or "ORG"?Components(l.Value).Select(Unescape).ToArray():
                new[]{l.Name is "BDAY" or "DEATHDATE" or "X-DEATHDATE"?ContactProfile.NormalizeDate(Unescape(l.Value)):Unescape(l.Value)})).ToArray(),StringComparer.Ordinal);
        var photos=_lines.Where(l=>l.Name=="PHOTO").Select(l=>ContactPhoto.FromVCard(l.Prefix,l.Value)).ToArray();
        if(photos.Length>0)result["PHOTO"]=photos;
        return result;
    }

    // Replace only explicitly changed groups. Unrecognized or encoded
    // fields and unrelated vCard parameters remain byte-for-byte intact.
    public string ApplyContactFields(IReadOnlyDictionary<string,ContactValue[]> changes,string? given=null,string? family=null)
    {
        var result=new List<string>();
        var written=new HashSet<string>(StringComparer.Ordinal);
        var labelChanges=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        static string Group(string prefix)
        {
            var property=prefix.Split(';')[0];var dot=property.LastIndexOf('.');
            return dot<0?"":property[..dot];
        }
        foreach(var key in changes.Keys.Where(k=>k is "TEL" or "EMAIL" or "ADR"))
        foreach(var value in changes[key])
        {
            var group=Group(value.Prefix);
            if(group.Length==0)continue;
            var previous=_lines.Where(l=>ProfileKey(l.Name)==key&&
                string.Equals(Group(l.Prefix),group,StringComparison.OrdinalIgnoreCase)).ToArray();
            if(previous.Length!=1)continue;
            var before=ContactProfile.ContactKind(previous[0].Prefix);
            var after=ContactProfile.ContactKind(value.Prefix);
            if(before!=after)labelChanges[group]=after;
        }
        bool hasN=false,hasFn=false;
        if(given is not null&&family is not null&&_lines.Any(l=>(l.Name is "N" or "FN")&&!Plain(l)))throw new InvalidOperationException("Unsupported encoded contact name.");
        void WriteGroup(string key)
        {
            if(!written.Add(key))return;
            if(key=="PHOTO")
            {
                foreach(var photo in changes[key])result.Add(Fold(ContactPhoto.WriteVCard(photo,_version)));
                return;
            }
            foreach(var value in changes[key])
            {
                var prefix=value.Prefix;
                var name=prefix.Split(';')[0].Split('.').Last().ToUpperInvariant();
                if(ProfileKey(name)!=key||prefix.Contains('\r')||prefix.Contains('\n')||Separator(prefix+":")!=prefix.Length)
                    throw new ArgumentException("Invalid contact field.");
                // vCard 3 needs the conventional X- extension names.
                if(_version=="3.0"&&prefix==key&&(key is "BIRTHPLACE" or "DEATHDATE" or "DEATHPLACE"))prefix="X-"+prefix;
                var scalar=value.Parts.FirstOrDefault()??"";
                bool uri=key=="URL"||prefix.Contains("VALUE=URI",StringComparison.OrdinalIgnoreCase)||key=="TEL"&&scalar.StartsWith("tel:",StringComparison.OrdinalIgnoreCase);
                if(uri&&(scalar.Contains('\r')||scalar.Contains('\n')))throw new ArgumentException("Invalid URI.");
                if(key=="TEL"&&_version=="4.0"&&!uri&&!prefix.Contains("VALUE=",StringComparison.OrdinalIgnoreCase))prefix+=";VALUE=text";
                var text=key is "ADR" or "ORG"?string.Join(";",value.Parts.Select(Escape)):uri?scalar:Escape(scalar);
                result.Add(Fold(prefix+":"+text));
            }
        }
        foreach(var line in _lines)
        {
            var key=ProfileKey(line.Name);
            if(line.Name=="X-ABLABEL"&&labelChanges.TryGetValue(Group(line.Prefix),out var kind))
            {
                var label=Unescape(line.Value);
                bool apple=label.StartsWith("_$!<",StringComparison.Ordinal)&&label.EndsWith(">!$_",StringComparison.Ordinal);
                var plain=apple?label[4..^4]:label;
                // Do not silently leave a conflicting standard group label.
                // Unknown custom labels are preserved byte-for-byte.
                if(new[]{"Home","Work","Mobile","Cell","Other"}.Contains(plain,StringComparer.OrdinalIgnoreCase))
                {
                    var next=kind switch{"HOME"=>"Home","WORK"=>"Work","CELL"=>"Mobile",_=>"Other"};
                    result.Add(Fold(line.Prefix+":"+(apple?"_$!<"+next+">!$_":next)));
                    continue;
                }
            }
            if(changes.ContainsKey(key)&&(key=="PHOTO"||ProfilePlain(line))){WriteGroup(key);continue;}
            if(given is not null&&family is not null&&line.Name=="N"&&Plain(line))
            {
                hasN=true;var parts=Components(line.Value);while(parts.Count<5)parts.Add("");
                parts[0]=Escape(family);parts[1]=Escape(given);
                result.Add(Fold(line.Prefix+":"+string.Join(";",parts)));continue;
            }
            if(given is not null&&family is not null&&line.Name=="FN"&&Plain(line))
            {
                hasFn=true;result.Add(Fold(line.Prefix+":"+Escape(string.Join(" ",new[]{given,family}.Where(x=>x.Length>0)))));continue;
            }
            if(line.Name=="END")
            {
                foreach(var field in changes.Keys)WriteGroup(field);
                if(given is not null&&family is not null)
                {
                    if(!hasN)result.Add(Fold("N:"+Escape(family)+";"+Escape(given)+";;;"));
                    if(!hasFn)result.Add(Fold("FN:"+Escape(string.Join(" ",new[]{given,family}.Where(x=>x.Length>0)))));
                }
            }
            result.Add(line.Raw);
        }
        return string.Join("\r\n",result)+"\r\n";
    }

    public string Edit(IReadOnlyDictionary<int,string> edits,string? given=null,string? family=null,
        string? newEmail=null,string? newPhone=null)
    {
        var fields=Fields.ToDictionary(f=>f.Index);
        var result=new List<string>(_lines.Count+2);
        for(int i=0;i<_lines.Count;i++)
        {
            var l=_lines[i];
            if(edits.TryGetValue(i,out var value))
            {
                if(!fields.TryGetValue(i,out var field)||!field.Editable)
                    throw new InvalidOperationException("Unsupported vCard field edit.");
                if(value!=field.Value)
                {
                    if(l.Name=="FN"&&string.IsNullOrWhiteSpace(value))throw new ArgumentException("Contact name required.");
                    result.Add(Fold(l.Prefix+":"+Escape(value)));continue;
                }
            }
            if(l.Name=="N"&&given is not null&&family is not null&&Plain(l))
            {
                var parts=Components(l.Value);
                while(parts.Count<5)parts.Add("");
                if(Unescape(parts[0])!=family||Unescape(parts[1])!=given)
                {
                    parts[0]=Escape(family);parts[1]=Escape(given);
                    result.Add(Fold(l.Prefix+":"+string.Join(';',parts)));continue;
                }
            }
            if(l.Name=="END")
            {
                if(!string.IsNullOrWhiteSpace(newEmail))result.Add(Fold("EMAIL:"+Escape(newEmail)));
                if(!string.IsNullOrWhiteSpace(newPhone))result.Add(Fold(
                    (_version=="4.0"?"TEL;VALUE=text:":"TEL:")+Escape(newPhone)));
            }
            result.Add(l.Raw);
        }
        return string.Join("\r\n",result)+"\r\n";
    }

    private static string Fold(string line)
    {
        var b=new StringBuilder();int bytes=0;
        foreach(var rune in line.EnumerateRunes())
        {
            if(bytes+rune.Utf8SequenceLength>75){b.Append("\r\n ");bytes=1;}
            b.Append(rune.ToString());bytes+=rune.Utf8SequenceLength;
        }
        return b.ToString();
    }

    public static string Create(string displayName,string given,string family,string email,string phone)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        var lines=new List<string>{"BEGIN:VCARD","VERSION:3.0","UID:"+Guid.NewGuid().ToString("D"),
            Fold("FN:"+Escape(displayName)),Fold("N:"+Escape(family)+";"+Escape(given)+";;;")};
        if(!string.IsNullOrWhiteSpace(email))lines.Add(Fold("EMAIL:"+Escape(email)));
        if(!string.IsNullOrWhiteSpace(phone))lines.Add(Fold("TEL:"+Escape(phone)));
        lines.Add("END:VCARD");return string.Join("\r\n",lines)+"\r\n";
    }
}
