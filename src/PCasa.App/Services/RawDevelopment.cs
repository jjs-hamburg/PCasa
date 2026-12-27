using System.IO;
using System.Text.Json;

namespace PCasa.App.Services;

public enum RawOutputLocation { Original, Parallel, Custom }
public enum RawOutputCollision { Skip, Overwrite, Copy, Ask }

public sealed record RawOutputOptions(RawOutputLocation Location = RawOutputLocation.Original,
    string? CustomDirectory = null, RawOutputCollision Collision = RawOutputCollision.Ask,
    bool AskLocation = true, string? Prefix = null,
    string RawExtension = ".jpg", string PanoramaExtension = ".Panorama",
    bool RawFormatExtension = false, bool PanoramaFormatExtension = false,
    bool ShowDeveloped = true, bool ShowPanoramaSources = true, int SchemaVersion = 0, bool ShowRawFolders = true)
{
    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PCasa", "raw-output.json");

    public static RawOutputOptions Load()
    {
        try
        {
            var value = JsonSerializer.Deserialize<RawOutputOptions>(File.ReadAllText(SettingsPath)) ?? new();
            // The former dialog never applied the serialized collision choice.
            return value.SchemaVersion == 0 ? value with { Collision = RawOutputCollision.Ask, AskLocation = true } : value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        var temp = SettingsPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this with { SchemaVersion = 1 }));
        File.Move(temp, SettingsPath, overwrite: true);
    }
}

public sealed record RawOutputTarget(int OutputIndex, string Target, string? ExistingHash);

public sealed record RawOutputSnapshot(int SourceIndex, string Path, long Size, DateTime ModifiedUtc);

public static class RawDevelopment
{
    // Two identical observations in the UI are required; opening without
    // write sharing also excludes exports currently held open by a writer.
    public static RawOutputSnapshot[]? ReadStableOutputSnapshot(IEnumerable<ExternalBatchOutput> outputs,
        bool allowPartial = false)
    {
        var snapshot = new List<RawOutputSnapshot>();
        foreach (var output in outputs.OrderBy(o => o.Path, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                using var stream = File.Open(output.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                var info = new FileInfo(output.Path);
                if (stream.Length <= 0 || stream.Length != info.Length)
                {
                    if (allowPartial) continue;
                    return null;
                }
                snapshot.Add(new RawOutputSnapshot(output.SourceIndex, output.Path,
                    info.Length, info.LastWriteTimeUtc));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!allowPartial) return null;
            }
        }
        return snapshot.ToArray();
    }

    // A stable subset is not proof of completion. Count DISTINCT valid
    // source identities; multiple formats for one RAW do not cover another.
    public static bool CoversAllSources(PanoramaSession session,IEnumerable<int> sourceIndices)
    {
        var ids=sourceIndices.ToHashSet();
        return session.Sources.Length>0 && ids.Count==session.Sources.Length &&
            ids.All(id=>id>=0&&id<session.Sources.Length);
    }

    public static bool IsSession(PanoramaSession session) => !session.IsPanorama &&
        session.Sources.Length > 0 && session.Sources.All(RawImageSource.IsRawPath);

    // Session kind is a return-detection policy, NOT a save-format policy.
    public static bool RequiresOutputLocation(PanoramaSession session, ExternalBatchOutput output)
        => EditableImageFormats.SupportsExternalResult(output.Path) &&
           !RawImageSource.IsRawPath(output.Path) &&
           (session.IsPanorama ? session.Sources.Length > 0 :
            output.SourceIndex >= 0 && output.SourceIndex < session.Sources.Length &&
            RawImageSource.IsRawPath(session.Sources[output.SourceIndex]));

    public static string Destination(PanoramaSession session, ExternalBatchOutput output, RawOutputOptions options,
        string? originalPanoramaPath = null, bool multiplePanoramas = false)
    {
        if (!RequiresOutputLocation(session, output))
            throw new InvalidDataException("Ungültiges RAW-Entwicklungsergebnis.");
        var source = session.Sources[session.IsPanorama ? 0 : output.SourceIndex];
        var stem = session.IsPanorama ? PanoramaTransaction.ResultStem(session,
            originalPanoramaPath ?? output.Path, multiplePanoramas ? null : session.Inputs.Length) : null;
        return DestinationCore(source, output.Path, options, "", session.IsPanorama, stem);
    }

    public static string Destination(string source, string output, RawOutputOptions options)
    {
        if (!RawImageSource.IsRawPath(source) || !EditableImageFormats.SupportsExternalResult(output) ||
            RawImageSource.IsRawPath(output))
            throw new InvalidDataException("Ungültiges RAW-Entwicklungsergebnis.");
        return DestinationCore(source, output, options, "", false);
    }

    public static string DestinationCore(string source, string output, RawOutputOptions options,
        string suffix, bool panorama, string? outputStem = null)
    {
        var extension = Path.GetExtension(output).ToUpperInvariant();
        var folder = Path.GetDirectoryName(Path.GetFullPath(source))!;
        var prefix = options.Location == RawOutputLocation.Custom || string.IsNullOrWhiteSpace(options.Prefix)
            ? null : options.Prefix.Trim();
        if (prefix is not null && !Path.IsPathFullyQualified(prefix))
            throw new InvalidDataException("Ungültiges Ausgabeverzeichnis.");
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        var parallelExtension = panorama
            ? (options.PanoramaFormatExtension ? extension : options.PanoramaExtension)
            : (options.RawFormatExtension ? extension : options.RawExtension);
        if (options.Location == RawOutputLocation.Parallel &&
            (string.IsNullOrWhiteSpace(name) || !ValidDirectoryExtension(parallelExtension)))
            throw new InvalidDataException("Ungültige Verzeichnis-Endung.");
        if (prefix is not null && options.Location != RawOutputLocation.Custom && string.IsNullOrWhiteSpace(name))
            throw new InvalidDataException("Ungültiges Ausgabeverzeichnis.");
        var directory = options.Location switch
        {
            RawOutputLocation.Original => prefix is null ? folder : Path.Combine(prefix, name),
            RawOutputLocation.Parallel when Path.GetDirectoryName(folder) is not null =>
                prefix is null ? folder + parallelExtension : Path.Combine(prefix, name + parallelExtension),
            RawOutputLocation.Custom when !string.IsNullOrWhiteSpace(options.CustomDirectory) &&
                Path.IsPathFullyQualified(options.CustomDirectory) => Path.GetFullPath(options.CustomDirectory),
            _ => throw new InvalidDataException("Ungültiges Ausgabeverzeichnis.")
        };
        return Path.Combine(directory, (outputStem ?? Path.GetFileNameWithoutExtension(source) + suffix) + extension);
    }

    public static bool ValidDirectoryExtension(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value != "." && value != ".." &&
        value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !value.EndsWith(' ') && !value.EndsWith('.');

    // Used by the UI and the noninteractive planner. Never replace a
    // reserved output or any input to the current session.
    public static RawOutputTarget? ResolveOccupiedTarget(int index, string target,
        RawOutputCollision choice, bool canReplace, IReadOnlySet<string> reserved,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (choice == RawOutputCollision.Skip) return null;
        if (choice == RawOutputCollision.Copy)
            return new(index, ExternalCopyNames.NextAvailable(target, reserved), null);
        if (choice != RawOutputCollision.Overwrite || !canReplace)
            throw new IOException("Mehrere Ergebnisse haben denselben Zieldateinamen: " + target);
        using var stream = File.OpenRead(target);
        return new(index, target, Convert.ToHexString(ContentHashService.Hash(stream, token)));
    }

    public static RawOutputTarget[] Plan(PanoramaSession session, ExternalBatchOutput[] outputs,
        RawOutputOptions options, CancellationToken token = default)
    {
        if (!IsSession(session)) throw new InvalidDataException("Ungültige RAW-Sitzung.");
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var plan = new List<RawOutputTarget>();
        for (var i = 0; i < outputs.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var output = outputs[i];
            if (output.SourceIndex < 0 || output.SourceIndex >= session.Sources.Length ||
                !string.Equals(Path.GetDirectoryName(Path.GetFullPath(output.Path)),
                    Path.GetFullPath(session.Directory), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Ungültige Ergebnis-Zuordnung.");
            var target = Destination(session.Sources[output.SourceIndex], output.Path, options);
            if (FolderExclusionRules.IsAtOrBelow(target, session.Directory))
                throw new InvalidDataException("Das Ausgabeverzeichnis darf nicht im Austauschverzeichnis liegen.");
            if (session.Sources.Contains(target, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("RAW-Originale dürfen nicht überschrieben werden.");
            string? hash = null;
            var presence = SourceFilePresence.Probe(target);
            // A not-yet-created output directory is valid. Existing targets
            // must never be overwritten without a known original identity.
            if (reserved.Contains(target) || presence == FilePresence.Present)
            {
                var resolved = ResolveOccupiedTarget(i, target, options.Collision,
                    !reserved.Contains(target), reserved, token);
                if (resolved is null) continue;
                target = resolved.Target;
                hash = resolved.ExistingHash;
            }
            reserved.Add(target);
            plan.Add(new RawOutputTarget(i, target, hash));
        }
        return plan.ToArray();
    }
}
