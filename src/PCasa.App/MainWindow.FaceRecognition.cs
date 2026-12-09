using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace PCasa.App;

public partial class MainWindow
{
    private readonly FaceCatalogRepository _faceCatalog;
    private readonly LazyFaceTensors _faceTensors;
    private readonly FaceAnalysisScheduler _faceJobs;
    private readonly bool _faceRuntimeAvailable;
    private bool FaceRecognitionEnabled=>_appearance.FaceRecognitionEnabled;
    private static bool IsOptionalFaceRecipe(string type)=>type is "face-analysis-v1" or "face-regroup-v1" or FacePreviewRecipe or LegacyFacePreviewRecipe;

    private void RetireDisabledFaceRecipesAtStartup()
    {
        var journal=new DurablePackageJournal(_database);
        foreach(var job in journal.Pending().Where(job=>IsOptionalFaceRecipe(job.Type)&&
            (!FaceRecognitionEnabled||job.Type!=FaceAnalysisScheduler.RecipeType)))journal.Cancel(job.Key);
    }
    private void OptionalFeaturesMenu_Opened(object sender,RoutedEventArgs e)
    {
        if(ReferenceEquals(sender,e.Source))UpdateOptionalFeatureMenuState();
    }
    private void UpdateOptionalFeatureMenuState()
    {
        FaceRecognitionOptionsMenuItem.IsChecked=FaceRecognitionEnabled;
        ExternalEditorsOptionsMenuItem.IsChecked=_externalEditors.Programs.Count>0;
        try{CardDavOptionsMenuItem.IsChecked=CardDavSettings.Load()?.Enabled==true;}
        catch(Exception ex){CardDavOptionsMenuItem.IsChecked=false;PCasaDiagnostics.Write("CardDAV.Options",ex);}
        try{GedcomOptionsMenuItem.IsChecked=GedcomSettings.Load()?.Enabled==true;}
        catch(Exception ex){GedcomOptionsMenuItem.IsChecked=false;PCasaDiagnostics.Write("GEDCOM.Options",ex);}
    }
    private async void FaceRecognitionOptions_Click(object sender,RoutedEventArgs e)
    {
        if(_shutdownStarted||_manualFaceMutating||_assigningReview||_removingReviewFaces||_faceCorrectionDepth>0)return;
        var dialog=new Window{Owner=this,Title=UiLanguage.T("Gesichtserkennung"),SizeToContent=SizeToContent.WidthAndHeight,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,ResizeMode=ResizeMode.NoResize,ShowInTaskbar=false};
        dialog.SetResourceReference(Window.BackgroundProperty,"PcasaPanelBrush");
        var panel=new StackPanel{Margin=new Thickness(20),MinWidth=360};
        var enabled=new CheckBox{Content=UiLanguage.T("Gesichtserkennung aktivieren"),IsChecked=FaceRecognitionEnabled,Margin=new Thickness(0,0,0,20)};
        panel.Children.Add(enabled);
        bool clear=false;
        var delete=new Button{Content=UiLanguage.T("Sämtliche Gesichtserkennungsdaten löschen …"),HorizontalAlignment=HorizontalAlignment.Left};
        delete.Click+=(_,_)=>{
            if(PcasaDialog.Show(dialog,UiLanguage.T("Alle erkannten Gesichter, Zuordnungen, Gruppierungen, Vektoren, ignorierten Gesichter und Gesichtsvorschauen werden unwiderruflich gelöscht. Personentags, Personenregister, Titelbilder, CardDAV- und GEDCOM-Verknüpfungen sowie Originaldateien bleiben erhalten. Fortfahren?"),UiLanguage.T("Gesichtserkennung"),MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)==MessageBoxResult.Yes)
            {clear=true;dialog.DialogResult=true;}
        };
        panel.Children.Add(delete);
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,20,0,0)};
        var ok=new Button{Content=UiLanguage.T("Übernehmen"),MinWidth=90,IsDefault=true,Margin=new Thickness(0,0,8,0)};
        ok.Click+=(_,_)=>dialog.DialogResult=true;
        buttons.Children.Add(ok);buttons.Children.Add(new Button{Content=UiLanguage.T("Abbrechen"),MinWidth=90,IsCancel=true});
        panel.Children.Add(buttons);dialog.Content=panel;
        if(dialog.ShowDialog()!=true)return;
        bool requested=enabled.IsChecked==true;
        if(!clear&&requested==FaceRecognitionEnabled)return;
        FaceRecognitionOptionsMenuItem.IsEnabled=false;
        try
        {
            if(clear||!requested)
            {
                _appearance.FaceRecognitionEnabled=false;SaveAppearance();
                SyncGalleryAttributeFilterUi();
                if(_manualFaceReviewImages is not null)await CloseManualFaceReviewAsync();
                _manualReviewBookmarks.Clear();_manualRequestKeys.Clear();
                if(IsFaceAttribute(_appearance.GalleryAttributeFilter))
                {
                    _appearance.GalleryAttributeFilter="None";_appearance.GalleryAttributeFilterInverted=false;SaveAppearance();
                    await ApplyTagFilterAsync();
                }
                 if(_peopleRegister is not null)await _peopleRegister.SetFaceFunctionsEnabledAsync(false);
                var journal=new DurablePackageJournal(_database);
                do
                {
                    foreach(var job in journal.Pending().Where(job=>IsOptionalFaceRecipe(job.Type)))
                        await _scheduler.DeleteDurableTaskAsync(job.Key);
                    if(Volatile.Read(ref _faceAnalysisAdmissions)==0)break;
                    await Task.Delay(25);
                }while(!_shutdownStarted);
                foreach(var job in journal.Pending().Where(job=>IsOptionalFaceRecipe(job.Type)))
                    await _scheduler.DeleteDurableTaskAsync(job.Key);
                if(_shutdownStarted)return;
                if(clear)
                {
                    _personViewLoad?.Cancel();
                    using(var pause=await _scheduler.AcquireMaintenancePauseAsync())
                    {
                        await Task.Run(()=>{_faceCatalog.ClearRecognitionData();FacePreviewReader.ClearAllCaches();});
                    }
                    await RefreshPersonViewAsync();
                }
            }
            _appearance.FaceRecognitionEnabled=requested;SaveAppearance();
            SyncGalleryAttributeFilterUi();
            if(_peopleRegister is not null)await _peopleRegister.SetFaceFunctionsEnabledAsync(FaceRecognitionEnabled);
            await RefreshFaceBadgesAsync();
            await ApplyTagFilterAsync(preserveFaceAnchor:true);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.Options",ex);PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Warning);}
        finally{FaceRecognitionOptionsMenuItem.IsEnabled=true;UpdateOptionalFeatureMenuState();}
    }
    private void AddRemoveRecognitionAction(ContextMenu menu,long[] ids)
    {
        var item=new MenuItem{Header=UiLanguage.T("Gesichtserkennungsdaten entfernen"),Visibility=Visibility.Collapsed};
        item.Click+=(_,_)=>_=RemoveSelectedRecognitionAsync(ids);
        menu.Items.Add(item);
        _=ShowRemoveRecognitionActionAsync(menu,item,ids);
    }

    private async Task ShowRemoveRecognitionActionAsync(ContextMenu menu,MenuItem item,long[] ids)
    {
        try
        {
            bool available=await _galleryCatalogReader.ReadAsync(token=>_faceCatalog.HasRecognitionData(ids,token));
            if(available&&!_shutdownStarted&&FaceRecognitionEnabled&&menu.Items.Contains(item))item.Visibility=Visibility.Visible;
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.RemoveRecognitionMenu",ex);}
    }

    private async Task RemoveSelectedRecognitionAsync(long[] ids)
    {
        if(_shutdownStarted||!FaceRecognitionEnabled||ids.Length==0||_manualFaceMutating||_removingReviewFaces)return;
        _manualFaceMutating=true;_manualReviewLoad?.Cancel();
        var scope=_manualFaceReviewImages;
        try
        {
            UpdateManualFaceActionState();
            var key="face:remove:"+Guid.NewGuid().ToString("N");
            await Task.Run(()=>_scheduler.EnqueueSessionWriteAsync(key,token=>
            {
                using var reader=new FacePreviewReader(_database);
                reader.RemoveRecognitionAndPreviews(ids,_faceCatalog,token);
                return Task.CompletedTask;
            },title:"Gesichtserkennungsdaten entfernen",total:ids.Length,resumable:false));
            if(_shutdownStarted)return;
            _manualPreviewLoad?.Cancel();
            _manualPreviewPending.Clear();_manualPreviewVisible.Clear();_manualPreviewMissing.Clear();_manualPreviewMemory.Clear();
            if(scope is not null&&ReferenceEquals(scope,_manualFaceReviewImages))
            {
                var removed=ids.ToHashSet();
                var remaining=scope.Where(id=>!removed.Contains(id)).ToHashSet();
                if(remaining.Count==0)await CloseManualFaceReviewAsync();
                else
                {
                    if(ReferenceEquals(_manualAnalysisScope,scope))_manualAnalysisScope=remaining;
                    Volatile.Write(ref _manualFaceReviewImages,remaining);
                    _manualPreviewLoad?.Dispose();_manualPreviewLoad=new CancellationTokenSource();
                    PublishManualFaceRows(_manualFaceRows.Where(r=>!removed.Contains(r.Face.ImageId)).ToArray());
                }
            }
            if(_peopleRegister is not null)await _peopleRegister.RefreshAsync();
            await RefreshFaceBadgesAsync();
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.RemoveRecognition",ex);if(!_shutdownStarted)PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Warning);}
        finally
        {
            _manualFaceMutating=false;UpdateManualFaceActionState();
            if(!_shutdownStarted)
            {
                if(_manualFaceReviewImages is not null)await RefreshManualFaceReviewAsync();
                else await ApplyTagFilterAsync(preserveFaceAnchor:true);
            }
        }
    }

    private bool _faceBadgeReadRunning,_faceBadgeReadDirty;
    private async Task RefreshFaceBadgesAsync()
    {
        if(!FaceRecognitionEnabled)
        {
            BrowseSurface.SetFaceAnalysisIds(new HashSet<long>());
            return;
        }
        _faceBadgeReadDirty=true;
        if(_faceBadgeReadRunning||_shutdownStarted)return;
        _faceBadgeReadRunning=true;
        try
        {
            do
            {
                _faceBadgeReadDirty=false;
                var ids=await _galleryCatalogReader.ReadAsync(token=>new FacePersonFilter(_database).AnalyzedImages(token));
                if(!_shutdownStarted)BrowseSurface.SetFaceAnalysisIds(FaceRecognitionEnabled?ids:new HashSet<long>());
            }while(_faceBadgeReadDirty&&!_shutdownStarted);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.AnalysisBadges",ex);}
        finally{_faceBadgeReadRunning=false;}
    }
 

    // Worker notifications only intersect an immutable UI selection.
    // At most one delayed dispatcher refresh is pending or running.
    private long[] _observedFaceFilterPeople=Array.Empty<long>();
    private int _observedFacesAttribute;
    private long _faceMembershipRevision;
    private int _faceFilterRefreshDirty;
    private int _faceFilterRefreshScheduled;

    private void OnFaceMembershipCommitted(IReadOnlyCollection<long> people)
    {
        Interlocked.Increment(ref _faceMembershipRevision);
        var selected=Volatile.Read(ref _observedFaceFilterPeople);
        if(Volatile.Read(ref _observedFacesAttribute)==0&&Volatile.Read(ref _manualFaceReviewImages) is null&&
            (selected.Length==0||!people.Any(p=>Array.IndexOf(selected,p)>=0)))return;
        Interlocked.Exchange(ref _faceFilterRefreshDirty,1);
        ScheduleFaceFilterRefresh();
    }

    private void ScheduleFaceFilterRefresh()
    {
        if(Dispatcher.HasShutdownStarted||Interlocked.CompareExchange(ref _faceFilterRefreshScheduled,1,0)!=0)return;
        _=Dispatcher.BeginInvoke(new Action(async ()=>
        {
            try
            {
                await Task.Delay(1000);
                Interlocked.Exchange(ref _faceFilterRefreshDirty,0);
                if(_shutdownStarted||Dispatcher.HasShutdownStarted||!_browseInitialized||
                    (_personFilterIds.Count==0&&_manualFaceReviewImages is null&&!IsFaceAttribute(CurrentAttributeFilter))||_browsePageCache is null||_faceCorrectionDepth>0||_removingReviewFaces||(_viewerOpen&&FaceReviewActive))return;
                if(_manualFaceReviewImages is not null)
                {
                    if(!_manualFaceMutating)await RefreshManualFaceReviewAsync();
                    // The active decision owns refresh after commit/cancel.
                }
                else await ApplyTagFilterAsync(preserveFaceAnchor:true);
            }
            catch(OperationCanceledException){}
            catch(Exception ex){PCasaDiagnostics.Write("Face.FilterRefresh",ex);}
            finally
            {
                Interlocked.Exchange(ref _faceFilterRefreshScheduled,0);
                if(Volatile.Read(ref _faceFilterRefreshDirty)!=0&&!_shutdownStarted)
                    ScheduleFaceFilterRefresh();
            }
        }),System.Windows.Threading.DispatcherPriority.Background);
    }

    private void FinishExplicitFaceWork(CancellationToken token)
    {
        void Check()
        {
            token.ThrowIfCancellationRequested();
            if(_scheduler.GracefulShutdownRequested)throw new OperationCanceledException(token);
        }
        Check();
        var regrouping=new FaceRegrouping(_database);
        if(regrouping.Needed())regrouping.Replay(token,checkYield:Check);
        while(regrouping.SuggestionsNeeded())
        {
            Check();regrouping.SuggestBatch(token);
        }
    }

    private int _faceAnalysisAdmissions;
    private int _facePreflightActive;
    private bool FaceAnalysisInProgress=>Volatile.Read(ref _faceAnalysisAdmissions)>0||
        _scheduler.Snapshot().Any(j=>j.Key.StartsWith("face:analysis:",StringComparison.Ordinal)&&!j.Paused&&
            j.State is SchedulerJobState.Queued or SchedulerJobState.Running or SchedulerJobState.YieldRequested);

    private async Task RecognizeSelectedFacesAsync(long[] images)
    {
        if(_shutdownStarted||!FaceRecognitionEnabled||!_faceRuntimeAvailable||_manualFaceMutating||images.Length==0)return;
        // No durable admission until the selected source roots are reachable.
        // Probe once per drive/share, outside the UI thread and catalog owner.
        if(Interlocked.CompareExchange(ref _facePreflightActive,1,0)!=0)return;
        bool preflightHeld=true;
        var requestedUtc=DateTime.UtcNow.ToString("O");
        var session=images.ToHashSet();
        Interlocked.Increment(ref _faceAnalysisAdmissions);
        try
        {
            var preflight=await Task.Run(()=>{
                    var sources=_faceCatalog.SelectedSources(images);
                    var unavailable=sources.Select(source=>SourceAvailabilityGate.RootOf(source.Path)).Distinct(StringComparer.OrdinalIgnoreCase)
                        .FirstOrDefault(root=>!_scheduler.SourceAvailability.CanAccess(root,force:true));
                    return (Ids:sources.Select(source=>source.ImageId).ToArray(),Unavailable:unavailable);
                });
            if(_shutdownStarted||!FaceRecognitionEnabled||_manualFaceMutating||preflight.Ids.Length==0)return;
            if(preflight.Unavailable is not null)
            {
                PcasaDialog.Show(this,UiLanguage.T("Bildquelle nicht erreichbar:")+" "+preflight.Unavailable,"PCasa",MessageBoxButton.OK,MessageBoxImage.Warning);
                return;
            }
            images=preflight.Ids;session=images.ToHashSet();
            // Hiding the preceding work area never cancels its scheduler owner.
            if(_manualFaceReviewImages is not null)await CloseManualFaceReviewAsync();
            if(_shutdownStarted||!FaceRecognitionEnabled||_manualFaceMutating)return;
            requestedUtc=DateTime.UtcNow.ToString("O");
            var analysis=Task.Run(()=>!FaceRecognitionEnabled?Task.CompletedTask:_faceJobs.EnqueueSelectedAsync(images,accepted:(key,completion)=>
            {
                _=Dispatcher.BeginInvoke(new Action(()=>
                {
                    if(!FaceRecognitionEnabled||_shutdownStarted)return;
                    _manualRequestKeys[requestedUtc]=key;
                    if(_manualReviewMinimumCompletedUtc==requestedUtc)
                        _manualAnalysisKey=key;
                    ObserveFacePresentation(key,completion,null);
                }));
            },allowDisabledFolder:true,requestedUtc:requestedUtc));
            if(!_viewerOpen&&!_manualFaceMutating)
                await OpenManualFaceWorkspaceAsync(session,minimumCompletedUtc:requestedUtc,analysisCompletion:analysis);
            Interlocked.Exchange(ref _facePreflightActive,0);preflightHeld=false;
            await analysis;
            if(_shutdownStarted)return;
            if(_manualReviewMinimumCompletedUtc==requestedUtc&&ReferenceEquals(_manualReviewAnalysisCompletion,analysis)&&
                _manualFaceReviewImages is { } currentScope)
            {
                ManualProgressTick(null,EventArgs.Empty);
                _manualProgressTimer?.Stop();
                var finalRead=await RefreshManualFaceReviewAsync();
                if(CanAutoCloseManualFaceReview(currentScope,finalRead))
                    await CloseManualFaceReviewAsync();
            }
            else if(_manualFaceReviewImages is null)await ApplyTagFilterAsync(preserveFaceAnchor:true);
            await RefreshFaceBadgesAsync();
            if(_peopleRegister is not null)await _peopleRegister.RefreshAsync();
            if(_sidebarMode=="Tags"&&_manualFaceReviewImages is null)await RefreshTagSidebarAsync();
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("Face.ManualReanalysis",ex);
            if(!_shutdownStarted)PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Error);
        }
        finally
        {
            if(preflightHeld)Interlocked.Exchange(ref _facePreflightActive,0);
            Interlocked.Decrement(ref _faceAnalysisAdmissions);
            if(!_shutdownStarted)SchedulePersonGroupFollowUp();
            if(_manualReviewMinimumCompletedUtc==requestedUtc)
            {
                ManualProgressTick(null,EventArgs.Empty);
                _manualProgressTimer?.Stop();
            }
        }
    }

    private async Task ShowReanalyzeFaceActionAsync(ContextMenu menu,MenuItem item,long[] images)
    {
        if(!FaceRecognitionEnabled||!_faceRuntimeAvailable)return;
        try
        {
            var eligible=await _galleryCatalogReader.ReadAsync(token=>_faceCatalog.HasEligibleSelection(images,token,allowDisabledFolder:true));
            if(eligible&&FaceRecognitionEnabled&&!_shutdownStarted&&menu.Items.Contains(item))item.Visibility=Visibility.Visible;
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.ManualReanalysisMenu",ex);}
    }

    private void ObserveFacePresentation(string key,Task completion,string? directory)
    {
        if(_shutdownStarted||Dispatcher.HasShutdownStarted||completion.IsCompleted)return;
        if(_visibleManualOperations.ContainsKey(key))return;
        BeginVisibleManualOperationForDirectory(key,"Gesichtserkennung",0,directory);
        _=FinishFacePresentationAsync(key,completion);
    }

    private async Task FinishFacePresentationAsync(string key,Task completion)
    {
        try{await completion;}
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.Presentation",ex);}
        finally
        {
            if(!Dispatcher.HasShutdownStarted)
            {
                EndVisibleManualOperation(key);
                if(!_shutdownStarted)
                {
                    if(_manualAnalysisKey==key&&_manualFaceReviewImages is { } scope&&
                        (_manualReviewAnalysisCompletion is null||ReferenceEquals(_manualReviewAnalysisCompletion,completion)))
                    {
                        // Restored and retried requests finish through this
                        // same observer, not through a duplicate UI job.
                        _manualReviewAnalysisCompletion=completion;
                        ManualProgressTick(null,EventArgs.Empty);
                        _manualProgressTimer?.Stop();
                        if(!_manualFaceMutating)
                        {
                            var finalRead=await RefreshManualFaceReviewAsync();
                            if(CanAutoCloseManualFaceReview(scope,finalRead))await CloseManualFaceReviewAsync();
                        }
                    }
                    await RefreshFaceBadgesAsync();
                    SchedulePersonGroupFollowUp();
                }
            }
        }
    }

    private sealed class PCasaFaceRuntimeInference(bool available, IFaceInference inner) : IFaceInference
    {
        public FaceInferenceResult Analyze(FaceCatalogRepository.AnalysisTicket source,
            CancellationToken token)
        {
            EnsureAvailable();
            return inner.Analyze(source, token);
        }

        public bool AnalyzeAndPublish(FaceCatalogRepository.AnalysisTicket source,
            Func<FaceInferenceResult,bool> publish, CancellationToken token)
        {
            EnsureAvailable();
            return inner.AnalyzeAndPublish(source, publish, token);
        }

        private void EnsureAvailable()
        {
            if (!available)
                throw new InvalidOperationException("Face runtime is not installed.");
        }
    }
}
