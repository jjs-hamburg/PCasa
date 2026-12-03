namespace PCasa.App.Data;

// The tag is the canonical spelling. Structured parts only describe the
// split of that same name; they cannot introduce a second spelling.
public static class PersonName
{
    public static string Compose(string? given,string? family)
        =>string.Join(" ",new[]{given?.Trim()??"",family?.Trim()??""}.Where(x=>x.Length>0));
    public static bool Consistent(string tag,string? given,string? family)
        =>string.Equals(tag.Trim(),Compose(given,family),StringComparison.Ordinal);
    public static (string Given,string Family) PartsForTag(string tag,string? given=null,string? family=null)
    {
        tag=tag.Trim();
        if(Consistent(tag,given,family))return (given?.Trim()??"",family?.Trim()??"");
        int split=tag.LastIndexOf(' ');
        if(split<0)return(tag,"");
        var first=tag[..split].Trim();var last=tag[(split+1)..].Trim();
        return Consistent(tag,first,last)?(first,last):(tag,"");
    }
    public static (string Tag,string Given,string Family) Validate(string tag,string? given,string? family)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        tag=tag.Trim();
        if(string.IsNullOrWhiteSpace(given)&&string.IsNullOrWhiteSpace(family))
        {
            var p=PartsForTag(tag);return(tag,p.Given,p.Family);
        }
        if(!Consistent(tag,given,family))
            throw new InvalidOperationException("Person name and tag must agree.");
        return(tag,given?.Trim()??"",family?.Trim()??"");
    }
}
