using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using PCasa.App.Services;
using PCasa.App.Models;
using PCasa.App.Data;

namespace PCasa.App;

public partial class MainWindow
{
    private sealed record InfoBatchRow(long Id,string Path,long Size,int Width,int Height,
        DateTime WriteUtc,DateTime? CreatedUtc,ExifDateMetadata.Fields Dates,bool HasExif,
        string? Capture,string Camera,string CameraMake,string? Keywords,double? Latitude,double? Longitude);
    private sealed record InfoBatchItem(long ImageId,string Path,string? Destination=null,
        ExplicitExifDateRecipe? Date=null,string? OriginalHash=null,string? IntermediatePath=null,bool StageDone=false);
    private sealed record InfoBatchRecipe(long[] ImageIds,InfoBatchItem[] Items,string? UndoOf=null);
    private sealed record InfoBatchPreview(string File,string Result,string Status,InfoBatchItem? Item)
    {
        public bool Conflict=>Item is null && Status!=UiLanguage.T("Unverändert");
        public string Detail=>string.IsNullOrEmpty(Status)?Result:
            string.IsNullOrEmpty(Result)?Status:Result+" · "+Status;
    }
    private sealed record DateBatchOptions(int Mode,int?[] Parts,bool Capture,bool Digitalized,
        bool ExifModified,bool Created,bool Modified,ExifDateMetadata.Fields? Exact=null);
    private sealed record RenameBatchOptions(string Pattern,string Prefix,string Suffix,string Search,
        string Replace,bool Regex,int RemoveAt,int RemoveCount,int Case,int Start,int Digits,bool Pair,bool Numbering=false,int DateSource=0,string ExtensionFrom="",string ExtensionTo="",bool NumberOnlyDuplicates=false);
    private const string InfoBatchRecipeType="info-batch-edit-v1";

    // Read the same revision-qualified local catalog as the compact sidebar.
    // Selected IDs are captured once, even when search inversion selected
    // hidden originals. No arbitrary replacement or second selection model.
    private InfoBatchRow[] LoadInfoBatchRows(long[] ids,string[]? paths=null,CancellationToken token=default)
    {
        using var db=_database.OpenConnection();
        var result=new List<InfoBatchRow>();
        var chunks=paths is null?ids.Select(id=>id.ToString(CultureInfo.InvariantCulture)).Chunk(400):
            paths.Distinct(StringComparer.OrdinalIgnoreCase).Chunk(400);
        
        foreach(var chunk in chunks)
        {
            token.ThrowIfCancellationRequested();
            using var cmd=db.CreateCommand();
            cmd.CommandText="""
                SELECT i.id,i.local_path,i.file_size,i.width,i.height,i.modified_utc_ticks,
                       i.created_utc_ticks,x.exif_json,x.date_time_original,x.camera_model,
                       x.camera_make,x.gps_latitude,x.gps_longitude,
                t.keywords
                FROM images i LEFT JOIN image_exif x ON x.image_id=i.id
                  AND x.source_modified_utc_ticks=i.modified_utc_ticks AND x.source_file_size=i.file_size
                LEFT JOIN image_tags t ON t.image_id=i.id
                """+" WHERE "+(paths is null?" i.id":" i.local_path COLLATE NOCASE")+" IN ("+
                string.Join(",",chunk.Select((_,i)=>"$v"+i))+");";
            for(int i=0;i<chunk.Length;i++)cmd.Parameters.AddWithValue("$v"+i,
                paths is null?(object)long.Parse(chunk[i],CultureInfo.InvariantCulture):chunk[i]);
            using var rows=cmd.ExecuteReader();
            while(rows.Read())
            {
                token.ThrowIfCancellationRequested();
                string? exif=rows.IsDBNull(7)?null:rows.GetString(7);
                ExifDateMetadata.Fields dates=new(null,null,null);
                if(exif is not null)
                {
                    try{dates=ExifDateMetadata.FieldsFromJson(exif);}
                    catch(JsonException ex){PCasaDiagnostics.Write("Sidebar.ExifDates",ex);exif=null;}
                }
                var path=rows.GetString(1);
                var dimensions=CatalogMediaFormats.IsRawPath(path)
                    ? RawInfoDimensions(exif)
                    : (Width:rows.IsDBNull(3)?0:rows.GetInt32(3),Height:rows.IsDBNull(4)?0:rows.GetInt32(4));
                result.Add(new InfoBatchRow(rows.GetInt64(0),path,rows.GetInt64(2),
                    dimensions.Width,dimensions.Height,new DateTime(rows.GetInt64(5),DateTimeKind.Utc),
                    rows.IsDBNull(6)?null:new DateTime(rows.GetInt64(6),DateTimeKind.Utc),
                    dates,exif is not null,
                    rows.IsDBNull(8)?null:rows.GetString(8),rows.IsDBNull(9)?"":rows.GetString(9),
                    rows.IsDBNull(10)?"":rows.GetString(10),rows.IsDBNull(13)?null:rows.GetString(13),
                    rows.IsDBNull(11)?null:rows.GetDouble(11),rows.IsDBNull(12)?null:rows.GetDouble(12)));
            }
        }
        if(paths is not null)return result.ToArray();
        var order=ids.Select((id,i)=>(id,i)).ToDictionary(x=>x.id,x=>x.i);
        return result.OrderBy(row=>order[row.Id]).ToArray();
    }

    internal static int?[] ParseInfoDateParts(string date,string time,int mode)
    {
        var result=new int?[6];
        void Parse(string text,char separator,int offset)
        {
            if(string.IsNullOrWhiteSpace(text))return;
            var fields=text.Trim().Split(separator);
            if(offset==0&&mode==0&&fields.Length==1&&fields[0].Length==4)
            {fields=["","",fields[0]];}
            else if(offset==0&&mode==0&&fields.Length==2&&fields[1].Length==4)
            {fields=["",fields[0],fields[1]];}
            if(fields.Length>3)throw new FormatException("Ungültiges Datum oder Uhrzeit.");
            for(int i=0;i<fields.Length;i++)
            {
                if(string.IsNullOrWhiteSpace(fields[i]))continue;
                if(!int.TryParse(fields[i],NumberStyles.Integer,CultureInfo.InvariantCulture,out int value)||
                    value is < -999999 or > 999999)throw new FormatException("Ungültiges Datum oder Uhrzeit.");
                result[offset+i]=value;
            }
        }
        Parse(date,'.',0);Parse(time,':',3);return result;
    }

    private static DateTime ParseBatchDate(string value)
        =>DateTime.ParseExact(ExifDateMetadata.ParseEditableDate(value)!,"yyyy:MM:dd HH:mm:ss",CultureInfo.InvariantCulture);

    // Empty absolute components are unchanged, not defaults. Month/year
    // offsets deliberately reject invalid day combinations rather than clamp.
    internal static DateTime TransformInfoDate(DateTime? source,int mode,int?[] parts)
    {
        if(parts.Length!=6)throw new FormatException("Ungültiges Datum.");
        if(mode==0)
        {
            if(source is null&&parts.Any(v=>!v.HasValue))
                throw new FormatException("Fehlendes Datum: alle sechs Felder erforderlich.");
            var d=source??DateTime.MinValue;
            var result=new DateTime(parts[2]??d.Year,parts[1]??d.Month,parts[0]??d.Day,
                parts[3]??d.Hour,parts[4]??d.Minute,parts[5]??d.Second);
            if(result.Year<1900)throw new FormatException("Ungültiges Datum.");
            return result.AddTicks(d.Ticks%TimeSpan.TicksPerSecond);
        }
        if(source is not DateTime original)throw new FormatException("Fehlendes Datum.");
        var months=checked((original.Year-1)*12+original.Month-1+(parts[2]??0)*12+(parts[1]??0));
        if(months<0)throw new FormatException("Ungültiges Datum.");
        var shift=new DateTime(months/12+1,months%12+1,original.Day,original.Hour,original.Minute,original.Second)
            .AddTicks(original.Ticks%TimeSpan.TicksPerSecond)
            .AddDays(parts[0]??0).AddHours(parts[3]??0).AddMinutes(parts[4]??0).AddSeconds(parts[5]??0);
        if(shift.Year<1900)throw new FormatException("Ungültiges Datum.");
        return shift;
    }

    // A missing native date has no implicit month/day/clock. Store only
    // contiguous known components in XMP, or a full EXIF date if supplied.
    internal static string TransformPhotoDate(string? source,int mode,int?[] parts)
    {
        if(parts.Length!=6)throw new FormatException("Ungültiges Datum.");
        // An explicitly supplied year defines the new precision, even
        // when replacing an existing complete EXIF timestamp.
        if(mode==0&&parts[2] is int explicitYear)
        {
            var explicitMonth=parts[1];var explicitDay=parts[0];
            if(explicitYear<1900||explicitYear>9999||explicitMonth is <1 or >12||
                explicitDay.HasValue&&(!explicitMonth.HasValue||explicitDay.Value<1||explicitDay.Value>DateTime.DaysInMonth(explicitYear,explicitMonth.Value)))
                throw new FormatException("Ungültiges Datum.");
            if(parts.Skip(3).All(v=>!v.HasValue))
                return new PartialPhotoDate(explicitYear,explicitMonth,explicitDay).Canonical;
            if(explicitMonth is not int monthValue||explicitDay is not int dayValue||parts.Skip(3).Any(v=>!v.HasValue))
                throw new FormatException("Für eine neue Uhrzeit sind vollständiger Tag und vollständige Uhrzeit erforderlich.");
            return new DateTime(explicitYear,monthValue,dayValue,parts[3]!.Value,parts[4]!.Value,parts[5]!.Value)
                .ToString("yyyy:MM:dd HH:mm:ss",CultureInfo.InvariantCulture);
        }
        if(source is not null&&!PartialPhotoDate.TryParse(source,out _))
            return TransformInfoDate(ParseBatchDate(source),mode,parts)
                .ToString("yyyy:MM:dd HH:mm:ss",CultureInfo.InvariantCulture);
        if(mode!=0)throw new FormatException("Fehlendes Datum.");
        PartialPhotoDate.TryParse(source,out var previous);
        int? year=parts[2]??(previous.Year>0?(int?)previous.Year:null);
        var month=parts[1]??previous.Month;
        var day=parts[0]??previous.Day;
        if(year is not int y||y<1900||y>9999||month is <1 or >12||
            day.HasValue&&(!month.HasValue||day.Value<1||day.Value>DateTime.DaysInMonth(y,month.Value)))
            throw new FormatException("Ungültiges Datum.");
        if(parts.Skip(3).All(v=>!v.HasValue))
            return new PartialPhotoDate(y,month,day).Canonical;
        if(month is not int m||day is not int d||parts.Skip(3).Any(v=>!v.HasValue))
            throw new FormatException("Für eine neue Uhrzeit sind vollständiger Tag und vollständige Uhrzeit erforderlich.");
        return new DateTime(y,m,d,parts[3]!.Value,parts[4]!.Value,parts[5]!.Value)
            .ToString("yyyy:MM:dd HH:mm:ss",CultureInfo.InvariantCulture);
    }

    private static string? ReadDate(string? value)
    {
        if(string.IsNullOrEmpty(value))return null;
        try{return ExifDateMetadata.ParseEditableDate(value);}catch(FormatException){return null;}
    }
    private static string? InfoDateSourceValue(InfoBatchRow row,int index)=>index switch
    {
        0=>ReadDate(FilenameCaptureDateWriter.IsMp4(row.Path)?row.Capture:row.Dates.DateTimeOriginal),
        1=>ReadDate(row.Dates.CreateDate),2=>ReadDate(row.Dates.ModifyDate),
        3=>row.CreatedUtc?.ToLocalTime().ToString("yyyy:MM:dd HH:mm:ss",CultureInfo.InvariantCulture),
        4=>row.WriteUtc.ToLocalTime().ToString("yyyy:MM:dd HH:mm:ss",CultureInfo.InvariantCulture),_=>null
    };
    private static string FormatRenameDateToken(string? value,bool clock)
    {
        if(value is null)throw new FormatException("Datum der gewählten Quelle fehlt.");
        if(PartialPhotoDate.TryParse(value,out var partial))
        {
            if(clock)throw new FormatException("Uhrzeit der gewählten Quelle fehlt.");
            return partial.Canonical.Replace(":","");
        }
        return ParseBatchDate(value).ToString(clock?"HHmmss":"yyyyMMdd",CultureInfo.InvariantCulture);
    }

    private static DateTime LocalStampToUtc(DateTime local)
    {
        var zone=TimeZoneInfo.Local;
        if(zone.IsInvalidTime(local)||zone.IsAmbiguousTime(local))
            throw new FormatException("Mehrdeutige oder ungültige Ortszeit.");
        return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local,DateTimeKind.Unspecified),zone);
    }

    private static InfoBatchPreview[] PlanInfoDates(InfoBatchRow[] rows,DateBatchOptions options,CancellationToken token)
    {
        var list=new List<InfoBatchPreview>(rows.Length);
        foreach(var row in rows)
        {
            token.ThrowIfCancellationRequested();
            string name=Path.GetFileName(row.Path);
            try
            {
                bool editExif=options.Capture||options.Digitalized||options.ExifModified;
                if(!editExif&&!options.Created&&!options.Modified)throw new FormatException("Keine Datumsfelder ausgewählt.");
                if(options.Mode<2&&!options.Parts.Any(v=>v.HasValue))
                    throw new FormatException("Keine Datumskomponenten eingegeben.");
                if(options.Mode==3&&options.Exact is null)throw new FormatException("Ungültiges Datum.");
                if(editExif&&(!CanManuallyEditExifDates(row.Path)||!row.HasExif))
                    throw new FormatException("EXIF-Datumsbearbeitung für diese Datei nicht unterstützt.");
                var created=row.CreatedUtc??throw new FormatException("Erstellungsdatum fehlt im Katalog.");
                var old=row.Dates;
                DateTime Apply(DateTime? before)
                {
                    if(options.Mode!=2)return TransformInfoDate(before,options.Mode,options.Parts);
                    var recognized=PhotoDateFromFilename.Recognize(name)
                        ??throw new FormatException("Im Dateinamen wurde kein gültiges Aufnahmedatum gefunden.");
                    // A date-only filename preserves the actual time of EACH
                    // field. No midnight or other invented capture time.
                    if(recognized.Time is null&&before is null)throw new FormatException("Der Dateiname enthält nur ein Datum. Bitte die Uhrzeit ergänzen.");
                    return recognized.Date.ToDateTime(recognized.Time??TimeOnly.FromDateTime(before!.Value));
                }
                string? Exif(string? before,bool selected,string? exact)=>!selected?before:
                    options.Mode==3?exact:options.Mode==2?
                        Apply(before is null?null:ParseBatchDate(before)).ToString("yyyy:MM:dd HH:mm:ss",CultureInfo.InvariantCulture):
                        TransformPhotoDate(before,options.Mode,options.Parts);
                var after=new ExifDateMetadata.Fields(Exif(old.DateTimeOriginal,options.Capture,options.Exact?.DateTimeOriginal),
                    Exif(old.CreateDate,options.Digitalized,options.Exact?.CreateDate),Exif(old.ModifyDate,options.ExifModified,options.Exact?.ModifyDate));
                var newCreated=options.Created?LocalStampToUtc(Apply(created.ToLocalTime())):created;
                var newWrite=options.Modified?LocalStampToUtc(Apply(row.WriteUtc.ToLocalTime())):
                    after!=old?SourceRevisionPolicy.NextWriteTime(row.WriteUtc):row.WriteUtc;
                var values=new List<string>();
                if(options.Capture)values.Add(UiLanguage.T("Aufnahmedatum")+": "+ExifDateMetadata.DisplayDate(old.DateTimeOriginal,UiLanguage.Current.Code)+" → "+ExifDateMetadata.DisplayDate(after.DateTimeOriginal,UiLanguage.Current.Code));
                if(options.Digitalized)values.Add(UiLanguage.T("Digitalisierungsdatum")+": "+ExifDateMetadata.DisplayDate(old.CreateDate,UiLanguage.Current.Code)+" → "+ExifDateMetadata.DisplayDate(after.CreateDate,UiLanguage.Current.Code));
                if(options.ExifModified)values.Add(UiLanguage.T("EXIF-Änderungsdatum")+": "+ExifDateMetadata.DisplayDate(old.ModifyDate,UiLanguage.Current.Code)+" → "+ExifDateMetadata.DisplayDate(after.ModifyDate,UiLanguage.Current.Code));
                if(options.Created)values.Add(UiLanguage.T("Erstellungsdatum")+": "+created.ToLocalTime().ToString("G")+" → "+newCreated.ToLocalTime().ToString("G"));
                if(options.Modified)values.Add(UiLanguage.T("Änderungsdatum")+": "+row.WriteUtc.ToLocalTime().ToString("G")+" → "+newWrite.ToLocalTime().ToString("G"));
                var changed=after!=old||newCreated!=created||newWrite!=row.WriteUtc;
                var item=changed?new InfoBatchItem(row.Id,row.Path,Date:new ExplicitExifDateRecipe(row.Id,row.Path,
                    row.WriteUtc,after,old,created,newCreated,newWrite,editExif)):null;
                list.Add(new(name,string.Join(" · ",values),changed?"":UiLanguage.T("Unverändert"),item));
            }
            catch(Exception ex) when(ex is FormatException or ArgumentException or OverflowException)
            {list.Add(new(name,"",UiLanguage.T(ex.Message),null));}
        }
        return list.ToArray();
    }

    private static bool PairImage(string path)=>CatalogMediaFormats.IsRawPath(path)||
        Path.GetExtension(path).Equals(".jpg",StringComparison.OrdinalIgnoreCase)||
        Path.GetExtension(path).Equals(".jpeg",StringComparison.OrdinalIgnoreCase);

    private InfoBatchRow[] AddInfoRenamePairs(InfoBatchRow[] source,CancellationToken token)
    {
        var extensions=CatalogMediaFormats.KnownExtensions.Where(ext=>PairImage("x"+ext)).ToArray();
        var possible=source.Where(row=>PairImage(row.Path)).SelectMany(row=>extensions.Select(ext=>
            Path.Combine(Path.GetDirectoryName(row.Path)!,Path.GetFileNameWithoutExtension(row.Path)+ext))).ToArray();
        if(possible.Length==0)return source;
        var counterparts=LoadInfoBatchRows([],possible,token);
        return source.Concat(counterparts).DistinctBy(row=>row.Id).ToArray();
    }

    internal static string ApplyInfoNameCase(string name,int mode)=>mode switch
    {
        1=>name.ToUpperInvariant(),
        2=>name.ToLowerInvariant(),
        // Keep separators, digits and punctuation untouched. Each letter-run starts a word.
        3=>Regex.Replace(name.ToLowerInvariant(),@"(?<![\p{L}\p{M}])\p{L}",m=>m.Value.ToUpperInvariant()),
        _=>name
    };

    private static bool ValidBatchName(string value)
    {
        if(!ValidRenamePart(value)||value.Length>240)return false;
        // Windows also reserves device basenames with arbitrary extensions.
        var first=value.Split('.')[0].TrimEnd(' ');
        return !Regex.IsMatch(first,@"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    }

    // Numbered pairs are one logical filename, not two independent photos.
    private static string InfoRenameGroup(InfoBatchRow row,RenameBatchOptions options)
        => options.Pair&&PairImage(row.Path)
            ?Path.Combine(Path.GetDirectoryName(row.Path)!,Path.GetFileNameWithoutExtension(row.Path)):row.Path;

    internal static string InfoRenameMask(string pattern,bool numbering,bool includeNumber)
    {
        if(!numbering)return pattern;
        var mask=pattern.Contains("{Nummer}",StringComparison.Ordinal)?pattern:pattern+"{Nummer}";
        if(includeNumber)return mask;
        // A separator next to an omitted number belongs to that number.
        // Leave other literal characters and the separate prefix/suffix fields intact.
        mask=Regex.Replace(mask,@"([-_ .]+)\{Nummer\}([-_ .]+)","$1");
        mask=Regex.Replace(mask,@"[-_ .]+\{Nummer\}$|^\{Nummer\}[-_ .]+","");
        return mask.Replace("{Nummer}","",StringComparison.Ordinal);
    }

    internal static Dictionary<string,int?> ConditionalInfoRenameNumbers(
        IReadOnlyDictionary<string,string> baseNames,int start)
    {
        var counts=baseNames.Values.GroupBy(name=>name,StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g=>g.Key,g=>g.Count(),StringComparer.OrdinalIgnoreCase);
        var next=new Dictionary<string,long>(StringComparer.OrdinalIgnoreCase);
        var result=new Dictionary<string,int?>(StringComparer.OrdinalIgnoreCase);
        foreach(var (group,name) in baseNames)
        {
            if(counts[name]==1){result[group]=null;continue;}
            long number=next.GetValueOrDefault(name,start);
            result[group]=checked((int)number);
            next[name]=number+1;
        }
        return result;
    }

    private static string RenderInfoRenameName(InfoBatchRow row,RenameBatchOptions options,
        IReadOnlySet<string>? personTags,Regex? searchRegex,int? sequence)
    {
        var mask=InfoRenameMask(options.Pattern,options.Numbering,sequence.HasValue);
        var stem=Path.GetFileNameWithoutExtension(row.Path);
        var name=Regex.Replace(mask,@"\{([^{}]+)\}",m=>m.Groups[1].Value switch
        {
            "Originalname"=>stem,
            "Personen"=>FormatRenamePersonTags(row.Keywords,personTags!),
            "Datum"=>FormatRenameDateToken(InfoDateSourceValue(row,options.DateSource),false),
            "Uhrzeit"=>FormatRenameDateToken(InfoDateSourceValue(row,options.DateSource),true),
            "Ordner"=>Path.GetFileName(Path.GetDirectoryName(row.Path)),
            "Kamera"=>row.Camera.Length>0?row.Camera:throw new FormatException("Kameramodell fehlt."),
            "Nummer" when options.Numbering&&sequence is int number=>number.ToString("D"+options.Digits,CultureInfo.InvariantCulture),
            _=>throw new FormatException("Unbekannter Namensbaustein: "+m.Value)
        });
        if(name.Contains('{')||name.Contains('}'))throw new FormatException("Ungültiges Namensmuster.");
        if(options.Search.Length>0)
            name=searchRegex is null?name.Replace(options.Search,options.Replace,StringComparison.Ordinal):
                searchRegex.Replace(name,options.Replace);
        if(options.RemoveCount>0)
        {
            int at=options.RemoveAt-1;
            if(at<0||at>name.Length-options.RemoveCount)throw new FormatException("Zeichenbereich außerhalb des Namens.");
            name=name.Remove(at,options.RemoveCount);
        }
        return ApplyInfoNameCase(options.Prefix+name+options.Suffix,options.Case);
    }

    private InfoBatchPreview[] PlanInfoRename(InfoBatchRow[] source,RenameBatchOptions options,CancellationToken token)
    {
        var rows=options.Pair?AddInfoRenamePairs(source,token):source;
        var personTags=options.Pattern.Contains("{Personen}",StringComparison.Ordinal)
            ?new PersonTagOperations(_database).ReadTags():null;
        var list=new List<InfoBatchPreview>(rows.Length);
        var names=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        int sequence=options.Start;
        Regex? searchRegex=options.Regex&&options.Search.Length>0?
            new Regex(options.Search,RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100)):null;
        var bases=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        var baseErrors=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        bool conditional=options.Numbering&&options.NumberOnlyDuplicates;
        Dictionary<string,int?>? conditionalNumbers=null;
        if(conditional)
        {
            foreach(var row in rows)
            {
                token.ThrowIfCancellationRequested();
                var key=InfoRenameGroup(row,options);
                if(bases.ContainsKey(key)||baseErrors.ContainsKey(key))continue;
                try{bases[key]=RenderInfoRenameName(row,options,personTags,searchRegex,null);}
                catch(Exception ex) when(ex is FormatException or ArgumentException or OverflowException or RegexMatchTimeoutException or IOException)
                {baseErrors[key]=ex.Message;}
            }
            conditionalNumbers=ConditionalInfoRenameNumbers(bases,options.Start);
        }
        foreach(var row in rows)
        {
            token.ThrowIfCancellationRequested();
            string file=Path.GetFileName(row.Path);
            try
            {
                var group=InfoRenameGroup(row,options);
                if(!names.TryGetValue(group,out var name))
                {
                    if(conditional)
                    {
                        if(baseErrors.TryGetValue(group,out var error))throw new FormatException(error);
                        var number=conditionalNumbers![group];
                        name=number.HasValue?RenderInfoRenameName(row,options,personTags,searchRegex,number):bases[group];
                    }
                    else
                        name=RenderInfoRenameName(row,options,personTags,searchRegex,options.Numbering?sequence:null);
                    if(!ValidBatchName(name))throw new FormatException("Ungültiger Name.");
                    names.Add(group,name);
                    if(options.Numbering&&!conditional)sequence=checked(sequence+1);
                }
                string target=Path.Combine(Path.GetDirectoryName(row.Path)!,name+RenameExtension(row.Path,options.ExtensionFrom,options.ExtensionTo));
                if(string.Equals(target,row.Path,StringComparison.Ordinal))
                    list.Add(new(file,Path.GetFileName(target),UiLanguage.T("Unverändert"),null));
                else if(string.Equals(target,row.Path,StringComparison.OrdinalIgnoreCase))
                {
                    if(Directory.EnumerateFiles(Path.GetDirectoryName(row.Path)!,Path.GetFileName(target))
                        .Any(path=>string.Equals(Path.GetFileName(path),Path.GetFileName(target),StringComparison.Ordinal)))
                        list.Add(new(file,Path.GetFileName(target),UiLanguage.T("Datei bereits vorhanden"),null));
                    else list.Add(new(file,Path.GetFileName(target),"",new(row.Id,row.Path,target,IntermediatePath:BatchRenameStage(row.Path))));
                }
                else if(SourceFilePresence.Probe(target)!=FilePresence.ConfirmedMissing||CatalogImageIdAtPath(target) is not null)
                    list.Add(new(file,Path.GetFileName(target),UiLanguage.T("Datei bereits vorhanden"),null));
                else list.Add(new(file,Path.GetFileName(target),"",new(row.Id,row.Path,target)));
            }
            catch(Exception ex) when(ex is FormatException or ArgumentException or OverflowException or RegexMatchTimeoutException or IOException)
            {list.Add(new(file,"",UiLanguage.T(ex.Message),null));}
        }
        var duplicates=list.Where(x=>x.Item?.Destination is not null).GroupBy(x=>x.Item!.Destination!,StringComparer.OrdinalIgnoreCase)
            .Where(group=>group.Count()>1).Select(group=>group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return list.Select(row=>row.Item?.Destination is string dest&&duplicates.Contains(dest)?
            row with {Item=null,Status=UiLanguage.T("Datei bereits vorhanden")}:row).ToArray();
    }

    internal static string FormatRenamePersonTags(string? keywords,IReadOnlySet<string> personTags)
        => string.Join("-", (keywords??"").Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries)
            .Where(personTags.Contains).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name=>name,StringComparer.CurrentCultureIgnoreCase));

    internal static string RenameExtension(string path,string? from,string? to)
    {
        var extension=Path.GetExtension(path);
        if(string.IsNullOrEmpty(from)&&string.IsNullOrEmpty(to))return extension;
        if(!ValidRenameExtension(from)||!ValidRenameExtension(to))
            throw new FormatException("Ungültige Dateiendung. Ohne Punkt eingeben.");
        return string.Equals(extension,"."+from,StringComparison.OrdinalIgnoreCase)?"."+to:extension;
    }

    private static bool ValidRenameExtension(string? value)=>!string.IsNullOrWhiteSpace(value)&&
        !value.Contains('.')&&value==value.Trim()&&ValidRenamePart(value);

    private static string BatchRenameStage(string path)=>Path.Combine(Path.GetDirectoryName(path)!,
        ".pcasa-batch-rename-"+Guid.NewGuid().ToString("N")+Path.GetExtension(path));

    private SchedulerTaskPackage BuildInfoBatchEditPackage(string key,string payload)
    {
        var recipe=JsonSerializer.Deserialize<InfoBatchRecipe>(payload)??throw new InvalidDataException("Invalid batch edit.");
        var package=new SchedulerTaskPackage(key);
        for(int i=0;i<recipe.Items.Length;i++)
        {
            int ordinal=i;
            package.AddStep(token=>
            {
                var item=recipe.Items[ordinal];
                _scheduler.ReportProgress(key,UiLanguage.T("Stapelbearbeitung"),ordinal,recipe.Items.Length,item.Path);
                RequireEarlierImageFileOperations(key,item.Path,item.Destination??item.Path);
                if(item.Date is { } date)ApplyExplicitExifDateStep(date,token);
                else if(item.Destination is string target)
                {
                    void Save(InfoBatchItem updated)
                    {
                        item=updated;
                        recipe.Items[ordinal]=updated;
                        PersistWriteRecipe(key,recipe);
                    }
                    if(item.IntermediatePath is string stage&&!item.StageDone)
                    {
                        ApplyImageRenameStep(key,key+":"+ordinal+":stage",
                            new ImageRenameRecipe(item.ImageId,item.Path,stage,item.OriginalHash),
                            updated=>Save(item with {OriginalHash=updated.OriginalHash}),token);
                        Save(item with {StageDone=true});
                    }
                    ApplyImageRenameStep(key,key+":"+ordinal,
                        new ImageRenameRecipe(item.ImageId,item.IntermediatePath??item.Path,target,item.OriginalHash),
                        updated=>Save(item with {OriginalHash=updated.OriginalHash}),token);
                }
                else throw new InvalidDataException("Missing batch operation.");
                _scheduler.ReportProgress(key,UiLanguage.T("Stapelbearbeitung"),ordinal+1,recipe.Items.Length,item.Destination??item.Path);
                return Task.CompletedTask;
            });
        }
        return package;
    }

    private bool InfoBatchConflicts(InfoBatchRecipe recipe)
    {
        var ids=recipe.Items.Select(item=>item.ImageId).ToHashSet();
        static IEnumerable<string> Paths(InfoBatchItem item)
        {
            yield return item.Path;
            if(item.Destination is not null)yield return item.Destination;
            if(item.IntermediatePath is not null)yield return item.IntermediatePath;
        }
        var paths=recipe.Items.SelectMany(Paths).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach(var pending in DurablePackageJournal.OpenExisting(_database).Pending().Where(r=>r.Type==InfoBatchRecipeType))
        {
            var other=JsonSerializer.Deserialize<InfoBatchRecipe>(pending.Payload);
            if(other is not null&&other.Items.Any(item=>ids.Contains(item.ImageId)||Paths(item).Any(paths.Contains)))
                return true;
        }
        return false;
    }

    private async Task<string?> ExecuteInfoBatchAsync(InfoBatchRecipe recipe)
    {
        if(recipe.Items.Length==0||RejectFaceFileOperation("InfoBatch"))return null;
        var key="info:batch:"+Guid.NewGuid().ToString("N");
        BeginVisibleManualOperation(key,UiLanguage.T("Stapelbearbeitung"),recipe.Items.Length);
        _infoDateAdmissionPending=true;
        try
        {
            if(await Task.Run(()=>InfoBatchConflicts(recipe)))
                throw new IOException("Datei ist bereits für eine Stapelbearbeitung vorgemerkt.");
            var task=await _scheduler.AdmitDurableRecipeAsync(key,InfoBatchRecipeType,
                JsonSerializer.Serialize(recipe),SchedulerPriority.ManualAction);
            _=ObserveInfoBatchAsync(key,recipe,task);
            return key;
        }
        catch
        {
            EndVisibleManualOperation(key);
            throw;
        }
        finally
        {
            _infoDateAdmissionPending=false;
            if(_closeAfterInfoDateAdmission)
            {
                _closeAfterInfoDateAdmission=false;
                Dispatcher.BeginInvoke(new Action(Close));
            }
        }
    }

    private async Task ObserveInfoBatchAsync(string key,InfoBatchRecipe recipe,Task task)
    {
        try
        {
            await task;
            if(_shutdownStarted||Dispatcher.HasShutdownStarted)return;
            if(await Task.Run(()=>DurablePackageJournal.OpenExisting(_database).CompletedPayload(key)) is null)
                throw new IOException("Stapelauftrag wurde nicht vollständig abgeschlossen.");
            if(_shutdownStarted||Dispatcher.HasShutdownStarted)return;
            foreach(var item in recipe.Items)_viewerOriginalCache.Invalidate(item.ImageId);
            if(_viewerOpen&&_viewerImageInfo is { } viewer&&recipe.Items.FirstOrDefault(item=>item.ImageId==viewer.Id)?.Destination is string target)
            {
                _viewerImageInfo=viewer with {LocalPath=target,FileName=Path.GetFileName(target)};
                UpdateViewerSequenceTitle();
            }
            await RefreshCommittedGalleryImagesAsync(recipe.Items.Select(item=>item.ImageId));
            _=RefreshRestoreBadgesAsync();
            if(!_shutdownStarted&&_sidebarMode=="Info"&&recipe.Items.Any(item=>_selectedImageIds.Contains(item.ImageId)))
                await RefreshInfoBatchSidebarAsync();
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("InfoBatch.Background",ex);
            if(!_shutdownStarted&&!Dispatcher.HasShutdownStarted)
                PcasaDialog.Show(this,UiLanguage.T(ex.Message),UiLanguage.T("Bildinformationen"),MessageBoxButton.OK,MessageBoxImage.Error);
        }
        finally{EndVisibleManualOperation(key);}
    }

    private (string Key,InfoBatchRecipe Recipe)? LastInfoBatch(long[] ids)
    {
        foreach(var row in DurablePackageJournal.OpenExisting(_database).RecentCompleted(200).Where(r=>r.Type==InfoBatchRecipeType))
        {
            var recipe=JsonSerializer.Deserialize<InfoBatchRecipe>(row.Payload);
            if(recipe is not null&&recipe.ImageIds.ToHashSet().SetEquals(ids))
                return recipe.UndoOf is null?(row.Key,recipe):null;
        }
        return null;
    }

    private InfoBatchRecipe ReverseInfoBatch(string key,InfoBatchRecipe recipe)
    {
        var items=recipe.Items.Reverse().Select(item=>
        {
            if(item.Date is { } date)
                return item with {Date=date with {Before=date.Values,Values=date.Before!,
                    SourceCreatedUtc=date.TargetCreatedUtc,TargetCreatedUtc=date.SourceCreatedUtc,
                    SourceWriteUtc=date.TargetWriteUtc!.Value,TargetWriteUtc=date.SourceWriteUtc}};
            if(item.Destination is null||item.OriginalHash is null)
                throw new IOException("Umbenennung nicht vollständig bestätigt.");
            bool caseOnly=string.Equals(item.Path,item.Destination,StringComparison.OrdinalIgnoreCase);
            if((!caseOnly&&SourceFilePresence.Probe(item.Path)!=FilePresence.ConfirmedMissing)||
                (caseOnly&&Directory.EnumerateFiles(Path.GetDirectoryName(item.Path)!,Path.GetFileName(item.Path))
                    .Any(path=>string.Equals(Path.GetFileName(path),Path.GetFileName(item.Path),StringComparison.Ordinal))))
                throw new IOException("Datei bereits vorhanden: "+item.Path);
            return item with {Path=item.Destination,Destination=item.Path,StageDone=false,
                IntermediatePath=caseOnly?BatchRenameStage(item.Destination):null};
        }).ToArray();
        return new(recipe.ImageIds,items,key);
    }

    private readonly SidebarInfoRequestGate _sidebarInfoRequests=new();
    private long[] _infoSidebarIds=[];
    private CancellationTokenSource? _infoSidebarLoad;
    private Action<bool>? _invalidateInfoBatchView;
    private Action<InfoBatchRow[]>? _bindInfoBatchView;
    private TabControl? _infoBatchTabs;
    // The existing summary has exactly one visual owner: the first tab.
    private readonly TextBlock SidePanelText=new(){TextWrapping=TextWrapping.Wrap,FontSize=12};

    private bool _infoSidebarDirty,_infoSidebarBusy;

    private bool InfoSelectionMatches(long[] ids)=>
        _sidebarMode=="Info"&&SidebarInfoRequestGate.Matches(ids,_selectedImageIds);

    // Invalidate immediately on selection change, before the gallery's
    // debounced catalog read. An old Apply button can never target new IDs.
    private void InvalidateInfoBatchSelection()
    {
        if(_sidebarMode!="Info"||InfoSelectionMatches(_infoSidebarIds))return;
        ClearInfoBatchSidebar();
        if(_infoBatchTabs is not null)InfoBatchSidebarHost.Visibility=Visibility.Visible;
        ShowInfoStatus(_selectedImageIds.Count==0?UiLanguage.T("Ein Bild auswählen."):
            UiLanguage.T("Bildinformationen laden …"));
    }

    private void ClearInfoBatchSidebar()
    {
        _sidebarInfoRequests.Invalidate();
        _infoSidebarLoad?.Cancel();
        _infoSidebarLoad=null;
        _infoSidebarIds=[];
        _invalidateInfoBatchView?.Invoke(true);
        if(InfoBatchSidebarHost is not null)InfoBatchSidebarHost.Visibility=Visibility.Collapsed;
    }

    private async Task RefreshInfoBatchSidebarAsync()
    {
        if(_shutdownStarted||_sidebarMode!="Info")return;
        if(_bindInfoBatchView is null)CreateInfoBatchSidebar();
        if(_selectedImageIds.Count==0)
        {
            ClearInfoBatchSidebar();
            InfoBatchSidebarHost.Visibility=Visibility.Visible;
            ShowInfoStatus(UiLanguage.T("Ein Bild auswählen."));
            return;
        }
        bool changed=!InfoSelectionMatches(_infoSidebarIds);
        if(changed)
        {
            if(_selectedImageIds.Count==1)_infoSidebarIds=_selectedImageIds.ToArray();
            else
            {
                var chosen=_selectedImageIds.ToHashSet();
                var ordered=new List<long>(chosen.Count);
                foreach(var entry in _displayedBrowseIndex)
                {
                    if(chosen.Remove(entry.ImageId))ordered.Add(entry.ImageId);
                    if(chosen.Count==0)break;
                }
                ordered.AddRange(chosen.OrderBy(id=>id));
                _infoSidebarIds=ordered.ToArray();
            }
            ShowInfoStatus(UiLanguage.T("Bildinformationen laden …"));
        }
        var ids=_infoSidebarIds;
        var request=_sidebarInfoRequests.Begin("Info",ids);
        _invalidateInfoBatchView?.Invoke(changed);
        InfoBatchSidebarHost.Visibility=Visibility.Visible;
        _infoSidebarLoad?.Cancel();
        var cancellation=new CancellationTokenSource();
        _infoSidebarLoad=cancellation;
        try
        {
            var snapshot=await _galleryCatalogReader.ReadAsync(token=>
            {
                var loaded=LoadInfoBatchRows(ids,token:token);
                if(loaded.Length!=ids.Length)throw new IOException("Bild ist nicht mehr im Katalog.");
                token.ThrowIfCancellationRequested();
                return loaded;
            },cancellationToken:cancellation.Token);
            if(cancellation.IsCancellationRequested||!_sidebarInfoRequests.IsCurrent(request,_sidebarMode,_selectedImageIds)||_shutdownStarted)return;
            var rows=snapshot;
            ShowInfoSummary(rows);
            _bindInfoBatchView?.Invoke(rows);
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("Sidebar.ReadInfo",ex);
            if(!cancellation.IsCancellationRequested&&_sidebarInfoRequests.IsCurrent(request,_sidebarMode,_selectedImageIds)&&!_shutdownStarted)
            {
                ShowInfoStatus(UiLanguage.T("Informationen konnten nicht gelesen werden."));
            }
        }
        finally
        {
            if(ReferenceEquals(_infoSidebarLoad,cancellation))_infoSidebarLoad=null;
            cancellation.Dispose();
        }
    }

    private static (double Lat,double Lon)? InfoRowGps(InfoBatchRow row)
        =>row.Latitude is double lat&&row.Longitude is double lon&&
           double.IsFinite(lat)&&double.IsFinite(lon)&&lat is >=-90 and <=90&&lon is >=-180 and <=180?
           (lat,lon):null;

    // Catalog dimensions for RAW come from the decoded embedded preview.
    // Use the physical RAW metadata instead, never present preview size
    // as the camera image size. Unknown dimensions are shown as unknown.
    internal static (int Width,int Height) RawInfoDimensions(string? exif)
    {
        if(string.IsNullOrEmpty(exif))return (0,0);
        using var doc=JsonDocument.Parse(exif);
        var obj=doc.RootElement;
        if(obj.ValueKind!=JsonValueKind.Object)return (0,0);
        int Number(string name)=>obj.TryGetProperty(name,out var v)&&
            v.ValueKind==JsonValueKind.Number&&v.TryGetInt32(out int n)&&n>0?n:0;
        var candidates=new List<(int Width,int Height)>();
        void Add(string w,string h)
        {
            var width=Number(w);var height=Number(h);
            if(width>0&&height>0)candidates.Add((width,height));
        }
        Add("ExifIFD:ExifImageWidth","ExifIFD:ExifImageHeight");
        foreach(var property in obj.EnumerateObject())
        {
            var group=property.Name.Split(':')[0];
            if(group.StartsWith("SubIFD",StringComparison.Ordinal)&&property.Name==group+":ImageWidth")
                Add(property.Name,group+":ImageHeight");
        }
        return candidates.OrderByDescending(x=>(long)x.Width*x.Height).FirstOrDefault();
    }

    private static string InfoDimensions(InfoBatchRow row)
        => row.Width>0&&row.Height>0?$"{row.Width} × {row.Height}":"–";

    private readonly Grid _infoSummaryGrid=new(){Margin=new Thickness(4,4,4,0)};
    private void ShowInfoStatus(string message)
    {
        _infoSummaryGrid.Visibility=Visibility.Collapsed;
        SidePanelText.Visibility=Visibility.Visible;
        SidePanelText.Text=message;
    }

    private void ShowInfoSummary(InfoBatchRow[] rows)
    {
        if(rows.Length!=1)
        {
            var formats=string.Join(", ",rows.Select(r=>Path.GetExtension(r.Path).ToUpperInvariant()).Distinct().Take(8));
            var dimensions=string.Join(", ",rows.Select(InfoDimensions).Distinct().Take(4));
            var cameras=string.Join(", ",rows.Select(r=>r.Camera).Where(v=>v.Length>0).Distinct().Take(4));
            ShowInfoStatus(UiLanguage.Format("{0:N0} Bilder ausgewählt",rows.Length)+" · "+formats+" · "+
                (rows.Sum(r=>(double)r.Size)/1048576).ToString("N1")+" MB"+Environment.NewLine+dimensions+
                (cameras.Length==0?"":Environment.NewLine+cameras));
            return;
        }
        var r=rows[0];var gps=InfoRowGps(r);
        var camera=string.Join(" ",new[]{r.CameraMake,r.Camera}.Where(v=>!string.IsNullOrWhiteSpace(v)));
        var tags=string.IsNullOrWhiteSpace(r.Keywords)?"–":string.Join("\n",r.Keywords.Split(['\r','\n'],
            StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries));
        _infoSummaryGrid.Children.Clear();
        _infoSummaryGrid.RowDefinitions.Clear();
        _infoSummaryGrid.ColumnDefinitions.Clear();
        _infoSummaryGrid.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
        _infoSummaryGrid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        foreach(var (label,value) in new[]{("Name",Path.GetFileName(r.Path)),("Ordner",Path.GetDirectoryName(r.Path)??"–"),
            ("Größe",$"{r.Size/1048576d:N2} MB"),("Abmessungen",InfoDimensions(r)),
            ("Kamera",camera.Length==0?"–":camera),("GPS",gps is { } g?FormatGpsCoordinates(g.Lat,g.Lon):"–"),("Tags",tags)})
        {
            var index=_infoSummaryGrid.RowDefinitions.Count;
            _infoSummaryGrid.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});
            var caption=new TextBlock{Text=UiLanguage.T(label)+":",Margin=new Thickness(0,0,12,9),FontSize=14};
            var detail=new TextBlock{Text=value,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,9),FontSize=14};
            Grid.SetRow(caption,index);Grid.SetRow(detail,index);Grid.SetColumn(detail,1);
            _infoSummaryGrid.Children.Add(caption);_infoSummaryGrid.Children.Add(detail);
        }
        SidePanelText.Visibility=Visibility.Collapsed;
        _infoSummaryGrid.Visibility=Visibility.Visible;
    }

    private void CreateInfoBatchSidebar()
    {
        var root=new DockPanel{LastChildFill=true,UseLayoutRounding=true,SnapsToDevicePixels=true};
        root.SetValue(System.Windows.Documents.TextElement.FontWeightProperty,FontWeights.Normal);
        TextOptions.SetTextFormattingMode(root,TextFormattingMode.Display);
        InfoBatchSidebarHost.Focusable=true;
        InfoBatchSidebarHost.IsTabStop=false;
        InfoBatchSidebarHost.Content=root;
        var footer=new UniformGrid{Columns=2,Margin=new Thickness(0,4,0,0)};
        DockPanel.SetDock(footer,Dock.Bottom);root.Children.Add(footer);
        Button ButtonFor(string label,Panel parent)
        {
            var b=new Button{Padding=new Thickness(5,3,5,3),Margin=new Thickness(2),FontWeight=FontWeights.Normal};
            b.SetBinding(ContentControl.ContentProperty,UiLanguage.BindingFor(label));
            parent.Children.Add(b);return b;
        }
        var undo=ButtonFor("Rückgängig",footer);undo.IsEnabled=false;
        var reset=ButtonFor("Zurücksetzen",footer);
        var tabs=new TabControl{Padding=new Thickness(0),BorderThickness=new Thickness(0),Tag="Compact"};
        _infoBatchTabs=tabs;
        tabs.SetResourceReference(FrameworkElement.StyleProperty,"PcasaSectionTabsStyle");
        tabs.SetResourceReference(Control.BackgroundProperty,"PcasaPanelBrush");
        tabs.SetResourceReference(Control.ForegroundProperty,"PcasaTextBrush");
        root.Children.Add(tabs);
        void Register(FrameworkElement element,string name)
        {
            element.Name=name;
            RegisterName(name,element);
        }
        Register(tabs,"InfoBatchTabs");
        StackPanel Tab(string header)
        {
            var panel=new StackPanel{Margin=new Thickness(3,6,3,3)};
            panel.SetValue(System.Windows.Documents.TextElement.FontWeightProperty,FontWeights.Normal);
            var tab=new TabItem{Tag="Compact",HorizontalContentAlignment=HorizontalAlignment.Stretch,
                VerticalContentAlignment=VerticalAlignment.Stretch,Content=new ScrollViewer{
                Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled}};
            tab.SetResourceReference(FrameworkElement.StyleProperty,"PcasaSectionTabItemStyle");
            tab.SetBinding(HeaderedContentControl.HeaderProperty,UiLanguage.BindingFor(header));
            tab.SetBinding(FrameworkElement.ToolTipProperty,UiLanguage.BindingFor(header));
            tab.SetResourceReference(Control.ForegroundProperty,"PcasaTextBrush");
            tab.SetResourceReference(Control.BackgroundProperty,"PcasaPanelAltBrush");
            tabs.Items.Add(tab);return panel;
        }
        TextBlock Line(Panel parent,string label)
        {
            var t=new TextBlock{TextWrapping=TextWrapping.Wrap,FontSize=13,FontWeight=FontWeights.Normal,Margin=new Thickness(0,3,0,3)};
            if(label.Length>0)t.SetBinding(TextBlock.TextProperty,UiLanguage.BindingFor(label));
            parent.Children.Add(t);return t;
        }
        TextBox Entry(Panel parent,string label,string value="")
        {
            if(label.Length>0)Line(parent,label);
            var t=new TextBox{Text=value,Margin=new Thickness(0,0,0,3),MinHeight=27,FontSize=13,FontWeight=FontWeights.Normal,VerticalContentAlignment=VerticalAlignment.Center};
            parent.Children.Add(t);return t;
        }
        (StackPanel Left,StackPanel Right) Two(Panel parent)
        {
            var g=new UniformGrid{Columns=2};parent.Children.Add(g);
            var left=new StackPanel{Margin=new Thickness(0,0,4,0)};var right=new StackPanel();
            g.Children.Add(left);g.Children.Add(right);return(left,right);
        }
        CheckBox Check(Panel parent,string label,bool value=false)
        {
            var text=new TextBlock{TextWrapping=TextWrapping.Wrap};
            text.SetBinding(TextBlock.TextProperty,UiLanguage.BindingFor(label));
            var c=new CheckBox{Content=text,IsChecked=value,FontSize=13,FontWeight=FontWeights.Normal,Margin=new Thickness(0,3,0,3),VerticalAlignment=VerticalAlignment.Center};
            parent.Children.Add(c);return c;
        }
        ComboBox Choices(Panel parent,params string[] labels)
        {
            var c=new ComboBox{Margin=new Thickness(0,2,0,4)};
            foreach(var label in labels)
            {
                var item=new ComboBoxItem();item.SetBinding(ContentControl.ContentProperty,UiLanguage.BindingFor(label));c.Items.Add(item);
            }
            c.SelectedIndex=0;parent.Children.Add(c);return c;
        }
        DataGrid Preview(Panel parent,bool names=false)
        {
            var table=new DataGrid{IsReadOnly=true,AutoGenerateColumns=false,CanUserAddRows=false,CanUserDeleteRows=false,
                EnableRowVirtualization=true,FontWeight=FontWeights.Normal,Height=138,Visibility=Visibility.Collapsed,Margin=new Thickness(0,4,0,2)};
            var wrap=new Style(typeof(TextBlock));
            wrap.Setters.Add(new Setter(TextBlock.TextWrappingProperty,TextWrapping.Wrap));
            wrap.Setters.Add(new Setter(TextBlock.MarginProperty,new Thickness(2)));
            wrap.Setters.Add(new Setter(TextBlock.FontWeightProperty,FontWeights.Normal));
            var rowStyle=new Style(typeof(DataGridRow));
            var conflict=new System.Windows.DataTrigger{Binding=new System.Windows.Data.Binding("Conflict"),Value=true};
            conflict.Setters.Add(new Setter(Control.ForegroundProperty,Brushes.IndianRed));
            rowStyle.Triggers.Add(conflict);table.RowStyle=rowStyle;
            var textConflict=new DataTrigger{Binding=new System.Windows.Data.Binding("Conflict"),Value=true};
            textConflict.Setters.Add(new Setter(TextBlock.ForegroundProperty,Brushes.IndianRed));
            wrap.Triggers.Add(textConflict);
            foreach(var (label,property,width) in new[]{(names?"Originalname":"Dateiname","File",1.0),(names?"Neuer Dateiname":"Bisher → Neu","Detail",1.5)})
                table.Columns.Add(new DataGridTextColumn{Header=UiLanguage.T(label),Binding=new System.Windows.Data.Binding(property),
                    ElementStyle=wrap,Width=new DataGridLength(width,DataGridLengthUnitType.Star)});
            parent.Children.Add(table);return table;
        }
        var summary=Tab("Bildinfo");
        Register(SidePanelText,"SidePanelText");
        summary.Children.Add(SidePanelText);
        Register(_infoSummaryGrid,"InfoSummaryGrid");
        summary.Children.Add(_infoSummaryGrid);
        var dateTab=Tab("Datum bearbeiten");
        var dates=new StackPanel();dateTab.Children.Add(dates);
        var mode=Choices(dates,"Datum/Uhrzeit setzen","Datum/Uhrzeit verschieben","Datum aus Dateinamen","EXIF-Datumsfelder einzeln setzen");
        Register(mode,"InfoBatchDateMode");
        var checks=new StackPanel();dates.Children.Add(checks);Register(checks,"InfoBatchDateSources");
        Line(checks,"Vorhandene Werte / zu ändernde Felder");
        var sources=new List<(Grid Row,CheckBox Check,TextBlock Value,Button Copy)>();
        CheckBox Source(string label,bool value=false)
        {
            var row=new Grid{Height=30,Margin=new Thickness(0,1,0,1)};
            row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
            row.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
            row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(30)});
            checks.Children.Add(row);
            var check=Check(row,label,value);
            if(check.Content is TextBlock caption)caption.TextWrapping=TextWrapping.NoWrap;
            check.Margin=new Thickness(0);check.VerticalAlignment=VerticalAlignment.Center;
            var current=new TextBlock{FontSize=14,FontWeight=FontWeights.Normal,TextAlignment=TextAlignment.Right,
                VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(4,0,6,0)};
            Grid.SetColumn(current,1);row.Children.Add(current);
            var glyph=new ContentControl{Width=17,Height=17};
            glyph.SetResourceReference(Control.TemplateProperty,"PcasaCopyGlyphTemplate");
            var button=new Button{Content=glyph,Width=28,Height=27,Padding=new Thickness(3,1,3,1),
                HorizontalAlignment=HorizontalAlignment.Right};
            button.SetBinding(FrameworkElement.ToolTipProperty,UiLanguage.BindingFor("Datum und Uhrzeit kopieren"));
            Grid.SetColumn(button,2);row.Children.Add(button);
            sources.Add((row,check,current,button));return check;
        }
        var capture=Source("Aufnahme",true);
        var digit=Source("Digitalisierung");
        var exifModified=Source("EXIF-Änderung");
        var created=Source("Erstellung");
        var modified=Source("Änderung");
        var newValuesLabel=Line(dates,"Neue Werte");newValuesLabel.Margin=new Thickness(0,8,0,3);
        var partsPanel=new StackPanel();dates.Children.Add(partsPanel);
        TextBox Clearable(Panel parent,string label,string value="",string? help=null)
        {
            if(label.Length>0)Line(parent,label);
            var row=new Grid{Margin=new Thickness(0,0,0,3)};parent.Children.Add(row);
            var field=new TextBox{Text=value,MinHeight=27,FontSize=13,FontWeight=FontWeights.Normal,
                Padding=new Thickness(4,0,29,0),VerticalContentAlignment=VerticalAlignment.Center};
            if(help is not null)field.SetBinding(FrameworkElement.ToolTipProperty,UiLanguage.BindingFor(help));
            row.Children.Add(field);
            var clear=new Button{HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Center,
                Margin=new Thickness(0,0,2,0),Visibility=field.Text.Length>0?Visibility.Visible:Visibility.Hidden};
            field.TextChanged+=(_,_)=>clear.Visibility=field.Text.Length>0?Visibility.Visible:Visibility.Hidden;
            clear.SetResourceReference(FrameworkElement.StyleProperty,"PcasaSearchClearButtonStyle");
            clear.SetBinding(FrameworkElement.ToolTipProperty,UiLanguage.BindingFor("Eingabe leeren"));
            clear.Click+=(_,_)=>{field.Clear();field.Focus();};
            row.Children.Add(clear);
            return field;
        }
        var dateColumns=Two(partsPanel);
        var dateInput=Clearable(dateColumns.Left,"Datum (auch nur Jahr)",help:"Teilwerte: 1977, 05.1977 oder 15.05.1977; Verschiebung: +1..");
        var timeInput=Clearable(dateColumns.Right,"Uhrzeit (HH:MM:SS)",help:"Teilwerte: 14:30 oder :30:; Verschiebung: -2:10");
        Register(dateInput,"InfoBatchDateInput");Register(timeInput,"InfoBatchTimeInput");
        var parts=new[]{dateInput,timeInput};
        var calendar=new DatePicker{Margin=new Thickness(0,2,0,3)};dates.Children.Add(calendar);
        var hint=Line(dates,"EXIF-Datum mit Jahr übernimmt nur die eingegebene Genauigkeit. Dateidaten und Teilkorrekturen behalten leere Komponenten.");
        var exactPanel=new StackPanel{Visibility=Visibility.Collapsed};dates.Children.Add(exactPanel);
        var exactOriginal=Clearable(exactPanel,"Aufnahmedatum");
        var exactCreated=Clearable(exactPanel,"Digitalisierungsdatum");
        var exactModified=Clearable(exactPanel,"EXIF-Änderungsdatum");
        Register(exactOriginal,"InfoBatchExactOriginal");
        foreach(var field in new[]{exactOriginal,exactCreated,exactModified})
            field.SetBinding(FrameworkElement.ToolTipProperty,UiLanguage.BindingFor("Datum: JJJJ, MM.JJJJ oder TT.MM.JJJJ; Uhrzeit optional."));
        var videoFromName=ButtonFor("Aus Dateinamen übernehmen",dates);
        videoFromName.Visibility=Visibility.Collapsed;
        var dateTable=Preview(dates);var dateStatus=Line(dates,"");
        var dateActions=new StackPanel();dates.Children.Add(dateActions);
        var paste=ButtonFor("Datum/Uhrzeit einfügen",dateActions);Register(paste,"InfoBatchDatePaste");
        var dateApply=ButtonFor("Änderungen speichern",dateActions);Register(dateApply,"InfoBatchDateApply");
        var divider=new Border{Height=1,Margin=new Thickness(2,7,2,7)};
        divider.SetResourceReference(Border.BackgroundProperty,"PcasaDividerBrush");
        dateActions.Children.Add(divider);
        var transfer=ButtonFor("Aufnahmedatum übertragen",dateActions);Register(transfer,"InfoBatchDateTransfer");
        foreach(var button in new[]{paste,dateApply,transfer})button.MinHeight=27;
        transfer.Click+=async (_,_)=>await OpenCaptureTransferAsync();
        var rename=Tab("Dateinamen bearbeiten");
        var pattern=Clearable(rename,"Namensmuster","{Originalname}");Register(pattern,"InfoBatchNamePattern");
        var tokens=new WrapPanel();rename.Children.Add(tokens);
        CheckBox numbering=null!;
        foreach(var name in new[]{"Originalname","Datum","Uhrzeit","Nummer","Ordner","Kamera","Personen"})
        {
            var token=ButtonFor(name,tokens);
            token.Click+=(_,_)=>{if(name=="Nummer"&&numbering is not null)numbering.IsChecked=true;var at=pattern.SelectionStart;pattern.Text=pattern.Text.Remove(at,pattern.SelectionLength).Insert(at,"{"+name+"}");pattern.CaretIndex=at+name.Length+2;pattern.Focus();};
        }
        Line(rename,"Datum");
        var renameDate=Choices(rename,"Aufnahmedatum","Digitalisierungsdatum","EXIF-Änderungsdatum","Erstellungsdatum","Änderungsdatum");
        Register(renameDate,"InfoBatchRenameDateSource");
        var affix=Two(rename);var prefix=Entry(affix.Left,"Präfix");var suffix=Entry(affix.Right,"Suffix");
        var searchReplace=Two(rename);var search=Entry(searchReplace.Left,"Suchen");var replace=Entry(searchReplace.Right,"Ersetzen");
        var regexRow=new DockPanel{Margin=new Thickness(0,4,SystemParameters.VerticalScrollBarWidth+3,5)};rename.Children.Add(regexRow);
        var regexHelp=new Button{Width=28,Height=26,Padding=new Thickness(2),
            Background=Brushes.Transparent,BorderThickness=new Thickness(0),
            Content=new Border{Width=20,Height=20,CornerRadius=new CornerRadius(10),
                Background=new SolidColorBrush(Color.FromRgb(32,128,64)),
                Child=new TextBlock{Text="i",Foreground=Brushes.White,FontFamily=new FontFamily("Segoe UI"),
                    FontSize=16,FontWeight=FontWeights.SemiBold,HorizontalAlignment=HorizontalAlignment.Center,
                    VerticalAlignment=VerticalAlignment.Center,TextAlignment=TextAlignment.Center}}};
        // A button remains keyboard accessible, but only its round icon is painted.
        var iconTemplate=new ControlTemplate(typeof(Button));
        // A transparent full-size border supplies the native hit-test surface.
        // The circular decoration is not itself an input target.
        var hitArea=new FrameworkElementFactory(typeof(Border));
        hitArea.SetValue(Border.BackgroundProperty,Brushes.Transparent);
        var presenter=new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.ContentSourceProperty,"Content");
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty,HorizontalAlignment.Center);
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty,VerticalAlignment.Center);
        presenter.SetValue(UIElement.IsHitTestVisibleProperty,false);
        hitArea.AppendChild(presenter);
        iconTemplate.VisualTree=hitArea;
        regexHelp.Template=iconTemplate;
        regexHelp.SetBinding(FrameworkElement.ToolTipProperty,UiLanguage.BindingFor("Reguläre Ausdrücke – Hilfe und Beispiele"));
        Register(regexHelp,"InfoBatchRegexHelp");
        regexHelp.Click+=HelpRegex_Click;
        DockPanel.SetDock(regexHelp,Dock.Right);regexRow.Children.Add(regexHelp);
        var regex=Check(regexRow,"Regulärer Ausdruck");
        regex.ToolTip=UiLanguage.T("Muster statt Klartext, z. B. ^IMG_ findet IMG_ am Namensanfang.");
        (CheckBox Enabled,StackPanel Inputs,TextBox First,TextBox Second) NumericOptions(
            string label,string firstLabel,string firstValue,double firstWidth,string secondLabel,string secondValue,double secondWidth)
        {
            var row=new DockPanel{Margin=new Thickness(0,5,0,5),LastChildFill=true};rename.Children.Add(row);
            var inputs=new StackPanel{Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
            DockPanel.SetDock(inputs,Dock.Right);row.Children.Add(inputs);
            TextBox NumberField(string caption,string value,double width)
            {
                var text=new TextBlock{FontSize=12,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(5,0,3,0)};
                text.SetBinding(TextBlock.TextProperty,caption=="Position"?TrExtension.CreateBinding("Zeichenposition","Position"):UiLanguage.BindingFor(caption));inputs.Children.Add(text);
                var field=new TextBox{Text=value,Width=width,Height=27,FontSize=13,FontWeight=FontWeights.Normal,
                    VerticalContentAlignment=VerticalAlignment.Center,Padding=new Thickness(3,0,3,0)};
                inputs.Children.Add(field);return field;
            }
            var first=NumberField(firstLabel,firstValue,firstWidth);
            var second=NumberField(secondLabel,secondValue,secondWidth);
            var enabled=Check(row,label);
            if(enabled.Content is TextBlock caption)caption.TextWrapping=TextWrapping.NoWrap;
            return(enabled,inputs,first,second);
        }
        var remove=NumericOptions("Zeichen entfernen","Position","1",49,"Anzahl","0",38);
        var removeEnabled=remove.Enabled;var removeAt=remove.First;var removeCount=remove.Second;
        var caseRow=new DockPanel{Margin=new Thickness(0,5,0,5)};rename.Children.Add(caseRow);
        var caseLabel=new TextBlock{FontSize=13,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,7,0)};
        caseLabel.SetBinding(TextBlock.TextProperty,UiLanguage.BindingFor("Schreibweise"));
        DockPanel.SetDock(caseLabel,Dock.Left);caseRow.Children.Add(caseLabel);
        var caseOptions=new UniformGrid{Columns=4};caseRow.Children.Add(caseOptions);
        var cases=new[]{"Original","XXX","xxx","Xxx"}.Select((label,index)=>{
            var radio=new RadioButton{GroupName="InfoBatchCase",IsChecked=index==0,FontSize=12,FontWeight=FontWeights.Normal,
                VerticalAlignment=VerticalAlignment.Center};
            radio.SetBinding(ContentControl.ContentProperty,UiLanguage.BindingFor(label));
            radio.SetBinding(FrameworkElement.ToolTipProperty,UiLanguage.BindingFor(new[]{"Schreibweise beibehalten","GROSSBUCHSTABEN","kleinbuchstaben","Wortanfänge großschreiben"}[index]));
            caseOptions.Children.Add(radio);return radio;
        }).ToArray();
        int CaseIndex()=>Array.FindIndex(cases,c=>c.IsChecked==true);
        var numbers=NumericOptions("Nummerierung","Ab","1",49,"Stellen","3",38);
        numbering=numbers.Enabled;var start=numbers.First;var digits=numbers.Second;
        var numberDuplicates=Check(rename,"Nur gleichnamige Dateien nummerieren");
        Register(numberDuplicates,"InfoBatchNumberOnlyDuplicates");
        var extensions=Check(rename,"Dateiendung ändern");
        var extensionFields=Two(rename);
        var extensionFrom=Entry(extensionFields.Left,"Von");
        var extensionTo=Entry(extensionFields.Right,"Bis");
        var pair=Check(rename,"RAW/JPEG-Paare gemeinsam umbenennen");
        pair.Margin=new Thickness(0,6,0,7);
        var nameTable=Preview(rename,true);var nameStatus=Line(rename,"");
        var nameApply=ButtonFor("Umbenennen",rename);Register(nameApply,"InfoBatchNameApply");
        Line(rename,"Namensvorlagen").Margin=new Thickness(0,12,0,4);
        var templateRow=Two(rename);
        var templateName=Entry(templateRow.Left,"");Register(templateName,"InfoBatchTemplateName");
        templateName.Height=27;templateName.Margin=new Thickness(0,0,0,0);
        templateName.SetBinding(FrameworkElement.ToolTipProperty,UiLanguage.BindingFor("Vorlagenname"));
        var templateList=new ComboBox{Height=27,VerticalContentAlignment=VerticalAlignment.Center,Margin=new Thickness(0)};Register(templateList,"InfoBatchTemplateList");
        templateList.SetBinding(FrameworkElement.ToolTipProperty,UiLanguage.BindingFor("Gespeicherte Namensvorlagen"));
        templateRow.Right.Children.Add(templateList);
        var templateButtons=new UniformGrid{Columns=3,Margin=new Thickness(0,4,0,0)};rename.Children.Add(templateButtons);
        var saveTemplate=ButtonFor("Speichern",templateButtons);
        var loadTemplate=ButtonFor("Laden",templateButtons);
        var deleteTemplate=ButtonFor("Löschen",templateButtons);
        Register(reset,"InfoBatchReset");
        tabs.SelectedIndex=0;
        footer.Visibility=Visibility.Collapsed;

        InfoBatchRow[] rows=[];
        InfoBatchPreview[] plan=[];
        long version=0,undoVersion=0;
        bool ready=false,updating=false,exactTouched=false;
        bool? undoAvailable=null;
        CancellationTokenSource? previewCancellation=null;
        var timer=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromMilliseconds(180)};
        static int Number(TextBox field,int minimum,int maximum)
        {
            if(!int.TryParse(field.Text,out int n)||n<minimum||n>maximum)throw new FormatException("Ungültige Zahl.");
            return n;
        }
        bool DateDraft()=>mode.SelectedIndex switch
        {
            2=>true,3=>exactTouched,_=>parts.Any(p=>!string.IsNullOrWhiteSpace(p.Text))
        };
        bool NameDraft()=>pattern.Text!="{Originalname}"||prefix.Text.Length>0||suffix.Text.Length>0||
            search.Text.Length>0||replace.Text.Length>0||removeEnabled.IsChecked==true||numbering.IsChecked==true||extensions.IsChecked==true||CaseIndex()!=0;
        bool Valid(InfoBatchPreview[] items)=>items.Any(p=>p.Item is not null)&&items.All(p=>p.Item is not null||p.Status==UiLanguage.T("Unverändert"));
        void UpdateDirty()=>_infoSidebarDirty=rows.Length>0&&InfoSelectionMatches(_infoSidebarIds)&&(DateDraft()||NameDraft());
        void ClearPreview()
        {
            version++;previewCancellation?.Cancel();timer.Stop();
            if(dateApply.IsKeyboardFocusWithin||nameApply.IsKeyboardFocusWithin)
                InfoBatchSidebarHost.Focus();
            plan=[];dateApply.IsEnabled=nameApply.IsEnabled=false;
            dateTable.ItemsSource=nameTable.ItemsSource=null;
            dateTable.Visibility=nameTable.Visibility=Visibility.Collapsed;
            dateStatus.Text=nameStatus.Text="";
        }
        void Schedule()
        {
            if(updating)return;
            ClearPreview();UpdateDirty();
            if(ready&&!_infoSidebarBusy&&InfoSelectionMatches(_infoSidebarIds))timer.Start();
        }
        void ShowDateMode()
        {
            bool exact=mode.SelectedIndex==3;
            partsPanel.Visibility=mode.SelectedIndex<2?Visibility.Visible:Visibility.Collapsed;
            newValuesLabel.Visibility=mode.SelectedIndex==2?Visibility.Collapsed:Visibility.Visible;
            calendar.Visibility=mode.SelectedIndex==0?Visibility.Visible:Visibility.Collapsed;
            exactPanel.Visibility=exact?Visibility.Visible:Visibility.Collapsed;
            foreach(var source in sources.Skip(3))
                source.Row.Visibility=exact?Visibility.Collapsed:Visibility.Visible;
            hint.SetBinding(TextBlock.TextProperty,UiLanguage.BindingFor(exact?"Nur ausgewählte EXIF-Felder werden ersetzt. Leere ausgewählte Felder werden gelöscht.":
                mode.SelectedIndex==1?"Verschiebungen mit Vorzeichen eingeben.":mode.SelectedIndex==2?
                "Enthält der Dateiname keine Uhrzeit, bleibt sie erhalten.":"EXIF-Datum mit Jahr übernimmt nur die eingegebene Genauigkeit. Dateidaten und Teilkorrekturen behalten leere Komponenten."));
        }
        void ExactValues(ExifDateMetadata.Fields values)
        {
            exactOriginal.Text=ExifDateMetadata.DisplayDate(values.DateTimeOriginal,UiLanguage.Current.Code);
            exactCreated.Text=ExifDateMetadata.DisplayDate(values.CreateDate,UiLanguage.Current.Code);
            exactModified.Text=ExifDateMetadata.DisplayDate(values.ModifyDate,UiLanguage.Current.Code);
        }
        void ResetDate()
        {
            mode.SelectedIndex=0;foreach(var part in parts)part.Clear();calendar.SelectedDate=null;
            capture.IsChecked=true;digit.IsChecked=exifModified.IsChecked=created.IsChecked=modified.IsChecked=false;
            ExactValues(new(null,null,null));exactTouched=false;ShowDateMode();
        }
        void ResetName()
        {
            pattern.Text="{Originalname}";prefix.Clear();suffix.Clear();search.Clear();replace.Clear();
            removeAt.Text="1";removeCount.Text="0";cases[0].IsChecked=true;removeEnabled.IsChecked=numbering.IsChecked=false;
            start.Text="1";digits.Text="3";numberDuplicates.IsChecked=false;regex.IsChecked=pair.IsChecked=extensions.IsChecked=false;extensionFrom.Clear();extensionTo.Clear();renameDate.SelectedIndex=0;
        }
        void ResetInputs(int tab)
        {
            updating=true;
            try{if(tab!=1)ResetDate();if(tab!=0)ResetName();}
            finally{updating=false;}
            Schedule();
        }
        DateBatchOptions DateOptions()
        {
            bool exact=mode.SelectedIndex==3;
            var values=exact?new ExifDateMetadata.Fields(
                capture.IsChecked==true?ExifDateMetadata.ParseEditableDate(exactOriginal.Text):null,
                digit.IsChecked==true?ExifDateMetadata.ParseEditableDate(exactCreated.Text):null,
                exifModified.IsChecked==true?ExifDateMetadata.ParseEditableDate(exactModified.Text):null):null;
            return new(mode.SelectedIndex,mode.SelectedIndex<2?ParseInfoDateParts(dateInput.Text,timeInput.Text,mode.SelectedIndex):new int?[6],
                capture.IsChecked==true,digit.IsChecked==true,exifModified.IsChecked==true,
                !exact&&created.IsChecked==true,!exact&&modified.IsChecked==true,values);
        }
        RenameBatchOptions NameOptions()
        {
            if(extensions.IsChecked==true&&(!ValidRenameExtension(extensionFrom.Text)||!ValidRenameExtension(extensionTo.Text)))
                throw new FormatException("Ungültige Dateiendung. Ohne Punkt eingeben.");
            return new(pattern.Text,prefix.Text,suffix.Text,search.Text,replace.Text,regex.IsChecked==true,
            removeEnabled.IsChecked==true?Number(removeAt,1,10000):1,
            removeEnabled.IsChecked==true?Number(removeCount,0,10000):0,CaseIndex(),
            numbering.IsChecked==true?Number(start,0,int.MaxValue-1):1,
            numbering.IsChecked==true?Number(digits,1,10):3,pair.IsChecked==true,numbering.IsChecked==true,renameDate.SelectedIndex,
            extensions.IsChecked==true?extensionFrom.Text:"",extensions.IsChecked==true?extensionTo.Text:"",
            numbering.IsChecked==true&&numberDuplicates.IsChecked==true);
        }
        void EnableNameOptions()
        {
            remove.Inputs.IsEnabled=removeEnabled.IsChecked==true;
            numbers.Inputs.IsEnabled=numbering.IsChecked==true;
            numberDuplicates.IsEnabled=numbering.IsChecked==true;
            extensionFields.Left.IsEnabled=extensionFields.Right.IsEnabled=extensions.IsChecked==true;
        }
        void RefreshTemplates(string? selected=null)
        {
            _appearance.InfoRenameTemplates??=new();
            templateList.ItemsSource=_appearance.InfoRenameTemplates.Keys.OrderBy(n=>n,StringComparer.CurrentCultureIgnoreCase).ToArray();
            templateList.SelectedItem=selected;
        }
        RefreshTemplates();
        saveTemplate.Click+=(_,_)=>{
            var name=templateName.Text.Trim();
            if(name.Length==0)return;
            try
            {
                if(_appearance.InfoRenameTemplates.ContainsKey(name)&&PcasaDialog.Show(this,UiLanguage.T("Vorlage überschreiben?"),
                    "PCasa",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
                _appearance.InfoRenameTemplates[name]=JsonSerializer.Serialize(NameOptions());SaveAppearance();RefreshTemplates(name);
            }
            catch(FormatException ex){nameStatus.Text=UiLanguage.T(ex.Message);}
        };
        loadTemplate.Click+=(_,_)=>{
            if(templateList.SelectedItem is not string name||!_appearance.InfoRenameTemplates.TryGetValue(name,out var json))return;
            try
            {
                var o=JsonSerializer.Deserialize<RenameBatchOptions>(json);if(o is null)return;
                updating=true;
                try
                {
                    templateName.Text=name;pattern.Text=o.Pattern;prefix.Text=o.Prefix;suffix.Text=o.Suffix;
                    search.Text=o.Search;replace.Text=o.Replace;regex.IsChecked=o.Regex;
                    removeEnabled.IsChecked=o.RemoveCount>0;removeAt.Text=o.RemoveAt.ToString();removeCount.Text=o.RemoveCount.ToString();
                    cases[Math.Clamp(o.Case,0,cases.Length-1)].IsChecked=true;numbering.IsChecked=o.Numbering;
                    numberDuplicates.IsChecked=o.NumberOnlyDuplicates;
                    start.Text=o.Start.ToString();digits.Text=o.Digits.ToString();pair.IsChecked=o.Pair;renameDate.SelectedIndex=Math.Clamp(o.DateSource,0,4);
                    extensionFrom.Text=o.ExtensionFrom??"";extensionTo.Text=o.ExtensionTo??"";extensions.IsChecked=extensionFrom.Text.Length>0||extensionTo.Text.Length>0;
                    EnableNameOptions();
                }
                finally{updating=false;}
                Schedule();
            }
            catch(JsonException ex){PCasaDiagnostics.Write("InfoBatch.Template",ex);}
        };
        deleteTemplate.Click+=(_,_)=>{
            if(templateList.SelectedItem is string name&&_appearance.InfoRenameTemplates.Remove(name))
            {SaveAppearance();RefreshTemplates();}
        };
        void Present(InfoBatchPreview[] items,bool date)
        {
            plan=items;
            var table=date?dateTable:nameTable;var status=date?dateStatus:nameStatus;
            var visible=items;
            table.ItemsSource=visible;table.Visibility=visible.Length==0?Visibility.Collapsed:Visibility.Visible;
            status.Text=UiLanguage.Format("{0:N0} Änderungen, {1:N0} Konflikte",visible.Count(p=>p.Item is not null),visible.Count(p=>p.Conflict));
            (date?dateApply:nameApply).IsEnabled=ready&&!_infoSidebarBusy&&Valid(items);
        }
        timer.Tick+=async (_,_)=>{
            timer.Stop();
            if(!ready||_infoSidebarBusy||!InfoSelectionMatches(_infoSidebarIds))return;
            if(tabs.SelectedIndex<=0)return; // summary is read-only
            bool date=tabs.SelectedIndex==1;
            if(date&&!DateDraft())return;
            var mine=version;var snapshot=rows;
            var cancellation=new CancellationTokenSource();previewCancellation=cancellation;
            var ct=cancellation.Token;
            try
            {
                InfoBatchPreview[] items;
                if(date){var options=DateOptions();items=await Task.Run(()=>PlanInfoDates(snapshot,options,ct),ct);}
                else if(!NameDraft())
                    items=await Task.Run(()=>snapshot.Select(row=>new InfoBatchPreview(Path.GetFileName(row.Path),
                        Path.GetFileName(row.Path),UiLanguage.T("Unverändert"),null)).ToArray(),ct);
                else{var options=NameOptions();items=await Task.Run(()=>PlanInfoRename(snapshot,options,ct),ct);}
                if(!ct.IsCancellationRequested&&mine==version&&ready&&InfoSelectionMatches(_infoSidebarIds))Present(items,date);
            }
            catch(OperationCanceledException){}
            catch(Exception ex){if(!ct.IsCancellationRequested&&mine==version)(date?dateStatus:nameStatus).Text=UiLanguage.T(ex.Message);}
            finally{if(ReferenceEquals(previewCancellation,cancellation))previewCancellation=null;cancellation.Dispose();}
        };
        foreach(var t in parts.Concat(new[]{pattern,prefix,suffix,search,replace,removeAt,removeCount,start,digits,extensionFrom,extensionTo}))t.TextChanged+=(_,_)=>Schedule();
        dateInput.TextChanged+=(_,_)=>{
            if(updating||calendar.SelectedDate is null)return;
            updating=true;try{calendar.SelectedDate=null;}finally{updating=false;}
        };
        foreach(var t in new[]{exactOriginal,exactCreated,exactModified})t.TextChanged+=(_,_)=>{if(!updating)exactTouched=true;Schedule();};
        foreach(var c in new[]{capture,digit,exifModified,created,modified,regex,pair})
        {
            void Changed(object sender,RoutedEventArgs e)
            {
                if(!updating&&mode.SelectedIndex==3&&(ReferenceEquals(sender,capture)||ReferenceEquals(sender,digit)||ReferenceEquals(sender,exifModified)))exactTouched=true;
                Schedule();
            }
            c.Checked+=Changed;c.Unchecked+=Changed;
        }
        renameDate.SelectionChanged+=(_,_)=>Schedule();
        mode.SelectionChanged+=(_,_)=>{
            if(updating)return;
            updating=true;
            try
            {
                foreach(var part in parts)part.Clear();
                calendar.SelectedDate=null;
                if(mode.SelectedIndex==3)
                {
                    ExactValues(rows.Length==1?rows[0].Dates:new(null,null,null));
                    capture.IsChecked=digit.IsChecked=exifModified.IsChecked=rows.Length==1;
                    exactTouched=false;
                }
                ShowDateMode();
            }
            finally{updating=false;}
            Schedule();
        };
        calendar.SelectedDateChanged+=(_,_)=>{
            if(updating||calendar.SelectedDate is not DateTime d)return;
            updating=true;
            try{dateInput.Text=d.ToString("dd.MM.yyyy",CultureInfo.InvariantCulture);}
            finally{updating=false;}
            Schedule();
        };
        foreach(var radio in cases)radio.Checked+=(_,_)=>Schedule();
        removeEnabled.Checked+=(_,_)=>{EnableNameOptions();Schedule();};
        removeEnabled.Unchecked+=(_,_)=>{EnableNameOptions();Schedule();};
        extensions.Checked+=(_,_)=>{EnableNameOptions();Schedule();};
        extensions.Unchecked+=(_,_)=>{EnableNameOptions();Schedule();};
        numberDuplicates.Checked+=(_,_)=>Schedule();
        numberDuplicates.Unchecked+=(_,_)=>Schedule();
        numbering.Checked+=(_,_)=>{EnableNameOptions();Schedule();};
        numbering.Unchecked+=(_,_)=>{
            if(!updating)pattern.Text=pattern.Text.Replace("{Nummer}","",StringComparison.Ordinal);
            EnableNameOptions();Schedule();
        };
        pattern.TextChanged+=(_,_)=>{if(!updating&&pattern.Text.Contains("{Nummer}",StringComparison.Ordinal))numbering.IsChecked=true;};
        EnableNameOptions();
        tabs.SelectionChanged+=(sender,e)=>{
            if(!ReferenceEquals(e.Source,tabs))return;
            footer.Visibility=tabs.SelectedIndex>0?Visibility.Visible:Visibility.Collapsed;
            Schedule();
        };
        reset.Click+=(_,_)=>{if(tabs.SelectedIndex>0)ResetInputs(tabs.SelectedIndex-1);};

        void RefreshActions()
        {
            bool enabled=rows.Length>0&&!_infoSidebarBusy;
            if(!enabled&&InfoBatchSidebarHost.IsKeyboardFocusWithin)
                InfoBatchSidebarHost.Focus();
            dates.IsEnabled=enabled;
            rename.IsEnabled=enabled;footer.IsEnabled=enabled;
            transfer.IsEnabled=!_infoSidebarBusy;
            paste.IsEnabled=ready;
            for(int i=0;i<sources.Count;i++)
            {
                var source=sources[i];var values=rows.Select(r=>InfoDateSourceValue(r,i)).Distinct().Take(2).ToArray();
                var value=values.Length==1?values[0]:null;
                source.Value.Text=values.Length>1?UiLanguage.T("Unterschiedlich"):value is null?"–":ExifDateMetadata.DisplayDate(value,UiLanguage.Current.Code);
                source.Copy.IsEnabled=ready&&value is not null;
            }
            videoFromName.Visibility=ready&&rows.Length>0&&rows.All(r=>FilenameCaptureDateWriter.IsMp4(r.Path))?
                Visibility.Visible:Visibility.Collapsed;
        }
        void FillDate(string value)
        {
            updating=true;
            try
            {
                mode.SelectedIndex=0;ShowDateMode();calendar.SelectedDate=null;
                if(PartialPhotoDate.TryParse(value,out var partial))
                {
                    dateInput.Text=partial.Display;timeInput.Clear();
                }
                else
                {
                    var date=ParseBatchDate(value);
                    dateInput.Text=date.ToString("dd.MM.yyyy",CultureInfo.InvariantCulture);
                    timeInput.Text=date.ToString("HH:mm:ss",CultureInfo.InvariantCulture);
                }
            }
            finally{updating=false;}
            Schedule();
        }
        for(int i=0;i<sources.Count;i++)
        {
            int index=i;
            sources[i].Copy.Click+=(_,_)=>{
                if(!ready||!InfoSelectionMatches(_infoSidebarIds))return;
                var values=rows.Select(r=>InfoDateSourceValue(r,index)).Distinct().Take(2).ToArray();
                if(values.Length!=1||values[0] is not string value)return;
                FillDate(value);
                try{Clipboard.SetText(ExifDateMetadata.DisplayDate(value,UiLanguage.Current.Code));}
                catch(System.Runtime.InteropServices.ExternalException ex){PCasaDiagnostics.Write("ImageInfo.Date.Copy",ex);}
            };
        }
        bool PasteTimestamp(string text)
        {
            if(string.IsNullOrWhiteSpace(text))return false;
            try{var value=ExifDateMetadata.ParseEditableDate(text);if(value is null)return false;FillDate(value);return true;}catch(FormatException){return false;}
        }
        foreach(var part in parts)
            System.Windows.DataObject.AddPastingHandler(part,(_,e)=>{
                if(e.DataObject.GetData(DataFormats.UnicodeText) is string text&&PasteTimestamp(text))e.CancelCommand();
            });
        paste.Click+=(_,_)=>{
            if(!ready||!InfoSelectionMatches(_infoSidebarIds))return;
            try
            {
                if(Clipboard.ContainsText()&&PasteTimestamp(Clipboard.GetText()))return;
                if(Clipboard.GetData(InfoDateClipboardFormat) is not string json){dateStatus.Text=UiLanguage.T("Kein gültiges Datum in der Zwischenablage.");return;}
                var values=JsonSerializer.Deserialize<ExifDateMetadata.Fields>(json);
                if(values is null)return;
                updating=true;
                try
                {
                    mode.SelectedIndex=3;ShowDateMode();ExactValues(values);
                    capture.IsChecked=digit.IsChecked=exifModified.IsChecked=true;exactTouched=true;
                }
                finally{updating=false;}
                Schedule();
            }
            catch(Exception ex) when(ex is JsonException or System.Runtime.InteropServices.ExternalException)
            {PCasaDiagnostics.Write("ImageInfo.ExifDates.Paste",ex);}
        };
        videoFromName.Click+=async (_,_)=>{
            if(ready&&!_infoSidebarBusy&&InfoSelectionMatches(_infoSidebarIds))
                await EditCaptureDatesFromNamesAsync(_infoSidebarIds.ToArray());
        };
        async Task UpdateUndo(long[] ids)
        {
            var mine=++undoVersion;
            if(undo.IsKeyboardFocusWithin)InfoBatchSidebarHost.Focus();
            undo.IsEnabled=false;
            try
            {
                var previous=await Task.Run(()=>LastInfoBatch(ids));
                if(mine==undoVersion&&ready&&!_infoSidebarBusy&&ReferenceEquals(ids,_infoSidebarIds)&&InfoSelectionMatches(ids))
                {
                    undoAvailable=previous is not null;
                    undo.IsEnabled=undoAvailable.Value;
                }
            }
            catch(Exception ex){PCasaDiagnostics.Write("InfoBatch.Undo",ex);}
        }
        async Task Run(InfoBatchRecipe recipe,int tab,long plannedVersion)
        {
            if(!ready||_infoSidebarBusy||!InfoSelectionMatches(recipe.ImageIds)||version!=plannedVersion)return;
            if(PcasaDialog.Show(this,UiLanguage.Format("{0:N0} Dateien bearbeiten?",recipe.Items.Length),UiLanguage.T("Bildinformationen"),
                MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
            if(!ready||!InfoSelectionMatches(recipe.ImageIds)||version!=plannedVersion)return;
            var admittedSelection=_infoSidebarIds;
            if(InfoBatchSidebarHost.IsKeyboardFocusWithin)InfoBatchSidebarHost.Focus();
            _infoSidebarBusy=true;ClearPreview();RefreshActions();
            try
            {
                if(await ExecuteInfoBatchAsync(recipe) is not null&&ReferenceEquals(admittedSelection,_infoSidebarIds)&&InfoSelectionMatches(recipe.ImageIds))ResetInputs(tab);
            }
            catch(OperationCanceledException){}
            catch(Exception ex){if(!_shutdownStarted)PcasaDialog.Show(this,UiLanguage.T(ex.Message),UiLanguage.T("Bildinformationen"),MessageBoxButton.OK,MessageBoxImage.Error);}
            finally
            {
                _infoSidebarBusy=false;undoAvailable=null;
                if(!_shutdownStarted){RefreshActions();Schedule();if(ready)_=UpdateUndo(_infoSidebarIds);}
            }
        }
        dateApply.Click+=async (_,_)=>{if(Valid(plan))await Run(new(_infoSidebarIds.ToArray(),plan.Where(p=>p.Item is not null).Select(p=>p.Item!).ToArray()),0,version);};
        nameApply.Click+=async (_,_)=>{if(Valid(plan))await Run(new(_infoSidebarIds.ToArray(),plan.Where(p=>p.Item is not null).Select(p=>p.Item!).ToArray()),1,version);};
        undo.Click+=async (_,_)=>{
            if(!ready||_infoSidebarBusy||!InfoSelectionMatches(_infoSidebarIds))return;
            var ids=_infoSidebarIds;var mine=version;
            if(undo.IsKeyboardFocusWithin)InfoBatchSidebarHost.Focus();
            undo.IsEnabled=false;
            try
            {
                var previous=await Task.Run(()=>LastInfoBatch(ids));
                if(previous is { } p)
                {
                    var inverse=await Task.Run(()=>ReverseInfoBatch(p.Key,p.Recipe));
                    await Run(inverse,-1,mine);
                }
            }
            catch(Exception ex){if(!_shutdownStarted)PcasaDialog.Show(this,UiLanguage.T(ex.Message),UiLanguage.T("Bildinformationen"),MessageBoxButton.OK,MessageBoxImage.Error);}
            finally{if(ready&&!_infoSidebarBusy&&ReferenceEquals(ids,_infoSidebarIds))await UpdateUndo(ids);}
        };
        _invalidateInfoBatchView=changed=>{
            ready=false;ClearPreview();undoVersion++;undoAvailable=null;undo.IsEnabled=false;
            if(changed){rows=[];undoAvailable=null;ResetInputs(-1);_infoSidebarDirty=false;}
            RefreshActions();
        };
        _bindInfoBatchView=values=>{
            rows=values;ready=true;RefreshActions();Schedule();
            if(undoAvailable is bool available)undo.IsEnabled=available&&!_infoSidebarBusy;
            else _=UpdateUndo(_infoSidebarIds);
        };
        RefreshActions();ClearPreview();
    }
}


