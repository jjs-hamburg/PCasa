using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private int _faceCorrectionDepth;
    private void BeginFaceCorrection()
    {
        _faceCorrectionDepth++;
        _tagSearchVersion++;_tagSearchCancellation?.Cancel();
        _peopleSelectionCancellation?.Cancel();
    }
    private Task CommitFaceCorrectionAsync(Action<FacePersonOperations,CancellationToken> mutation)
        =>FaceDecisionCommitter.CommitAsync(_scheduler,_database,mutation,FaceRecognitionEnabled?FinishExplicitFaceWork:null);
    private async Task EndFaceCorrectionAsync(bool changed)
    {
        _faceCorrectionDepth=Math.Max(0,_faceCorrectionDepth-1);
        if(_faceCorrectionDepth!=0||_shutdownStarted)return;
        try
        {
            if(changed)await RefreshAfterGalleryFaceCorrectionAsync();
            else await ApplyTagFilterAsync(preserveFaceAnchor:true);
        }
        finally{if(changed)StartPendingTagDrain();}
    }

    private async Task ShowAssignFaceActionAsync(ContextMenu menu,MenuItem item,long[] images,long[] people,bool review,bool allPhotoFaces=false)
    {
        try
        {
            var exists=await Task.Run(()=>new FacePersonOperations(_database).SelectedFaces(images,people,
                limit:1,reviewOnly:review,allPhotoFaces:allPhotoFaces).Count>0);
            if(!_shutdownStarted&&!Dispatcher.HasShutdownStarted&&menu.Items.Contains(item)&&exists)
                item.Visibility=Visibility.Visible;
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("Face.AssignContext",ex);}
    }

    private Task AssignGalleryPhotoFacesAsync(long[] images,long[] people,bool review)
        =>CorrectGalleryFacesAsync(images,people,reviewOnly:review,assignOnly:true);

    private async Task RefreshAfterGalleryFaceCorrectionAsync()
    {
        if(_shutdownStarted||Dispatcher.HasShutdownStarted)return;
        var before=_selectedImageIds.ToHashSet();
        // Update the currently visible tags immediately after the catalog
        // commit, even if rebuilding the person's gallery takes longer.
        if(_sidebarMode=="Tags")await RefreshTagSidebarAsync();
        if(FaceReviewActive&&_peopleRegister is not null)
        {
            await _peopleRegister.FinishReviewAsync(_peopleRegister.ReviewSelection.ToArray());
            await PublishPeopleSelectionAsync(preserveSelection:true,previousSelection:before);
        }
        else
        {
            await ApplyTagFilterAsync(preserveFaceAnchor:true);
            if(_peopleRegister is not null)await _peopleRegister.RefreshAsync();
        }
        if(_sidebarMode=="Tags"&&!before.SetEquals(_selectedImageIds))await RefreshTagSidebarAsync();
    }

    private async Task ReviewConfirmedPersonFacesAsync(long personId)
    {
        if(!FaceRecognitionEnabled||_shutdownStarted||_manualFaceMutating)return;
        try
        {
            var scope=await _galleryCatalogReader.ReadAsync(token=>
            {
                var ops=new FacePersonOperations(_database);
                var images=new HashSet<long>();long after=0;
                while(true)
                {
                    var batch=ops.SelectedFaces(Array.Empty<long>(),new[]{personId},after,128,
                        token,allImages:true);
                    foreach(var face in batch)
                        if(face.State is FaceAssignmentState.Confirmed or FaceAssignmentState.Corrected)
                            images.Add(face.ImageId);
                    if(batch.Count<128)break;after=batch[^1].Id;
                }
                return images;
            });
            if(scope.Count>0)
                await OpenManualFaceWorkspaceAsync(scope,"Faces",correction:true,confirmedPersonId:personId);
            else StatusText.Text=UiLanguage.T("Keine Bilder mit diesen Eigenschaften gefunden");
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("Face.ConfirmedReview",ex);
            if(!_shutdownStarted)PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Error);
        }
    }

    private async Task CorrectGalleryFacesAsync(long[] images,long[] people,bool ignoredOnly=false,bool pendingOnly=false,bool allImages=false,
        bool reviewOnly=false,bool assignOnly=false)
    {
        if(!FaceRecognitionEnabled||_shutdownStarted||(!allImages&&images.Length==0)||(!ignoredOnly&&people.Length==0&&allImages))return;
        // Person-directory review stays scoped. An explicit photo correction
        // shows every non-ignored face, even when opened from pending review.
        if(_peopleWorkspace&&_peopleRegister?.PendingOnly==true&&!ignoredOnly&&(allImages||reviewOnly||assignOnly))pendingOnly=true;
        try
        {
            // Capture the operation's images before any assignment changes.
            // A directory-wide review resolves its original membership once.
            var scope=images.Distinct().ToArray();
            if(allImages)
            {
                scope=await Task.Run(()=>
                {
                    var ops=new FacePersonOperations(_database);
                    var ids=new HashSet<long>();long after=0;
                    while(true)
                    {
                        var batch=ops.SelectedFaces(Array.Empty<long>(),people,after,128,
                            ignoredOnly:ignoredOnly,pendingOnly:pendingOnly,allImages:true,reviewOnly:reviewOnly,
                            galleryFaceFilter:ignoredOnly?"FacesIgnored":null);
                        foreach(var face in batch)ids.Add(face.ImageId);
                        if(batch.Count<128)break;after=batch[^1].Id;
                    }
                    return ids.ToArray();
                });
            }
            if(scope.Length==0)return;
            HashSet<long>? allowed=null;
            if(assignOnly)
            {
                allowed=await Task.Run(()=>
                {
                    var ops=new FacePersonOperations(_database);
                    var ids=new HashSet<long>();long after=0;
                    while(true)
                    {
                        var batch=ops.SelectedFaces(scope,people,after,128,reviewOnly:reviewOnly,pendingOnly:pendingOnly);
                        foreach(var face in batch)ids.Add(face.Id);
                        if(batch.Count<128)break;after=batch[^1].Id;
                    }
                    return ids;
                });
                if(allowed.Count==0)return;
            }
            await OpenManualFaceWorkspaceAsync(scope.ToHashSet(),ignoredOnly?"FacesIgnored":"Faces",
                correction:!assignOnly&&!ignoredOnly,allowed:allowed);
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("Face.GalleryCorrection",ex);
            if(!_shutdownStarted&&!Dispatcher.HasShutdownStarted)
                PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Error);
        }
    }
}

