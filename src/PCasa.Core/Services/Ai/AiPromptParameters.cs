using System.Text.RegularExpressions;

namespace PCasa.App.Services.Ai;

// Names start with a letter/underscore, may contain spaces and punctuation
// used in labels. Ordinary percentages stay literal. Substitute exactly once.
public static partial class AiPromptParameters
{
    [GeneratedRegex(@"%([\p{L}_](?:[\p{L}\p{N}_ .-]*[\p{L}\p{N}_])?)%", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    public static string[] Names(string template) => Pattern().Matches(template)
        .Select(m=>m.Groups[1].Value).Distinct(StringComparer.Ordinal).ToArray();

    public static string Expand(string template,IReadOnlyDictionary<string,string> values)
        => Pattern().Replace(template,m=>values.TryGetValue(m.Groups[1].Value,out var value)&&
            value is not null ? (string.IsNullOrWhiteSpace(value) ? "" : value) :
            throw new ArgumentException("Prompt-Parameter fehlt: "+m.Groups[1].Value));

    public static Dictionary<string,string> EmptyValues(string template)
        => Names(template).ToDictionary(n=>n,_=>"",StringComparer.Ordinal);
}
