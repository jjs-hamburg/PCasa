using System.IO;
using System.Text.Json;
using PCasa.App.Services.Ai;

namespace PCasa.App.Services;

internal sealed record AiProviderSettings(bool Enabled = false, string ProtectedKey = "",
    string? LastModel = null, decimal? MonthlyLimitUsd = null)
{
    public string ReadKey() => WindowsUserSecret.Unprotect(ProtectedKey);
}

internal sealed record AiSettings(Dictionary<AiProvider,AiProviderSettings> Providers,
    AiProvider LastProvider = AiProvider.Gemini, Guid[]? ExpandedGroups = null,
    double? Left = null, double? Top = null, double? Width = null, bool Enabled = true,
    Dictionary<string,Dictionary<string,string>>? PromptParameters = null, double? Height = null, bool ShowPromptPreview = false)
{
    internal static string Profile => Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "PCasa");
    internal static string PathName => Path.Combine(Profile, "ai-settings.json");
    internal static string LibraryPath => Path.Combine(Profile, "ai-prompts.json");
    public static AiSettings Load()
        => File.Exists(PathName) ? JsonSerializer.Deserialize<AiSettings>(File.ReadAllText(PathName))
            ?? throw new InvalidDataException("Ungültige KI-Einstellungen.")
            : new([],Enabled:false);
    public AiProviderSettings For(AiProvider provider)
        => Providers.TryGetValue(provider, out var setting) ? setting : new();
    public bool AnyEnabled => Enabled && Providers.Values.Any(p => p.Enabled && !string.IsNullOrWhiteSpace(p.ProtectedKey));
    public void Save()
    {
        Directory.CreateDirectory(Profile);
        var temp = PathName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this));
            File.Move(temp, PathName, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}

// Usage is an application-local reservation ledger, not the provider invoice.
// An ambiguous or canceled paid request stays reserved; never automatically
// retry or release it merely because no image was received.
internal sealed record AiUsageEntry(Guid Id, DateTimeOffset Accepted, AiProvider Provider,
    string Model, string Prompt, string? PromptTitle, bool Generated, decimal? ReservedUsd,
    string State, JsonElement? Usage = null, decimal? EstimatedUsageUsd = null, bool AutomaticEstimate = false);

internal static class AiUsageLedger
{
    private static readonly string PathName = Path.Combine(AiSettings.Profile, "ai-usage.json");
    private static readonly object Gate = new();
    private static List<AiUsageEntry> Read() => File.Exists(PathName)
        ? JsonSerializer.Deserialize<List<AiUsageEntry>>(File.ReadAllText(PathName))
            ?? throw new InvalidDataException("Ungültige KI-Verbrauchsdaten.") : [];
    public static AiUsageEntry[] Entries(){lock(Gate)return Read().ToArray();}
    private static void Save(List<AiUsageEntry> rows)
    {
        Directory.CreateDirectory(AiSettings.Profile);
        var temp = PathName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temp, JsonSerializer.Serialize(rows)); File.Move(temp, PathName, true); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    private static bool Current(AiUsageEntry entry, AiProvider provider)
        => entry.Provider == provider && entry.Accepted.LocalDateTime.Year == DateTime.Now.Year &&
            entry.Accepted.LocalDateTime.Month == DateTime.Now.Month;
    public static (int Count, decimal Reserved, int Unknown, decimal Estimated, int Unpriced) Summary(AiProvider provider)
    {
        lock (Gate)
        {
            var rows = Read().Where(r => Current(r, provider)).ToArray();
            return (rows.Length, rows.Sum(r => Reserved(r) ?? 0), rows.Count(Uncertain),
                rows.Sum(r=>r.EstimatedUsageUsd??0),rows.Count(Uncertain));
        }
    }
    // Actual provider usage supersedes the provisional estimate. Old manually
    // reserved sums never masquerade as incurred costs. Unknown charges remain visible.
    private static decimal? Reserved(AiUsageEntry entry) => entry.EstimatedUsageUsd ?? (entry.AutomaticEstimate ? entry.ReservedUsd : null);
    private static bool Uncertain(AiUsageEntry entry)=>entry.EstimatedUsageUsd is null && entry.State!="rejected";
    public static string? CheckBudget(AiProvider provider,decimal? limit,decimal? estimate,out bool uncertain)
    {
        lock(Gate)
        {
            var current=Read().Where(r=>Current(r,provider)).ToArray();
            var spent=current.Sum(r=>Reserved(r)??0);
            uncertain=current.Any(Uncertain)||estimate is null;
            if(limit is decimal cap&&(spent>=cap||spent+(estimate??0)>cap))
                return $"PCasa-Monatslimit {cap:F2} USD: erfasster Verbrauch/Schätzung {spent:F4} USD, aktuelle Bild-Ausgabe {(estimate is decimal cost?cost.ToString("F4")+" USD":"unbekannt")}.";
            return null;
        }
    }
    public static void Reserve(AiUsageEntry entry, decimal? limit, bool uncertaintyAccepted)
    {
        lock (Gate)
        {
            var blocked=CheckBudget(entry.Provider,limit,entry.ReservedUsd,out bool uncertain);
            if(blocked is not null)throw new InvalidOperationException(blocked);
            if(limit is not null&&uncertain&&!uncertaintyAccepted)
                throw new InvalidOperationException("Kosten nicht vollständig bekannt; bitte Auftrag mit Kostenhinweis neu bestätigen.");
            var rows=Read();rows.Add(entry);Save(rows);
        }
    }
    public static void Finish(Guid id, string state, JsonElement? usage)
    {
        lock (Gate)
        {
            var rows = Read();
            var index = rows.FindIndex(r => r.Id == id);
            if (index >= 0)
            {
                var entry=rows[index];
                rows[index] = entry with { State = state, Usage = usage,
                    EstimatedUsageUsd=state=="rejected"?0m:usage is JsonElement value?AiPricing.FromUsage(entry.Provider,entry.Model,value):null };
                Save(rows);
            }
        }
    }
}
