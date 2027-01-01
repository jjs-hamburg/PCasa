using System.Text.Json;

namespace PCasa.App.Services.Ai;

public enum AiProcessingMode { Individual, Series, References }

// Legacy PreferredProvider JSON fields are intentionally ignored by deserialization.
public sealed record AiPrompt(Guid Id, string Title, string Text, bool Favorite = false, string? Description = null, AiProcessingMode Mode = AiProcessingMode.Individual);
public sealed record AiPromptGroup(Guid Id, string Title, List<AiPromptGroup> Groups, List<AiPrompt> Prompts);
public sealed record AiPromptLibrary(List<AiPromptGroup> Groups)
{
    public static AiPromptLibrary Empty() => new([]);

    public static AiPromptLibrary Load(string path)
        => File.Exists(path) ? Parse(File.ReadAllText(path)) : Empty();

    public static AiPromptLibrary Parse(string json)
    {
        var library = JsonSerializer.Deserialize<AiPromptLibrary>(json)
            ?? throw new InvalidDataException("Ungültige Prompt-Bibliothek.");
        library.Validate();
        return library;
    }

    public void Save(string path)
    {
        Validate();
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var temporary = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, full, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public IEnumerable<AiPromptGroup> AllGroups() => Descendants(Groups);
    private static IEnumerable<AiPromptGroup> Descendants(IEnumerable<AiPromptGroup> groups)
    {
        foreach (var group in groups)
        {
            yield return group;
            foreach (var child in Descendants(group.Groups)) yield return child;
        }
    }

    public AiPromptGroup AddGroup(string title, Guid? parent = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        var group = new AiPromptGroup(Guid.NewGuid(), title.Trim(), [], []);
        (parent is null ? Groups : FindGroup(parent.Value).Groups).Add(group);
        return group;
    }

    public AiPrompt AddPrompt(Guid group, string title, string text, string? description=null, AiProcessingMode mode=AiProcessingMode.Individual)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var prompt = new AiPrompt(Guid.NewGuid(), title.Trim(), text, Description:description, Mode:mode);
        FindGroup(group).Prompts.Add(prompt);
        return prompt;
    }

    public AiPromptGroup FindGroup(Guid id) => AllGroups().Single(g => g.Id == id);
    public AiPrompt FindPrompt(Guid id) => AllGroups().SelectMany(g => g.Prompts).Single(p => p.Id == id);

    public void ReplacePrompt(AiPrompt prompt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt.Title);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt.Text);
        var owner = AllGroups().Single(g => g.Prompts.Any(p => p.Id == prompt.Id));
        owner.Prompts[owner.Prompts.FindIndex(p => p.Id == prompt.Id)] = prompt;
    }

    public void MovePrompt(Guid id, Guid target, int index)
    {
        var owner = AllGroups().Single(g => g.Prompts.Any(p => p.Id == id));
        var destination = FindGroup(target).Prompts;
        var item = owner.Prompts.Single(p => p.Id == id);
        owner.Prompts.Remove(item);
        destination.Insert(Math.Clamp(index, 0, destination.Count), item);
    }

    public void MoveGroup(Guid id, Guid? parent, int index)
    {
        var group = FindGroup(id);
        if (parent == id || (parent is Guid p && Descendants(group.Groups).Any(g => g.Id == p)))
            throw new InvalidOperationException("Thema kann nicht in sich selbst verschoben werden.");
        var destination = parent is null ? Groups : FindGroup(parent.Value).Groups;
        var origin = GroupOwner(id);
        origin.Remove(group);
        destination.Insert(Math.Clamp(index, 0, destination.Count), group);
    }

    public void MoveGroupBefore(Guid source, Guid target)
    {
        if (source == target) return;
        var owner = GroupOwner(target);
        var parent = AllGroups().FirstOrDefault(g => ReferenceEquals(g.Groups, owner));
        var index = owner.FindIndex(g => g.Id == target);
        if (ReferenceEquals(GroupOwner(source), owner) && owner.FindIndex(g => g.Id == source) < index) index--;
        MoveGroup(source, parent?.Id, index);
    }

    private List<AiPromptGroup> GroupOwner(Guid id) => Groups.Any(g => g.Id == id)
        ? Groups : AllGroups().Single(g => g.Groups.Any(c => c.Id == id)).Groups;

    public void RenameGroup(Guid id, string title)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        var owner = GroupOwner(id);
        var index = owner.FindIndex(g => g.Id == id);
        owner[index] = owner[index] with { Title = title.Trim() };
    }
    public void RemoveGroup(Guid id) => GroupOwner(id).RemoveAll(g => g.Id == id);
    public void RemovePrompt(Guid id) => AllGroups().Single(g => g.Prompts.Any(p => p.Id == id))
        .Prompts.RemoveAll(p => p.Id == id);

    // Import appends independent identities, never overwrites existing entries.
    public void Import(AiPromptLibrary other)
    {
        other.Validate();
        Groups.AddRange(other.Groups.Select(Clone).ToArray());
        static AiPromptGroup Clone(AiPromptGroup group) => new(Guid.NewGuid(), group.Title,
            group.Groups.Select(Clone).ToList(), group.Prompts.Select(p => p with { Id = Guid.NewGuid() }).ToList());
    }

    public void Validate()
    {
        var ids = new HashSet<Guid>();
        if (Groups is null) throw new InvalidDataException("Prompt-Themen fehlen.");
        ValidateGroups(Groups, 0);
        void ValidateGroups(IEnumerable<AiPromptGroup> groups, int depth)
        {
            if (depth > 32) throw new InvalidDataException("Zu tief verschachtelte Prompt-Bibliothek.");
            foreach (var g in groups)
            {
                if (g is null || g.Id == Guid.Empty || !ids.Add(g.Id) ||
                    string.IsNullOrWhiteSpace(g.Title) || g.Groups is null || g.Prompts is null)
                    throw new InvalidDataException("Ungültiges Prompt-Thema.");
                foreach (var p in g.Prompts)
                    if (p is null || p.Id == Guid.Empty || !ids.Add(p.Id) ||
                        string.IsNullOrWhiteSpace(p.Title) || string.IsNullOrWhiteSpace(p.Text) || !Enum.IsDefined(p.Mode))
                        throw new InvalidDataException("Ungültiger Prompt.");
                ValidateGroups(g.Groups, depth + 1);
            }
        }
    }
}

public static class AiFileName
{
    public static string Suggest(string? original, string model, string? promptTitle, string extension, DateTime today)
    {
        var stem = original is null ? today.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture)
            : Path.GetFileNameWithoutExtension(original);
        return Clean(stem) + "_" + Clean(model) + "_" + Clean(promptTitle ?? "FreierPrompt") + "." + extension;
    }

    // Provenance is supplied by the completed journal, not guessed from a
    // filename. A manually chosen name that does not contain this suffix stays intact.
    public static bool HasSuggestedSuffix(string path,string model,string? promptTitle)
    {
        var stem=Path.GetFileNameWithoutExtension(path);
        var suffix="_"+Clean(model)+"_"+Clean(promptTitle??"FreierPrompt");
        // This is invoked only for a proven completed AI receipt; accept
        // both Alpha.263 collision names and the new numeric-only copies.
        return System.Text.RegularExpressions.Regex.IsMatch(stem,
            System.Text.RegularExpressions.Regex.Escape(suffix)+@"(?:-Kopie(?:-[2-9][0-9]*|-1[0-9]+)?|-(?:[2-9][0-9]*|1[0-9]+))?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase|System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    }

    public static string NextAvailable(string desired) => NextAvailable(desired, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    public static string NextAvailable(string desired,IReadOnlySet<string> reserved)
    {
        var folder=Path.GetDirectoryName(desired)??"";
        var stem=Path.GetFileNameWithoutExtension(desired);
        var extension=Path.GetExtension(desired);
        for(int i=1;i<100000;i++)
        {
            var candidate=i==1?desired:Path.Combine(folder,stem+"-"+i.ToString(System.Globalization.CultureInfo.InvariantCulture)+extension);
            if(!reserved.Contains(candidate)&&!File.Exists(candidate)&&!Directory.Exists(candidate))return candidate;
        }
        throw new IOException("Kein freier KI-Dateiname.");
    }

    private static string Clean(string value)
    {
        var chars = value.Where(c => !char.IsControl(c) && !"<>:\"/\\|?*".Contains(c)).ToArray();
        var clean = new string(chars).Trim().TrimEnd('.');
        if (clean.Length == 0) return "_";
        return clean.Length > 70 ? clean[..70].TrimEnd(' ', '.') : clean;
    }
}
