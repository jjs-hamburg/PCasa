using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PCasa.App.Data;
using PCasa.App.Services;
using PCasa.App.Services.Ai;

namespace PCasa.App;

public partial class MainWindow
{
    // One session owns the gallery selection, the selected prompt, and the
    // immutable inputs. Each result gets its own existing durable save identity.
    private async Task StartGalleryAiAsync(long[] imageIds)
    {
        if(imageIds.Length==0||_aiBusy||_viewerOpen||!AiEnabled()||WorkspaceExternalActive(this)||
            ExternalOwnedByOtherWorkspace||RejectFaceFileOperation("AI"))return;
        _aiBusy=true;
        var batchId=Guid.NewGuid();
        var key="ai:request:"+batchId.ToString("N");
        var directory=Path.Combine(AiSettings.Profile,"AiReview",batchId.ToString("N"));
        var reviews=new List<ExternalEditReview>();
        Window? progressWindow=null;
        using var cancel=new CancellationTokenSource();
        bool finished=false,bulkAdmissionPending=false;
        try
        {
            var images=await Task.Run(()=>
            {
                var repository=new ImageViewerRepository(_database);
                return imageIds.Distinct().Select(id=>repository.Get(id)
                    ??throw new IOException("Ausgewähltes Bild ist nicht mehr im Katalog.")).ToArray();
            });
            var paths=images.Select(i=>Path.GetFullPath(i.LocalPath)).ToArray();
            if(paths.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=paths.Length||paths.Any(VideoFormats.IsVideo))
                throw new InvalidOperationException("Bitte unterschiedliche Fotodateien auswählen.");
            foreach(var image in images)
                if(await HasUnfinishedImageEditAsync(image.Id))
                    throw new InvalidOperationException("Für dieses Bild ist ein Speicherauftrag noch nicht abgeschlossen: "+image.FileName);
            var settings=AiSettings.Load();
            if(!settings.AnyEnabled){if(settings.Enabled)AiOptions_Click(this,new RoutedEventArgs());return;}
            var client=new AiImageClient(AiHttp);
            var selector=new AiPromptWindow(settings,AiPromptLibrary.Load(AiSettings.LibraryPath),client,paths){Owner=this};
            if(selector.ShowDialog()!=true||selector.Selection is not { } selected)return;
            var withReferences=await SelectAiReferencesAsync(selected,paths);
            if(withReferences is null||_shutdownStarted)return;
            selected=withReferences;
            var template=selected.Request;
            var references=selected.ReferencePaths??[];
            if(paths.Intersect(references,StringComparer.OrdinalIgnoreCase).Any())
                throw new InvalidOperationException("Zielbilder dürfen nicht gleichzeitig Referenzbilder sein.");
            AiSeriesPlan.ValidateSelection(selected.Mode,template.Provider,template.Model,paths.Length,references.Length,enforceLimit:false);
            var apiKey=settings.For(template.Provider).ReadKey();
            var progressText=new TextBlock{Text="Warte auf Taskmanager …",TextWrapping=TextWrapping.Wrap};
            var progress=new ProgressBar{Minimum=0,Maximum=paths.Length,Height=9,Margin=new Thickness(0,8,0,8)};
            var cancelButton=new Button{Content="Abbrechen",HorizontalAlignment=HorizontalAlignment.Right};
            cancelButton.Click+=(_,_)=>{cancel.Cancel();cancelButton.IsEnabled=false;};
            var panel=new StackPanel{Margin=new Thickness(12)};
            panel.Children.Add(progressText);panel.Children.Add(progress);panel.Children.Add(cancelButton);
            progressWindow=new Window{Title="KI – "+template.Model,Width=440,SizeToContent=SizeToContent.Height,Owner=this,
                WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false,Content=panel};
            progressWindow.SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
            progressWindow.SetResourceReference(ForegroundProperty,"PcasaTextBrush");
            progressWindow.Closing+=(_,e)=>{if(!finished){e.Cancel=true;cancel.Cancel();cancelButton.IsEnabled=false;}};
            progressWindow.Show();IsEnabled=false;
            int runCount=paths.Length;
            void Phase(int index,string phase)
            {
                _scheduler.ReportProgress(key,phase,index,runCount,index<runCount?paths[index]:null);
                if(!Dispatcher.HasShutdownStarted)_=Dispatcher.BeginInvoke(new Action(()=>
                {progress.Maximum=runCount;progress.Value=index;progressText.Text=$"{Math.Min(index+1,runCount)}/{runCount} · {phase}";}));
            }
            Exception? processingError=null;
            bool declined=false,paidRequestAttempted=false;
            var spool=Path.Combine(directory,"preflight");
            try
            {
                await _scheduler.EnqueueAsync(key,SchedulerPriority.ManualAction,async token=>
                {
                    Directory.CreateDirectory(directory);
                    // Preflight freezes the actual upload bytes before any
                    // paid request. Individual mode spools to disk instead of
                    // holding an arbitrarily large gallery selection in RAM.
                    (ExternalEditSnapshot Snapshot,AiImageInput Input)[]? prepared=null;
                    var individual=new List<(ExternalEditSnapshot Snapshot,string Path,string Mime)>();
                    AiImageInput[] refs=[];
                    AiImageInput[] inputs=[];
                    string? reason=null;
                    Phase(0,"Bilddaten und Anbieterlimits werden geprüft …");
                    if(selected.Mode!=AiProcessingMode.Individual)
                    {
                        int max=AiSeriesPlan.MaxImages(template.Provider,template.Model);
                        int provisional=Math.Min(paths.Length,Math.Max(0,max-references.Length));
                        int minimum=selected.Mode==AiProcessingMode.Series?2:1;
                        if(provisional<minimum)
                            throw new AiRequestLimitException($"Anbieterlimit: {max} Eingabebilder einschließlich {references.Length} Referenzen. Keine gültige Zielbildauswahl möglich.");
                        if(provisional<paths.Length)reason=$"Anbieterlimit: {max} Eingabebilder einschließlich Referenzen.";
                        prepared=paths.Take(provisional).Select(path=>PrepareAiSource(path,Guid.NewGuid(),token)).ToArray();
                        inputs=prepared.Select(p=>p.Input).ToArray();
                        refs=references.Select(path=>PrepareAiSource(path,Guid.NewGuid(),token).Input).ToArray();
                        var fit=AiSeriesPlan.FitPrefix(template,selected.Mode,inputs,refs);
                        runCount=fit.Count;reason=fit.Reason??reason;
                        inputs=inputs.Take(runCount).ToArray();
                    }
                    else
                    {
                        Directory.CreateDirectory(spool);
                        for(int i=0;i<paths.Length;i++)
                        {
                            token.ThrowIfCancellationRequested();
                            var source=PrepareAiSource(paths[i],Guid.NewGuid(),token);
                            try{AiSeriesPlan.ValidateRequest(template with {Input=source.Input});}
                            catch(AiRequestLimitException ex){runCount=i;reason=ex.Message;break;}
                            var file=Path.Combine(spool,i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                            File.WriteAllBytes(file,source.Input.Bytes);
                            individual.Add((source.Snapshot,file,source.Input.MimeType));
                        }
                    }
                    if(runCount==0)throw new AiRequestLimitException(reason??"Keine gültige Bildauswahl möglich.");
                    if(runCount<paths.Length)
                    {
                        token.ThrowIfCancellationRequested();
                        var answer=await Dispatcher.InvokeAsync(()=>PcasaDialog.Show(progressWindow!,
                            $"{reason}\n\nVon den {paths.Length} ausgewählten Bildern müssen die letzten {paths.Length-runCount} Bilder weggelassen werden.\nMöchten Sie die ersten {runCount} Bilder verarbeiten?",
                            "KI-Mehrfachverarbeitung",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No,
                            new Dictionary<MessageBoxResult,string>{[MessageBoxResult.Yes]="Verarbeiten",[MessageBoxResult.No]="Abbrechen"}));
                        if(answer!=MessageBoxResult.Yes){declined=true;return;}
                    }
                    for(int i=0;i<runCount;i++)
                    {
                        token.ThrowIfCancellationRequested();
                        Phase(i,"Bild wird vorbereitet …");
                        var source=prepared is null?(Snapshot:individual[i].Snapshot,Input:new AiImageInput(File.ReadAllBytes(individual[i].Path),individual[i].Mime)):prepared[i];
                        var request=prepared is null?template with {Input=source.Input}:
                            AiSeriesPlan.ForTarget(template,selected.Mode,inputs,i,refs);
                        int current=i;
                        var result=await client.ExecuteAsync(request,apiKey,new InlineAiProgress(phase=>
                        {
                            if(phase==AiPhase.Sending)paidRequestAttempted=true;
                            Phase(current,phase switch
                        {
                            AiPhase.Sending=>"Anfrage wird übertragen …",
                            AiPhase.Processing=>"KI verarbeitet das Zielbild …",
                            _=>"Ergebnis wird empfangen …"
                        });}),token).ConfigureAwait(false);
                        // Persist paid result before processing the next one.
                        var folder=Path.Combine(directory,source.Snapshot.Id.ToString("N"));
                        Directory.CreateDirectory(folder);
                        var output=Path.Combine(folder,"result."+AiImageClient.Extension(result.MimeType));
                        var before=Path.Combine(folder,"before."+AiImageClient.Extension(source.Input.MimeType));
                        File.WriteAllBytes(output,result.Bytes);
                        File.WriteAllBytes(before,source.Input.Bytes);
                        var stamp=new FileInfo(output);
                        reviews.Add(new ExternalEditReview(source.Snapshot with {BackupPath=output,BeforeSnapshotPath=before},
                            images[i].Id,template.Model,false)
                        {
                            Ai=new AiReviewInfo(selected,result.Usage is JsonElement usage?AiPricing.FromUsage(template.Provider,template.Model,usage):null),
                            ResultPath=output,ResultSize=stamp.Length,ResultWriteUtc=stamp.LastWriteTimeUtc,Ready=true
                        });
                        // Carry a common color/style anchor forward in addition
                        // to the user-provided prompt. The first target's edited
                        // result substitutes its original as series context;
                        // target identities and request count remain unchanged.
                        if(i==0&&prepared is not null&&inputs.Length>1)
                        {
                            var anchor=new AiImageInput(result.Bytes,result.MimeType);
                            var candidate=inputs.ToArray();candidate[0]=anchor;
                            try
                            {
                                AiSeriesPlan.ValidateRequest(AiSeriesPlan.ForTarget(template,selected.Mode,candidate,1,refs));
                                inputs=candidate;
                            }
                            catch(ArgumentException){} // the unchanged source context remains valid
                        }
                        Phase(i+1,"Ergebnis lokal gespeichert");
                    }
                },cancellationToken:cancel.Token,workKind:SchedulerWorkKind.ExternalStaging,
                    sessionWrite:true,sessionTitle:"KI – "+template.Model,sessionPath:paths[0],sessionTotal:paths.Length);
            }
            catch(Exception ex){processingError=ex;}
            finally{TryDeleteAiDirectory(spool);finished=true;progressWindow.Close();progressWindow=null;IsEnabled=true;}
            if(declined){TryDeleteAiDirectory(directory);return;}
            if(_shutdownStarted)return;
            if(processingError is not null)
                PcasaDialog.Show(this,$"Verarbeitung beendet: {processingError.Message}\n{reviews.Count}/{runCount} Ergebnisse vorhanden."+(paidRequestAttempted?" API-Kosten können entstanden sein.":" Keine kostenpflichtige Bildanfrage gestartet."),
                    "KI-Bildbearbeitung",MessageBoxButton.OK,MessageBoxImage.Warning);
            // Do not discard already-paid results after a cancellation or later
            // error. The user can individually approve or reject each one.
            var protectedPaths=paths.Concat(references).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int admitted=0,discarded=0;
            ExternalEditDecision? bulkDecision=null;
            RawOutputTarget[]? bulkPlan=null;
            int bulkStart=0;
            for(int index=0;index<reviews.Count;index++)
            {
                var review=reviews[index];
                if(_shutdownStarted)break;
                while(true)
                {
                    var remaining=reviews.Skip(index).ToArray();
                    var choice=bulkDecision is { } all?new AiReviewChoice(all,false):
                        await ReviewGalleryAiResultAsync(review,index+1,reviews.Count,remaining.All(CanSaveAiOriginal));
                    if(choice is null)goto ReviewEnded;
                    var decision=choice.Decision;
                    if(decision==ExternalEditDecision.Cancel)
                    {TryDeleteAiDirectory(review.Snapshot.DirectoryPath);discarded++;break;}
                    if(choice.All)
                    {
                        if(decision==ExternalEditDecision.SaveCopy)
                        {
                            var desired=remaining.Select(r=>SuggestedAiCopyTarget(r,Path.GetExtension(r.ResultPath!))).ToArray();
                            bulkPlan=await ChooseSaveTargetsAsync(desired,protectedPaths,nextCopyName:AiFileName.NextAvailable);
                            if(bulkPlan is null||bulkPlan.Length!=remaining.Length)continue;
                        }
                        else if(remaining.Any(r=>ExternalEditTransaction.FormatDiffers(r.Snapshot.OriginalPath,r.ResultPath!))&&
                            !ConfirmAiFormatConversion())continue;
                        bulkStart=index;bulkDecision=decision;
                        // A close request may run only after the remaining
                        // confirmed decisions have been handed to the journal.
                        bulkAdmissionPending=true;_cropSavePending=true;
                    }
                    var source=review.ResultPath!;
                    string? target=review.Snapshot.OriginalPath;
                    string? existingHash=null;
                    if(decision==ExternalEditDecision.SaveCopy)
                    {
                        RawOutputTarget copy;
                        if(bulkDecision is not null)copy=bulkPlan![index-bulkStart];
                        else
                        {
                            target=ChooseAiCopyTarget(review,Path.GetExtension(source));
                            if(target is null)continue;
                            var plan=await ChooseSaveTargetsAsync([target],protectedPaths,nextCopyName:AiFileName.NextAvailable);
                            if(plan is null||plan.Length!=1)continue;
                            copy=plan[0];
                        }
                        target=copy.Target;existingHash=copy.ExistingHash;
                        if(protectedPaths.Contains(target))throw new IOException("KI-Kopieziel kollidiert mit einem geschützten Bild: "+target);
                    }
                    else if(bulkDecision is null&&ExternalEditTransaction.FormatDiffers(review.Snapshot.OriginalPath,source)&&
                        !ConfirmAiFormatConversion())continue;
                    var recipe=new ExternalCommitRecipe(review.ImageId,review.Snapshot,decision,source,
                        review.ResultSize,review.ResultWriteUtc,[],StagedPath:source,ChosenTarget:target,ExistingTargetHash:existingHash,
                        AiModel:template.Model,AiPrompt:template.Prompt,AiPromptTitle:selected.PromptTitle);
                    var saveKey="external:commit:"+review.Snapshot.Id.ToString("N");
                    _cropSavePending=true;
                    try
                    {
                        await AdmitGalleryAiSaveAsync(recipe,saveKey);
                        protectedPaths.Add(target!);admitted++;
                    }
                    finally
                    {
                        if(!bulkAdmissionPending){_cropSavePending=false;ReplayCloseAfterEditAdmission();}
                    }
                    break;
                }
            }
            ReviewEnded:
            if(Directory.Exists(directory)&&!Directory.EnumerateFileSystemEntries(directory).Any())Directory.Delete(directory);
            var cost=reviews.All(r=>r.Ai?.Cost is not null)?$"Verbrauch ca. {reviews.Sum(r=>r.Ai!.Cost!.Value):F5} USD":"Verbrauch nicht vollständig ermittelbar";
            StatusText.Text=$"KI · {admitted} Speicheraufträge übergeben, {discarded} verworfen · {cost}";
            if(Directory.Exists(directory))
                PcasaDialog.Show(this,"Noch nicht entschiedene KI-Ergebnisse bleiben lokal erhalten:\n"+directory,"KI-Bildbearbeitung",MessageBoxButton.OK,MessageBoxImage.Information);
        }
        catch(Exception ex)
        {
            if(!_shutdownStarted)PcasaDialog.Show(this,ex.Message+(Directory.Exists(directory)?"\nKI-Ergebnisse lokal erhalten: "+directory:""),
                "KI-Bildbearbeitung",MessageBoxButton.OK,MessageBoxImage.Error);
        }
        finally
        {
            finished=true;progressWindow?.Close();
            IsEnabled=true;_aiBusy=false;
            if(bulkAdmissionPending){_cropSavePending=false;ReplayCloseAfterEditAdmission();}
        }
    }

    private async Task AdmitGalleryAiSaveAsync(ExternalCommitRecipe recipe,string key)
    {
        var accepted=await ClaimAndAdmitExternalResultAsync(recipe,key,true);
        bool ownsPending=ExternalSaveBlocksImage(recipe.Decision,recipe.ImageId,recipe.ImageId)&&
            _pendingEditImageIds.Add(recipe.ImageId);
        // Admission, not NAS publication, is the ownership boundary. The
        // existing recipe publishes each result, catalog delta and thumbnail.
        _=ObserveGalleryAiSaveAsync(accepted,key,recipe.ImageId,ownsPending);
        await Task.Run(()=>TryDeleteAiDirectory(recipe.Snapshot.DirectoryPath));
        _taskManagerWindow?.RequestRefresh();
    }

    private async Task ObserveGalleryAiSaveAsync(Task completion,string key,long imageId,bool ownsPendingImage)
    {
        try{await completion;}
        catch(OperationCanceledException){} // journal retains unresolved writes
        catch(Exception ex){PCasaDiagnostics.Write("AI.SeriesSave."+key,ex);}
        finally
        {
            if(ownsPendingImage)_pendingEditImageIds.Remove(imageId);
            if(!_shutdownStarted&&!Dispatcher.HasShutdownStarted)
            {
                _taskManagerWindow?.RequestRefresh();
                if(_viewerOpen)UpdateEditControls();
            }
        }
    }

    private sealed record AiReviewChoice(ExternalEditDecision Decision,bool All);
    private static bool CanSaveAiOriginal(ExternalEditReview review)
        => !ExternalEditTransaction.RequiresNewFile(review.Snapshot.OriginalPath,review.ResultPath!);
    private bool ConfirmAiFormatConversion()
        => PcasaDialog.Show(this,"Das Ergebnis wird in das ursprüngliche Dateiformat umgewandelt. Transparenz, Farbtiefe oder Qualität können verloren gehen. Fortfahren?",
            "KI-Bildbearbeitung",MessageBoxButton.YesNo,MessageBoxImage.Warning)==MessageBoxResult.Yes;

    private async Task<AiReviewChoice?> ReviewGalleryAiResultAsync(ExternalEditReview review,int index,int count,bool canSaveAll)
    {
        var images=await Task.Run(()=>
        {
            System.Windows.Media.Imaging.BitmapSource Load(string path)
            {
                var (w,h)=EditableImageFormats.Dimensions(path);
                return PhotoViewerImageLoader.Load(new PhotoViewerImageInfo(review.ImageId,path,Path.GetFileName(path),w,h),1400,CancellationToken.None);
            }
            return (Before:Load(review.Snapshot.BeforePath),After:Load(review.ResultPath!));
        });
        var dialog=new Window{Title=$"KI – {index}/{count} – {Path.GetFileName(review.Snapshot.OriginalPath)}",
            Owner=this,WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false,
            Width=Math.Min(1100,SystemParameters.WorkArea.Width-40),Height=Math.Min(720,SystemParameters.WorkArea.Height-50)};
        dialog.SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        dialog.SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var layout=new DockPanel{Margin=new Thickness(12)};
        var buttons=new WrapPanel{HorizontalAlignment=HorizontalAlignment.Right};
        AiReviewChoice? decision=null;
        void Add(string title,ExternalEditDecision? choice,bool enabled=true,bool all=false)
        {
            var button=new Button{Content=UiLanguage.T(title),Margin=new Thickness(4),Padding=new Thickness(10,4,10,4),IsEnabled=enabled};
            button.Click+=(_,_)=>{decision=choice is { } value?new AiReviewChoice(value,all):null;dialog.Close();};buttons.Children.Add(button);
        }
        Add("Speichern",ExternalEditDecision.Save,CanSaveAiOriginal(review));
        Add("Als Kopie speichern",ExternalEditDecision.SaveCopy);
        Add("Alles speichern",ExternalEditDecision.Save,canSaveAll,true);
        Add("Alles als Kopie speichern",ExternalEditDecision.SaveCopy,true,true);
        Add("Nicht speichern",ExternalEditDecision.Cancel);
        Add("Rest lokal behalten",null);
        DockPanel.SetDock(buttons,Dock.Bottom);layout.Children.Add(buttons);
        var columns=new Grid();
        for(int i=0;i<2;i++)columns.ColumnDefinitions.Add(new ColumnDefinition());
        void AddPreview(int column,string caption,ImageSource bitmap)
        {
            var cell=new DockPanel{Margin=new Thickness(4)};
            var label=new TextBlock{Text=UiLanguage.T(caption),Margin=new Thickness(0,0,0,5)};
            DockPanel.SetDock(label,Dock.Top);cell.Children.Add(label);
            cell.Children.Add(new Image{Source=bitmap,Stretch=Stretch.Uniform});
            Grid.SetColumn(cell,column);columns.Children.Add(cell);
        }
        AddPreview(0,"Vorher",images.Before);AddPreview(1,"Nachher",images.After);
        layout.Children.Add(columns);dialog.Content=layout;dialog.ShowDialog();
        return decision;
    }
}
