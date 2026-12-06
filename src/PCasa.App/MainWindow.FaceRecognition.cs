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
        if(FaceRecognitionEnabled)return;
        var journal=new DurablePackageJournal(_database);
        foreach(var job in journal.Pending().Where(job=>IsOptionalFaceRecipe(job.Type)))journal.Cancel(job.Key);
    }
    private async void FaceRecognitionOptions_Click(object sender,RoutedEventArgs e)
    {
        if(_shutdownStarted)return;
        if(_manualFaceMutating)
        {
            FaceRecognitionOptionsMenuItem.IsChecked=FaceRecognitionEnabled;
            return;
        }
        _appearance.FaceRecognitionEnabled=FaceRecognitionOptionsMenuItem.IsChecked;
        SaveAppearance();
        FaceRecognitionOptionsMenuItem.IsEnabled=false;
        SyncGalleryAttributeFilterUi();
        try
        {
            if(!FaceRecognitionEnabled)
            {
                if(_manualFaceReviewImages is not null)await CloseManualFaceReviewAsync();
                if(IsFaceAttribute(_appearance.GalleryAttributeFilter))
                {
                    _appearance.GalleryAttributeFilter="None";_appearance.GalleryAttributeFilterInverted=false;SaveAppearance();
                    await ApplyTagFilterAsync();
                }
                _visiblePreviewPending.Clear();
                var journal=new DurablePackageJournal(_database);
                foreach(var job in journal.Pending().Where(job=>IsOptionalFaceRecipe(job.Type)))
                    await _scheduler.DeleteDurableTaskAsync(job.Key);
            }
            else
            {
                _facePreviewBackfillStarted=false;
                _=AdmitFacePreviewBackfillAsync();
                _=AdmitFaceRegroupAsync();
            }
            SyncGalleryAttributeFilterUi();
            if(_peopleRegister is not null)await _peopleRegister.SetFaceFunctionsEnabledAsync(FaceRecognitionEnabled);
            await RefreshFaceBadgesAsync();
            await ApplyTagFilterAsync(preserveFaceAnchor:true);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.Options",ex);}
        finally{FaceRecognitionOptionsMenuItem.IsEnabled=true;}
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

    private SchedulerTaskPackage BuildFaceRegroupPackage(string key,string payload)
    {
        var package=new SchedulerTaskPackage(key);
        package.AddStep(token=>
        {
            var regrouping=new FaceRegrouping(_database);
            regrouping.Replay(token,(done,total)=>
                _scheduler.ReportProgress(key,"Gesichtserkennung",done,total,null),()=>
                {
                    if(_scheduler.GracefulShutdownRequested)
                        throw new OperationCanceledException(token);
                });
            // A single durable recipe owns the whole pass. Its database
            // reference/candidate cursors are checkpointed per batch.
            // Cooperative yield keeps the same task and does not replay a
            // committed comparison. No full gallery badge refresh per batch.
            while(regrouping.SuggestionsNeeded())
            {
                token.ThrowIfCancellationRequested();
                if(_scheduler.GracefulShutdownRequested)throw new OperationCanceledException(token);
                regrouping.SuggestBatch(token);
            }
            return Task.CompletedTask;
        });
        return package;
    }

    private int _faceRegroupAdmissionRunning;
    private int _faceAnalysisAdmissions;
    private bool FaceAnalysisInProgress=>Volatile.Read(ref _faceAnalysisAdmissions)>0||
        _scheduler.Snapshot().Any(j=>j.Key.StartsWith("face:analysis:",StringComparison.Ordinal)&&!j.Paused&&
            j.State is SchedulerJobState.Queued or SchedulerJobState.Running or SchedulerJobState.YieldRequested);
    private async Task AdmitFaceRegroupAsync()
    {
        if(!FaceRecognitionEnabled||_shutdownStarted||FaceAnalysisInProgress||_removingReviewFaces||(_viewerOpen&&FaceReviewActive)||Interlocked.Exchange(ref _faceRegroupAdmissionRunning,1)!=0)return;
        try
        {
            var token=_backgroundLifetime?.Token??default;
            await Task.Run(()=>
            {
                var regrouping=new FaceRegrouping(_database);
                if(!FaceRecognitionEnabled||(!regrouping.Needed()&&!regrouping.SuggestionsNeeded())||
                    _scheduler.HasActiveDurablePackageType("face-regroup-v1"))return;
                var key="face:regroup:"+Guid.NewGuid().ToString("N");
                var completion=_scheduler.EnqueueDurableRecipeAsync(key,"face-regroup-v1","{}",
                    SchedulerPriority.UserAction,SchedulerWorkKind.CatalogScan,token);
                _=Dispatcher.BeginInvoke(new Action(()=>ObserveFaceRegroup(key,completion)));
            },token);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.RegroupAdmission",ex);}
        finally{Interlocked.Exchange(ref _faceRegroupAdmissionRunning,0);}
    }

    private void ObserveFaceRegroup(string key,Task completion)
    {
        if(_shutdownStarted||Dispatcher.HasShutdownStarted)return;
        // Automatic grouping is derived catalog work, never the active foreground
        // progress window. Its actual task remains visible in Task Manager.
        _=FinishFaceRegroupAsync(key,completion);
    }

    private async Task FinishFaceRegroupAsync(string key,Task completion)
    {
        try{await completion;}
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.RegroupPresentation",ex);}
        finally
        {
            if(!Dispatcher.HasShutdownStarted)EndVisibleManualOperation(key);
        }
        // Regrouping changes memberships, not analysis status or folder
        // policy. Its commit notifications already refresh the people list.
        if(completion.IsCompletedSuccessfully&&!_shutdownStarted)await AdmitFaceRegroupAsync();
    }

    private async Task RecognizeSelectedFacesAsync(long[] images)
    {
        if(_shutdownStarted||!FaceRecognitionEnabled||!_faceRuntimeAvailable||_manualFaceMutating)return;
        HashSet<long>? session=null;
        string? analysisKey=null;
        // The review and the durable recipe share the same admission
        // timestamp. An old observation may not enter the new review.
        var requestedUtc=DateTime.UtcNow.ToString("O");
        Interlocked.Increment(ref _faceAnalysisAdmissions);
        try
        {
            // Admit P0 before awaiting any gallery/query/preview presentation.
            // Existing scheduler owns preemption and the durable recipe identity.
            var analysis=Task.Run(()=>!FaceRecognitionEnabled?Task.CompletedTask:_faceJobs.EnqueueSelectedAsync(images,accepted:(key,completion)=>
            {
                analysisKey=key;
                _=Dispatcher.BeginInvoke(new Action(()=>
                {
                    if(ReferenceEquals(session,_manualAnalysisScope))_manualAnalysisKey=key;
                    ObserveFacePresentation(key,completion,null);
                }));
            },allowDisabledFolder:true,requestedUtc:requestedUtc));
            if(!_viewerOpen&&!_manualFaceMutating)
            {
                session=images.ToHashSet();
                _manualAnalysisScope=session;
                _manualAnalysisKey=analysisKey;
                await OpenManualFaceWorkspaceAsync(session,minimumCompletedUtc:requestedUtc,analysisCompletion:analysis);
            }
            await analysis;
            if(session is not null&&ReferenceEquals(session,_manualAnalysisScope))
            {
                _manualAnalysisKey=analysisKey;
                ManualProgressTick(null,EventArgs.Empty);
                _manualProgressTimer?.Stop();
                _manualAnalysisScope=null;
            }
            if(_shutdownStarted)return;
            await RefreshFaceBadgesAsync();
            if(session is not null&&ReferenceEquals(session,_manualFaceReviewImages))
            {
                var finalRead=await RefreshManualFaceReviewAsync();
                if(CanAutoCloseManualFaceReview(session,finalRead))
                    await CloseManualFaceReviewAsync();
            }
            else await ApplyTagFilterAsync(preserveFaceAnchor:true);
            if(_peopleRegister is not null)await _peopleRegister.RefreshAsync();
            if(_sidebarMode=="Tags")await RefreshTagSidebarAsync();
            _=AdmitFaceRegroupAsync();
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("Face.ManualReanalysis",ex);
            if(!_shutdownStarted)PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Error);
        }
        finally
        {
            Interlocked.Decrement(ref _faceAnalysisAdmissions);
            // Follow-up is admitted after the analysis, even on cancellation.
            if(!_shutdownStarted)SchedulePersonGroupFollowUp();
            if(session is not null&&ReferenceEquals(session,_manualAnalysisScope))
            {
                ManualProgressTick(null,EventArgs.Empty);
                _manualProgressTimer?.Stop();_manualAnalysisScope=null;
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
