using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PCasa.App.Services;

/// <summary>
/// Immutable native capture dates, separate from NTFS creation/last-write
/// timestamps. A normal image editor must not get to redefine these fields.
/// Only an explicit user edit of an EXIF field is allowed to change them.
/// </summary>
public static class ExifDateMetadata
{
    // ExifTool -G1 group names in ImageExifReader's single-source JSON.
    // Do not include FileModifyDate/FileCreateDate: editing legitimately
    // advances the filesystem revision timestamp.
    private static readonly (string WriteTag, string ReadTag)[] ProtectedTags =
        ProtectedExifDateTags.ProtectedTags;

    public sealed record Fields(string? DateTimeOriginal, string? CreateDate,
        string? ModifyDate);

    public static Fields FieldsFromJson(string json)
    {
        var tags = ParseJson(json);
        string? Read(string exif, string xmp) => tags[exif] ??
            (PartialPhotoDate.TryParse(tags[xmp], out var partial) ? partial.Canonical : null);
        return new Fields(Read("EXIF:DateTimeOriginal", "XMP-exif:DateTimeOriginal"),
            Read("EXIF:CreateDate", "XMP-exif:DateTimeDigitized"),
            Read("EXIF:ModifyDate", "XMP-xmp:ModifyDate"));
    }

    public static Fields ReadFields(string file,
        CancellationToken token = default)
    {
        using var reader = new ImageExifReader();
        return FieldsFromJson(reader.Read(file, token).Json);
    }

    public static string? ParseEditableDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (PartialPhotoDate.TryParse(value, out var partial)) return partial.Canonical;
        var formats = new[]
        {
            "dd.MM.yyyy HH:mm:ss", "dd.MM.yyyy H:mm:ss",
            "yyyy:MM:dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss",
            "yyyy/MM/dd HH:mm:ss", "dd MMM yyyy HH:mm:ss", "dd MMM yyyy H:mm:ss"
        };
        if (!DateTime.TryParseExact(value.Trim(), formats,
                CultureInfo.InvariantCulture, DateTimeStyles.None,
                out var date) && !DateTime.TryParseExact(value.Trim(),formats,CultureInfo.GetCultureInfo("en-GB"),DateTimeStyles.None,out date) || date.Year < 1900 || date.Year > 9999)
            throw new FormatException(
                "Ungültiges EXIF-Datum. Format: TT.MM.JJJJ HH:MM:SS.");
        return date.ToString("yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture);
    }

    public static string DisplayDate(string? date)=>DisplayDate(date,"de");
    public static string DisplayDate(string? date,string language)
    {
        if (string.IsNullOrWhiteSpace(date)) return "";
        if (PartialPhotoDate.TryParse(date, out var partial)) return partial.Display;
        try
        {
            var normalized = ParseEditableDate(date);
            var value=DateTime.ParseExact(normalized!, "yyyy:MM:dd HH:mm:ss",CultureInfo.InvariantCulture);
            return PersonDateFormatting.Date(value,language)+" "+value.ToString("HH:mm:ss",CultureInfo.InvariantCulture);
        }
        catch (FormatException) { return date; }
    }

    public static void Preserve(string original, string result,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (ImageExifReader.IsSameSourcePath(original, result))
            return;
        using var reader = new ImageExifReader();
        PreserveReadMetadata(reader.Read(original,token),reader.Read(result,token),result,reader,token);
    }

    // CopyAll has already read both files. Use those exact observations
    // instead of starting two more ExifTool reads for the same dates.
    internal static void PreserveReadMetadata(ImageExifData source,ImageExifData observed,
        string result,ImageExifReader reader,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var sourceTags = ParseJson(source.Json);
        var resultTags = ParseJson(observed.Json);
        // Compare time VALUES, not the punctuation used by the scanner.
        // ExifTool may normalize 2022/01/30 into 2022:01:30, which is
        // not a change of date. Write only genuinely different fields.
        var different = ProtectedTags
            .Where(tag => !SameProtectedTag(tag.WriteTag,
                sourceTags[tag.WriteTag], resultTags[tag.WriteTag]))
            .ToDictionary(tag => tag.WriteTag,
                tag => sourceTags[tag.WriteTag], StringComparer.Ordinal);
        if (different.Count == 0) return;
        if (RawImageSource.IsRawPath(result))
            throw new InvalidDataException(
                "Externes RAW-Ergebnis hat das ursprüngliche Aufnahmedatum verändert.");

        // Log tag IDENTIFIERS only, never the user's photo timestamps.
        PCasaDiagnostics.WriteMessage("Image.Edit.ExifDateRepair",
            "Restoring protected date tags on staged result: " +
            string.Join(", ", different.Keys));

        using (var writer = new ExifToolKeywordWriter.Session())
            writer.WriteExactExifDates(result, different, token);

        // Reject before publication if the native writer failed, ignored a
        // format-specific tag, or unintentionally changed another date field.
        var verified = ParseJson(reader.Read(result, token).Json);
        if (!SameTags(sourceTags, verified))
        {
            ReportDateDifferences("Image.Edit.ExifDateRepairRemaining",
                sourceTags, verified);
            throw new InvalidDataException(
                "Exif-Aufnahmedaten des Originals konnten nicht vollständig wiederhergestellt werden.");
        }
    }

    public static void VerifyUnchanged(string original, string result,
        CancellationToken token = default)
    {
        using var reader = new ImageExifReader();
        var expected = ParseJson(reader.Read(original, token).Json);
        var actual = ParseJson(reader.Read(result, token).Json);
        if (!SameTags(expected, actual))
        {
            ReportDateDifferences("Image.Edit.ExifDateMismatch",
                expected, actual);
            throw new InvalidDataException(
                "Bildbearbeitung hat EXIF-Aufnahme- oder Digitalisierungsdatum verändert.");
        }
    }

    public static void SaveExplicit(string path, Fields updated,
        CancellationToken token = default, UndoOptions? undoOptions = null)
        =>SaveExplicitCore(path,updated,token,false);

    internal static (OriginalFileMutationReceipts.MetadataHashProof? Proof,ImageExifData? Exif)
        SaveExplicitCore(string path,Fields updated,CancellationToken token,bool captureHash,bool preserveWriteStamp=false)
    {
        if (RawImageSource.IsRawPath(path))
            throw new NotSupportedException(
                "EXIF-Datumsbearbeitung in RAW-Dateien ist nicht freigegeben.");
        var normalized = new Fields(
            ParseEditableDate(updated.DateTimeOriginal),
            ParseEditableDate(updated.CreateDate),
            ParseEditableDate(updated.ModifyDate));
        using var lease = SourceFileLocks.Enter(path, token);
        var initial = ReadFields(path, token);
        if (normalized == initial) return default;
        var beforeModifiedUtc = File.GetLastWriteTimeUtc(path);
        var beforeCreatedUtc = File.GetCreationTimeUtc(path);
        using var writerLease = MetadataWriteScope.RentWriter();
        var writer = writerLease.Value;
        writer.CaptureMetadataHash=captureHash;
        var changes = new Dictionary<string, string?>();
        void Add(string exif, string xmp, string? before, string? after)
        {
            if (string.Equals(before, after, StringComparison.Ordinal)) return;
            if (PartialPhotoDate.TryParse(after, out var partial))
            {
                changes[exif] = null;
                changes[xmp] = partial.Canonical;
            }
            else
            {
                changes[exif] = after;
                if (PartialPhotoDate.TryParse(before, out _)) changes[xmp] = null;
            }
        }
        Add("EXIF:DateTimeOriginal", "XMP-exif:DateTimeOriginal", initial.DateTimeOriginal, normalized.DateTimeOriginal);
        Add("EXIF:CreateDate", "XMP-exif:DateTimeDigitized", initial.CreateDate, normalized.CreateDate);
        Add("EXIF:ModifyDate", "XMP-xmp:ModifyDate", initial.ModifyDate, normalized.ModifyDate);
        writer.WriteExactExifDates(path, changes, token);
        var verified = writer.LastVerifiedExif is { } confirmed
            ? FieldsFromJson(confirmed.Json) : ReadFields(path, CancellationToken.None);
        if (verified != normalized)
            throw new InvalidDataException(
                "Gespeicherte EXIF-Datumsfelder stimmen nicht mit der Eingabe überein.");
        // ExifTool's -P preserves last-write timestamps by default. An
        // EXPLICIT metadata edit must advance the file revision so the
        // catalog cache and file watchers recognize its new EXIF fields.
        var now = DateTime.UtcNow;
        // ExifTool replaces the native file through a temporary. Retain the
        // filesystem CREATION date even though this intentional edit must
        // advance its LAST MODIFIED revision.
        File.SetCreationTimeUtc(path, beforeCreatedUtc);
        File.SetLastWriteTimeUtc(path, preserveWriteStamp?beforeModifiedUtc:now > beforeModifiedUtc
            ? now : beforeModifiedUtc.AddMilliseconds(1));
        return (writer.LastMetadataHash,writer.LastVerifiedExif);
    }

    // Other services must not write arbitrary -stay_open commands. This
    // whitelist is also the allowed set of restore tags for external editors.
    internal static bool IsAllowedTag(string tag) =>
        ProtectedExifDateTags.IsAllowedTag(tag);

    internal static IReadOnlyDictionary<string, string?> ParseJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var o = doc.RootElement;
        if (o.ValueKind == JsonValueKind.Array && o.GetArrayLength() == 1)
            o = o[0];
        if (o.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("EXIF enthält kein gültiges JSON-Objekt.");

        var tags = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (writeTag, readTag) in ProtectedTags)
        {
            var alternate = readTag.StartsWith("ExifIFD:", StringComparison.Ordinal)
                ? "IFD0:" + readTag["ExifIFD:".Length..] : readTag;
            JsonElement field;
            if (!o.TryGetProperty(readTag, out field) &&
                !o.TryGetProperty(alternate, out field))
                tags.Add(writeTag, null);
            else
                tags.Add(writeTag, field.ValueKind == JsonValueKind.String
                    ? field.GetString()
                    : field.ValueKind == JsonValueKind.Number
                        ? field.GetRawText() : null);
        }
        return tags;
    }

    private static void ReportDateDifferences(string eventName,
        IReadOnlyDictionary<string, string?> expected,
        IReadOnlyDictionary<string, string?> actual)
    {
        // Report only field NAMES, never embedded capture dates or paths.
        var differing = ProtectedTags
            .Where(t => !SameProtectedTag(t.WriteTag,
                expected[t.WriteTag], actual[t.WriteTag]))
            .Select(t => t.WriteTag);
        PCasaDiagnostics.WriteMessage(eventName,
            "Protected date tag mismatch: " + string.Join(", ", differing));
    }

    // The strict safety invariant is *semantic* date equality. Only a
    // recognizable, fully valid date can be normalized; missing dates,
    // different clock times, zone offsets, subseconds and unrecognized
    // values continue to be compared EXACTLY. No local timezone conversion.
    internal static bool SameProtectedTag(string tag, string? original,
        string? candidate)
    {
        if (string.Equals(original, candidate, StringComparison.Ordinal))
            return true;
        if (original is null || candidate is null)
            return false;
        if (tag.StartsWith("XMP-", StringComparison.Ordinal) &&
            PartialPhotoDate.TryParse(original, out var a) && PartialPhotoDate.TryParse(candidate, out var b))
            return a == b;
        return TryNormalizeProtectedDate(tag, original, out var left) &&
            TryNormalizeProtectedDate(tag, candidate, out var right) &&
            string.Equals(left, right, StringComparison.Ordinal);
    }

    private static readonly string[] DateSeparators =
        ["yyyy:MM:dd", "yyyy/MM/dd", "yyyy-MM-dd", "yyyy.MM.dd"];

    private static readonly Regex ValidOptionalTimestampSuffix = new(
        @"^(?:\.\d+)?(?:Z|[+-](?:0\d|1\d|2[0-3]):[0-5]\d)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static bool TryNormalizeProtectedDate(string tag, string raw,
        out string normalized)
    {
        normalized = "";
        if (tag == "IPTC:DateCreated")
        {
            if (!DateOnly.TryParseExact(raw, DateSeparators,
                    CultureInfo.InvariantCulture, DateTimeStyles.None,
                    out var dateOnly)) return false;
            normalized = dateOnly.ToString("yyyy-MM-dd",
                CultureInfo.InvariantCulture);
            return true;
        }
        // EXIF timestamps do not contain timezone information; its
        // dedicated OffsetTime* and SubSecTime* tags must stay exact.
        var isExif = tag.StartsWith("EXIF:", StringComparison.Ordinal);
        if (isExif && tag is not ("EXIF:DateTimeOriginal" or
            "EXIF:CreateDate" or "EXIF:ModifyDate")) return false;
        if (tag.StartsWith("IPTC:", StringComparison.Ordinal)) return false;
        if (!isExif && !tag.StartsWith("XMP-", StringComparison.Ordinal))
            return false;
        if (raw.Length < 19 || raw[10] is not (' ' or 'T'))
            return false;
        if (!DateOnly.TryParseExact(raw[..10], DateSeparators,
                CultureInfo.InvariantCulture, DateTimeStyles.None,
                out var date)) return false;
        if (!TimeOnly.TryParseExact(raw.Substring(11, 8), "HH:mm:ss",
                CultureInfo.InvariantCulture, DateTimeStyles.None,
                out var time)) return false;
        var suffix = raw[19..];
        if (isExif && suffix.Length != 0) return false;
        if (!ValidOptionalTimestampSuffix.IsMatch(suffix)) return false;
        normalized = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            + "T" + time.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
            + suffix;
        return true;
    }

    private static bool SameTags(IReadOnlyDictionary<string, string?> a,
        IReadOnlyDictionary<string, string?> b) =>
        ProtectedTags.All(t => SameProtectedTag(t.WriteTag,
            a[t.WriteTag], b[t.WriteTag]));
}

/// <summary>Strict known smartphone filename timestamps; never guess a clock time.</summary>
public static class PhotoDateFromFilename
{
    public sealed record Detected(DateOnly Date, TimeOnly? Time)
    {
        public string AsExifDateTime => Time is { } time
            ? Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                  .Replace('-', ':') +
              " " + time.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
            : "";
    }

    private static readonly Regex Compact = new(
        @"(?<!\d)(?<date>20\d{6})[_\- ](?<time>\d{6})(?<fraction>\d{0,3})(?!\d)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Separated = new(
        @"(?<!\d)(?<date>20\d{2}[-_.]\d{2}[-_.]\d{2})[_ T-](?<time>\d{2}[-:.]\d{2}[-:.]\d{2})(?!\d)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex WhatsApp = new(
        @"^(?:IMG|VID)[-_](?<date>20\d{6})[-_]WA\d+(?:[-_].*)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant |
        RegexOptions.IgnoreCase);

    public static Detected? Recognize(string filename)
    {
        var name = Path.GetFileNameWithoutExtension(filename);
        foreach (var match in new[] { Compact.Match(name), Separated.Match(name) })
        {
            if (!match.Success) continue;
            var day = match.Groups["date"].Value.Replace("-", "")
                .Replace("_", "").Replace(".", "");
            var clock = match.Groups["time"].Value.Replace("-", "")
                .Replace(":", "").Replace(".", "");
            if (DateOnly.TryParseExact(day, "yyyyMMdd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date) &&
                TimeOnly.TryParseExact(clock, "HHmmss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var time))
                return new Detected(date, time);
        }
        var whatsapp = WhatsApp.Match(name);
        if (whatsapp.Success &&
            DateOnly.TryParseExact(whatsapp.Groups["date"].Value,
                "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var whatsappDate))
            return new Detected(whatsappDate, null);
        return null;
    }
}
