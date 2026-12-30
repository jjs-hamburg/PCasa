using System.IO;

namespace PCasa.App.Services;

/// <summary>
/// Copy camera/capture and descriptive metadata from a source image to an
/// already-rendered external result. Never convert layered PSD pixels.
/// ExifTool's -TagsFromFile is restricted to metadata groups; not Photoshop
/// image resources, previews, ICC color profiles or the layer/mask payload.
/// </summary>
public static class ExternalResultMetadata
{
    public static void CopyAll(string original, string result,
        CancellationToken token = default,bool preserveProtectedDates=false,bool preserveResultRegions=false)
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(original) || !File.Exists(result))
            throw new FileNotFoundException("Metadatenquelle oder Ergebnis fehlt.");
        if (Path.GetFullPath(original).Equals(Path.GetFullPath(result),
            StringComparison.OrdinalIgnoreCase))
            return;
        using var reader = new ImageExifReader();
        var before = reader.Read(original, token,includeRegionHistory:true);

        using var writer=new ExifToolKeywordWriter.Session();
        var commands=ExifToolKeywordWriter.Session.EditMetadataCopyCommands(original);
        // No known external pixel transform: archive the source rectangles
        // rather than copying invalid active face regions into the result.
        var regions=preserveResultRegions?new XmpFaceRegions.PreparedRegions(null,null):XmpFaceRegions.PrepareUnmapped(before.Json);
        commands.Add("--"+XmpFaceRegions.Tag);
        if(preserveResultRegions||regions.History is not null)commands.Add("--"+XmpFaceRegions.HistoryTag);
        if(!preserveProtectedDates)
            commands.AddRange(["-XMP-exif:DateTimeOriginal<EXIF:DateTimeOriginal",
                "-XMP-tiff:Make<EXIF:Make","-XMP-tiff:Model<EXIF:Model",
                "-XMP-exif:GPSLatitude<Composite:GPSLatitude","-XMP-exif:GPSLongitude<Composite:GPSLongitude"]);
        var replacements=new List<string>();
        if(!preserveResultRegions&&XmpFaceRegions.Structure(reader.Read(result,token).Json) is not null)
            replacements.Add(XmpFaceRegions.Command(null));
        if(regions.History is not null)replacements.Add(XmpFaceRegions.HistoryCommand(regions.History));
        writer.WritePrivateCandidateMetadata(original,result,token,commands,replacements);

        var after = reader.Read(result, token,includeRegionHistory:regions.History is not null);
        if(preserveProtectedDates)
        {
            ExifDateMetadata.PreserveReadMetadata(before,after,result,reader,token);
            after=reader.Read(result,token,includeRegionHistory:regions.History is not null);
        }
        if(!preserveResultRegions&&(XmpFaceRegions.Structure(after.Json) is not null ||
            regions.History is not null&&!XmpFaceRegions.Equivalent(regions.History,XmpFaceRegions.HistoryStructure(after.Json))))
            throw new InvalidDataException("Externe XMP-Gesichtsregionen konnten nicht sicher archiviert werden.");
        if (!string.IsNullOrWhiteSpace(before.DateTimeOriginal) &&
            !string.Equals(before.DateTimeOriginal, after.DateTimeOriginal,
                StringComparison.Ordinal))
            throw new InvalidDataException(
                "Originales Aufnahmedatum wurde nicht vollständig übertragen.");
        if (!string.IsNullOrWhiteSpace(before.CameraMake) &&
            !string.Equals(before.CameraMake, after.CameraMake,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Kamerahersteller wurde nicht übertragen.");
        if (!string.IsNullOrWhiteSpace(before.CameraModel) &&
            !string.Equals(before.CameraModel, after.CameraModel,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Kameramodell wurde nicht übertragen.");
        if (before.GpsLatitude is double latitude &&
            before.GpsLongitude is double longitude &&
            (after.GpsLatitude is not double resultLat ||
             after.GpsLongitude is not double resultLon ||
             Math.Abs(latitude - resultLat) > .00001 ||
             Math.Abs(longitude - resultLon) > .00001))
            throw new InvalidDataException("GPS-Koordinaten wurden nicht übertragen.");
        ExifToolKeywordWriter.PreserveImageKeywords(original, result, token);
    }
}
