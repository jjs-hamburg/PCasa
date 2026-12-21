using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using PCasa.App.Services;
using PCasa.App.Models;
using PCasa.App.Data;

namespace PCasa.App;

public partial class MainWindow
{
    private sealed record InfoBatchRow(long Id,string Path,long Size,int Width,int Height,
        DateTime WriteUtc,DateTime? CreatedUtc,ExifDateMetadata.Fields Dates,bool HasExif,
        string? Capture,string Camera,string? ExifJson);
    private sealed record InfoBatchItem(long ImageId,string Path,string? Destination=null,
        ExplicitExifDateRecipe? Date=null,string? OriginalHash=null,string? IntermediatePath=null,bool StageDone=false);
    private sealed record InfoBatchRecipe(long[] ImageIds,InfoBatchItem[] Items,string? UndoOf=null);
    private sealed record InfoBatchPreview(string File,string Result,string Status,InfoBatchItem? Item);
    private sealed record DateBatchOptions(int Mode,int?[] Parts,bool Capture,bool Digitalized,
        bool ExifModified,bool Created,bool Modified);
    private sealed record RenameBatchOptions(string Pattern,string Prefix,string Suffix,string Search,
        string Replace,bool Regex,int RemoveAt,int RemoveCount,int Case,int Start,int Digits,bool Pair);
    private bool _infoBatchWindowOpen;
    private const string InfoBatchRecipeType="info-batch-edit-v1";

    // Read the same revision-qualified local catalog as the compact sidebar.
    // Selected IDs are captured once, even when search inversion selected
    // hidden originals. No arbitrary replacement or second selection model.
    private InfoBatchRow[] LoadInfoBatchRows(long[] ids,string[]? paths=null)
    {
        using var db=_database.OpenConnection();
        var result=new List<InfoBatchRow>();
        var chunks=paths is null?ids.Select(id=>id.ToString(CultureInfo.InvariantCulture)).Chunk(400):
            paths.Distinct(StringComparer.OrdinalIgnoreCase).Chunk(400);
        foreach(var chunk in chunks)
        {
            using var cmd=db.CreateCommand();
            cmd.CommandText="""
                SELECT i.id,i.local_path,i.file_size,i.width,i.height,i.modified_utc_ticks,
                       i.created_utc_ticks,x.exif_json,x.date_time_original,x.camera_model
                FROM images i LEFT JOIN image_exif x ON x.image_id=i.id
                  AND x.source_modified_utc_ticks=i.modified_utc_ticks AND x.source_file_size=i.file_size
                WHERE
                """+(paths is null?" i.id":" i.local_path COLLATE NOCASE")+" IN ("+
                string.Join(",",chunk.Select((_,i)=>"$v"+i))+");";
            for(int i=0;i<chunk.Length;i++)cmd.Parameters.AddWithValue("$v"+i,
                paths is null?(object)long.Parse(chunk[i],CultureInfo.InvariantCulture):chunk[i]);
            using var rows=cmd.ExecuteReader();
            while(rows.Read())
            {
                string? exif=rows.IsDBNull(7)?null:rows.GetString(7);
                result.Add(new InfoBatchRow(rows.GetInt64(0),rows.GetString(1),rows.GetInt64(2),
                    rows.IsDBNull(3)?0:rows.GetInt32(3),rows.IsDBNull(4)?0:rows.GetInt32(4),new DateTime(rows.GetInt64(5),DateTimeKind.Utc),
                    rows.IsDBNull(6)?null:new DateTime(rows.GetInt64(6),DateTimeKind.Utc),
                    exif is null?new(null,null,null):ExifDateMetadata.FieldsFromJson(exif),exif is not null,
                    rows.IsDBNull(8)?null:rows.GetString(8),rows.IsDBNull(9)?"":rows.GetString(9),exif));
            }
        }
        if(paths is not null)return result.ToArray();
        var order=ids.Select((id,i)=>(id,i)).ToDictionary(x=>x.id,x=>x.i);
        return result.OrderBy(row=>order[row.Id]).ToArray();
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
                if(options.Mode!=2&&!options.Parts.Any(v=>v.HasValue))
                    throw new FormatException("Keine Datumskomponenten eingegeben.");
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
                string? Exif(string? before,bool selected)=>!selected?before:
                    Apply(before is null?null:ParseBatchDate(before)).ToString("yyyy:MM:dd HH:mm:ss",CultureInfo.InvariantCulture);
                var after=new ExifDateMetadata.Fields(Exif(old.DateTimeOriginal,options.Capture),
                    Exif(old.CreateDate,options.Digitalized),Exif(old.ModifyDate,options.ExifModified));
                var newCreated=options.Created?LocalStampToUtc(Apply(created.ToLocalTime())):created;
                var newWrite=options.Modified?LocalStampToUtc(Apply(row.WriteUtc.ToLocalTime())):row.WriteUtc;
                var values=new List<string>();
                if(options.Capture)values.Add(UiLanguage.T("Aufnahmedatum")+": "+ExifDateMetadata.DisplayDate(after.DateTimeOriginal,UiLanguage.Current.Code));
                if(options.Digitalized)values.Add(UiLanguage.T("Digitalisierungsdatum")+": "+ExifDateMetadata.DisplayDate(after.CreateDate,UiLanguage.Current.Code));
                if(options.ExifModified)values.Add(UiLanguage.T("EXIF-Änderungsdatum")+": "+ExifDateMetadata.DisplayDate(after.ModifyDate,UiLanguage.Current.Code));
                if(options.Created)values.Add(UiLanguage.T("Erstellungsdatum")+": "+newCreated.ToLocalTime().ToString("G"));
                if(options.Modified)values.Add(UiLanguage.T("Änderungsdatum")+": "+newWrite.ToLocalTime().ToString("G"));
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

    private InfoBatchRow[] AddInfoRenamePairs(InfoBatchRow[] source)
    {
        var extensions=CatalogMediaFormats.KnownExtensions.Where(ext=>PairImage("x"+ext)).ToArray();
        var possible=source.Where(row=>PairImage(row.Path)).SelectMany(row=>extensions.Select(ext=>
            Path.Combine(Path.GetDirectoryName(row.Path)!,Path.GetFileNameWithoutExtension(row.Path)+ext))).ToArray();
        if(possible.Length==0)return source;
        var counterparts=LoadInfoBatchRows([],possible);
        return source.Concat(counterparts).DistinctBy(row=>row.Id).ToArray();
    }

    private static bool ValidBatchName(string value)
    {
        if(!ValidRenamePart(value)||value.Length>240)return false;
        // Windows also reserves device basenames with arbitrary extensions.
        var first=value.Split('.')[0].TrimEnd(' ');
        return !Regex.IsMatch(first,@"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    }

    private InfoBatchPreview[] PlanInfoRename(InfoBatchRow[] source,RenameBatchOptions options,CancellationToken token)
    {
        var rows=options.Pair?AddInfoRenamePairs(source):source;
        var list=new List<InfoBatchPreview>(rows.Length);
        var names=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        int sequence=options.Start;
        Regex? searchRegex=options.Regex&&options.Search.Length>0?
            new Regex(options.Search,RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100)):null;
        foreach(var row in rows)
        {
            token.ThrowIfCancellationRequested();
            string file=Path.GetFileName(row.Path);
            try
            {
                var stem=Path.GetFileNameWithoutExtension(row.Path);
                var group=options.Pair&&PairImage(row.Path)?Path.Combine(Path.GetDirectoryName(row.Path)!,stem):row.Path;
                if(!names.TryGetValue(group,out var name))
                {
                    DateTime Capture()=>row.Capture is {Length:>0} value?ParseBatchDate(value):
                        throw new FormatException("Aufnahmedatum fehlt.");
                    name=Regex.Replace(options.Pattern,@"\{([^{}]+)\}",m=>m.Groups[1].Value switch
                    {
                        "Originalname"=>stem,
                        "Datum"=>Capture().ToString("yyyyMMdd",CultureInfo.InvariantCulture),
                        "Uhrzeit"=>Capture().ToString("HHmmss",CultureInfo.InvariantCulture),
                        "Ordner"=>Path.GetFileName(Path.GetDirectoryName(row.Path)),
                        "Kamera"=>row.Camera.Length>0?row.Camera:throw new FormatException("Kameramodell fehlt."),
                        "Nummer"=>sequence.ToString("D"+options.Digits,CultureInfo.InvariantCulture),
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
                    name=options.Prefix+name+options.Suffix;
                    name=options.Case switch{1=>name.ToUpperInvariant(),2=>name.ToLowerInvariant(),_=>name};
                    if(!ValidBatchName(name))throw new FormatException("Ungültiger Name.");
                    names.Add(group,name);
                    sequence=checked(sequence+1);
                }
                string target=Path.Combine(Path.GetDirectoryName(row.Path)!,name+Path.GetExtension(row.Path));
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

    private async Task<string?> ExecuteInfoBatchAsync(InfoBatchRecipe recipe)
    {
        if(recipe.Items.Length==0||RejectFaceFileOperation("InfoBatch"))return null;
        var key="info:batch:"+Guid.NewGuid().ToString("N");
        BeginVisibleManualOperation(key,UiLanguage.T("Stapelbearbeitung"),recipe.Items.Length);
        try
        {
            var task=await _scheduler.AdmitDurableRecipeAsync(key,InfoBatchRecipeType,
                JsonSerializer.Serialize(recipe),SchedulerPriority.ManualAction);
            await task;
            if(await Task.Run(()=>DurablePackageJournal.OpenExisting(_database).CompletedPayload(key)) is null)
                throw new IOException("Stapelauftrag wurde nicht vollständig abgeschlossen.");
            foreach(var item in recipe.Items)_viewerOriginalCache.Remove(item.ImageId);
            if(_viewerOpen&&_viewerImageInfo is { } viewer&&recipe.Items.FirstOrDefault(item=>item.ImageId==viewer.Id)?.Destination is string target)
            {
                _viewerImageInfo=viewer with {LocalPath=target,FileName=Path.GetFileName(target)};
                UpdateViewerSequenceTitle();
            }
            await RefreshBrowseGalleryAsync(forceIndexReload:true,warmViewport:false);
            await UpdateSidebarContentAsync();
            _=RefreshRestoreBadgesAsync();
            return key;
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

    private async void InfoBatchEditor_Click(object sender,RoutedEventArgs e)
    {
        if(_infoBatchWindowOpen||_selectedImageIds.Count==0||RejectFaceFileOperation("InfoBatch"))return;
        if(_infoDatesEditing)
        {
            PcasaDialog.Show(this,UiLanguage.T("Bitte die laufende Bildbearbeitung zuerst speichern oder abbrechen."),
                UiLanguage.T("Bildinformationen"),MessageBoxButton.OK,MessageBoxImage.Information);
            return;
        }
        _infoBatchWindowOpen=true;
        var chosen=_selectedImageIds.ToHashSet();
        var ids=_displayedBrowseIndex.Where(entry=>chosen.Remove(entry.ImageId)).Select(entry=>entry.ImageId)
            .Concat(chosen.OrderBy(id=>id)).ToArray();
        try
        {
            var rows=await Task.Run(()=>LoadInfoBatchRows(ids));
            if(rows.Length!=ids.Length)throw new IOException("Bild ist nicht mehr im Katalog.");
            if(!_shutdownStarted)ShowInfoBatchEditor(ids,rows);
        }
        catch(Exception ex){if(!_shutdownStarted)ShowFileActionError(ex);}
        finally{_infoBatchWindowOpen=false;}
    }

    private void ShowInfoBatchEditor(long[] ids,InfoBatchRow[] initial)
    {
        var rows=initial;
        var window=new Window{Owner=this,Title=UiLanguage.T("Bildinformationen und Stapelbearbeitung"),
            Width=Math.Min(1180,SystemParameters.WorkArea.Width),Height=Math.Min(860,SystemParameters.WorkArea.Height),ShowInTaskbar=false,
            WindowStartupLocation=WindowStartupLocation.CenterOwner};
        window.SetResourceReference(Window.BackgroundProperty,"PcasaPanelBrush");
        window.SetResourceReference(Window.ForegroundProperty,"PcasaTextBrush");
        var root=new DockPanel{Margin=new Thickness(16)};
        window.Content=root;
        var footer=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        DockPanel.SetDock(footer,Dock.Bottom);root.Children.Add(footer);
        Button ButtonFor(string label,Panel parent)
        {
            var b=new Button{Content=UiLanguage.T(label),Padding=new Thickness(12,5,12,5),Margin=new Thickness(4)};
            parent.Children.Add(b);return b;
        }
        var undo=ButtonFor("Letzten Stapel rückgängig machen",footer);
        var close=ButtonFor("Schließen",footer);close.Click+=(_,_)=>window.Close();
        var scroll=new ScrollViewer{VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        root.Children.Add(scroll);
        var grid=new Grid();grid.ColumnDefinitions.Add(new ColumnDefinition());grid.ColumnDefinitions.Add(new ColumnDefinition());
        scroll.Content=grid;
        var left=new StackPanel{Margin=new Thickness(0,0,8,0)};
        var right=new StackPanel{Margin=new Thickness(8,0,0,0)};
        grid.Children.Add(left);grid.Children.Add(right);Grid.SetColumn(right,1);
        StackPanel Card(Panel parent,string title)
        {
            var border=new Border{CornerRadius=new CornerRadius(8),Padding=new Thickness(12),Margin=new Thickness(0,0,0,8)};
            border.SetResourceReference(Border.BackgroundProperty,"PcasaPanelAltBrush");
            parent.Children.Add(border);
            var panel=new StackPanel();border.Child=panel;
            panel.Children.Add(new TextBlock{Text=UiLanguage.T(title),FontSize=17,FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,0,0,8)});
            return panel;
        }
        TextBlock Line(Panel parent,string label)
        {
            var t=new TextBlock{Text=UiLanguage.T(label),TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,3,0,3)};
            parent.Children.Add(t);return t;
        }
        TextBox Entry(Panel parent,string label,string value="")
        {
            Line(parent,label);var t=new TextBox{Text=value,Margin=new Thickness(0,0,0,4),MinHeight=25};
            parent.Children.Add(t);return t;
        }
        CheckBox Check(Panel parent,string label,bool value=false)
        {
            var c=new CheckBox{Content=UiLanguage.T(label),IsChecked=value,Margin=new Thickness(0,3,0,3)};
            parent.Children.Add(c);return c;
        }
        ComboBox Choices(Panel parent,params string[] labels)
        {
            var c=new ComboBox{ItemsSource=labels.Select(UiLanguage.T).ToArray(),SelectedIndex=0,Margin=new Thickness(0,3,0,5)};
            parent.Children.Add(c);return c;
        }
        DataGrid Preview(Panel parent)
        {
            var table=new DataGrid{IsReadOnly=true,AutoGenerateColumns=false,CanUserAddRows=false,
                CanUserDeleteRows=false,EnableRowVirtualization=true,Height=185,Margin=new Thickness(0,6,0,4)};
            foreach(var (label,property,width) in new[]{("Dateiname","File",1.0),("Vorschau","Result",1.5),("Status","Status",1.0)})
                table.Columns.Add(new DataGridTextColumn{Header=UiLanguage.T(label),Binding=new System.Windows.Data.Binding(property),
                    Width=new DataGridLength(width,DataGridLengthUnitType.Star)});
            parent.Children.Add(table);return table;
        }
        var information=Card(left,"Bildinformationen");
        var summary=Line(information,"");
        void Summarize()
        {
            var formats=string.Join(", ",rows.Select(r=>Path.GetExtension(r.Path).ToUpperInvariant()).Distinct().Take(8));
            var dimensions=string.Join(", ",rows.Select(r=>$"{r.Width} × {r.Height}").Distinct().Take(4));
            var cameras=string.Join(", ",rows.Select(r=>r.Camera).Where(v=>v.Length>0).Distinct().Take(4));
            summary.Text=UiLanguage.Format("{0:N0} Bilder ausgewählt",rows.Length)+" · "+formats+" · "+
                (rows.Sum(r=>(double)r.Size)/1048576).ToString("N1")+" MB"+Environment.NewLine+dimensions+
                (cameras.Length==0?"":Environment.NewLine+cameras);
        }
        Summarize();
        var dates=Card(left,"Datum und Uhrzeit");
        var mode=Choices(dates,"Datum/Uhrzeit setzen","Datum/Uhrzeit verschieben","Datum aus Dateinamen");
        Line(dates,"Leere Felder bleiben unverändert. Verschiebungen mit Vorzeichen eingeben.");
        var partsPanel=new UniformGrid{Columns=6};dates.Children.Add(partsPanel);
        var parts=new[]{"Tag","Monat","Jahr","Stunde","Minute","Sekunde"}.Select(label=>
        {var p=new StackPanel{Margin=new Thickness(1)};partsPanel.Children.Add(p);return Entry(p,label);}).ToArray();
        var calendar=new DatePicker{Margin=new Thickness(0,3,0,4)};dates.Children.Add(calendar);
        calendar.SelectedDateChanged+=(_,_)=>{if(calendar.SelectedDate is DateTime d)
        {parts[0].Text=d.Day.ToString();parts[1].Text=d.Month.ToString();parts[2].Text=d.Year.ToString();}};
        var capture=Check(dates,"Aufnahmedatum",true);
        var digit=Check(dates,"Digitalisierungsdatum");
        var exifModified=Check(dates,"EXIF-Änderungsdatum");
        var created=Check(dates,"Erstellungsdatum");
        var modified=Check(dates,"Änderungsdatum");
        var dateTable=Preview(dates);var dateStatus=Line(dates,"");
        var dateApply=ButtonFor("Datum übernehmen",dates);
        var rename=Card(right,"Dateinamen bearbeiten");
        var pattern=Entry(rename,"Namensmuster","{Originalname}");
        var tokens=new WrapPanel();rename.Children.Add(tokens);
        foreach(var name in new[]{"Originalname","Datum","Uhrzeit","Nummer","Ordner","Kamera"})
        {
            var token=ButtonFor(name,tokens);
            token.Click+=(_,_)=>{var at=pattern.SelectionStart;pattern.Text=pattern.Text.Remove(at,pattern.SelectionLength).Insert(at,"{"+name+"}");pattern.CaretIndex=at+name.Length+2;pattern.Focus();};
        }
        var prefix=Entry(rename,"Präfix");var suffix=Entry(rename,"Suffix");
        var search=Entry(rename,"Suchen");var replace=Entry(rename,"Ersetzen");
        var regex=Check(rename,"Regulärer Ausdruck");
        var removeGrid=new UniformGrid{Columns=2};rename.Children.Add(removeGrid);
        var removeLeft=new StackPanel{Margin=new Thickness(0,0,4,0)};var removeRight=new StackPanel();
        removeGrid.Children.Add(removeLeft);removeGrid.Children.Add(removeRight);
        var removeAt=Entry(removeLeft,"Zeichen entfernen ab Position","1");
        var removeCount=Entry(removeRight,"Anzahl Zeichen entfernen","0");
        var letterCase=Choices(rename,"Schreibweise beibehalten","GROSSBUCHSTABEN","kleinbuchstaben");
        var numGrid=new UniformGrid{Columns=2};rename.Children.Add(numGrid);
        var numLeft=new StackPanel{Margin=new Thickness(0,0,4,0)};var numRight=new StackPanel();
        numGrid.Children.Add(numLeft);numGrid.Children.Add(numRight);
        var start=Entry(numLeft,"Nummerierung ab","1");var digits=Entry(numRight,"Anzahl Stellen","3");
        var pair=Check(rename,"RAW/JPEG-Paare gemeinsam umbenennen");
        var nameTable=Preview(rename);var nameStatus=Line(rename,"");
        var nameApply=ButtonFor("Umbenennen",rename);
        InfoBatchPreview[] datePlan=[],namePlan=[];
        CancellationTokenSource? previewCancellation=null;
        bool busy=false,closed=false;
        var timer=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromMilliseconds(250)};
        static int Number(TextBox field,int minimum,int maximum)
        {
            if(!int.TryParse(field.Text,out int n)||n<minimum||n>maximum)throw new FormatException("Ungültige Zahl.");
            return n;
        }
        DateBatchOptions DateOptions()=>new(mode.SelectedIndex,parts.Select(p=>string.IsNullOrWhiteSpace(p.Text)?(int?)null:Number(p,-999999,999999)).ToArray(),
            capture.IsChecked==true,digit.IsChecked==true,exifModified.IsChecked==true,created.IsChecked==true,modified.IsChecked==true);
        RenameBatchOptions NameOptions()=>new(pattern.Text,prefix.Text,suffix.Text,search.Text,replace.Text,regex.IsChecked==true,
            Number(removeAt,1,10000),Number(removeCount,0,10000),letterCase.SelectedIndex,Number(start,0,int.MaxValue-1),Number(digits,1,10),pair.IsChecked==true);
        bool Valid(InfoBatchPreview[] plan)=>plan.Any(p=>p.Item is not null)&&plan.All(p=>p.Item is not null||p.Status==UiLanguage.T("Unverändert"));
        void Schedule()
        {
            previewCancellation?.Cancel();dateApply.IsEnabled=nameApply.IsEnabled=false;
            timer.Stop();if(!busy&&!closed)timer.Start();
        }
        void Present(InfoBatchPreview[] plan,DataGrid table,TextBlock status,Button apply)
        {
            table.ItemsSource=plan;
            status.Text=UiLanguage.Format("{0:N0} Änderungen, {1:N0} Konflikte",plan.Count(p=>p.Item is not null),
                plan.Count(p=>p.Item is null&&p.Status!=UiLanguage.T("Unverändert")));
            apply.IsEnabled=!busy&&Valid(plan);
        }
        timer.Tick+=async (_,_)=>{
            timer.Stop();if(busy||closed)return;
            previewCancellation?.Cancel();
            var cancellation=new CancellationTokenSource();previewCancellation=cancellation;
            var ct=cancellation.Token;var snapshot=rows;
            DateBatchOptions? dateOptions=null;RenameBatchOptions? nameOptions=null;
            try{dateOptions=DateOptions();}catch(Exception ex){dateStatus.Text=UiLanguage.T(ex.Message);dateTable.ItemsSource=null;}
            try{nameOptions=NameOptions();}catch(Exception ex){nameStatus.Text=UiLanguage.T(ex.Message);nameTable.ItemsSource=null;}
            async Task BuildDate()
            {
                if(dateOptions is null)return;
                try{var plan=await Task.Run(()=>PlanInfoDates(snapshot,dateOptions,ct),ct);
                    if(!ct.IsCancellationRequested&&!closed){datePlan=plan;Present(plan,dateTable,dateStatus,dateApply);}}
                catch(OperationCanceledException){}
                catch(Exception ex){if(!ct.IsCancellationRequested&&!closed){dateStatus.Text=UiLanguage.T(ex.Message);dateTable.ItemsSource=null;}}
            }
            async Task BuildName()
            {
                if(nameOptions is null)return;
                try{var plan=await Task.Run(()=>PlanInfoRename(snapshot,nameOptions,ct),ct);
                    if(!ct.IsCancellationRequested&&!closed){namePlan=plan;Present(plan,nameTable,nameStatus,nameApply);}}
                catch(OperationCanceledException){}
                catch(Exception ex){if(!ct.IsCancellationRequested&&!closed){nameStatus.Text=UiLanguage.T(ex.Message);nameTable.ItemsSource=null;}}
            }
            try{await Task.WhenAll(BuildDate(),BuildName());}
            finally{if(ReferenceEquals(previewCancellation,cancellation))previewCancellation=null;cancellation.Dispose();}
        };
        foreach(var t in parts.Concat(new[]{pattern,prefix,suffix,search,replace,removeAt,removeCount,start,digits}))t.TextChanged+=(_,_)=>Schedule();
        foreach(var c in new[]{capture,digit,exifModified,created,modified,regex,pair})
        {c.Checked+=(_,_)=>Schedule();c.Unchecked+=(_,_)=>Schedule();}
        mode.SelectionChanged+=(_,_)=>{
            partsPanel.Visibility=mode.SelectedIndex==2?Visibility.Collapsed:Visibility.Visible;
            calendar.Visibility=mode.SelectedIndex==0?Visibility.Visible:Visibility.Collapsed;
            Schedule();};
        letterCase.SelectionChanged+=(_,_)=>Schedule();
        async Task UpdateUndo()
        {
            undo.IsEnabled=false;
            try{var previous=await Task.Run(()=>LastInfoBatch(ids));if(!closed&&!busy)undo.IsEnabled=previous is not null;}
            catch(Exception ex){PCasaDiagnostics.Write("InfoBatch.Undo",ex);}
        }
        async Task Run(InfoBatchRecipe recipe)
        {
            if(busy||closed)return;
            if(PcasaDialog.Show(window,UiLanguage.Format("{0:N0} Dateien bearbeiten?",recipe.Items.Length),window.Title,
                MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
            busy=true;timer.Stop();previewCancellation?.Cancel();grid.IsEnabled=false;footer.IsEnabled=false;
            try
            {
                await ExecuteInfoBatchAsync(recipe);
                rows=await Task.Run(()=>LoadInfoBatchRows(ids));Summarize();
            }
            catch(OperationCanceledException){}
            catch(Exception ex){PcasaDialog.Show(window,UiLanguage.T(ex.Message),window.Title,MessageBoxButton.OK,MessageBoxImage.Error);}
            finally{busy=false;grid.IsEnabled=true;footer.IsEnabled=true;Schedule();await UpdateUndo();}
        }
        dateApply.Click+=async (_,_)=>{if(Valid(datePlan))await Run(new(ids,datePlan.Where(p=>p.Item is not null).Select(p=>p.Item!).ToArray()));};
        nameApply.Click+=async (_,_)=>{if(Valid(namePlan))await Run(new(ids,namePlan.Where(p=>p.Item is not null).Select(p=>p.Item!).ToArray()));};
        undo.Click+=async (_,_)=>{
            try{var previous=await Task.Run(()=>LastInfoBatch(ids));
                if(previous is { } p)await Run(await Task.Run(()=>ReverseInfoBatch(p.Key,p.Recipe)));}
            catch(Exception ex){PcasaDialog.Show(window,UiLanguage.T(ex.Message),window.Title,MessageBoxButton.OK,MessageBoxImage.Error);}
        };
        window.Closing+=(_,e)=>{if(busy)e.Cancel=true;};
        window.Closed+=(_,_)=>{closed=true;timer.Stop();previewCancellation?.Cancel();};
        window.Loaded+=async (_,_)=>{Schedule();await UpdateUndo();};
        window.ShowDialog();
    }
}
