using System.IO;
using System.Text.Json;
using PCasa.App.Services.Ai;

namespace PCasa.App.Services;

internal sealed record AiProviderSettings(bool Enabled = false, string ProtectedKey = "",
    string? LastModel = null, decimal? MonthlyLimitUsd = null, decimal? RequestReserveUsd = null)
{
    public string ReadKey() => WindowsUserSecret.Unprotect(ProtectedKey);
}

internal sealed record AiSettings(Dictionary<AiProvider,AiProviderSettings> Providers,
    AiProvider LastProvider = AiProvider.Gemini, Guid[]? ExpandedGroups = null,
    double? Left = null, double? Top = null, double? Width = null)
{
    internal static string Profile => Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "PCasa");
    internal static string PathName => Path.Combine(Profile, "ai-settings.json");
    internal static string LibraryPath => Path.Combine(Profile, "ai-prompts.json");
    public static AiSettings Load()
        => File.Exists(PathName) ? JsonSerializer.Deserialize<AiSettings>(File.ReadAllText(PathName))
            ?? throw new InvalidDataException("Ungültige KI-Einstellungen.")
            : new([]);
    public AiProviderSettings For(AiProvider provider)
        => Providers.TryGetValue(provider, out var setting) ? setting : new();
    public bool AnyEnabled => Providers.Values.Any(p => p.Enabled && !string.IsNullOrWhiteSpace(p.ProtectedKey));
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
    string State, JsonElement? Usage = null);

internal static class AiUsageLedger
{
    private static readonly string PathName = Path.Combine(AiSettings.Profile, "ai-usage.json");
    private static readonly object Gate = new();
    private static List<AiUsageEntry> Read() => File.Exists(PathName)
        ? JsonSerializer.Deserialize<List<AiUsageEntry>>(File.ReadAllText(PathName))
            ?? throw new InvalidDataException("Ungültige KI-Verbrauchsdaten.") : [];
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
    public static (int Count, decimal Reserved, int Unknown) Summary(AiProvider provider)
    {
        lock (Gate)
        {
            var rows = Read().Where(r => Current(r, provider)).ToArray();
            return (rows.Length, rows.Sum(r => r.ReservedUsd ?? 0), rows.Count(r => r.ReservedUsd is null));
        }
    }
    public static void Reserve(AiUsageEntry entry, decimal? limit)
    {
        lock (Gate)
        {
            var rows = Read();
            if (limit is { } cap)
            {
                var current = rows.Where(r => Current(r, entry.Provider)).ToArray();
                if (entry.ReservedUsd is not decimal reserve || reserve <= 0 ||
                    current.Any(r => r.ReservedUsd is null) ||
                    current.Sum(r => r.ReservedUsd ?? 0) + reserve > cap)
                    throw new InvalidOperationException("KI-Ausgabenlimit erreicht oder keine belastbare Kostenreserve konfiguriert.");
            }
            rows.Add(entry);
            Save(rows);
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
                rows[index] = rows[index] with { State = state, Usage = usage };
                Save(rows);
            }
        }
    }
}
