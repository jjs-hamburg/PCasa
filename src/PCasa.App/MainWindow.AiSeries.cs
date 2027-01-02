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
        using var cancel=new CancellationTokenSource();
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
            await AiProviderCatalog.RefreshAsync(AiSettings.Profile,cancel.Token);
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
            BeginCancelableManualOperation(key,"KI – "+template.Model,paths.Length,cancel.Cancel);
            int runCount=paths.Length;
            void Phase(int index,string phase)
            {
                _scheduler.ReportProgress(key,phase,index,runCount,index<runCount?paths[index]:null);
            }
            Exception? processingError=null;
            bool declined=false,paidRequestAttempted=false;
            var spool=Path.Combine(directory,"preflight");
            try
            {
                await _scheduler.EnqueueAsync(key,SchedulerPriority.ManualAction,async token=>
                {
                    Directory.CreateDirectory(directory);
                    // Spool immutable inputs once; only one bounded context is loaded at a time.
                    Directory.CreateDirectory(spool);
                    var individual=new List<(ExternalEditSnapshot Snapshot,string Path,string Mime)>();
                    var refs=references.Select(path=>PrepareAiSource(path,Guid.NewGuid(),token).Input).ToArray();
                    Phase(0,"Bilddaten und Anbieterlimits werden geprüft …");
                    string? rejectedSuffix=null;
                    for(int i=0;i<paths.Length;i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var source=PrepareAiSource(paths[i],Guid.NewGuid(),token);
                        try{AiSeriesPlan.ValidateRequest(template with {Input=source.Input});}
                        catch(AiRequestLimitException ex){rejectedSuffix=ex.Message;break;}
                        var file=Path.Combine(spool,i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        File.WriteAllBytes(file,source.Input.Bytes);
                        individual.Add((source.Snapshot,file,source.Input.MimeType));
                    }
                    if(individual.Count< (selected.Mode==AiProcessingMode.Series?2:1))
                        throw new AiRequestLimitException(rejectedSuffix??"Keine gültige Bildauswahl möglich.");
                    if(rejectedSuffix is not null)
                    {
                        var answer=await Dispatcher.InvokeAsync(()=>PcasaDialog.Show(this,
                            $"{rejectedSuffix}\nDie letzten {paths.Length-individual.Count} Bilder können nicht verarbeitet werden. Die ersten {individual.Count} Bilder verarbeiten?",
                            "KI-Mehrfachverarbeitung",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No));
                        if(answer!=MessageBoxResult.Yes){declined=true;return;}
                        runCount=individual.Count;
                    }
                    AiImageInput Read(int index)=>new(File.ReadAllBytes(individual[index].Path),individual[index].Mime);
                    int max=AiSeriesPlan.MaxImages(template.Provider,template.Model);
                    var groups=AiSeriesPlan.PlanRuns(template,selected.Mode,runCount,Read,refs,allowPrefix:true);
                    int possible=groups.Sum(g=>g.Count);
                    if(possible<runCount)
                    {
                        var answer=await Dispatcher.InvokeAsync(()=>PcasaDialog.Show(this,
                            $"Die letzten {runCount-possible} Bilder passen mit den erforderlichen Referenzen in keinen weiteren Run. Die ersten {possible} Bilder verarbeiten?",
                            "KI-Mehrfachverarbeitung",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No));
                        if(answer!=MessageBoxResult.Yes){declined=true;return;}
                        runCount=possible;
                    }
                    if(groups.Count>1)
                    {
                        var price=AiPricing.ImageOutputUsd(template.Provider,template.Model,template.Resolution,template.Quality);
                        var estimatedCharge=price is decimal p?$"Alle Runs: Bild-Ausgaben ca. {p*runCount:F5} USD; erster Run: ca. {p*groups[0].Count:F5} USD (jeweils + Eingaben/Text).":"Gesamtkosten nicht zuverlässig vorab ermittelbar.";
                        var answer=await Dispatcher.InvokeAsync(()=>PcasaDialog.Show(this,
                            $"Anbieterlimit: {max} Bilder einschließlich Referenzen.\n{runCount} Ziele in {groups.Count} Runs; bis zu drei bearbeitete Referenzen pro Folgerun.\n{estimatedCharge}\nNur die ersten {groups[0].Count} Bilder oder alle Runs verarbeiten?",
                            "KI-Mehrfachverarbeitung",MessageBoxButton.YesNoCancel,MessageBoxImage.Question,MessageBoxResult.Cancel,
                            new Dictionary<MessageBoxResult,string>{[MessageBoxResult.Yes]="Alle Runs",[MessageBoxResult.No]="Erster Run",[MessageBoxResult.Cancel]="Abbrechen"}));
                        if(answer==MessageBoxResult.Cancel){declined=true;return;}
                        if(answer==MessageBoxResult.No){groups.RemoveRange(1,groups.Count-1);runCount=groups[0].Count;}
                    }
                    for(int run=0;run<groups.Count;run++)
                    {
                    var group=groups[run];
                    var previous=run==0?(Start:0,Count:0):groups[run-1];
                    var anchors=run==0?Array.Empty<AiImageInput>():
                        AiSeriesPlan.ReferenceIndices(previous.Count,AiSeriesPlan.ReferenceCount(previous.Count,max,refs.Length)).Select(j=>
                        {
                            var file=reviews[previous.Start+j].ResultPath!;
                            return new AiImageInput(File.ReadAllBytes(file),Path.GetExtension(file).ToLowerInvariant() switch {".png"=>"image/png",".webp"=>"image/webp",_=>"image/jpeg"});
                        }).ToArray();
                    var runRefs=refs.Concat(anchors).ToArray();
                    var inputs=selected.Mode==AiProcessingMode.Individual?Array.Empty<AiImageInput>():
                        Enumerable.Range(group.Start,group.Count).Select(Read).ToArray();
                    var modeForRun=selected.Mode==AiProcessingMode.Series&&group.Start>0?AiProcessingMode.References:selected.Mode;
                    // Output bytes are only known after the previous run. Refit
                    // before sending anything, never retry a paid request.
                    if(run>0&&selected.Mode!=AiProcessingMode.Individual)
                    {
                        var actualFit=AiSeriesPlan.FitPrefix(template,modeForRun,inputs,runRefs);
                        if(actualFit.Count==0)throw new AiRequestLimitException(actualFit.Reason??"Referenzbilder überschreiten das Anbieterlimit.");
                        if(actualFit.Count<group.Count)
                        {
                            groups.Insert(run+1,(group.Start+actualFit.Count,group.Count-actualFit.Count));
                            group=(group.Start,actualFit.Count);groups[run]=group;
                            inputs=inputs.Take(group.Count).ToArray();
                        }
                    }
                    for(int i=group.Start;i<group.Start+group.Count;i++)
                    {
                        token.ThrowIfCancellationRequested();
                        Phase(i,"Bild wird vorbereitet …");
                        var source=(Snapshot:individual[i].Snapshot,Input:Read(i));
                        var request=selected.Mode==AiProcessingMode.Individual?template with {Input=source.Input}:
                            AiSeriesPlan.ForTarget(template,modeForRun,inputs,i-group.Start,runRefs);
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
                        if(i==group.Start&&inputs.Length>1)
                        {
                            var anchor=new AiImageInput(result.Bytes,result.MimeType);
                            var candidate=inputs.ToArray();candidate[0]=anchor;
                            try
                            {
                                AiSeriesPlan.ValidateRequest(AiSeriesPlan.ForTarget(template,modeForRun,candidate,1,runRefs));
                                inputs=candidate;
                            }
                            catch(ArgumentException){} // the unchanged source context remains valid
                        }
                        Phase(i+1,"Ergebnis lokal gespeichert");
                    }
                    }
                },cancellationToken:cancel.Token,workKind:SchedulerWorkKind.ExternalStaging,
                    sessionWrite:true,sessionTitle:"KI – "+template.Model,sessionPath:paths[0],sessionTotal:paths.Length);
            }
            catch(Exception ex){processingError=ex;}
            finally{TryDeleteAiDirectory(spool);EndVisibleManualOperation(key);}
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
            AiSaveFormat? seriesFormat=null;
            bool saveStopped=false,conversionConfirmed=false,unsupportedConfirmed=false;
            bool outputCopyConfirmed=false;
            for(int index=0;index<reviews.Count;index++)
            {
                var review=reviews[index];
                if(_shutdownStarted||saveStopped)break;
                while(true)
                {
                    var remaining=reviews.Skip(index).ToArray();
                    var choice=bulkDecision is { } all?new AiReviewChoice(all,false):
                        await ReviewGalleryAiResultAsync(review,index+1,reviews.Count,remaining.All(CanSaveAiOriginal));
                    if(choice is null)goto ReviewEnded;
                    var decision=choice.Decision;
                    if(decision==ExternalEditDecision.Cancel)
                    {TryDeleteAiDirectory(review.Snapshot.DirectoryPath);discarded++;break;}
                    // Resolve format once for the review series; a differing AI format
                    // cannot replace an original under a different extension.
                    if(seriesFormat is null)
                    {
                        seriesFormat=ChooseAiSaveFormat(settings.SaveFormat,reviews);
                        if(seriesFormat is null)continue;
                    }
                    var affected=choice.All?remaining:new[]{review};
                    if(seriesFormat==AiSaveFormat.Source)
                    {
                        if(!unsupportedConfirmed&&affected.Any(r=>!r.Snapshot.GeneratedImage&&ExternalEditTransaction.RequiresNewFile(r.Snapshot.OriginalPath,r.ResultPath!)))
                        {
                            if(!ConfirmAiUnsupportedSourceFormat())continue;
                            unsupportedConfirmed=true;
                        }
                        if(!conversionConfirmed&&affected.Any(r=>CanUseAiSourceFormat(r)&&ExternalEditTransaction.FormatDiffers(r.Snapshot.OriginalPath,r.ResultPath!)))
                        {
                            if(!ConfirmAiFormatConversion())continue;
                            conversionConfirmed=true;
                        }
                    }
                    if(decision==ExternalEditDecision.Save&&seriesFormat==AiSaveFormat.Output&&affected.Any(r=>ExternalEditTransaction.FormatDiffers(r.Snapshot.OriginalPath,r.ResultPath!)))
                    {
                        if(!outputCopyConfirmed&&!ConfirmAiOutputCopy())continue;
                        outputCopyConfirmed=true;decision=ExternalEditDecision.SaveCopy;
                    }
                    if(choice.All)
                    {
                        if(decision==ExternalEditDecision.SaveCopy)
                        {
                            var desired=remaining.Select(r=>SuggestedAiCopyTarget(r,AiSaveExtension(r,seriesFormat.Value))).ToArray();
                            bulkPlan=await ChooseSaveTargetsAsync(desired,protectedPaths,nextCopyName:AiFileName.NextAvailable);
                            if(bulkPlan is null||bulkPlan.Length!=remaining.Length)continue;
                        }
                        bulkStart=index;bulkDecision=decision;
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
                            target=ChooseAiCopyTarget(review,AiSaveExtension(review,seriesFormat.Value));
                            if(target is null)continue;
                            var plan=await ChooseSaveTargetsAsync([target],protectedPaths,nextCopyName:AiFileName.NextAvailable);
                            if(plan is null||plan.Length!=1)continue;
                            copy=plan[0];
                        }
                        target=copy.Target;existingHash=copy.ExistingHash;
                        if(protectedPaths.Contains(target))throw new IOException("KI-Kopieziel kollidiert mit einem geschützten Bild: "+target);
                    }
                    var recipe=new ExternalCommitRecipe(review.ImageId,review.Snapshot,decision,source,
                        review.ResultSize,review.ResultWriteUtc,[],StagedPath:source,ChosenTarget:target,ExistingTargetHash:existingHash,
                        AiModel:template.Model,AiPrompt:template.Prompt,AiPromptTitle:selected.PromptTitle,
                        AiSourceFormatCopy:decision==ExternalEditDecision.SaveCopy&&seriesFormat==AiSaveFormat.Source&&CanUseAiSourceFormat(review),
                        AiSeriesIndex:bulkDecision is null?0:index-bulkStart,AiSeriesCount:bulkDecision is null?0:reviews.Count-bulkStart);
                    var saveKey="external:commit:"+review.Snapshot.Id.ToString("N");
                    _cropSavePending=true;
                    bool releaseAdmission=true;
                    try
                    {
                        if(bulkDecision is not null)
                        {
                            BeginCancelableManualOperation(saveKey,"KI-Ergebnisse speichern",reviews.Count-bulkStart,()=>saveStopped=true);
                            try
                            {
                                // Only the current confirmed atomic write is admitted.
                                // Cancelling leaves all remaining paid review files intact.
                                await AdmitGalleryAiSaveAsync(recipe,saveKey,waitForCompletion:true,
                                    onAdmitted:()=>{releaseAdmission=false;_cropSavePending=false;ReplayCloseAfterEditAdmission();});
                            }
                            finally{EndVisibleManualOperation(saveKey);}
                        }
                        else await AdmitGalleryAiSaveAsync(recipe,saveKey);
                        protectedPaths.Add(target!);admitted++;
                    }
                    finally
                    {
                        if(releaseAdmission){_cropSavePending=false;ReplayCloseAfterEditAdmission();}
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
            EndVisibleManualOperation(key);
            _aiBusy=false;
        }
    }

    private async Task AdmitGalleryAiSaveAsync(ExternalCommitRecipe recipe,string key,bool waitForCompletion=false,Action? onAdmitted=null)
    {
        var accepted=await ClaimAndAdmitExternalResultAsync(recipe,key,true);
        bool ownsPending=ExternalSaveBlocksImage(recipe.Decision,recipe.ImageId,recipe.ImageId)&&
            _pendingEditImageIds.Add(recipe.ImageId);
        if(ownsPending)_viewerOriginalCache.Invalidate(recipe.ImageId);
        // Admission, not NAS publication, is the ownership boundary. The
        // existing recipe publishes each result, catalog delta and thumbnail.
        if(waitForCompletion)
        {
            // The journal now owns the accepted bytes. Unblock viewer and
            // close/navigation immediately; only the next admission waits.
            onAdmitted?.Invoke();
            try{await accepted;await Task.Run(()=>TryDeleteAiDirectory(recipe.Snapshot.DirectoryPath));}
            finally{await ObserveGalleryAiSaveAsync(accepted,key,recipe.ImageId,ownsPending);}
        }
        else
        {
            _=ObserveGalleryAiSaveAsync(accepted,key,recipe.ImageId,ownsPending);
            await Task.Run(()=>TryDeleteAiDirectory(recipe.Snapshot.DirectoryPath));
        }
        _taskManagerWindow?.RequestRefresh();
    }

    private async Task ObserveGalleryAiSaveAsync(Task completion,string key,long imageId,bool ownsPendingImage)
    {
        try{await completion;}
        catch(OperationCanceledException){} // journal retains unresolved writes
        catch(Exception ex){PCasaDiagnostics.Write("AI.SeriesSave."+key,ex);}
        finally
        {
            if(ownsPendingImage)
            {
                _pendingEditImageIds.Remove(imageId);
                _viewerOriginalCache.Invalidate(imageId);
            }
            if(!_shutdownStarted&&!Dispatcher.HasShutdownStarted)
            {
                _taskManagerWindow?.RequestRefresh();
                if(ownsPendingImage && IsCurrentViewerImage(imageId) &&
                    _photoEditSession?.ImageId != imageId)
                    ShowViewerImage(keepCurrentAsPlaceholder:true, forceOriginalReload:true);
                if(_viewerOpen)UpdateEditControls();
            }
        }
    }

    private sealed record AiReviewChoice(ExternalEditDecision Decision,bool All);
    private static bool CanSaveAiOriginal(ExternalEditReview review)
        => EditableImageFormats.Supports(review.Snapshot.OriginalPath)&&!ExternalEditTransaction.RequiresNewFile(review.Snapshot.OriginalPath,review.ResultPath!);
    private static bool CanUseAiSourceFormat(ExternalEditReview review)=>
        !review.Snapshot.GeneratedImage&&EditableImageFormats.Supports(review.Snapshot.OriginalPath)&&
        !ExternalEditTransaction.RequiresNewFile(review.Snapshot.OriginalPath,review.ResultPath!);
    private static string AiSaveExtension(ExternalEditReview review,AiSaveFormat format,string? resultPath=null)=>
        format==AiSaveFormat.Source&&CanUseAiSourceFormat(review)?
            Path.GetExtension(review.Snapshot.OriginalPath):Path.GetExtension(resultPath??review.ResultPath!);
    private AiSaveFormat? ChooseAiSaveFormat(AiSaveFormat format,IReadOnlyList<ExternalEditReview> reviews)
    {
        if(format!=AiSaveFormat.Ask)return format;
        if(!reviews.Any(r=>!r.Snapshot.GeneratedImage&&ExternalEditTransaction.FormatDiffers(r.Snapshot.OriginalPath,r.ResultPath!)))return AiSaveFormat.Output;
        var answer=PcasaDialog.Show(this,"In welchem Format sollen die KI-Ergebnisse gespeichert werden?",
            "KI-Bildbearbeitung",MessageBoxButton.YesNoCancel,MessageBoxImage.Question,MessageBoxResult.Cancel,
            new Dictionary<MessageBoxResult,string>{[MessageBoxResult.Yes]="Quellformat",[MessageBoxResult.No]="KI-Ausgabeformat",[MessageBoxResult.Cancel]="Abbrechen"});
        return answer==MessageBoxResult.Yes?AiSaveFormat.Source:answer==MessageBoxResult.No?AiSaveFormat.Output:null;
    }
    private bool ConfirmAiUnsupportedSourceFormat()=>PcasaDialog.Show(this,
        "Mindestens ein Quellformat kann nicht ohne Datenverlust geschrieben werden (z. B. RAW oder PSD). Betroffene Ergebnisse im KI-Ausgabeformat als Kopie speichern?",
        "KI-Bildbearbeitung",MessageBoxButton.YesNo,MessageBoxImage.Warning)==MessageBoxResult.Yes;
    private bool ConfirmAiOutputCopy()=>PcasaDialog.Show(this,
        "Das KI-Ausgabeformat unterscheidet sich vom Original. Als neue Datei speichern und das Original unverändert lassen?",
        "KI-Bildbearbeitung",MessageBoxButton.YesNo,MessageBoxImage.Question)==MessageBoxResult.Yes;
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
