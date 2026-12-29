using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using PCasa.App.Services;
using PCasa.App.Data;
using PCasa.App.Services.Ai;

namespace PCasa.App;

public partial class MainWindow
{
    private bool _aiBusy;
    private sealed record AiReviewInfo(AiSelection Selection, AiPromptLibrary Library, decimal? Cost);
    private Button? _aiPromptSaveButton;
    private ColumnDefinition? _aiPromptSaveColumn;
    private bool? _aiEnabled;
    private static readonly HttpClient AiHttp = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromMinutes(10) };

    private bool AiEnabled()
    {
        try { return _aiEnabled ??= AiSettings.Load().Enabled; }
        catch (Exception ex) { PCasaDiagnostics.Write("AI.Settings",ex);_aiEnabled=false;return false; }
    }

    private void AiOptions_Click(object sender,RoutedEventArgs e)
    {
        try
        {
            var dialog=new AiOptionsWindow(AiSettings.Load()){Owner=this};
            dialog.ShowDialog();
            if(dialog.SavedSettings is not null)_aiEnabled=dialog.SavedSettings.Enabled;
            if(dialog.SavedSettings is not null&&_externalEditorDisplayedImageId>0&&
                _externalEditorDisplayedFileName is { } file)
                RefreshExternalEditorToolButtons(_externalEditorDisplayedImageId,file);
            if(_cropToolsReady)UpdateEditControls();
        }
        catch(Exception ex){PcasaDialog.Show(this,ex.Message,"KI-Bildbearbeitung",MessageBoxButton.OK,MessageBoxImage.Error);}
    }

    private StackPanel? _aiToolCard;
    private void InitializeAiTool()
    {
        _aiToolCard=AddEditorTool(new TextBlock{Text="✦",FontSize=26},"KI","KI-Bildbearbeitung",
            ()=>{if(_viewerImageInfo is { } image)_=StartAiAsync(image.Id);},automatic:true);
        _aiToolCard.Visibility=AiEnabled()?Visibility.Visible:Visibility.Collapsed;
    }

    private void UpdateAiTool(bool internalToolsVisible,bool canChooseAnotherEditor)
    {
        bool visible=AiEnabled();
        foreach(var card in ViewerAutoToolsList.Children.OfType<StackPanel>())
            card.Visibility=(ReferenceEquals(card,_aiToolCard)?visible:internalToolsVisible)?Visibility.Visible:Visibility.Collapsed;
        ViewerAutoToolsList.Visibility=visible||internalToolsVisible?Visibility.Visible:Visibility.Collapsed;
        if(_aiToolCard?.Children[0] is Button button)
            button.IsEnabled=visible&&_viewerHasOriginal&&canChooseAnotherEditor&&_viewerImageInfo is { } current&&
                !_pendingEditImageIds.Contains(current.Id)&&!_cropSavePending;
    }

    private async Task StartAiAsync(long imageId)
    {
        if(!AiEnabled()||_aiBusy||!_viewerOpen||_viewerImageInfo is not { } visible||visible.Id!=imageId||
            !_viewerHasOriginal||_externalEditLaunchPending||_externalEditReview is not null||
            HasInteractiveExternalBatch||_cropSavePending||_pendingEditImageIds.Contains(imageId))return;
        if(RejectFaceFileOperation("AI",imageId.ToString()))return;
        if(GetPendingLiveEditStep() is not null||(_photoEditSession?.ImageId==imageId&&_photoEditSession.AppliedSteps.Count>0))
        {
            PcasaDialog.Show(this,"Bitte die laufende Bildbearbeitung zuerst speichern oder verwerfen.","KI-Bildbearbeitung",MessageBoxButton.OK,MessageBoxImage.Information);
            return;
        }
        _aiBusy=true;
        var original=visible.LocalPath;
        var workId=Guid.NewGuid();
        var key="ai:request:"+workId.ToString("N");
        string? temporary=null;
        string? reviewDirectory=null;
        bool presented=false;
        Window? progressWindow=null;
        using var cancel = new CancellationTokenSource();
        bool finished=false;
        try
        {
            if(await HasUnfinishedImageEditAsync(imageId))
                throw new InvalidOperationException("Für dieses Bild ist ein Speicherauftrag noch nicht abgeschlossen.");
            var settings=AiSettings.Load();
            if(!settings.AnyEnabled){if(settings.Enabled)AiOptions_Click(this,new RoutedEventArgs());return;}
            var library=AiPromptLibrary.Load(AiSettings.LibraryPath);
            var client=new AiImageClient(AiHttp);
            var selector=new AiPromptWindow(settings,library,client){Owner=this};
            if(selector.ShowDialog()!=true||selector.Selection is not { } selected)return;
            var request=selected.Request;
            var provider=settings.For(request.Provider);
            var apiKey=provider.ReadKey();
            var progressText=new TextBlock{Text="Warte auf Taskmanager …",TextWrapping=TextWrapping.Wrap};
            var progress=new ProgressBar{IsIndeterminate=true,Height=9,Margin=new Thickness(0,8,0,8)};
            var cancelButton=new Button{Content="Abbrechen",HorizontalAlignment=HorizontalAlignment.Right};
            cancelButton.Click+=(_,_)=>{cancel.Cancel();cancelButton.IsEnabled=false;progressText.Text="Abbruch angefordert – API-Kosten können bereits entstanden sein.";};
            var panel=new StackPanel{Margin=new Thickness(12)};
            panel.Children.Add(progressText);panel.Children.Add(progress);panel.Children.Add(cancelButton);
            progressWindow=new Window{Title="KI-Bildbearbeitung – "+request.Model,Width=420,SizeToContent=SizeToContent.Height,Owner=this,
                WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false,Content=panel};
            progressWindow.SetResourceReference(BackgroundProperty,"PcasaPanelBrush");progressWindow.SetResourceReference(ForegroundProperty,"PcasaTextBrush");
            progressWindow.Closing+=(_,e)=>{if(!finished){e.Cancel=true;cancel.Cancel();cancelButton.IsEnabled=false;}};
            progressWindow.Show();
            IsEnabled=false;
            ExternalEditSnapshot? snapshot=null;
            AiImageResult? result=null;
            void Phase(string phase)
            {
                _scheduler.ReportProgress(key,phase,0,0,original);
                if(!Dispatcher.HasShutdownStarted)_=Dispatcher.BeginInvoke(new Action(()=>progressText.Text=phase));
            }
            await _scheduler.EnqueueAsync(key,SchedulerPriority.ManualAction,async token=>
            {
                // Capture an immutable input under the same source lock as
                // other image readers. The result is never written to source.
                var info=new FileInfo(original);
                string originalHash="";
                if(!selected.Generated)
                {
                    if(VideoFormats.IsVideo(original))throw new InvalidOperationException("KI-Bildbearbeitung unterstützt keine Videos.");
                    Phase("Bild wird vorbereitet …");
                    // Existing portable orientation-aware image exporter,
                    // with private metadata removed before the API receives it.
                    using(SourceFileLocks.Enter(original,token))
                    {
                        originalHash=WriteHash(original);
                        info.Refresh();
                    }
                    var input=PhotoExport.ReadAiInput(original,token);
                    using(SourceFileLocks.Enter(original,token))
                        if(WriteHash(original)!=originalHash)throw new IOException("Ausgangsbild wurde während der Vorbereitung verändert.");
                    request=request with {Input=input};
                }
                snapshot=new ExternalEditSnapshot(workId,original,"",originalHash,
                    selected.Generated?0:info.Length,selected.Generated?DateTime.UtcNow:info.LastWriteTimeUtc,
                    DateTime.UtcNow,[]){GeneratedImage=selected.Generated};
                token.ThrowIfCancellationRequested();
                AiUsageLedger.Reserve(new(workId,DateTimeOffset.Now,request.Provider,request.Model,request.Prompt,
                    selected.PromptTitle,selected.Generated,AiPricing.ReservationEstimate(request),"submitted",AutomaticEstimate:true),provider.MonthlyLimitUsd,selected.UncertaintyAccepted);
                try
                {
                    var updates=new InlineAiProgress(phase=>Phase(phase switch
                    {
                        AiPhase.Sending=>"Bild/Prompt wird übertragen …",
                        AiPhase.Processing=>"KI verarbeitet die Anfrage …",
                        _=>"Ergebnis wird empfangen …"
                    }));
                    result=await client.ExecuteAsync(request,apiKey,updates,token).ConfigureAwait(false);
                }
                catch(Exception failure)
                {
                    var rejected=failure is HttpRequestException {StatusCode:System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound};
                    try{AiUsageLedger.Finish(workId,rejected?"rejected":"unknown",null);}catch(Exception ex){PCasaDiagnostics.Write("AI.Usage",ex);}
                    throw;
                }
                // A failed accounting write must not discard a paid image.
                // The original reservation remains available for reconciliation.
                try{AiUsageLedger.Finish(workId,"received",result.Usage);}catch(Exception ex){PCasaDiagnostics.Write("AI.Usage",ex);}
                Phase("Ergebnis wird angezeigt …");
            },cancellationToken:cancel.Token,workKind:SchedulerWorkKind.ExternalStaging,
                sessionWrite:true,sessionTitle:"KI – "+request.Model,sessionPath:original,sessionTotal:0);
            finished=true;progressWindow.Close();progressWindow=null;
            if(result is null||snapshot is null||_shutdownStarted||cancel.IsCancellationRequested)return;
            reviewDirectory=Path.Combine(AiSettings.Profile,"AiReview",workId.ToString("N"));
            Directory.CreateDirectory(reviewDirectory);
            temporary=Path.Combine(reviewDirectory,"result."+AiImageClient.Extension(result.MimeType));
            await Task.Run(()=>File.WriteAllBytes(temporary,result.Bytes));
            string? before=null;
            if(!selected.Generated&&request.Input is { } input)
            {
                before=Path.Combine(reviewDirectory,"before."+AiImageClient.Extension(input.MimeType));
                await Task.Run(()=>File.WriteAllBytes(before,input.Bytes));
            }
            snapshot=snapshot with {BackupPath=temporary,BeforeSnapshotPath=before};
            if(!_viewerOpen||_viewerImageInfo?.Id!=imageId||_externalEditReview is not null)
                throw new InvalidOperationException("Ausgangsbild nicht mehr in der Einzelbildansicht; Ergebnis lokal erhalten.");
            var size=GetViewerRequiredPixelSize();
            BitmapSource Load(string path)
            {
                var (w,h)=EditableImageFormats.Dimensions(path);
                return PhotoViewerImageLoader.Load(new PhotoViewerImageInfo(imageId,path,Path.GetFileName(path),w,h),size,CancellationToken.None);
            }
            var output=await Task.Run(()=>Load(temporary));
            var inputPixels=before is null?null:await Task.Run(()=>Load(before));
            if(!_viewerOpen||_viewerImageInfo?.Id!=imageId||_externalEditReview is not null)
                throw new InvalidOperationException("Ausgangsbild nicht mehr in der Einzelbildansicht; Ergebnis lokal erhalten.");
            var stamp=new FileInfo(temporary);
            var review=new ExternalEditReview(snapshot,imageId,request.Model,false)
            {
                Ai=new AiReviewInfo(selected,library,result.Usage is JsonElement consumption?AiPricing.FromUsage(request.Provider,request.Model,consumption):null),
                ResultPath=temporary,ResultSize=stamp.Length,ResultWriteUtc=stamp.LastWriteTimeUtc,
                Ready=true,PreviewReady=true,Combined=!selected.Generated
            };
            _viewerDecodeCancellation?.Cancel();_viewerZoomCancellation?.Cancel();++_viewerImageRequest;
            _viewerPendingOriginalImageId=null;_viewerPendingOriginalPixels=0;
            if(inputPixels is not null)
            {
                _photoEditSession=new PhotoEditSession(imageId,inputPixels);
                _photoEditSession.Apply(new PhotoEditStep("external",ExternalPath:temporary,ExternalName:request.Model));
            }
            else _photoEditSession=null;
            _externalEditReview=review;presented=true;
            ResetEditComparison();SetViewerBitmap(output);_viewerHasOriginal=true;
            SetViewerQualityMessage(null);ApplyViewerImageLayout();UpdateEditControls();
            StatusText.Text=$"KI · {request.Model} · "+(review.Ai.Cost is decimal cost?$"Verbrauch geschätzt {cost:F5} USD":"Verbrauch nicht vollständig ermittelbar");
        }
        catch(OperationCanceledException){if(!_shutdownStarted)StatusText.Text="KI-Auftrag abgebrochen; API-Kosten können entstanden sein.";}
        catch(Exception ex)
        {
            if(!_shutdownStarted)
            {
                finished=true;progressWindow?.Close();progressWindow=null;IsEnabled=true;
                var message=ex.Message;
                if(!presented&&temporary is not null&&File.Exists(temporary))
                    message+="\n\nKI-Ergebnis lokal erhalten: "+temporary;
                PcasaDialog.Show(this,message,"KI-Bildbearbeitung",MessageBoxButton.OK,MessageBoxImage.Error);
            }
        }
        finally
        {
            finished=true;progressWindow?.Close();
            IsEnabled=true;
            // If paid output could not be presented, retain it and report its path.
            if(!presented&&temporary is null&&reviewDirectory is not null)TryDeleteAiDirectory(reviewDirectory);
            _aiBusy=false;
            if(!_shutdownStarted&&_viewerOpen)UpdateEditControls();
        }
    }
    private static void TryDeleteAiDirectory(string directory)
    {
        try{if(Directory.Exists(directory))Directory.Delete(directory,true);}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){PCasaDiagnostics.Write("AI.Cleanup",ex);}
    }

    private void UpdateAiReviewControls()
    {
        var review=_externalEditReview;
        if(review?.Ai is not { } ai)
        {
            if(_aiPromptSaveButton is not null){ViewerCropFooter.Children.Remove(_aiPromptSaveButton);_aiPromptSaveButton=null;}
            if(_aiPromptSaveColumn is not null){ViewerCropFooter.ColumnDefinitions.Remove(_aiPromptSaveColumn);_aiPromptSaveColumn=null;}
            return;
        }
        if(_aiPromptSaveButton is null)
        {
            _aiPromptSaveColumn=new ColumnDefinition{Width=GridLength.Auto};ViewerCropFooter.ColumnDefinitions.Add(_aiPromptSaveColumn);
            _aiPromptSaveButton=new Button{Content="Prompt",Margin=new Thickness(3,0,0,0),ToolTip=UiLanguage.T("Prompt speichern")};
            _aiPromptSaveButton.SetResourceReference(StyleProperty,"PcasaActionButtonStyle");
            Grid.SetColumn(_aiPromptSaveButton,ViewerCropFooter.ColumnDefinitions.Count-1);ViewerCropFooter.Children.Add(_aiPromptSaveButton);
            _aiPromptSaveButton.Click+=(_,_)=>{if(_externalEditReview?.Ai is { } active)AiPromptWindow.EditExecutedPrompt(this,active.Library,active.Selection);};
        }
        _aiPromptSaveButton.IsEnabled=!review.Busy;
        ExternalSessionStopButton.Visibility=Visibility.Collapsed;
        if(review.Snapshot.GeneratedImage){CropSaveButton.IsEnabled=CropSaveCopyButton.IsEnabled;CropSaveCopyButton.IsEnabled=false;}
    }

    private string? ChooseAiCopyTarget(ExternalEditReview review,string extension)
    {
        var ai=review.Ai!;var original=review.Snapshot.OriginalPath;
        var stem=ai.Selection.Generated?null:OriginalAiName(original);
        var suggested=AiFileName.Suggest(stem,ai.Selection.Request.Model,ai.Selection.PromptTitle,extension.TrimStart('.'),DateTime.Today);
        var dialog=new Window{Title="Dateiname",Owner=this,Width=480,SizeToContent=SizeToContent.Height,WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false};
        dialog.SetResourceReference(BackgroundProperty,"PcasaPanelBrush");dialog.SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var panel=new StackPanel{Margin=new Thickness(12)};dialog.Content=panel;
        var name=new TextBox{Text=suggested,Margin=new Thickness(0,0,0,8)};panel.Children.Add(name);
        var save=new Button{Content="Speichern",IsDefault=true};panel.Children.Add(save);
        string? target=null;
        save.Click+=(_,_)=>
        {
            var value=name.Text.Trim();
            if(value.Length==0||value!=Path.GetFileName(value)||value.IndexOfAny(Path.GetInvalidFileNameChars())>=0||!Path.GetExtension(value).Equals(extension,StringComparison.OrdinalIgnoreCase))
            {PcasaDialog.Show(dialog,"Bitte einen gültigen Dateinamen mit "+extension+" wählen.",dialog.Title,MessageBoxButton.OK,MessageBoxImage.Warning);return;}
            var path=Path.Combine(Path.GetDirectoryName(original)!,value);
            if(File.Exists(path)||Directory.Exists(path)){name.Text=Path.GetFileName(AiFileName.NextAvailable(path));PcasaDialog.Show(dialog,"Dieser Name existiert bereits. Bitte den neuen Vorschlag prüfen.",dialog.Title,MessageBoxButton.OK,MessageBoxImage.Warning);return;}
            target=path;dialog.DialogResult=true;
        };
        return dialog.ShowDialog()==true?target:null;
    }

    // Only strip a suffix for a positively identified completed AI output;
    // never parse arbitrary user filenames as if they were PCasa metadata.
    private string OriginalAiName(string original)
    {
        var current=original;
        var journal=DurablePackageJournal.OpenExisting(_database);
        foreach(var entry in AiUsageLedger.Entries().Reverse())
        {
            var receipt=journal.CompletedPayload("external:commit:"+entry.Id.ToString("N"));
            if(receipt is null)continue;
            var recipe=JsonSerializer.Deserialize<ExternalCommitRecipe>(receipt);
            if(recipe?.AiModel is null||recipe.Target is not string target||!string.Equals(target,current,StringComparison.OrdinalIgnoreCase)||recipe.Decision!=ExternalEditDecision.SaveCopy)continue;
            if(!AiFileName.HasSuggestedSuffix(target,entry.Model,entry.PromptTitle))return current;
            if(recipe.Snapshot.GeneratedImage)return entry.Accepted.LocalDateTime.ToString("yyyyMMdd",System.Globalization.CultureInfo.InvariantCulture)+Path.GetExtension(original);
            current=recipe.Snapshot.OriginalPath;
        }
        return current;
    }

    private sealed class InlineAiProgress(Action<AiPhase> report):IProgress<AiPhase>
    {public void Report(AiPhase value)=>report(value);}
}
