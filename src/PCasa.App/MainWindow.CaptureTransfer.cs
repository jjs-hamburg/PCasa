using System.IO;
using System.Windows;
using System.Windows.Controls;
using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private sealed record CaptureTransferPair(BrowseThumbnailIndexEntry Source,
        BrowseThumbnailIndexEntry Target,InfoBatchItem Item);
    private Dictionary<long,CaptureTransferPair>? _captureTransferPairs;
    private bool _captureTransferBusy;
    private int _captureTransferSkipped;
    private bool CaptureTransferActive=>_captureTransferPairs is not null;

    // Both independent options permit arbitrary, varying affixes. A complete
    // source basename must be present. Exact matches win; competing source
    // stems or multiple destinations never become a guessed pair.
    internal static (long Source,long Target)[] MatchCaptureTransferNames(
        (long Id,string Name)[] sources,(long Id,string Name)[] targets,bool prefix,bool suffix)
    {
        var comparer=StringComparer.OrdinalIgnoreCase;
        var sourceGroups=sources.GroupBy(x=>Path.GetFileNameWithoutExtension(x.Name),comparer)
            .Where(g=>g.Key.Length>0).ToDictionary(g=>g.Key,g=>g.ToArray(),comparer);
        var targetGroups=targets.GroupBy(x=>Path.GetFileNameWithoutExtension(x.Name),comparer)
            .Where(g=>g.Key.Length>0).ToDictionary(g=>g.Key,g=>g.ToArray(),comparer);
        var exact=new List<(long Source,long Target)>();
        var reservedSources=new HashSet<long>();
        var duplicateTargets=targetGroups.Values.Where(g=>g.Length>1).SelectMany(g=>g).Select(t=>t.Id).ToHashSet();
        var candidates=new List<(long Source,long Target)>();
        var lengths=sourceGroups.Keys.Select(s=>s.Length).Distinct().ToArray();
        foreach(var (stem,group) in targetGroups)
        {
            if(sourceGroups.TryGetValue(stem,out var originals))
            {
                foreach(var original in originals)reservedSources.Add(original.Id);
                if(originals.Length==1&&group.Length==1)exact.Add((originals[0].Id,group[0].Id));
                continue;
            }
            if(!prefix&&!suffix)continue;
            var matches=new HashSet<string>(comparer);
            foreach(var length in lengths)
            {
                if(length>=stem.Length)continue;
                int first=prefix&&!suffix?stem.Length-length:0;
                int last=prefix?stem.Length-length:0;
                for(int at=first;at<=last;at++)
                {
                    if(!suffix&&at+length!=stem.Length)continue;
                    var piece=stem.Substring(at,length);
                    if(sourceGroups.ContainsKey(piece))matches.Add(piece);
                }
            }
            // Even a duplicated target stem or an ambiguous competing
            // target blocks the source from any guessed non-exact pairing.
            foreach(var match in matches)
                foreach(var original in sourceGroups[match])
                    foreach(var target in group)
                        candidates.Add((original.Id,target.Id));
        }
        var sourceCounts=candidates.GroupBy(p=>p.Source).ToDictionary(g=>g.Key,g=>g.Count());
        var targetCounts=candidates.GroupBy(p=>p.Target).ToDictionary(g=>g.Key,g=>g.Count());
        return exact.Concat(candidates.Where(p=>!reservedSources.Contains(p.Source)&&
            sourceCounts[p.Source]==1&&targetCounts[p.Target]==1&&
            !duplicateTargets.Contains(p.Target)))
            .OrderBy(p=>p.Target).ToArray();
    }

    private IReadOnlyList<BrowseThumbnailIndexEntry>? CaptureTransferRows()
        =>_captureTransferPairs?.Values.SelectMany(p=>new[]{p.Source,p.Target}).ToArray();

    private void UpdateCaptureTransferPanel()
    {
        CaptureTransferPanel.Visibility=CaptureTransferActive?Visibility.Visible:Visibility.Collapsed;
        CaptureTransferAll.IsEnabled=!_captureTransferBusy&&_captureTransferPairs is {Count:>0};
        CaptureTransferClose.IsEnabled=!_captureTransferBusy;
        CaptureTransferSummary.Text=UiLanguage.Format("{0:N0} Bildpaare",_captureTransferPairs?.Count??0)+
            (_captureTransferSkipped>0?UiLanguage.Format(" · {0:N0} Zielbilder nicht zugeordnet oder nicht bearbeitbar",_captureTransferSkipped):"");
    }

    private void ClearCaptureTransfer()
    {
        _captureTransferPairs=null;_captureTransferSkipped=0;
        UpdateCaptureTransferPanel();
    }

    // Resolve only the current catalog folder; never probe the source drive
    // or select a different directory simply because the network is offline.
    internal static string? CaptureTransferDefaultSource(IReadOnlyList<PhotoFolderSummary> folders,long? activeFolderId)
        =>folders.FirstOrDefault(folder=>folder.Id==activeFolderId)?.LocalPath;

    internal static Microsoft.Win32.OpenFolderDialog CaptureTransferFolderPicker(string? start)
    {
        var picker=new Microsoft.Win32.OpenFolderDialog();
        if(!string.IsNullOrWhiteSpace(start))picker.InitialDirectory=start;
        return picker;
    }

    private async Task OpenCaptureTransferAsync()
    {
        if(_captureTransferBusy||_infoDateAdmissionPending||_peopleWorkspace||
            _manualFaceReviewImages is not null||_viewerOpen||_shutdownStarted)return;
        if(_activeBrowseTier is not int tier||_browseCacheRepository is not { } repository)return;
        _captureTransferBusy=true;
        UpdateCaptureTransferPanel();
        try
        {
            var folders=_photoFolders;
            if(_shutdownStarted)return;
            var paths=folders.Select(f=>f.LocalPath).OrderBy(p=>p,StringComparer.OrdinalIgnoreCase).ToArray();
            var dialog=new Window{Owner=this,Title=UiLanguage.T("Aufnahmedatum übertragen"),
                Width=650,SizeToContent=SizeToContent.Height,WindowStartupLocation=WindowStartupLocation.CenterOwner,
                ShowInTaskbar=false,ResizeMode=ResizeMode.NoResize};
            dialog.SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
            dialog.SetResourceReference(ForegroundProperty,"PcasaTextBrush");
            var panel=new StackPanel{Margin=new Thickness(16)};
            dialog.Content=panel;
            PhotoFolderSummary? Find(string path)
            {
                if(string.IsNullOrWhiteSpace(path))return null;
                try
                {
                    var normalized=FolderExclusionRules.Normalize(path);
                    return folders.FirstOrDefault(f=>string.Equals(FolderExclusionRules.Normalize(f.LocalPath),
                        normalized,StringComparison.OrdinalIgnoreCase));
                }
                catch(ArgumentException){return null;}
                catch(NotSupportedException){return null;}
            }
            ComboBox Folder(string label,Func<string>? start=null)
            {
                panel.Children.Add(new TextBlock{Text=UiLanguage.T(label),Margin=new Thickness(0,5,0,3)});
                var row=new DockPanel{Margin=new Thickness(0,0,0,8)};
                var browse=new Button{Content=UiLanguage.T("Durchsuchen"),Margin=new Thickness(6,0,0,0),Padding=new Thickness(8,3,8,3)};
                DockPanel.SetDock(browse,Dock.Right);row.Children.Add(browse);
                var input=new ComboBox{IsEditable=true,ItemsSource=paths,IsTextSearchEnabled=true};
                row.Children.Add(input);panel.Children.Add(row);
                browse.Click+=(_,_)=>{
                    var picker=CaptureTransferFolderPicker(Find(start?.Invoke()??input.Text)?.LocalPath);
                    if(picker.ShowDialog(dialog)==true)input.Text=picker.FolderName;
                };
                return input;
            }
            var source=Folder("Quellverzeichnis");
            var selectedId=(SelectedGalleryNavigationTree.SelectedItem as TreeViewItem)?.Tag is FolderTreeTag tag
                ?tag.PhotoFolderId??_activePhotoFolderId:_activePhotoFolderId;
            source.Text=CaptureTransferDefaultSource(folders,selectedId)??"";
            var target=Folder("Zielverzeichnis",()=>source.Text);
            var prefix=new CheckBox{Content=UiLanguage.T("Präfix automatisch erkennen"),IsChecked=true,Margin=new Thickness(0,3,0,3)};
            var suffix=new CheckBox{Content=UiLanguage.T("Suffix automatisch erkennen"),IsChecked=true,Margin=new Thickness(0,3,0,3)};
            panel.Children.Add(prefix);panel.Children.Add(suffix);
            var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,12,0,0)};
            var search=new Button{Content=UiLanguage.T("Suchen"),IsDefault=true,MinWidth=100,Margin=new Thickness(0,0,6,0)};
            var cancel=new Button{Content=UiLanguage.T("Abbrechen"),IsCancel=true,MinWidth=100};
            buttons.Children.Add(search);buttons.Children.Add(cancel);panel.Children.Add(buttons);
            PhotoFolderSummary? sourceFolder=null,targetFolder=null;
            search.Click+=(_,_)=>{
                sourceFolder=Find(source.Text);
                targetFolder=Find(target.Text);
                if(sourceFolder is null||targetFolder is null||sourceFolder.Id==targetFolder.Id)
                {
                    PcasaDialog.Show(dialog,UiLanguage.T("Zwei unterschiedliche katalogisierte Verzeichnisse auswählen."),
                        dialog.Title,MessageBoxButton.OK,MessageBoxImage.Information);
                    return;
                }
                dialog.DialogResult=true;
            };
            if(dialog.ShowDialog()!=true)return;
            var sourceId=sourceFolder!.Id;var targetId=targetFolder!.Id;
            var allowPrefix=prefix.IsChecked==true;var allowSuffix=suffix.IsChecked==true;
            PublishPassiveStatus(UiLanguage.T("Bildpaare werden gesucht …"));
            var prepared=await Task.Run(()=>{
                var entries=repository.GetGalleryProjectionForFolders(tier,new[]{sourceId,targetId});
                var matches=MatchCaptureTransferNames(entries.Where(e=>e.PhotoFolderId==sourceId)
                    .Select(e=>(e.ImageId,e.FileName)).ToArray(),entries.Where(e=>e.PhotoFolderId==targetId)
                    .Select(e=>(e.ImageId,e.FileName)).ToArray(),allowPrefix,allowSuffix);
                var rows=LoadInfoBatchRows(matches.SelectMany(p=>new[]{p.Source,p.Target}).Distinct().ToArray())
                    .ToDictionary(r=>r.Id);
                var index=entries.ToDictionary(e=>e.ImageId);
                var result=new Dictionary<long,CaptureTransferPair>();
                int unchanged=0;
                foreach(var match in matches)
                {
                    if(!rows.TryGetValue(match.Source,out var from)||!rows.TryGetValue(match.Target,out var to))continue;
                    var capture=InfoDateSourceValue(from,0);
                    if(capture is null)continue;
                    if(capture==InfoDateSourceValue(to,0)){unchanged++;continue;}
                    var options=new DateBatchOptions(3,new int?[6],true,false,false,false,false,
                        new ExifDateMetadata.Fields(capture,null,null));
                    var planned=PlanInfoDates(new[]{to},options,default)[0].Item;
                    if(planned is null)continue;
                    BrowseThumbnailIndexEntry Caption(BrowseThumbnailIndexEntry entry,InfoBatchRow row,string label)
                        =>entry with{DuplicateGroupId=to.Id,DuplicateShowVersions=true,DuplicateDetail=row.Path,
                            CaptureTransferCaption=UiLanguage.T(label)+": "+entry.FileName+" · "+
                            ExifDateMetadata.DisplayDate(InfoDateSourceValue(row,0),UiLanguage.Current.Code)};
                    result.Add(to.Id,new(Caption(index[from.Id],from,"Original"),Caption(index[to.Id],to,"Ziel"),planned));
                }
                return (Pairs:result,Skipped:entries.Count(e=>e.PhotoFolderId==targetId)-result.Count-unchanged);
            });
            if(_shutdownStarted||_peopleWorkspace||_manualFaceReviewImages is not null||_viewerOpen)return;
            _captureTransferPairs=prepared.Pairs;_captureTransferSkipped=prepared.Skipped;
            _selectedImageIds.Clear();_gallerySelection.Reset();ApplyGallerySelection();
            SyncGalleryAttributeFilterUi();UpdateCaptureTransferPanel();
            await ApplyTagFilterAsync(scrollToTop:true);
        }
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("CaptureTransfer.Prepare",ex);
            if(!_shutdownStarted)PcasaDialog.Show(this,UiLanguage.T(ex.Message),UiLanguage.T("Aufnahmedatum übertragen"),
                MessageBoxButton.OK,MessageBoxImage.Error);
        }
        finally{_captureTransferBusy=false;if(!_shutdownStarted)UpdateCaptureTransferPanel();}
    }

    private async Task DecideCaptureTransferAsync(long? id,bool accept)
    {
        if(_captureTransferBusy||_infoDateAdmissionPending||_shutdownStarted||_captureTransferPairs is not { } pairs)return;
        var chosen=id is long key?pairs.Where(p=>p.Key==key).ToArray():pairs.ToArray();
        if(chosen.Length==0)return;
        _captureTransferBusy=true;
        UpdateCaptureTransferPanel();
        try
        {
            if(accept)
            {
                var items=chosen.Select(p=>p.Value.Item).ToArray();
                if(await ExecuteInfoBatchAsync(new(items.Select(i=>i.ImageId).ToArray(),items)) is null)return;
            }
            foreach(var pair in chosen)pairs.Remove(pair.Key);
            if(ReferenceEquals(pairs,_captureTransferPairs)&&!_shutdownStarted)await ApplyTagFilterAsync();
        }
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("CaptureTransfer.Admit",ex);
            if(!_shutdownStarted)PcasaDialog.Show(this,UiLanguage.T(ex.Message),UiLanguage.T("Aufnahmedatum übertragen"),
                MessageBoxButton.OK,MessageBoxImage.Error);
        }
        finally{_captureTransferBusy=false;if(!_shutdownStarted)UpdateCaptureTransferPanel();}
    }

    private async void CaptureTransferAll_Click(object sender,RoutedEventArgs e)
        =>await DecideCaptureTransferAsync(null,true);

    private async void CaptureTransferClose_Click(object sender,RoutedEventArgs e)
    {
        if(_captureTransferBusy)return;
        ClearCaptureTransfer();SyncGalleryAttributeFilterUi();
        await ApplyTagFilterAsync();
    }
}
