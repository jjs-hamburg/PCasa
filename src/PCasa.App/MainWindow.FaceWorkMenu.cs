using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    // These are view bookmarks only. The scheduler journal contains the
    // durable immutable image scope and its request identity.
    private sealed record ManualReviewBookmark(long[] Photos,bool FollowsScope,long[] Faces,long[] Done,
        long?[] GroupOrder,double LowerOffset,(long ImageId,double RelativeY)? UpperAnchor,ManualReviewGroups Groups);
    private readonly Dictionary<string,ManualReviewBookmark> _manualReviewBookmarks=new(StringComparer.Ordinal);
    private readonly Dictionary<string,string> _manualRequestKeys=new(StringComparer.Ordinal);
    private long _faceWorkMenuVersion;

    private async void FaceRecognitionRoot_Opened(object sender,RoutedEventArgs e)
    {
        if(!ReferenceEquals(sender,e.Source)||!FaceRecognitionEnabled||_shutdownStarted)return;
        var version=++_faceWorkMenuVersion;
        FaceRecognizeMenuItem.IsEnabled=_faceRuntimeAvailable&&!_viewerOpen&&!_manualFaceMutating&&
            _manualFaceReviewImages is null&&_selectedImageIds.Count>0;
        FaceOpenRequestsMenu.Items.Clear();
        FaceOpenRequestsSeparator.Visibility=FaceOpenRequestsMenu.Visibility=Visibility.Collapsed;
        try
        {
            var requests=await Task.Run(()=>
            {
                var journal=DurablePackageJournal.OpenExisting(_database);
                return journal.OpenFaceReviewRequests().Select(job=>(Job:job,Counts:journal.FaceReviewRequestDetails(job.Key))).ToArray();
            });
            if(version!=_faceWorkMenuVersion||!FaceRecognitionEnabled||_shutdownStarted||!FaceRecognitionRootMenu.IsSubmenuOpen)return;
            var availableKeys=requests.Select(x=>x.Job.Key).ToHashSet();
            foreach(var request in _manualRequestKeys.Where(x=>!availableKeys.Contains(x.Value)).Select(x=>x.Key).ToArray())
            {
                if(request==_manualReviewMinimumCompletedUtc)continue;
                _manualRequestKeys.Remove(request);_manualReviewBookmarks.Remove(request);
            }
            foreach(var entry in requests)
            {
                var request=entry.Job;
                var recipe=JsonSerializer.Deserialize<FaceAnalysisScheduler.Recipe>(request.Payload);
                if(recipe?.Images is not {Length:>0} images||string.IsNullOrEmpty(recipe.RequestedUtc))continue;
                var timestamp=DateTimeOffset.TryParse(recipe.RequestedUtc,CultureInfo.InvariantCulture,
                    DateTimeStyles.None,out var time)?time.ToLocalTime().ToString("g",CultureInfo.CurrentCulture):recipe.RequestedUtc;
                var c=entry.Counts;
                var count=c.Legacy?UiLanguage.Format("{0:N0}/{1:N0} Bilder · ?/{2:N0} Gesichter (gesamt/offen)",c.Images,c.RemainingImages,c.OpenFaces):
                    UiLanguage.Format("{0:N0}/{1:N0} Bilder · {2:N0}/{3:N0} Gesichter (gesamt/offen)",c.Images,c.RemainingImages,c.Faces,c.OpenFaces);
                var state=request.State=="completed"?UiLanguage.T("Bearbeitung"):request.State=="deferred"?UiLanguage.T("Wartend"):UiLanguage.T("Erkennung");
                var header=timestamp+" · "+state+" · "+count+(c.Legacy?" · "+UiLanguage.T("Altauftrag"):"");
                var item=new MenuItem{Header=header,IsEnabled=!_manualFaceMutating&&!_viewerOpen};
                var open=new MenuItem{Header=UiLanguage.T("Öffnen")};
                open.Click+=async (_,_)=>await ResumeFaceWorkRequestAsync(request,recipe);
                item.Items.Add(open);
                item.Items.Add(new Separator());
                var remaining=new MenuItem{Header=UiLanguage.T("Verbleibenden Auftrag verwerfen")};
                remaining.Click+=async (_,_)=>await DiscardFaceWorkRequestAsync(request,recipe,false,c.Legacy);
                item.Items.Add(remaining);
                var all=new MenuItem{Header=UiLanguage.T("Gesamten Auftrag verwerfen")};
                all.Click+=async (_,_)=>await DiscardFaceWorkRequestAsync(request,recipe,true,c.Legacy);
                item.Items.Add(all);
                FaceOpenRequestsMenu.Items.Add(item);
            }
            if(FaceOpenRequestsMenu.Items.Count>0)
                FaceOpenRequestsSeparator.Visibility=FaceOpenRequestsMenu.Visibility=Visibility.Visible;
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.WorkMenu",ex);}
    }

    private async Task DiscardFaceWorkRequestAsync(DurablePackageRecord request,FaceAnalysisScheduler.Recipe recipe,bool whole,bool legacy)
    {
        if(_shutdownStarted||_manualFaceMutating||!FaceRecognitionEnabled)return;
        if(whole||legacy)
        {
            var prompt=UiLanguage.T(whole?"Gesamten Auftrag verwerfen? Personentags und Originalbilder bleiben erhalten.":"Verbleibenden Auftrag verwerfen?");
            if(legacy)prompt+="\n"+UiLanguage.T("Altauftrag: Nicht eindeutig zugehörige Gesichtsdaten bleiben erhalten.");
            if(PcasaDialog.Show(this,prompt,"PCasa",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)return;
        }
        _manualFaceMutating=true;
        try
        {
            UpdateManualFaceActionState();
            await _scheduler.PauseDurableTaskAsync(request.Key);
            await _scheduler.DeleteDurableTaskAsync(request.Key);
            if(_manualAnalysisKey==request.Key)await CloseManualFaceReviewAsync();
            bool removed=false;
            var completion=await _scheduler.AdmitSessionWriteAsync("face:discard:"+request.Key,token=>
            {
                using var reader=new FacePreviewReader(_database);
                removed=reader.DiscardRequestAndPreviews(request.Key,whole,token);
                return Task.CompletedTask;
            },title:"Gesichtserkennung",total:1,localFaceDecision:true);
            await completion;
            if(!removed)throw new InvalidOperationException(UiLanguage.T("Auftrag konnte nicht verworfen werden."));
            if(recipe.RequestedUtc is { } utc)
            {_manualReviewBookmarks.Remove(utc);_manualRequestKeys.Remove(utc);}
            await RefreshFaceBadgesAsync();
            if(_manualFaceReviewImages is not null)
            {
                _manualFaceMutating=false;
                await RefreshManualFaceReviewAsync();
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.DiscardWork",ex);if(!_shutdownStarted)PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Warning);}
        finally{_manualFaceMutating=false;UpdateManualFaceActionState();}
    }

    private async Task ResumeFaceWorkRequestAsync(DurablePackageRecord request,FaceAnalysisScheduler.Recipe recipe)
    {
        if(!FaceRecognitionEnabled||_shutdownStarted||_manualFaceMutating||_viewerOpen||
           recipe.Images is not {Length:>0} images||string.IsNullOrEmpty(recipe.RequestedUtc))return;
        if(_manualReviewMinimumCompletedUtc==recipe.RequestedUtc&&_manualFaceReviewImages is not null)return;
        try
        {
            if(_manualFaceReviewImages is not null)await CloseManualFaceReviewAsync();
            // The journal entry may have changed since the menu opened.
            var fresh=await Task.Run(()=>DurablePackageJournal.OpenExisting(_database).OpenFaceReviewRequests()
                .FirstOrDefault(j=>j.Key==request.Key));
            if(fresh is null||!FaceRecognitionEnabled||_shutdownStarted)return;
            _manualRequestKeys[recipe.RequestedUtc]=request.Key;
            var completion=fresh.State=="completed"?Task.CompletedTask:_scheduler.ActiveDurableCompletion(request.Key);
            if(completion is not null&&!completion.IsCompleted)ObserveFacePresentation(request.Key,completion,null);
            await OpenManualFaceWorkspaceAsync(images.ToHashSet(),minimumCompletedUtc:recipe.RequestedUtc,
                analysisCompletion:completion);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.ResumeWork",ex);}
    }

    private async void FaceRecognitionRootAction_Click(object sender,RoutedEventArgs e)
    {
        if(sender is not MenuItem {Tag:string action}||!FaceRecognitionEnabled||_shutdownStarted||
           _manualFaceMutating||_viewerOpen)return;
        try
        {
            if(action=="Recognize")
            {
                if(_manualFaceReviewImages is null)await RecognizeSelectedFacesAsync(_selectedImageIds.ToArray());
                return;
            }
            if(action is not ("Faces" or "FacesUnknown" or "FacesPending" or "FacesIgnored"))return;
            if(_manualFaceReviewImages is not null)await CloseManualFaceReviewAsync();
            // These are workflows over the catalog, not mutations of the
            // gallery attribute filter or the user's current photo selection.
            var scope=await _galleryCatalogReader.ReadAsync(token=>new FacePersonFilter(_database).ImagesWithFaces(token,action));
            if(scope.Count>0)await OpenManualFaceWorkspaceAsync(scope,action,correction:action=="Faces");
            else StatusText.Text=UiLanguage.T("Keine Bilder mit diesen Eigenschaften gefunden");
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("Face.WorkMenuAction",ex);
            if(!_shutdownStarted)PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Error);
        }
    }
}
