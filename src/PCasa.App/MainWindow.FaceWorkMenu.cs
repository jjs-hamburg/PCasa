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
    private sealed record ManualReviewBookmark(long[] Photos,long[] Faces,long[] Done,
        long?[] GroupOrder,double LowerOffset,(long ImageId,double RelativeY)? UpperAnchor);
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
                return journal.OpenFaceReviewRequests().Select(job=>(Job:job,Counts:journal.FaceReviewRequestCounts(job.Key))).ToArray();
            });
            if(version!=_faceWorkMenuVersion||!FaceRecognitionEnabled||_shutdownStarted||!FaceRecognitionRootMenu.IsSubmenuOpen)return;
            var snapshots=_scheduler.Snapshot().GroupBy(j=>j.Key).ToDictionary(g=>g.Key,g=>g.Last());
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
                var job=snapshots.GetValueOrDefault(request.Key);
                var count=request.State=="completed"?UiLanguage.Format("{0:N0} Bilder · {1:N0} Gesichter",images.Length,entry.Counts.OpenFaces):
                    UiLanguage.Format("Bild {0:N0}/{1:N0}",Math.Clamp(Math.Max(job?.Processed??0,entry.Counts.Analyzed),0,images.Length),images.Length);
                var header=timestamp+" · "+count;
                var item=new MenuItem{Header=header,IsEnabled=!_manualFaceMutating&&!_viewerOpen};
                item.Click+=async (_,_)=>await ResumeFaceWorkRequestAsync(request,recipe);
                FaceOpenRequestsMenu.Items.Add(item);
            }
            if(FaceOpenRequestsMenu.Items.Count>0)
                FaceOpenRequestsSeparator.Visibility=FaceOpenRequestsMenu.Visibility=Visibility.Visible;
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.WorkMenu",ex);}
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
