using System.Windows;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.IO;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private DispatcherTimer? _cardDavTimer;
    private readonly CancellationTokenSource _cardDavLifetime=new();
    private readonly SemaphoreSlim _contactSyncGate;
    // All callers and continuations of the contact coordinator run on the
    // Dispatcher. A manual waiter inherits priority through the gate.
    private int _workspaceForegroundContactWaiters;
    private int _foregroundContactWaiters {get=>_workspaceHost._workspaceForegroundContactWaiters;set=>_workspaceHost._workspaceForegroundContactWaiters=value;}
    private string? _workspaceGatedContactCommitKey;
    private string? _gatedContactCommitKey {get=>_workspaceHost._workspaceGatedContactCommitKey;set=>_workspaceHost._workspaceGatedContactCommitKey=value;}
    private async Task EnterContactGateAsync(bool foreground,CancellationToken token)
    {
        if(!foreground){await _contactSyncGate.WaitAsync(token);return;}
        _foregroundContactWaiters++;
        try
        {
            if(_gatedContactCommitKey is { } key)_scheduler.ExpediteQueuedCatalogWork(key);
            await _contactSyncGate.WaitAsync(token);
        }
        finally{_foregroundContactWaiters--;}
    }
    private DateTime _nextCardDavSync=DateTime.MinValue;
    private bool _cardDavPolling;
    private PersonContactPanel? _contactPanel;
    private long? _contactPanelId;
    private void StartCardDavSchedule()
    {
        if (!IsWorkspaceHost) { _workspaceHost.StartCardDavSchedule(); return; }
        if(_cardDavTimer is not null||_shutdownStarted)return;
        _cardDavTimer=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromSeconds(10)};
        _cardDavTimer.Tick+=async (_,_)=>await PollCardDavAsync();
        _cardDavTimer.Start();
    }
    private void StopCardDavSchedule()
    {
        _cardDavTimer?.Stop();_cardDavLifetime.Cancel();
    }
    private void ResetCardDavSchedule()=>_workspaceHost._nextCardDavSync=DateTime.MinValue;
    private async Task PollCardDavAsync()
    {
        if(_cardDavPolling||_shutdownStarted||DateTime.UtcNow<_nextCardDavSync)return;
        _cardDavPolling=true;
        try
        {
            var settings=CardDavSettings.Load();
            if(settings is null||settings.SyncMinutes==0){_nextCardDavSync=DateTime.UtcNow.AddSeconds(10);return;}
            _nextCardDavSync=DateTime.UtcNow.AddMinutes(settings.SyncMinutes);
            // An interval is a server poll, not a read of the UI cache.
            await SyncCardDavAsync(settings,true,_cardDavLifetime.Token);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("CardDAV.Sync",new InvalidOperationException(ex.GetType().Name));}
        finally{_cardDavPolling=false;}
    }
    private async Task<bool> CommitContactAsync(long id,PersonContactStore.State state,PersonRegister.Details original,
        (string Given,string Family)? rename,SchedulerPriority priority,CancellationToken token,bool ownsGate=false)
    {
        bool committed=false,finished=false;
        var key="person:contact:"+Guid.NewGuid().ToString("N");
        if(ownsGate)
        {
            _gatedContactCommitKey=key;
            if(_foregroundContactWaiters>0)priority=SchedulerPriority.ManualAction;
        }
        try
        {
            Task Write(CancellationToken t)
            {
                token.ThrowIfCancellationRequested();
                t.ThrowIfCancellationRequested();
                // A yield requested just after SQLite committed must not
                // repeat a successful transaction against its old revision.
                if(!finished)
                {
                    var store=new PersonContactStore(_database,recordFaceRegions:true);
                    committed=store.Write(id,state,original,rename,t);
                    if(committed)FaceDecisionCommitter.ActivateRegionWrites(_scheduler,store.RegionWrites);
                    finished=true;
                }
                return Task.CompletedTask;
            }
            if(priority==SchedulerPriority.ManualAction)
            {
                var completion=await _scheduler.AdmitSessionWriteAsync(key,Write,title:"CardDAV",total:1);
                await completion;
            }
            else await _scheduler.EnqueueAsync(key,priority,Write,cancellationToken:token);
        }
        finally{if(ownsGate&&_gatedContactCommitKey==key)_gatedContactCommitKey=null;}
        if(committed&&rename is not null&&!_shutdownStarted)
            _=Dispatcher.BeginInvoke(new Action(()=>{if(!_shutdownStarted)StartPendingTagDrain();}),DispatcherPriority.Background);
        return committed;
    }
    private sealed record LegacyTitlePhoto(bool Checked,ContactValue? Photo);

    private LegacyTitlePhoto ReadLegacyTitlePhoto(long id,bool explicitOnly,CancellationToken token)
    {
        var register=new PersonRegister(_database);
        var portrait=explicitOnly?register.ReadSelectedPortrait(id,token):register.ReadPortrait(id,token);
        if(portrait is null)return new(true,null);
        using var reader=new FacePreviewReader(_database);
        // Do not open an original on the NAS while holding the contact
        // coordinator gate. The existing local gallery/crop is the source
        // for the previously displayed title image.
        var bitmap=reader.LoadLocalPortrait(portrait,token);
        // A missing local portrait remains eligible for a later sync after
        // an explicit recognition or a visible portrait read fills the cache.
        // CardDAV must not initiate face processing or read NAS originals.
        if(bitmap is null)return new(false,null);
        double scale=Math.Min(1,512d/Math.Max(bitmap.PixelWidth,bitmap.PixelHeight));
        BitmapSource reduced=scale<1?new TransformedBitmap(bitmap,new ScaleTransform(scale,scale)):bitmap;
        var encoder=new JpegBitmapEncoder{QualityLevel=90};
        encoder.Frames.Add(BitmapFrame.Create(reduced));
        using var stream=new MemoryStream();encoder.Save(stream);
        return new(true,ContactPhoto.Create(stream.ToArray()));
    }

    private static (string Given,string Family) RemoteName(CardDavVCard card)
        =>card.NameParts??PersonName.PartsForTag(card.DisplayName);
    private async Task SyncCardDavAsync(CardDavSettings settings,bool force,CancellationToken token,long? onlyPerson=null,bool refreshView=true,bool background=false,bool firstReadOnly=false)
    {
        if(_shutdownStarted||CardDavSettings.Load()?.SourceKey!=settings.SourceKey)return;
        if(onlyPerson is null)
        {
            // A whole-address-book poll must not monopolize the contact
            // gate while successive background scheduler writes are pending.
            // Keep each merge/upload/commit serialized, but yield the gate
            // between contacts so a manual request can enter.
            var linked=await Task.Run(()=>new PersonContactStore(_database).Linked(settings.SourceKey,token),token);
            if(linked.Count==0)return;
            await CardDavSourceCache.ReadAsync(settings,force,token);
            PCasaDiagnostics.WriteMessage("CardDAV.Sync",$"Polling {linked.Count} linked contacts.");
            foreach(var (personId,_) in linked.OrderByDescending(x=>x.Id==CurrentPersonViewId))
            {
                token.ThrowIfCancellationRequested();
                if(_shutdownStarted||CardDavSettings.Load()?.SourceKey!=settings.SourceKey)break;
                await SyncCardDavAsync(settings,false,token,personId,refreshView,background:true);
            }
            return;
        }
        await EnterContactGateAsync(!background,token);
        bool changed=false;bool renamed=false;bool followUpLegacyPhoto=false;
        try
        {
            var store=new PersonContactStore(_database);
            var links=await Task.Run(()=>store.Linked(settings.SourceKey,token).Where(x=>onlyPerson is null||x.Id==onlyPerson).ToArray(),token);
            if(links.Length==0)return;
            // Revalidate the shared cache under the contact gate. A manual
            // PUT may have invalidated the poll's snapshot between contacts.
            var snapshot=await CardDavSourceCache.ReadAsync(settings,force,token);
            var entries=snapshot.Entries.ToDictionary(x=>x.Identity,StringComparer.Ordinal);
            if(!force&&!background&&links.Any(link=>!entries.ContainsKey(link.ExternalId)))
            {
                snapshot=await CardDavSourceCache.ReadAsync(settings,true,token);
                entries=snapshot.Entries.ToDictionary(x=>x.Identity,StringComparer.Ordinal);
            }
            foreach(var (id,externalId) in links)
            {
                token.ThrowIfCancellationRequested();
                if(_shutdownStarted||CardDavSettings.Load()?.SourceKey!=settings.SourceKey)break;
                if(!entries.TryGetValue(externalId,out var entry)){PCasaDiagnostics.WriteMessage("CardDAV.Sync","Linked contact not in snapshot.");continue;}
                // Do not refresh a contact the user is currently editing.
                if(_contactPanelId==id&&_contactPanel?.Dirty==true)continue;
                try
                {
                    var pair=await Task.Run(()=>(Details:new PersonRegister(_database).Read(id,token,includeTagCount:false),State:store.Read(id,token)),token);
                    var details=pair.Details;var state=pair.State;
                    if(_contactPanelId==id&&_contactPanel?.Dirty==true)continue;
                    if(details is null||!details.Links.Contains(new PersonRegister.Link("carddav",settings.SourceKey,externalId)))continue;
                    bool changedSource=state.Source!=settings.SourceKey||state.ExternalId!=externalId;
                    bool initial=changedSource||state.ReadVersion==0&&state.Remote.Count==0;
                    if(changedSource)
                    {
                        // An old linked contact's address/phone data must
                        // never be uploaded into a different contact.
                        var personal=state.Values.Where(x=>x.Key=="BDAY"||x.Key=="PHOTO"&&ContactPhoto.Read(x.Value.FirstOrDefault()) is not null||ContactProfile.LocalOnlyGroups.Contains(x.Key))
                            .ToDictionary(x=>x.Key,x=>x.Value,StringComparer.Ordinal);
                        state=state with {Values=personal,Remote=new(),CardConflicts=Array.Empty<string>(),
                            CardCandidates=new(),LocalName="",RemoteName="",CardNameCandidate="",KeepDistinctNames=false};
                    }
                    bool firstVerifiedRead=initial||state.ReadVersion==0;
                    if(firstReadOnly&&!firstVerifiedRead)continue;
                    var remote=entry.Card.ContactFields();
                    if(remote.Count==0&&state.Remote.Keys.Any(k=>k!="PHOTO")){PCasaDiagnostics.WriteMessage("CardDAV.Sync","Empty readable contact snapshot; retained previous fields.");continue;}
                    bool legacyChecked=state.LegacyPhotoChecked;
                    bool importedLegacy=false;
                    var localValues=state.Values;
                    if(!legacyChecked)
                    {
                        // A prior PHOTO receipt or local edit is authoritative.
                        // With a populated remote PHOTO, consider only a
                        // deliberately selected legacy portrait; ordinary
                        // auto-portraits must not produce spurious conflicts.
                        if(ContactProfile.Get(state.Values,"PHOTO").Length>0||
                            ContactProfile.Get(state.Remote,"PHOTO").Length>0||
                            state.CardConflicts.Contains("PHOTO"))
                            legacyChecked=true;
                        else
                        {
                            bool remoteHasPhoto=ContactProfile.Get(remote,"PHOTO").Length>0;
                            var legacy=await Task.Run(()=>ReadLegacyTitlePhoto(id,remoteHasPhoto,token),token);
                            legacyChecked=legacy.Checked;
                            if(legacy.Photo is not null)
                            {
                                localValues=new Dictionary<string,ContactValue[]>(state.Values,StringComparer.Ordinal)
                                    {["PHOTO"]=new[]{legacy.Photo}};
                                importedLegacy=true;
                            }
                        }
                    }
                    var merge=ContactProfile.Merge(localValues,state.Remote,remote,initial);
                    var conflicts=merge.Conflicts.ToList();
                    var remoteParts=RemoteName(entry.Card);var remoteName=PersonName.Compose(remoteParts.Given,remoteParts.Family);
                    var localParts=PersonName.PartsForTag(details.Tag,details.GivenName,details.FamilyName);
                    string localName=details.Tag;
                    string localBase=initial?localName:state.LocalName;
                    string remoteBase=initial?remoteName:state.RemoteName;
                    bool keepDistinct=!initial&&state.KeepDistinctNames;
                    (string Given,string Family)? rename=null;bool uploadName=false;
                    if(initial&&remoteName.Length>0&&localName!=remoteName)
                    {
                        conflicts.Add("N");remoteBase="";localBase="";
                    }
                    if(keepDistinct)
                    {
                        if(ContactProfile.SeparateNamesNeedReview(localName,remoteName,localBase,remoteBase))
                            conflicts.Add("N");
                        else if(localName==remoteName)keepDistinct=false;
                    }
                    else if(!initial&&remoteName.Length>0)
                    {
                        bool localChanged=localName!=localBase,remoteChanged=remoteName!=remoteBase;
                        if(localChanged&&remoteChanged&&localName!=remoteName)conflicts.Add("N");
                        else if(remoteChanged&&!localChanged)
                        {
                            if(!PersonName.Consistent(details.Tag,details.GivenName,details.FamilyName)&&
                                (!string.IsNullOrEmpty(details.GivenName)||!string.IsNullOrEmpty(details.FamilyName)))conflicts.Add("N");
                            else
                            {
                                var owner=await Task.Run(()=>new FacePersonOperations(_database).FindRegistered(remoteName),token);
                                if(owner is not null&&owner!=id)conflicts.Add("N");
                                else rename=remoteParts;
                            }
                        }
                        else if(localChanged&&!remoteChanged)uploadName=true;
                    }
                    // Capture the real server state, and retain the old
                    // baseline for any group with a concurrent edit conflict.
                    var finalRemote=remote;var actualRemoteName=remoteName;
                    bool uploaded=false;
                    // First import is read-only. Never use an uninitialized local profile to modify the server.
                    // Keep unresolved groups out of uploads until the user
                    // has explicitly chosen a side.
                    foreach(var key in state.CardConflicts.Where(k=>k!="N"))
                    {
                        if(!ContactProfile.Equal(ContactProfile.Get(state.Values,key),ContactProfile.Get(remote,key)))
                        {
                            if(!conflicts.Contains(key))conflicts.Add(key);
                            merge.Upload.Remove(key);
                            var held=ContactProfile.Get(state.Values,key);
                            if(held.Length==0)merge.Local.Remove(key);else merge.Local[key]=held;
                        }
                    }
                    if(state.CardConflicts.Contains("N")&&localName!=remoteName)
                    {
                        if(!conflicts.Contains("N"))conflicts.Add("N");
                        uploadName=false;rename=null;
                    }
                    if(_contactPanelId==id&&_contactPanel?.Dirty==true)continue;
                    if(CardDavSettings.Load()?.SourceKey!=settings.SourceKey)break;
                    if(!firstVerifiedRead&&(merge.Upload.Count>0||uploadName))
                    {
                        // The ETag obtained with this exact contact protects
                        // other edits. Never issue an unconditional PUT.
                        try
                        {
                            var payload=entry.Card.ApplyContactFields(merge.Upload,uploadName?localParts.Given:null,uploadName?localParts.Family:null);
                            using var client=settings.Connect();
                            var original=entry.Contact;
                            if(string.IsNullOrWhiteSpace(original.ETag)||original.ETag.StartsWith("W/",StringComparison.OrdinalIgnoreCase))
                            {
                                original=await client.GetAsync(original.Uri,token);
                                var fresh=CardDavVCard.Parse(original.VCard);
                                var freshName=RemoteName(fresh);
                                if(CardDavSourceCache.Identity(original,fresh)!=externalId||!ContactProfile.Equal(remote,fresh.ContactFields())||
                                    PersonName.Compose(freshName.Given,freshName.Family)!=remoteName){CardDavSourceCache.Invalidate();throw new CardDavClient.ConflictException();}
                                payload=fresh.ApplyContactFields(merge.Upload,uploadName?localParts.Given:null,uploadName?localParts.Family:null);
                            }
                            var updated=await client.UpdateAsync(original,payload,token);
                            var result=CardDavVCard.Parse(updated.VCard);
                            if(CardDavSourceCache.Identity(updated,result)!=externalId)throw new InvalidOperationException("Contact identity changed.");
                            finalRemote=result.ContactFields();
                            // A successful HTTP status does not prove that the
                            // server accepted the requested phone/mail type.
                            // Keep the desired local field and actual server
                            // candidate as a conflict rather than reverting it.
                            foreach(var key in merge.Upload.Keys.Where(k=>k is "TEL" or "EMAIL" or "ADR"))
                                if(!ContactProfile.SameClassifications(merge.Upload[key],ContactProfile.Get(finalRemote,key)))
                                {
                                    if(!conflicts.Contains(key))conflicts.Add(key);
                                    PCasaDiagnostics.WriteMessage("CardDAV.TypeVerification","Server did not retain requested classification: "+key);
                                }
                            if(merge.Upload.TryGetValue("PHOTO",out var desiredPhoto)&&
                                !ContactProfile.Equal(desiredPhoto,ContactProfile.Get(finalRemote,"PHOTO")))
                            {
                                if(!conflicts.Contains("PHOTO"))conflicts.Add("PHOTO");
                                PCasaDiagnostics.WriteMessage("CardDAV.PhotoVerification","Server did not retain the requested contact photo.");
                            }
                            var n=RemoteName(result);actualRemoteName=PersonName.Compose(n.Given,n.Family);
                            if(uploadName&&actualRemoteName!=localName&&!conflicts.Contains("N"))conflicts.Add("N");
                            uploaded=true;CardDavSourceCache.Invalidate();
                        }
                        catch(OperationCanceledException){throw;}
                        catch(Exception ex)
                        {
                            // Persist the local desired values with their old
                            // baseline, so a failed upload remains retryable.
                            PCasaDiagnostics.Write("CardDAV.Upload",new InvalidOperationException(ex.GetType().Name));
                        }
                    }
                    var baseline=new Dictionary<string,ContactValue[]>(finalRemote,StringComparer.Ordinal);
                    var values=new Dictionary<string,ContactValue[]>(merge.Local,StringComparer.Ordinal);
                    if(ContactProfile.Scalar(values,"DEATHDATE").Length==0&&entry.Card.DeathDate is string death)
                        ContactProfile.SetScalar(values,"DEATHDATE",death);
                    foreach(var key in ContactProfile.Groups)
                    {
                        if(conflicts.Contains(key)||(!uploaded&&merge.Upload.ContainsKey(key)))
                        {
                            var old=initial?ContactProfile.Get(remote,key):ContactProfile.Get(state.Remote,key);
                            // On first link keep an empty baseline for a
                            // conflict so it remains unresolved next pass.
                            if(initial&&conflicts.Contains(key))old=Array.Empty<ContactValue>();
                            if(old.Length==0)baseline.Remove(key);else baseline[key]=old;
                        }
                        else if(uploaded&&merge.Upload.ContainsKey(key))
                        {
                            var actual=ContactProfile.Get(finalRemote,key);
                            if(actual.Length==0)values.Remove(key);else values[key]=actual;
                        }
                    }
                    if(!conflicts.Contains("N"))
                    {
                        if(rename is not null)localBase=remoteName;
                        else if(!uploadName||uploaded)localBase=localName;
                        if(!uploadName||uploaded)remoteBase=actualRemoteName;
                    }
                    var next=state with {Source=settings.SourceKey,ExternalId=externalId,ReadVersion=1,LegacyPhotoChecked=legacyChecked,Values=values,Remote=baseline,
                        LocalName=localBase,RemoteName=remoteBase,KeepDistinctNames=keepDistinct,CardConflicts=conflicts.ToArray(),
                        CardCandidates=finalRemote,CardNameCandidate=actualRemoteName};
                    if(rename is null&&state.Source==next.Source&&state.ExternalId==next.ExternalId&&state.ReadVersion==next.ReadVersion&&
                        state.LocalName==next.LocalName&&state.RemoteName==next.RemoteName&&state.CardNameCandidate==next.CardNameCandidate&&
                        state.KeepDistinctNames==next.KeepDistinctNames&&state.LegacyPhotoChecked==next.LegacyPhotoChecked&&
                        state.CardConflicts.SequenceEqual(next.CardConflicts)&&ContactProfile.Equal(state.Values,next.Values)&&
                        ContactProfile.Equal(state.Remote,next.Remote)&&ContactProfile.Equal(state.CardCandidates,next.CardCandidates))continue;
                    if(!uploaded&&_contactPanelId==id&&_contactPanel?.Dirty==true)continue;
                    // Only a changed contact reaches this short transaction.
                    // Give its catalog commit interactive admission without
                    // holding a background write behind a multi-hour import.
                    if(await CommitContactAsync(id,next,details,rename,SchedulerPriority.ManualAction,token,ownsGate:true))
                    {
                        changed|=CurrentPersonViewId==id;renamed|=rename is not null;
                        followUpLegacyPhoto|=importedLegacy&&firstVerifiedRead;
                        PCasaDiagnostics.WriteMessage("CardDAV.Sync",$"Contact committed; upload={uploaded}; conflicts={conflicts.Count}.");
                    }
                    else PCasaDiagnostics.WriteMessage("CardDAV.Sync","Contact commit rejected by revision or identity fence.");
                }
                catch(OperationCanceledException){throw;}
                catch(Exception ex){PCasaDiagnostics.Write("CardDAV.ContactSync",new InvalidOperationException(ex is Microsoft.Data.Sqlite.SqliteException sql?"SQLite "+sql.SqliteErrorCode:ex.GetType().Name));}
            }
        }
        finally{_contactSyncGate.Release();}
        // Complete the read-only first import with the usual fenced merge.
        // The persisted marker prevents re-importing a deleted server photo.
        if(followUpLegacyPhoto&&!_shutdownStarted&&onlyPerson is long legacyId)
            await SyncCardDavAsync(settings,false,token,legacyId,refreshView:false,background:background);
        if(!_shutdownStarted&&renamed&&_peopleRegister is not null)await _peopleRegister.RefreshAsync();
        if(refreshView&&!_shutdownStarted&&changed&&PersonOverviewTab.IsChecked==true&&_contactPanel?.Dirty!=true)
        {
            // Invalidate the previous view revision, including its portrait,
            // rather than returning through the unchanged-ID/tab guard.
            _personViewLoad?.Cancel();
            await RefreshPersonViewAsync();
        }
    }
    // Once a valid remote snapshot is obtained, the local first import
    // belongs to the application, not the currently displayed view. Only
    // the network read has a deadline. The scheduler retains its own lifetime.
    private async Task HydrateContactAsync(CardDavSettings settings,long id)
    {
        try
        {
            await SyncCardDavAsync(settings,false,_cardDavLifetime.Token,id,refreshView:false,firstReadOnly:true);
            // After a verified local baseline, send pending local-only
            // values (including an existing PCasa title photo) immediately.
            // Never overwrite a nonempty conflicting remote PHOTO.
            await SyncCardDavAsync(settings,false,_cardDavLifetime.Token,id,refreshView:false);
        }
        catch(OperationCanceledException)when(_cardDavLifetime.IsCancellationRequested){}
        catch(Exception ex){PCasaDiagnostics.Write("CardDAV.FirstCommit",new InvalidOperationException(ex.GetType().Name));}
    }

    private async Task SyncCardDavAfterEditAsync(long id,bool refreshView=true)
    {
        if(_shutdownStarted)return;
        try
        {
            var settings=CardDavSettings.Load();
            if(settings is null)return;
            var token=_cardDavLifetime.Token;
            var before=await Task.Run(()=>new PersonContactStore(_database).Read(id,token),token);
            await SyncCardDavAsync(settings,true,token,id,refreshView:refreshView);
            var after=await Task.Run(()=>new PersonContactStore(_database).Read(id,token),token);
            // The first verified read must stay read-only. Complete the
            // pending local merge immediately, even when polling is off.
            if(after.ReadVersion>0&&(before.ReadVersion==0||before.Source!=after.Source||before.ExternalId!=after.ExternalId))
                await SyncCardDavAsync(settings,false,token,id,refreshView:refreshView);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("CardDAV.Sync",new InvalidOperationException(ex.GetType().Name));}
    }

    private static Dictionary<string,string> GenealogyValues(GedcomDocument.Person? person)
    {
        var result=new Dictionary<string,string>();
        if(person is null)return result;
        if(!string.IsNullOrWhiteSpace(person.Birth.Date))result["BDAY"]=ContactProfile.GenealogyDate(person.Birth.Date);
        if(!string.IsNullOrWhiteSpace(person.Death.Date))result["DEATHDATE"]=ContactProfile.GenealogyDate(person.Death.Date);

        return result;
    }

    private async Task<PersonContactStore.State> FillGenealogyFieldsAsync(PersonRegister.Details person,PersonContactStore.State state,
        Dictionary<string,string> genealogy,PersonRegister.Link? cardLink,CancellationToken token)
    {
        if(cardLink is not null&&(state.Source!=cardLink.SourceKey||state.ExternalId!=cardLink.ExternalId||state.ReadVersion==0))return state;
        var next=new Dictionary<string,ContactValue[]>(state.Values,StringComparer.Ordinal);
        foreach(var (key,value) in genealogy)
            if(ContactProfile.Scalar(next,key).Length==0&&!state.CardConflicts.Contains(key))ContactProfile.SetScalar(next,key,value);
        if(ContactProfile.Equal(next,state.Values))return state;
        if(await CommitContactAsync(person.Id,state with {Values=next},person,null,SchedulerPriority.ManualAction,token))
        {
            // Only a newly filled exact birthday can be sent to CardDAV.
            // Local genealogy expressions/death dates need no network sync.
            var birth=ContactProfile.Scalar(next,"BDAY");
            if(cardLink is not null&&ContactProfile.IsFullCalendarDate(birth)&&
                birth!=ContactProfile.Scalar(state.Values,"BDAY"))_=SyncCardDavAfterEditAsync(person.Id);
            return await Task.Run(()=>new PersonContactStore(_database).Read(person.Id,token),token);
        }
        return await Task.Run(()=>new PersonContactStore(_database).Read(person.Id,token),token);
    }

    private async Task SavePersonContactAsync(PersonRegister.Details person,PersonContactStore.State baseline,
        Dictionary<string,ContactValue[]> values,string given,string family,Dictionary<string,string> accepted,
        HashSet<string> resolved,CancellationToken token)
    {
        var editedPanel=_contactPanelId==person.Id?_contactPanel:null;
        await EnterContactGateAsync(true,token);
        try
        {
            var store=new PersonContactStore(_database);
            var pair=await Task.Run(()=>(State:store.Read(person.Id,token),
                Details:new PersonRegister(_database).Read(person.Id,token,includeTagCount:false)),token);
            var latest=pair.State;var current=pair.Details;
            if(current is null||!current.Links.SequenceEqual(person.Links)||
                latest.Source!=baseline.Source||latest.ExternalId!=baseline.ExternalId)
                throw new InvalidOperationException(UiLanguage.T("Personendaten wurden zwischenzeitlich geändert."));
            // Rebase the user's draft against the current local snapshot.
            // Unchanged fields follow the current data; overlapping edits
            // remain visible as conflicts, not as a rejected whole form.
            var rebased=ContactProfile.Merge(values,baseline.Values,latest.Values,false,localRebase:true);
            var conflicts=latest.CardConflicts.Concat(rebased.Conflicts).ToHashSet(StringComparer.Ordinal);
            var candidates=new Dictionary<string,ContactValue[]>(latest.CardCandidates,StringComparer.Ordinal);
            // Both names are part of the explicit decision. Reject a stale
            // choice rather than acknowledging a different pair of names.
            bool keepBoth=resolved.Remove("N:both");
            if(resolved.Contains("N")&&(current.Tag!=person.Tag||baseline.CardNameCandidate!=latest.CardNameCandidate))
                throw new InvalidOperationException(UiLanguage.T("Personendaten wurden zwischenzeitlich geändert."));
            // A choice made against an old conflict candidate is not an
            // authorization to overwrite a new remote value.
            foreach(var key in resolved.ToArray())
            {
                bool changed=key=="N"?baseline.CardNameCandidate!=latest.CardNameCandidate:
                    !ContactProfile.Equal(ContactProfile.Get(baseline.CardCandidates,key),ContactProfile.Get(latest.CardCandidates,key));
                if(changed){resolved.Remove(key);conflicts.Add(key);}
            }
            foreach(var key in rebased.Conflicts)
            {
                // The latest server receipt is the CardDAV side of the
                // conflict. Preserve a competing local edit as well by
                // rejecting an unrelated local-only collision, never
                // mislabeling it as a value read from the server.
                var v=ContactProfile.Get(latest.Values,key);
                if(ContactProfile.LocalOnlyGroups.Contains(key)||!ContactProfile.Equal(v,ContactProfile.Get(latest.CardCandidates,key)))
                    throw new InvalidOperationException(UiLanguage.T("Personendaten wurden zwischenzeitlich geändert.")+" "+key);
                if(v.Length==0)candidates.Remove(key);else candidates[key]=v;
                resolved.Remove(key);
            }
            var originalParts=PersonName.PartsForTag(person.Tag,person.GivenName,person.FamilyName);
            var currentParts=PersonName.PartsForTag(current.Tag,current.GivenName,current.FamilyName);
            if((given,family)==originalParts){(given,family)=currentParts;}
            else if(currentParts!=originalParts&&currentParts!=(given,family))
                throw new InvalidOperationException(UiLanguage.T("Namensangaben stimmen nicht überein."));
            var tag=PersonName.Compose(given,family);
            if(tag.Length==0)throw new InvalidOperationException(UiLanguage.T("Ungültiger Name."));
            var remote=new Dictionary<string,ContactValue[]>(latest.Remote,StringComparer.Ordinal);
            foreach(var key in resolved.Where(k=>k!="N"))
            {
                var actual=ContactProfile.Get(latest.CardCandidates,key);
                if(actual.Length==0)remote.Remove(key);else remote[key]=actual;
            }
            var receipts=new Dictionary<string,string>(latest.AcceptedGedcom,StringComparer.Ordinal);
            foreach(var key in baseline.AcceptedGedcom.Keys.Concat(accepted.Keys).Distinct())
            {
                if(baseline.AcceptedGedcom.GetValueOrDefault(key)==accepted.GetValueOrDefault(key))continue;
                if(accepted.TryGetValue(key,out var value))receipts[key]=value;else receipts.Remove(key);
            }
            var nameReceipt=resolved.Contains("N")
                ?ContactProfile.ResolveName(tag,latest.CardNameCandidate,keepBoth)
                :new ContactProfile.NameReceipt(latest.LocalName,latest.RemoteName,latest.KeepDistinctNames);
            var next=latest with {Values=rebased.Local,AcceptedGedcom=receipts,Remote=remote,CardCandidates=candidates,
                RemoteName=nameReceipt.RemoteName,LocalName=nameReceipt.LocalName,KeepDistinctNames=nameReceipt.KeepDistinctNames,
                CardConflicts=conflicts.Where(k=>!resolved.Contains(k)).ToArray()};
            (string Given,string Family)? rename=tag!=current.Tag||given!=current.GivenName||family!=(current.FamilyName??"")?(given,family):null;
            if(!await CommitContactAsync(person.Id,next,current,rename,SchedulerPriority.ManualAction,token,ownsGate:true))
                throw new InvalidOperationException(UiLanguage.T("Personendaten wurden zwischenzeitlich geändert."));
        }
        finally{_contactSyncGate.Release();}
        // Mark only the form whose draft was accepted. A navigation
        // during the write must not clear a different person's draft.
        editedPanel?.MarkSaved();
        await SyncCardDavAfterEditAsync(person.Id,refreshView:false);
        if(_peopleRegister is not null&&CurrentPersonViewId==person.Id)
        {
            await _peopleRegister.SelectRegisteredPersonAsync(person.Id);
            if(CurrentPersonViewId==person.Id)
            {
                _personViewLoad?.Cancel();
                await RefreshPersonViewAsync();
            }
        }
    }
}
