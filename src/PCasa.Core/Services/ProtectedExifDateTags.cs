using System.Globalization;
using System.Text.RegularExpressions;

namespace PCasa.App.Services;

// One shared whitelist for native metadata writes and date preservation.
internal static class ProtectedExifDateTags
{
    internal static readonly (string WriteTag, string ReadTag)[] ProtectedTags =
    [
        ("EXIF:DateTimeOriginal", "ExifIFD:DateTimeOriginal"),
        ("EXIF:CreateDate", "ExifIFD:CreateDate"),
        ("EXIF:ModifyDate", "IFD0:ModifyDate"),
        ("EXIF:SubSecTimeOriginal", "ExifIFD:SubSecTimeOriginal"),
        ("EXIF:SubSecTimeDigitized", "ExifIFD:SubSecTimeDigitized"),
        ("EXIF:SubSecTime", "ExifIFD:SubSecTime"),
        ("EXIF:OffsetTimeOriginal", "ExifIFD:OffsetTimeOriginal"),
        ("EXIF:OffsetTimeDigitized", "ExifIFD:OffsetTimeDigitized"),
        ("EXIF:OffsetTime", "ExifIFD:OffsetTime"),
        ("XMP-exif:DateTimeOriginal", "XMP-exif:DateTimeOriginal"),
        ("XMP-exif:DateTimeDigitized", "XMP-exif:DateTimeDigitized"),
        ("XMP-xmp:CreateDate", "XMP-xmp:CreateDate"),
        ("XMP-xmp:ModifyDate", "XMP-xmp:ModifyDate"),
        ("XMP-photoshop:DateCreated", "XMP-photoshop:DateCreated"),
        ("IPTC:DateCreated", "IPTC:DateCreated"),
        ("IPTC:TimeCreated", "IPTC:TimeCreated")
    ];

    internal static bool IsAllowedTag(string tag) =>
        ProtectedTags.Any(t => t.WriteTag.Equals(tag, StringComparison.Ordinal));

    // Both the staged native writer and edit-preservation code read the
    // same physical EXIF fields and apply the same strict value comparison.
    internal static string AlternateReadTag(string readTag) =>
        readTag.StartsWith("ExifIFD:",StringComparison.Ordinal)
            ? "IFD0:"+readTag["ExifIFD:".Length..] : readTag;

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

}
