using System.IO;
using System.Text.Json;

namespace PCasa.App.Services;

public enum RawOutputLocation { Original, Parallel, Custom }
public enum RawOutputCollision { Skip, Overwrite, Copy }

public sealed record RawOutputOptions(RawOutputLocation Location = RawOutputLocation.Original,
    string? CustomDirectory = null, RawOutputCollision Collision = RawOutputCollision.Skip)
{
    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PCasa", "raw-output.json");

    public static RawOutputOptions Load()
    {
        try { return JsonSerializer.Deserialize<RawOutputOptions>(File.ReadAllText(SettingsPath)) ?? new(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        var temp = SettingsPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this));
        File.Move(temp, SettingsPath, overwrite: true);
    }
}

public sealed record RawOutputTarget(int OutputIndex, string Target, string? ExistingHash);

public sealed record RawOutputSnapshot(int SourceIndex, string Path, long Size, DateTime ModifiedUtc);

public static class RawDevelopment
{
    // Two identical observations in the UI are required; opening without
    // write sharing also excludes exports currently held open by a writer.
    public static RawOutputSnapshot[]? ReadStableOutputSnapshot(IEnumerable<ExternalBatchOutput> outputs)
    {
        try
        {
            var snapshot = new List<RawOutputSnapshot>();
            foreach (var output in outputs.OrderBy(o => o.Path, StringComparer.OrdinalIgnoreCase))
            {
                using var stream = File.Open(output.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                var info = new FileInfo(output.Path);
                if (stream.Length <= 0 || stream.Length != info.Length) return null;
                snapshot.Add(new RawOutputSnapshot(output.SourceIndex, output.Path,
                    info.Length, info.LastWriteTimeUtc));
            }
            return snapshot.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return null; }
    }

    public static bool IsSession(PanoramaSession session) => !session.IsPanorama &&
        session.Sources.Length > 0 && session.Sources.All(RawImageSource.IsRawPath);

    // Session kind is a return-detection policy, NOT a save-format policy.
    public static bool RequiresOutputLocation(PanoramaSession session, ExternalBatchOutput output)
        => EditableImageFormats.SupportsExternalResult(output.Path) &&
           !RawImageSource.IsRawPath(output.Path) &&
           (session.IsPanorama ? session.Sources.Any(RawImageSource.IsRawPath) :
            output.SourceIndex >= 0 && output.SourceIndex < session.Sources.Length &&
            RawImageSource.IsRawPath(session.Sources[output.SourceIndex]));

    public static string Destination(PanoramaSession session, ExternalBatchOutput output, RawOutputOptions options)
    {
        if (!RequiresOutputLocation(session, output))
            throw new InvalidDataException("Ungültiges RAW-Entwicklungsergebnis.");
        var source = session.Sources[session.IsPanorama ? 0 : output.SourceIndex];
        var suffix = session.IsPanorama ? "-" + session.Inputs.Length + "px-Panorama" : "";
        return DestinationCore(source, output.Path, options, suffix);
    }

    public static string Destination(string source, string output, RawOutputOptions options)
    {
        if (!RawImageSource.IsRawPath(source) || !EditableImageFormats.SupportsExternalResult(output) ||
            RawImageSource.IsRawPath(output))
            throw new InvalidDataException("Ungültiges RAW-Entwicklungsergebnis.");
        return DestinationCore(source, output, options, "");
    }

    private static string DestinationCore(string source, string output, RawOutputOptions options, string suffix)
    {
        var extension = Path.GetExtension(output).ToUpperInvariant();
        var folder = Path.GetDirectoryName(Path.GetFullPath(source))!;
        var directory = options.Location switch
        {
            RawOutputLocation.Original => folder,
            RawOutputLocation.Parallel when Path.GetDirectoryName(folder) is not null => folder + extension,
            RawOutputLocation.Custom when !string.IsNullOrWhiteSpace(options.CustomDirectory) &&
                Path.IsPathFullyQualified(options.CustomDirectory) => Path.GetFullPath(options.CustomDirectory),
            _ => throw new InvalidDataException("Ungültiges Ausgabeverzeichnis.")
        };
        return Path.Combine(directory, Path.GetFileNameWithoutExtension(source) + suffix + extension);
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
                if (options.Collision == RawOutputCollision.Skip) continue;
                if (options.Collision == RawOutputCollision.Copy)
                    target = ExternalCopyNames.NextAvailable(target, reserved);
                else
                {
                    if (reserved.Contains(target))
                        throw new IOException("Mehrere Ergebnisse haben denselben Zieldateinamen: " + target);
                    using var stream = File.OpenRead(target);
                    hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
                }
            }
            reserved.Add(target);
            plan.Add(new RawOutputTarget(i, target, hash));
        }
        return plan.ToArray();
    }
}
