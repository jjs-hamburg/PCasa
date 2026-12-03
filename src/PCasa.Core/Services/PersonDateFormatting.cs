using System.Globalization;
using System.Text.RegularExpressions;

namespace PCasa.App.Services;

// Display only. Never convert an approximate date into an invented day.
public static class PersonDateFormatting
{
    private static CultureInfo Culture(string language)=>CultureInfo.GetCultureInfo(language=="en"?"en-GB":"de-DE");
    public static string Date(DateTime value,string language)=>value.ToString(language=="en"?"dd MMM yyyy":"dd.MM.yyyy",Culture(language));
    public static string CardDav(string value,string language)
    {
        if(DateTime.TryParseExact(value,new[]{"yyyy-MM-dd","yyyyMMdd"},CultureInfo.InvariantCulture,DateTimeStyles.None,out var date))
            return Date(date,language);
        return value;
    }
    public static string Gedcom(string value,string language)
    {
        if(string.IsNullOrWhiteSpace(value))return value;
        if(value.Contains('@')||value.Contains('/')||value.Contains("BCE",StringComparison.OrdinalIgnoreCase)||value.Contains('('))return value;
        var culture=Culture(language);
        var text=Regex.Replace(value,@"(?<![A-Z0-9])(?:(\d{1,2}) )?(JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|OCT|NOV|DEC) (\d{1,4})(?!\d)",m=>
        {
            if(m.Groups[1].Success&&DateTime.TryParseExact(m.Value,"d MMM yyyy",CultureInfo.InvariantCulture,DateTimeStyles.None,out var full))return Date(full,language);
            if(!m.Groups[1].Success&&DateTime.TryParseExact("1 "+m.Groups[2].Value+" 2000","d MMM yyyy",CultureInfo.InvariantCulture,DateTimeStyles.None,out var month))
                return culture.DateTimeFormat.GetMonthName(month.Month)+" "+m.Groups[3].Value;
            return m.Value;
        },RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        if(language=="en")return Regex.Replace(text,@"\b(ABT|BEF|AFT|BET|AND|FROM|TO|CAL|EST)\b",m=>m.Value.ToUpperInvariant() switch
            {"ABT"=>"about","BEF"=>"before","AFT"=>"after","BET"=>"between","AND"=>"and","FROM"=>"from","TO"=>"to","CAL"=>"calculated","EST"=>"estimated",_=>m.Value});
        return Regex.Replace(text,@"\b(ABT|BEF|AFT|BET|AND|FROM|TO|CAL|EST)\b",m=>m.Value.ToUpperInvariant() switch
            {"ABT"=>"ca.","BEF"=>"vor","AFT"=>"nach","BET"=>"zwischen","AND"=>"und","FROM"=>"von","TO"=>"bis","CAL"=>"berechnet","EST"=>"geschätzt",_=>m.Value});
    }
    public static string ParentageLabel(GedcomDocument.Parentage kind)=>kind switch
    {
        GedcomDocument.Parentage.Birth=>"Leiblich",
        GedcomDocument.Parentage.Step=>"Stiefkind",
        GedcomDocument.Parentage.Adopted=>"Adoption",
        GedcomDocument.Parentage.Foster=>"Pflegekind",
        GedcomDocument.Parentage.Other=>"Andere Eltern-Kind-Beziehung",
        _=>"Elternschaft nicht näher angegeben"
    };
}
