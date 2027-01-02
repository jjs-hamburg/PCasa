using System.IO;
using System.Text.Json;
using PCasa.App.Services.Ai;

namespace PCasa.App.Services;

internal sealed record AiProviderSettings(bool Enabled = false, string ProtectedKey = "",
    string? LastModel = null)
{
    public string ReadKey() => WindowsUserSecret.Unprotect(ProtectedKey);
}

internal enum AiSaveFormat { Ask, Source, Output }

internal sealed record AiSettings(Dictionary<AiProvider,AiProviderSettings> Providers,
    AiProvider LastProvider = AiProvider.Gemini, Guid[]? ExpandedGroups = null,
    double? Left = null, double? Top = null, double? Width = null, bool Enabled = true,
    double? Height = null, bool ShowPromptPreview = false, AiSaveFormat SaveFormat = AiSaveFormat.Ask)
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

// Read only the naming information from pre-269 history. New receipts
// contain the title themselves; no new local accounting file is written.
internal sealed record LegacyAiName(Guid Id,string? PromptTitle);
internal static class LegacyAiNames
{
    internal static string? ReadTitle(Guid id)
    {
        try
        {
            var path=Path.Combine(AiSettings.Profile,"ai-usage.json");
            return File.Exists(path)?JsonSerializer.Deserialize<LegacyAiName[]>(File.ReadAllText(path))?
                .LastOrDefault(x=>x.Id==id)?.PromptTitle:null;
        }
        catch(Exception ex){PCasaDiagnostics.Write("AI.LegacyNames",ex);return null;}
    }
}
