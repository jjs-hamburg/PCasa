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
    private bool? _aiEnabled;
    private static readonly HttpClient AiHttp = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromMinutes(10) };

    private bool AiEnabled()
    {
        try { return _aiEnabled ??= AiSettings.Load().AnyEnabled; }
        catch (Exception ex) { PCasaDiagnostics.Write("AI.Settings",ex);_aiEnabled=false;return false; }
    }

    private void AiOptions_Click(object sender,RoutedEventArgs e)
    {
        try
        {
            var dialog=new AiOptionsWindow(AiSettings.Load()){Owner=this};
            dialog.ShowDialog();
            if(dialog.SavedSettings is not null)_aiEnabled=dialog.SavedSettings.AnyEnabled;
            if(dialog.SavedSettings is not null&&_externalEditorDisplayedImageId>0&&
                _externalEditorDisplayedFileName is { } file)
                RefreshExternalEditorToolButtons(_externalEditorDisplayedImageId,file);
        }
        catch(Exception ex){PcasaDialog.Show(this,ex.Message,"KI-Bildbearbeitung",MessageBoxButton.OK,MessageBoxImage.Error);}
    }

    private void AddAiTool(long id)
    {
        if(!AiEnabled())return;
        var button=new Button{Width=64,Height=43,Padding=new Thickness(2),HorizontalAlignment=HorizontalAlignment.Center,
            Content=new TextBlock{Text="✦",FontSize=26},ToolTip=UiLanguage.T("KI-Bildbearbeitung")};
        button.Click+=(_,_)=>_=StartAiAsync(id);
        var caption=new TextBlock{Text="KI",Width=76,Height=26,FontSize=10,TextAlignment=TextAlignment.Center,Margin=new Thickness(0,3,0,0)};
        caption.SetResourceReference(TextBlock.ForegroundProperty,"PcasaTextBrush");
        var card=new StackPanel{Width=80,Margin=new Thickness(1,1,1,2)};
        card.Children.Add(button);card.Children.Add(caption);ExternalEditorToolsList.Children.Add(card);
    }

    private async Task StartAiAsync(long imageId)
    {
        if(_aiBusy||!_viewerOpen||_viewerImageInfo is not { } visible||visible.Id!=imageId||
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
        bool discardTemporary=false;
        Window? progressWindow=null;
        using var cancel = new CancellationTokenSource();
        bool finished=false;
        try
        {
            if(await HasUnfinishedImageEditAsync(imageId))
                throw new InvalidOperationException("Für dieses Bild ist ein Speicherauftrag noch nicht abgeschlossen.");
            var settings=AiSettings.Load();
            if(!settings.AnyEnabled)return;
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
                    var bytes=PhotoExport.ReadJpeg(original,0,true,token,95);
                    using(SourceFileLocks.Enter(original,token))
                        if(WriteHash(original)!=originalHash)throw new IOException("Ausgangsbild wurde während der Vorbereitung verändert.");
                    request=request with {Input=new(bytes,"image/jpeg")};
                }
                snapshot=new ExternalEditSnapshot(workId,original,"",originalHash,
                    selected.Generated?0:info.Length,selected.Generated?DateTime.UtcNow:info.LastWriteTimeUtc,
                    DateTime.UtcNow,[]){GeneratedImage=selected.Generated};
                token.ThrowIfCancellationRequested();
                AiUsageLedger.Reserve(new(workId,DateTimeOffset.Now,request.Provider,request.Model,request.Prompt,
                    selected.PromptTitle,selected.Generated,provider.RequestReserveUsd,"submitted"),provider.MonthlyLimitUsd);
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
                catch
                {
                    try{AiUsageLedger.Finish(workId,"unknown",null);}catch(Exception ex){PCasaDiagnostics.Write("AI.Usage",ex);}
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
            temporary=Path.Combine(AiSettings.Profile,"AiResult-"+workId.ToString("N")+"."+AiImageClient.Extension(result.MimeType));
            await Task.Run(()=>File.WriteAllBytes(temporary,result.Bytes));
            string proposed=AiFileName.Suggest(selected.Generated?null:original,request.Model,selected.PromptTitle,
                AiImageClient.Extension(result.MimeType),DateTime.Today);
            var review=new AiResultWindow(temporary,original,proposed,selected.Generated,request.Prompt,
                selected.PromptTitle,request.Provider,library){Owner=this};
            if(review.ShowDialog()!=true||review.Target is not { } target){discardTemporary=true;return;}
            if(review.Decision==ExternalEditDecision.Save && (_pendingEditImageIds.Contains(imageId)||
                _externalEditReview?.ImageId==imageId||(_photoEditSession?.ImageId==imageId&&_photoEditSession.AppliedSteps.Count>0)||
                await HasUnfinishedImageEditAsync(imageId)))
                throw new InvalidOperationException("Für das Ausgangsbild läuft bereits eine andere Bearbeitung.");
            var saveKey="external:commit:"+workId.ToString("N");
            var stamp=new FileInfo(temporary);
            var claimed=await Task.Run(()=>ExternalEditTransaction.ClaimIndependentResult(snapshot,temporary,stamp.Length,stamp.LastWriteTimeUtc,saveKey));
            var claimedInfo=new FileInfo(claimed.BackupPath);
            var recipe=new ExternalCommitRecipe(imageId,claimed,review.Decision,claimed.BackupPath,
                claimedInfo.Length,claimedInfo.LastWriteTimeUtc,[],StagedPath:claimed.BackupPath,
                ChosenTarget:target,IndependentWorkspace:true,AiModel:request.Model,AiPrompt:request.Prompt);
            Task accepted;
            try
            {
                accepted=await _scheduler.AdmitDurableRecipeAsync(saveKey,ExternalCommitType,
                    JsonSerializer.Serialize(recipe),SchedulerPriority.ManualAction);
            }
            catch
            {
                var journal=DurablePackageJournal.OpenExisting(_database);
                if(!journal.Pending().Any(row=>row.Key==saveKey)&&journal.CompletedPayload(saveKey) is null)
                    ExternalEditTransaction.CleanupAcceptedResult(claimed);
                throw;
            }
            // From here on the durable external recipe owns the exact bytes.
            discardTemporary=true;
            _taskManagerWindow?.RequestRefresh();
            await accepted;
            if(review.Decision==ExternalEditDecision.Save&&_viewerOpen&&_viewerImageInfo?.Id==imageId)
                ShowViewerImage(keepCurrentAsPlaceholder:true);
        }
        catch(OperationCanceledException){if(!_shutdownStarted)StatusText.Text="KI-Auftrag abgebrochen; API-Kosten können entstanden sein.";}
        catch(Exception ex)
        {
            if(!_shutdownStarted)
            {
                var message=ex.Message;
                if(!discardTemporary&&temporary is not null&&File.Exists(temporary))
                    message+="\n\nKI-Ergebnis lokal erhalten: "+temporary;
                PcasaDialog.Show(this,message,"KI-Bildbearbeitung",MessageBoxButton.OK,MessageBoxImage.Error);
            }
        }
        finally
        {
            finished=true;progressWindow?.Close();
            if(discardTemporary&&temporary is not null)try{File.Delete(temporary);}catch(IOException){}
            _aiBusy=false;
        }
    }
    private sealed class InlineAiProgress(Action<AiPhase> report):IProgress<AiPhase>
    {public void Report(AiPhase value)=>report(value);}
}
