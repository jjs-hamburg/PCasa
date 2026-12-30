using System.Security.Cryptography;
using System.Text;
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
            !string.IsNullOrWhiteSpace(value)?value:throw new ArgumentException("Prompt-Parameter fehlt: "+m.Groups[1].Value));

    // Saved prompts retain defaults across text changes and renames. Unsaved
    // prompts are scoped to their exact template, never to another prompt.
    public static string HistoryKey(Guid? id,string template) => id is Guid saved
        ?saved.ToString("N"):"draft:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(template)));

    public static Dictionary<string,string> Defaults(string template,IReadOnlyDictionary<string,string>? previous)
        => Names(template).ToDictionary(n=>n,n=>previous?.GetValueOrDefault(n)??"",StringComparer.Ordinal);
}
