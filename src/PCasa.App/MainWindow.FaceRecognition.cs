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
    private bool _faceAdmissionRunning;
    private bool _faceBadgeReadRunning,_faceBadgeReadDirty;
    private FaceCatalogRepository.FolderPolicy? _displayFacePolicy;
    private IReadOnlyDictionary<string,int> _displayFaceStates=new Dictionary<string,int>();
    private void ConfigureFaceFolderTag(FolderTreeTag tag)
    {
        var path=Path.TrimEndingDirectorySeparator(CatalogPathPolicy.NormalizeSeparators(tag.FullPath));
        tag.FacePolicyState=_faceRuntimeAvailable?_displayFaceStates.GetValueOrDefault(path,-1):-1;
        tag.FacePolicyCommand=new FolderTreeTag.FaceCommand(()=>ToggleFaceFolderTag(tag));
    }

    private void UpdateFaceFolderStates(FaceCatalogRepository.FolderPolicy policy)
    {
        _displayFacePolicy=policy;
        var folders=_photoFolders.ToDictionary(f=>f.Id);
        foreach(var (id,latest) in _liveFolderCountSummaries)
        {
            if(latest is null)folders.Remove(id);else folders[id]=latest;
        }
        _displayFaceStates=policy.DirectoryStates(folders.Values.Where(f=>f.ImageCount>0).Select(f=>f.LocalPath));
        void Update(ItemsControl parent)
        {
            foreach(var item in parent.Items.OfType<TreeViewItem>())
            {
                if(item.Tag is FolderTreeTag tag)
                    tag.FacePolicyState=_faceRuntimeAvailable?_displayFaceStates.GetValueOrDefault(
                        Path.TrimEndingDirectorySeparator(CatalogPathPolicy.NormalizeSeparators(tag.FullPath)),-1):-1;
                Update(item);
            }
        }
        if(FoldersTree is not null)Update(FoldersTree);
        if(FlatFoldersTree is not null)Update(FlatFoldersTree);
    }

    private void ToggleFaceFolderTag(FolderTreeTag tag)
    {
        if(_displayFacePolicy is null||tag.FacePolicyState<0||_facePolicyChangePending||_shutdownStarted)return;
        var owner=DisplayedMonitoredRoot(tag.FullPath);
        if(owner is null)return;
        // Reuse the existing P0 policy operation and confirmation.
        var item=new MenuItem{Tag=new FaceFolderTarget(owner.Id,tag.FullPath),
            IsCheckable=true,IsChecked=!_displayFacePolicy.IsEnabled(tag.FullPath)};
        FolderContext_FaceEnabled_Click(item,new RoutedEventArgs());
    }
    private async Task RefreshFaceBadgesAsync()
    {
        _faceBadgeReadDirty=true;
        if(_faceBadgeReadRunning||_shutdownStarted)return;
        _faceBadgeReadRunning=true;
        try
        {
            do
            {
                _faceBadgeReadDirty=false;
                var state=await _galleryCatalogReader.ReadAsync(token=>(
                    Ids:new FacePersonFilter(_database).AnalyzedImages(token),
                    Policy:_faceCatalog.ReadPolicy()));
                if(!_shutdownStarted)
                {
                    BrowseSurface.SetFaceAnalysisIds(state.Ids);
                    UpdateFaceFolderStates(state.Policy);
                }
            }while(_faceBadgeReadDirty&&!_shutdownStarted);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.AnalysisBadges",ex);}
        finally{_faceBadgeReadRunning=false;}
    }
    private bool _preferFaceIdle = true;
    private long _lastFaceRootId;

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
                    (_personFilterIds.Count==0&&_manualFaceReviewImages is null&&CurrentAttributeFilter!="Faces")||_browsePageCache is null||_faceCorrectionDepth>0||_removingReviewFaces)return;
                if(_manualFaceReviewImages is not null)await RefreshManualFaceReviewAsync();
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

    private async Task AdmitFaceIdleAsync(string directory)
    {
        if (_faceAdmissionRunning || !_faceRuntimeAvailable || _shutdownStarted)
            return;
        _faceAdmissionRunning = true;
        try
        {
            // Admission does SQLite work off Dispatcher; the actual analysis
            // is exclusively a recipe of the existing scheduler.
            var token = _backgroundLifetime?.Token ?? default;
            await Task.Run(() => _faceJobs.EnqueueAsync(directory,true,false,token,
                accepted:(key,completion)=>_=Dispatcher.BeginInvoke(new Action(()=>
                    _=FinishFacePresentationAsync(key,completion)))),token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { PCasaDiagnostics.Write("Face.IdleAdmission", ex); }
        finally
        {
            _faceAdmissionRunning = false;
            if (!_shutdownStarted && !_backgroundMonitorClosing && !Dispatcher.HasShutdownStarted)
                RefreshBackgroundMonitor();
        }
    }

    // A context menu is a short-lived projection of the durable policy.
    // Capture the clicked directory; never apply to a later selection.
    private sealed record FaceFolderTarget(long OwnerId,string Path);
    private int _faceMenuRevision;
    private bool _facePolicyChangePending;

    private async Task PrepareFaceFolderMenuAsync(ContextMenu menu, FolderTreeTag? folder)
    {
        int revision=++_faceMenuRevision;
        var toggle=menu.Items.OfType<MenuItem>().FirstOrDefault(i=>i.Name=="ContextFaceEnabledMenuItem");
        var run=menu.Items.OfType<MenuItem>().FirstOrDefault(i=>i.Name=="ContextFaceRunMenuItem");
        if(toggle is null||run is null)return;
        toggle.Visibility=run.Visibility=Visibility.Collapsed;
        toggle.Tag=run.Tag=null;
        if(!_faceRuntimeAvailable||_facePolicyChangePending||folder is null||_shutdownStarted)return;
        var root=DisplayedMonitoredRoot(folder.FullPath);
        if(root is null||FolderExclusionRules.IsExcluded(folder.FullPath,
            DisplayedExcludedPaths(root.Id),DisplayedIncludedPaths(root.Id)))return;
        var target=new FaceFolderTarget(root.Id,folder.FullPath);
        try
        {
            var policy=await Task.Run(()=>_faceCatalog.ReadPolicy());
            if(!menu.IsOpen||revision!=_faceMenuRevision||_shutdownStarted||
                _facePolicyChangePending||ContextFolder()?.FullPath!=target.Path)return;
            toggle.Tag=run.Tag=target;
            toggle.IsChecked=policy.IsEnabled(target.Path);
            toggle.Visibility=Visibility.Collapsed;
            run.Visibility=toggle.IsChecked?Visibility.Visible:Visibility.Collapsed;
            run.IsEnabled=!IsPathKnownOffline(target.Path);
        }
        catch(Exception ex){PCasaDiagnostics.Write("Face.FolderMenu",ex);}
    }

    private bool ValidateFaceFolderTarget(FaceFolderTarget target)
    {
        var owner=FolderExclusionRules.FindOwner(target.Path,_folderRepository.GetAll());
        return owner?.Id==target.OwnerId&&
            !FolderExclusionRules.IsExcluded(target.Path,
                _folderRepository.GetExcludedPaths(target.OwnerId),
                _folderRepository.GetIncludedPaths(target.OwnerId));
    }

    private async void FolderContext_FaceEnabled_Click(object sender,RoutedEventArgs e)
    {
        if(sender is not MenuItem {Tag:FaceFolderTarget target} item||
            !_faceRuntimeAvailable||_facePolicyChangePending||_shutdownStarted)return;
        bool enable=item.IsChecked;
        if(!enable&&PcasaDialog.Show(this,UiLanguage.T("Gesichtserkennung für diesen Ordner deaktivieren? Gespeicherte Gesichtsdaten werden entfernt. Bereits geschriebene Namenstags bleiben erhalten."),
            "PCasa",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)
        {
            item.IsChecked=true;return;
        }
        _facePolicyChangePending=true;
        ++_faceMenuRevision;
        try
        {
            // The one scheduler preempts background inference before the
            // policy write. Repository revision also fences stale results.
            await _scheduler.EnqueueAsync("face:policy:"+Guid.NewGuid().ToString("N"),
                SchedulerPriority.ManualAction, token=>
                {
                    token.ThrowIfCancellationRequested();
                    if(ValidateFaceFolderTarget(target))
                        _faceCatalog.SetFolderEnabled(target.OwnerId,target.Path,enable);
                    return Task.CompletedTask;
                });
            if(!_shutdownStarted)
            {
                if(enable)_=AdmitFaceIdleAsync(target.Path);
                await RefreshFaceBadgesAsync();
                if(_peopleRegister is not null)await _peopleRegister.RefreshAsync();
                if(_personFilterIds.Count>0||CurrentAttributeFilter=="Faces")await ApplyTagFilterAsync(preserveFaceAnchor:true);
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("Face.FolderPolicy",ex);
            if(!_shutdownStarted)PcasaDialog.Show(this,ex.Message,"PCasa",
                MessageBoxButton.OK,MessageBoxImage.Error);
        }
        finally
        {
            _facePolicyChangePending=false;
            if(!_shutdownStarted)RefreshBackgroundMonitor();
        }
    }

    private async void FolderContext_FaceRun_Click(object sender,RoutedEventArgs e)
    {
        if(sender is not MenuItem {Tag:FaceFolderTarget target}||
            !_faceRuntimeAvailable||_facePolicyChangePending||_shutdownStarted)return;
        try
        {
            // Do not await a nested durable job from inside a scheduler job.
            // Admission revalidates the scope/policy in the repository.
            await Task.Run(async ()=>
            {
                if(ValidateFaceFolderTarget(target)&&_faceCatalog.ReadPolicy().IsEnabled(target.Path))
                    await _faceJobs.EnqueueAsync(target.Path,true,true,accepted:(key,completion)=>
                        _=Dispatcher.BeginInvoke(new Action(()=>ObserveFacePresentation(key,completion,target.Path))));
            });
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("Face.ManualAdmission",ex);
            if(!_shutdownStarted)PcasaDialog.Show(this,ex.Message,"PCasa",
                MessageBoxButton.OK,MessageBoxImage.Error);
        }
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
    private async Task AdmitFaceRegroupAsync()
    {
        if(_shutdownStarted||Interlocked.Exchange(ref _faceRegroupAdmissionRunning,1)!=0)return;
        try
        {
            var token=_backgroundLifetime?.Token??default;
            await Task.Run(()=>
            {
                var regrouping=new FaceRegrouping(_database);
                if((!regrouping.Needed()&&!regrouping.SuggestionsNeeded())||
                    _scheduler.HasActiveDurablePackageType("face-regroup-v1"))return;
                var key="face:regroup:"+Guid.NewGuid().ToString("N");
                var completion=_scheduler.EnqueueDurableRecipeAsync(key,"face-regroup-v1","{}",
                    SchedulerPriority.Idle,SchedulerWorkKind.CatalogScan,token);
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
        // Automatic grouping is P4/idle work, never the active foreground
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
        if(_shutdownStarted||!_faceRuntimeAvailable)return;
        HashSet<long>? session=null;
        try
        {
            if(!_peopleWorkspace&&!_viewerOpen)
            {
                session=images.ToHashSet();
                await BeginManualFaceReviewAsync(session);
            }
            await Task.Run(()=>_faceJobs.EnqueueSelectedAsync(images,accepted:(key,completion)=>
                _=Dispatcher.BeginInvoke(new Action(()=>ObserveFacePresentation(key,completion,null))),allowDisabledFolder:true));
            if(_shutdownStarted)return;
            await RefreshFaceBadgesAsync();
            if(session is not null&&ReferenceEquals(session,_manualFaceReviewImages))await RefreshManualFaceReviewAsync();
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
    }

    private async Task ShowReanalyzeFaceActionAsync(ContextMenu menu,MenuItem item,long[] images)
    {
        if(!_faceRuntimeAvailable)return;
        try
        {
            var eligible=await _galleryCatalogReader.ReadAsync(token=>_faceCatalog.HasEligibleSelection(images,token,allowDisabledFolder:true));
            if(eligible&&!_shutdownStarted&&menu.Items.Contains(item))item.Visibility=Visibility.Visible;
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
                if(!_shutdownStarted)await RefreshFaceBadgesAsync();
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
