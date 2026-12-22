using System.Globalization;
using System.Text.RegularExpressions;

namespace PCasa.App.Services;

// XMP permits reduced date precision. Never convert these values into a
// complete native timestamp. Bounds are for sorting/filtering only.
internal readonly record struct PartialPhotoDate(int Year, int? Month, int? Day)
{
    internal int Precision => Day.HasValue ? 3 : Month.HasValue ? 2 : 1;
    internal DateTime FirstDay => new(Year, Month ?? 1, Day ?? 1);
    internal DateTime LastDay => new(Year, Month ?? 12,
        Day ?? DateTime.DaysInMonth(Year, Month ?? 12));
    internal string Canonical => Year.ToString("D4", CultureInfo.InvariantCulture) +
        (Month is int m ? ":" + m.ToString("D2", CultureInfo.InvariantCulture) : "") +
        (Day is int d ? ":" + d.ToString("D2", CultureInfo.InvariantCulture) : "");
    internal string Display => Day is int d ? $"{d:D2}.{Month:D2}.{Year:D4}" :
        Month is int m ? $"{m:D2}.{Year:D4}" : $"{Year:D4}";

    internal static bool TryParse(string? source, out PartialPhotoDate result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(source)) return false;
        // Accept ExifTool's colon form, ISO XMP and UI's German date form.
        var s = source.Trim();
        if (s.Length is < 4 or > 10) return false;
        var match = Regex.Match(s, @"^(?<y>[0-9]{4})(?:[:-](?<m>[0-9]{2})(?:[:-](?<d>[0-9]{2}))?)?$");
        if (!match.Success)
            match = Regex.Match(s, @"^(?:(?<d>[0-9]{1,2})\.)?(?<m>[0-9]{1,2})\.(?<y>[0-9]{4})$");
        if (!match.Success) return false;
        int? Read(string key) => match.Groups[key].Success ?
            int.Parse(match.Groups[key].Value, CultureInfo.InvariantCulture) : null;
        var y = Read("y")!.Value;
        var m = Read("m");
        var d = Read("d");
        if (y is < 1900 or > 9999 || m is < 1 or > 12 ||
            d.HasValue && (!m.HasValue || d.Value < 1 || d.Value > DateTime.DaysInMonth(y, m.Value)))
            return false;
        result = new(y, m, d);
        return true;
    }
}
