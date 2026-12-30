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

        var existing=reader.Read(result,token);
        using var writer=new ExifToolKeywordWriter.Session();
        // Copying a group does not remove a value absent from the source.
        // Clear conflicting capture-only fields before copying their original
        // values, including the case where the original never had GPS.
        var clear=new List<string>();
        if(before.GpsLatitude!=existing.GpsLatitude||before.GpsLongitude!=existing.GpsLongitude||
            before.GpsAltitude!=existing.GpsAltitude)
            clear.AddRange(["-GPS:all=","-XMP-exif:GPSLatitude=","-XMP-exif:GPSLongitude=",
                "-XMP-exif:GPSAltitude=","-XMP-exif:GPSAltitudeRef="]);
        if(before.CameraMake is null&&existing.CameraMake is not null)
            clear.AddRange(["-EXIF:Make=","-XMP-tiff:Make="]);
        if(before.CameraModel is null&&existing.CameraModel is not null)
            clear.AddRange(["-EXIF:Model=","-XMP-tiff:Model="]);
        var relations=PortableMediaRelations.Values(before.Json);
        if(!relations.ToHashSet(StringComparer.Ordinal).SetEquals(PortableMediaRelations.Values(existing.Json)))
            clear.Add("-XMP-dc:Relation=");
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
        if(!preserveResultRegions&&XmpFaceRegions.Structure(existing.Json) is not null)
            replacements.Add(XmpFaceRegions.Command(null));
        if(regions.History is not null)replacements.Add(XmpFaceRegions.HistoryCommand(regions.History));
        writer.WritePrivateCandidateMetadata(original,result,token,clear,commands,replacements);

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
        static bool SameCoordinate(double? a,double? b)=>a is null?b is null:
            b is double value&&Math.Abs(a.Value-value)<.00001;
        if(!SameCoordinate(before.GpsLatitude,after.GpsLatitude)||
            !SameCoordinate(before.GpsLongitude,after.GpsLongitude)||
            !SameCoordinate(before.GpsAltitude,after.GpsAltitude))
            throw new InvalidDataException("GPS-Koordinaten wurden nicht übertragen.");
        if(!relations.ToHashSet(StringComparer.Ordinal).SetEquals(PortableMediaRelations.Values(after.Json)))
            throw new InvalidDataException("Originale XMP-Verknüpfungen wurden nicht übertragen.");
        writer.PreserveImageKeywords(original,result,token,verifyOnly:false);
    }
}
