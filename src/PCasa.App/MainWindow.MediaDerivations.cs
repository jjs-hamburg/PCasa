using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Controls;
using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private RawOutputOptions _rawOutputOptions = RawOutputOptions.Load();

    private async void RawOutputOptions_Click(object sender,RoutedEventArgs e)
    {
        try
        {
            string? example = null;
            if (_selectedImageIds.Count==1)
            {
                var paths=await SelectedGalleryPathsAsync(_selectedImageIds.ToArray());
                example=paths.FirstOrDefault();
            }
            var sourceFolder=SelectedDevelopmentDirectory();
            var dialog=new RawOutputWindow(RawOutputOptions.Load(),settings:true,exampleSource:example,
                linkSourceFolder:sourceFolder){Owner=this};
            var accepted=dialog.ShowDialog();
            if(dialog.LinkRequested&&sourceFolder is not null)
            {
                OpenDevelopmentLinkDialog(sourceFolder);
                return;
            }
            if(accepted!=true||dialog.Selection is not { } options)return;
            options.Save();
            _rawOutputOptions=options;
            BrowseSurface.SetDerivationIconOptions(options.ShowDeveloped,options.ShowPanoramaSources);
            foreach(var entry in _gpsFilmstripEntries)
                if(_gpsFilmstripIndexes.TryGetValue(entry.Id,out var index))
                    entry.UpdateStatus(index,options.ShowDeveloped,options.ShowPanoramaSources);
        }
        catch(Exception ex){ShowFileActionError(ex);}
    }

    private const string DevelopmentLinkRecipeType="development-link-v1";
    private const string DevelopmentLinkCaption="Bildentwicklungen verknüpfen …";
    private Window? _developmentLinkDialog;
    private string? SelectedDevelopmentDirectory()
        => (SelectedGalleryNavigationTree?.SelectedItem as TreeViewItem)?.Tag is FolderTreeTag tag &&
            Path.IsPathFullyQualified(tag.FullPath)?tag.FullPath:null;

    private void OpenDevelopmentLinkDialog(string source)
    {
        if(_developmentLinkDialog is { } existing){existing.Activate();return;}
        var dialog=new Window {Owner=this,Title=UiLanguage.T(DevelopmentLinkCaption),
            Width=560,SizeToContent=SizeToContent.Height,ResizeMode=ResizeMode.NoResize,
            WindowStartupLocation=WindowStartupLocation.CenterOwner};
        dialog.SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        dialog.SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var panel=new StackPanel {Margin=new Thickness(16)};dialog.Content=panel;
        panel.Children.Add(new TextBlock {Text=UiLanguage.T("Originalverzeichnis (RAW/JPG)")});
        panel.Children.Add(new TextBlock {Text=source,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,4,0,10)});
        panel.Children.Add(new TextBlock {Text=UiLanguage.T("Verzeichnis der entwickelten Bilder")});
        var target=new TextBlock {Text=UiLanguage.T("Zielverzeichnis im Ordnerbaum auswählen."),
            TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,4,0,10)};
        panel.Children.Add(target);
        var buttons=new StackPanel {Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        var ok=new Button {Content=UiLanguage.T("Verknüpfen"),IsEnabled=false,MinWidth=100,IsDefault=true};
        var cancel=new Button {Content=UiLanguage.T("Abbrechen"),MinWidth=100,Margin=new Thickness(8,0,0,0)};
        buttons.Children.Add(ok);buttons.Children.Add(cancel);panel.Children.Add(buttons);
        string? destination=null;
        RoutedPropertyChangedEventHandler<object> selectionChanged=(sender,e)=>
        {
            if(!ReferenceEquals(sender,SelectedGalleryNavigationTree))return;
            destination=(e.NewValue as TreeViewItem)?.Tag is FolderTreeTag tag&&Path.IsPathFullyQualified(tag.FullPath)
                &&!string.Equals(Path.TrimEndingDirectorySeparator(tag.FullPath),Path.TrimEndingDirectorySeparator(source),StringComparison.OrdinalIgnoreCase)
                ?tag.FullPath:null;
            target.Text=destination??UiLanguage.T("Zielverzeichnis im Ordnerbaum auswählen.");
            ok.IsEnabled=destination is not null;
        };
        FoldersTree.SelectedItemChanged+=selectionChanged;
        FlatFoldersTree.SelectedItemChanged+=selectionChanged;
        dialog.Closed+=(_,_)=>{FoldersTree.SelectedItemChanged-=selectionChanged;FlatFoldersTree.SelectedItemChanged-=selectionChanged;_developmentLinkDialog=null;};
        cancel.Click+=(_,_)=>dialog.Close();
        ok.Click+=(_,_)=>{if(destination is not { } output)return;dialog.Close();LinkDevelopedFolders(source,output);};
        _developmentLinkDialog=dialog;
        dialog.Show();
    }

    private sealed record DevelopmentPair(long Source,long Output);
    private sealed record DevelopmentLinkRecipe(string SourceDirectory,string OutputDirectory,
        DevelopmentPair[] Pairs,int Unmatched,int Ambiguous);

    private async void LinkDevelopedFolders(string raw,string output)
    {
        var key="raw:link:"+Guid.NewGuid().ToString("N");
        BeginVisibleManualOperationForDirectory(key,UiLanguage.T(DevelopmentLinkCaption),0,output);
        try
        {
            // Plan exactly once; the durable scheduler cursor then advances
            // independently for every confirmed pair. Do not repeat planning on resume.
            var plan=await _scheduler.RunAsync(key,SchedulerPriority.ManualAction,token=>
                new MediaDerivationRepository(_database).PlanDevelopedFolders(raw,output,
                    RawImageSource.IsRawPath,EditableImageFormats.SupportsExternalResult,null,token),
                workKind:SchedulerWorkKind.Catalog);
            if(_shutdownStarted)return;
            var recipe=new DevelopmentLinkRecipe(raw,output,
                plan.Pairs.Select(p=>new DevelopmentPair(p.Source,p.Output)).ToArray(),plan.Unmatched,plan.Ambiguous);
            if(recipe.Pairs.Length==0)
            {
                StatusText.Text=UiLanguage.Format("{0:N0} neu verknüpft, {1:N0} bereits verknüpft, {2:N0} ohne Original, {3:N0} mehrdeutig.",0,0,recipe.Unmatched,recipe.Ambiguous);
                return;
            }
            var accepted=await _scheduler.AdmitDurableRecipeAsync(key,DevelopmentLinkRecipeType,
                JsonSerializer.Serialize(recipe),SchedulerPriority.ManualAction);
            await ObserveDevelopmentLinkAsync(accepted,key,recipe,ownsPresentation:false);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){if(!_shutdownStarted)ShowFileActionError(ex);}
        finally{EndVisibleManualOperation(key);}
    }

    private SchedulerTaskPackage BuildDevelopmentLinkPackage(string key,string payload)
    {
        var recipe=JsonSerializer.Deserialize<DevelopmentLinkRecipe>(payload)
            ??throw new InvalidDataException("Invalid development link recipe.");
        var package=new SchedulerTaskPackage(key);
        for(int ordinal=0;ordinal<recipe.Pairs.Length;ordinal++)
        {
            int index=ordinal;
            var pair=recipe.Pairs[index];
            package.AddStep(token=>
            {
                token.ThrowIfCancellationRequested();
                // Once the pair starts, finish verification and catalog publication
                // before honoring a pause or shutdown at the scheduler checkpoint.
                var outcome=PersistManualPortablePair(pair.Source,pair.Output,CancellationToken.None,
                    key,recipe.SourceDirectory,recipe.OutputDirectory);
                if(outcome==PortableLinkOutcome.Failed)
                    throw new IOException(UiLanguage.Format("{0:N0} konnten nicht verknüpft werden.",1));
                if(outcome==PortableLinkOutcome.Conflict)
                    PCasaDiagnostics.WriteMessage("Derivation.PairConflict",$"Source={pair.Source}; Output={pair.Output}");
                else
                    PublishDevelopmentPair(pair);
                _scheduler.ReportProgress(key,UiLanguage.T(DevelopmentLinkCaption),index+1,recipe.Pairs.Length,recipe.OutputDirectory);
                return Task.CompletedTask;
            });
        }
        return package;
    }

    private async Task ObserveDevelopmentLinkAsync(Task accepted,string key,DevelopmentLinkRecipe recipe,bool ownsPresentation=true)
    {
        try
        {
            await accepted;
            if(!_shutdownStarted)
                StatusText.Text=UiLanguage.Format("{0:N0} Bildpaare geprüft · {1:N0} ohne Original, {2:N0} mehrdeutig.",
                    recipe.Pairs.Length,recipe.Unmatched,recipe.Ambiguous);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Derivation.Link",ex);}
        finally{if(ownsPresentation&&!_shutdownStarted)EndVisibleManualOperation(key);}
    }

    // Only the two committed provenance projections are changed. Coalesce
    // pending UI callbacks on the dispatcher; no gallery re-read or decode.
    private readonly object _developmentProjectionGate=new();
    private readonly Dictionary<long,BrowseThumbnailIndexEntry> _developmentProjectionPending=[];
    private bool _developmentProjectionScheduled;
    private void PublishDevelopmentPair(DevelopmentPair pair)
    {
        if(_activeBrowseTier is not int tier||_browseCacheRepository is not { } repo||Dispatcher.HasShutdownStarted)return;
        var entries=new[]{repo.GetIndexEntry(tier,pair.Source),repo.GetIndexEntry(tier,pair.Output)};
        lock(_developmentProjectionGate)
        {
            foreach(var entry in entries)
                if(entry is not null)_developmentProjectionPending[entry.ImageId]=entry;
            if(_developmentProjectionScheduled||_developmentProjectionPending.Count==0)return;
            _developmentProjectionScheduled=true;
        }
        _=Dispatcher.BeginInvoke(new Action(()=>_=ApplyDevelopmentProjectionAsync()),DispatcherPriority.Background);
    }

    private async Task ApplyDevelopmentProjectionAsync()
    {
        try
        {
            Dictionary<long,BrowseThumbnailIndexEntry> pending;
            lock(_developmentProjectionGate)
            {
                pending=new(_developmentProjectionPending);_developmentProjectionPending.Clear();
            }
            if(_shutdownStarted||_activeBrowseTier is not int tier)return;
            var changes=new Dictionary<long,BrowseThumbnailIndexEntry>();
            foreach(var entry in pending.Values)
            {
                if(_dragPublishedImages.TryGetValue(entry.ImageId,out var current))
                    changes[entry.ImageId]=current with {IsRawDeveloped=entry.IsRawDeveloped,
                        IsPanoramaResult=entry.IsPanoramaResult,IsPanoramaSource=entry.IsPanoramaSource};
                if(_gpsFilmstripIndexes.TryGetValue(entry.ImageId,out var gps))
                    _gpsFilmstripIndexes[entry.ImageId]=gps with {IsRawDeveloped=entry.IsRawDeveloped,
                        IsPanoramaResult=entry.IsPanoramaResult,IsPanoramaSource=entry.IsPanoramaSource};
            }
            foreach(var item in _gpsFilmstripEntries)
                if(pending.ContainsKey(item.Id)&&_gpsFilmstripIndexes.TryGetValue(item.Id,out var updated))
                    item.UpdateStatus(updated,_rawOutputOptions.ShowDeveloped,_rawOutputOptions.ShowPanoramaSources);
            await ApplyThumbnailReplacementsAsync(tier,changes,
                new Dictionary<long,System.Windows.Media.Imaging.BitmapSource>(),
                refreshFilters:CurrentAttributeFilter is "RawDeveloped" or "RawUndeveloped" or "PanoramaSource" or "PanoramaResult");
        }
        catch(Exception ex){PCasaDiagnostics.Write("Derivation.Projection",ex);}
        finally
        {
            bool again;
            lock(_developmentProjectionGate)
            {
                again=_developmentProjectionPending.Count>0;
                if(!again)_developmentProjectionScheduled=false;
            }
            if(again&&!Dispatcher.HasShutdownStarted)
                _=Dispatcher.BeginInvoke(new Action(()=>_=ApplyDevelopmentProjectionAsync()),DispatcherPriority.Background);
        }
    }

    private void AddDerivationContextMenu(ContextMenu menu,long imageId)
    {
        var item=new MenuItem{Header=UiLanguage.T("Verknüpfte Bilder"),Visibility=Visibility.Collapsed};
        item.Click+=(_,_)=>_=NavigateToRelatedImagesAsync(imageId);
        menu.Items.Add(item);
        _=UpdateDerivationContextAsync(item,imageId);
    }

    private Task<IReadOnlyList<RelatedMedia>> ReadRelatedImagesAsync(long imageId)
        => _galleryCatalogReader.ReadAsync(token=>
        {
            token.ThrowIfCancellationRequested();
            return new MediaDerivationRepository(_database).Related(imageId);
        });

    private async Task UpdateDerivationContextAsync(MenuItem item,long imageId)
    {
        try
        {
            var related=await ReadRelatedImagesAsync(imageId);
            if(!_shutdownStarted)
                item.Visibility=related.Count>0?Visibility.Visible:Visibility.Collapsed;
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Gallery.RelatedMedia",ex);}
    }

    private async Task NavigateToRelatedImagesAsync(long imageId)
    {
        try
        {
            if(_shutdownStarted || _viewerOpen || _manualFaceReviewImages is not null)return;
            var navigationVersion=_explicitGalleryNavigationVersion;
            var related=await ReadRelatedImagesAsync(imageId);
            if(_shutdownStarted || _viewerOpen || navigationVersion!=_explicitGalleryNavigationVersion)return;
            var ids=related.Select(x=>x.ImageId).ToHashSet();
            if(ids.Count==0)return;
            if(_peopleWorkspace)await SwitchWorkspaceAsync(false);
            if(_displayedBrowseIndex.Count(x=>ids.Contains(x.ImageId))!=ids.Count)
            {
                TagSearchBox.Clear();
                // This explicit action owns filter publication; the delayed
                // text-change search must not restore a previous viewport.
                _tagSearchCancellation?.Cancel();
                _gpsAreaFilterIds=null;
                await ChangeGalleryAttributeFilterAsync("None",false);
                _scanGalleryPublicationDeferred=false;
                await RefreshBrowseGalleryAsync(forceIndexReload:true,warmViewport:false);
            }
            var targets=_displayedBrowseIndex.Where(x=>ids.Contains(x.ImageId)).ToArray();
            if(targets.Length==0)
            {
                StatusText.Text=UiLanguage.T("Position nicht mehr in der aktuellen Galerie sichtbar");
                return;
            }
            var hiddenTargets=targets.Select(x=>x.PhotoFolderId)
                .Where(BrowseSurface.HiddenFolderIds.Contains).Distinct().ToArray();
            if(hiddenTargets.Length>0)
            {
                if(_appearance.FlatFolderView)
                {
                    // Retain every target folder of this jump, not only
                    // the folder of the first highlighted image.
                    _flatExplicitRevealIds.UnionWith(targets.Select(x=>x.PhotoFolderId));
                }
                else
                {
                    _bulkFolderExpansion=true;
                    try
                    {
                        foreach(var folderId in hiddenTargets)
                            if(GetCatalogTreeFolder(folderId) is { } tree)
                                for(var parent=ItemsControl.ItemsControlFromItemContainer(tree) as TreeViewItem;
                                    parent is not null;parent=ItemsControl.ItemsControlFromItemContainer(parent) as TreeViewItem)
                                    parent.IsExpanded=true;
                    }
                    finally{_bulkFolderExpansion=false;}
                    SaveFolderTreeState();
                }
                UpdateGalleryFolderVisibility(preserveGalleryAnchor:false);
            }
            var visible=targets.Where(x=>!BrowseSurface.HiddenFolderIds.Contains(x.PhotoFolderId)).ToArray();
            if(visible.Length==0)
            {
                StatusText.Text=UiLanguage.T("Position nicht mehr in der aktuellen Galerie sichtbar");
                return;
            }
            var first=visible[0];
            MarkExplicitGalleryNavigation();
            _gallerySelection.SelectAll(visible,_selectedImageIds,followScope:false);
            ApplyGallerySelection();
            BrowseScrollViewer.UpdateLayout();
            if(BrowseSurface.GetImageAnchorOffset(first.ImageId,0) is double offset)
                ScrollToExplicitGalleryFolder(first.PhotoFolderId,offset);
            _activePhotoFolderId=first.PhotoFolderId;
            UpdateActiveFolderDisplay(first.PhotoFolderId,updateTreeSelection:true);
            System.Windows.Input.Keyboard.Focus(BrowseSurface);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){ShowFileActionError(ex);}
    }
}

