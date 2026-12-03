using System.Windows;
using System.Windows.Threading;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private DispatcherTimer? _cardDavTimer;
    private readonly CancellationTokenSource _cardDavLifetime=new();
    private readonly SemaphoreSlim _contactSyncGate=new(1,1);
    private DateTime _nextCardDavSync=DateTime.MinValue;
    private bool _cardDavPolling;
    private PersonContactPanel? _contactPanel;
    private long? _contactPanelId;
    private void StartCardDavSchedule()
    {
        if(_cardDavTimer is not null||_shutdownStarted)return;
        _cardDavTimer=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromSeconds(10)};
        _cardDavTimer.Tick+=async (_,_)=>await PollCardDavAsync();
        _cardDavTimer.Start();
    }
    private void StopCardDavSchedule()
    {
        _cardDavTimer?.Stop();_cardDavLifetime.Cancel();
    }
    private void ResetCardDavSchedule()=>_nextCardDavSync=DateTime.MinValue;
    private async Task PollCardDavAsync()
    {
        if(_cardDavPolling||_shutdownStarted||DateTime.UtcNow<_nextCardDavSync)return;
        _cardDavPolling=true;
        try
        {
            var settings=CardDavSettings.Load();
            if(settings is null||settings.SyncMinutes==0){_nextCardDavSync=DateTime.UtcNow.AddSeconds(10);return;}
            _nextCardDavSync=DateTime.UtcNow.AddMinutes(settings.SyncMinutes);
            await SyncCardDavAsync(settings,false,_cardDavLifetime.Token);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("CardDAV.Sync",new InvalidOperationException(ex.GetType().Name));}
        finally{_cardDavPolling=false;}
    }
    private async Task<bool> CommitContactAsync(long id,PersonContactStore.State state,PersonRegister.Details original,
        (string Given,string Family)? rename,SchedulerPriority priority,CancellationToken token)
    {
        bool committed=false;
        await _scheduler.EnqueueAsync("person:contact:"+Guid.NewGuid().ToString("N"),priority,t=>
        {
            t.ThrowIfCancellationRequested();
            committed=new PersonContactStore(_database).Write(id,state,original,rename,t);
            return Task.CompletedTask;
        },cancellationToken:token);
        if(committed&&rename is not null&&!_shutdownStarted)
            _=Dispatcher.BeginInvoke(new Action(()=>{if(!_shutdownStarted)StartPendingTagDrain();}),DispatcherPriority.Background);
        return committed;
    }
    private static (string Given,string Family) RemoteName(CardDavVCard card)
        =>card.NameParts??PersonName.PartsForTag(card.DisplayName);
    private async Task SyncCardDavAsync(CardDavSettings settings,bool force,CancellationToken token,long? onlyPerson=null,bool refreshView=true,bool background=false)
    {
        if(_shutdownStarted)return;
        if(onlyPerson is null)
        {
            // A whole-address-book poll must not monopolize the contact
            // gate while successive background scheduler writes are pending.
            // Keep each merge/upload/commit serialized, but yield the gate
            // between contacts so a manual request can enter.
            var linked=await Task.Run(()=>new PersonContactStore(_database).Linked(settings.SourceKey,token),token);
            foreach(var (personId,_) in linked.OrderByDescending(x=>x.Id==CurrentPersonViewId))
            {
                token.ThrowIfCancellationRequested();
                if(_shutdownStarted||CardDavSettings.Load()?.SourceKey!=settings.SourceKey)break;
                await SyncCardDavAsync(settings,force,token,personId,refreshView,background:true);
                force=false;
            }
            return;
        }
        await _contactSyncGate.WaitAsync(token);
        bool changed=false;bool renamed=false;
        try
        {
            var store=new PersonContactStore(_database);
            var links=await Task.Run(()=>store.Linked(settings.SourceKey,token).Where(x=>onlyPerson is null||x.Id==onlyPerson).ToArray(),token);
            if(links.Length==0)return;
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
                    if(details is null||!details.Links.Contains(new PersonRegister.Link("carddav",settings.SourceKey,externalId)))continue;
                    bool initial=state.Source!=settings.SourceKey||state.ExternalId!=externalId||state.ReadVersion==0&&state.Remote.Count==0;
                    bool firstVerifiedRead=initial||state.ReadVersion==0;
                    var remote=entry.Card.ContactFields();
                    if(remote.Count==0&&state.Remote.Count>0){PCasaDiagnostics.WriteMessage("CardDAV.Sync","Empty readable contact snapshot; retained previous fields.");continue;}
                    var merge=ContactProfile.Merge(state.Values,state.Remote,remote,initial);
                    var conflicts=merge.Conflicts.ToList();
                    var remoteParts=RemoteName(entry.Card);var remoteName=PersonName.Compose(remoteParts.Given,remoteParts.Family);
                    var localParts=PersonName.PartsForTag(details.Tag,details.GivenName,details.FamilyName);
                    string localName=details.Tag;
                    string localBase=initial?localName:state.LocalName;
                    string remoteBase=initial?remoteName:state.RemoteName;
                    (string Given,string Family)? rename=null;bool uploadName=false;
                    if(initial&&remoteName.Length>0&&localName!=remoteName)
                    {
                        conflicts.Add("N");remoteBase="";localBase="";
                    }
                    if(!initial&&remoteName.Length>0)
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
                            var n=RemoteName(result);actualRemoteName=PersonName.Compose(n.Given,n.Family);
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
                    var next=state with {Source=settings.SourceKey,ExternalId=externalId,ReadVersion=1,Values=values,Remote=baseline,
                        LocalName=localBase,RemoteName=remoteBase,CardConflicts=conflicts.ToArray(),
                        CardCandidates=finalRemote,CardNameCandidate=actualRemoteName};
                    if(rename is null&&state.Source==next.Source&&state.ExternalId==next.ExternalId&&state.ReadVersion==next.ReadVersion&&
                        state.LocalName==next.LocalName&&state.RemoteName==next.RemoteName&&state.CardNameCandidate==next.CardNameCandidate&&
                        state.CardConflicts.SequenceEqual(next.CardConflicts)&&ContactProfile.Equal(state.Values,next.Values)&&
                        ContactProfile.Equal(state.Remote,next.Remote)&&ContactProfile.Equal(state.CardCandidates,next.CardCandidates))continue;
                    if(await CommitContactAsync(id,next,details,rename,background?SchedulerPriority.Background:SchedulerPriority.ManualAction,token))
                    {changed|=CurrentPersonViewId==id;renamed|=rename is not null;}
                    else PCasaDiagnostics.WriteMessage("CardDAV.Sync","Contact commit rejected by revision or identity fence.");
                }
                catch(OperationCanceledException){throw;}
                catch(Exception ex){PCasaDiagnostics.Write("CardDAV.ContactSync",new InvalidOperationException(ex is Microsoft.Data.Sqlite.SqliteException sql?"SQLite "+sql.SqliteErrorCode:ex.GetType().Name));}
            }
        }
        finally{_contactSyncGate.Release();}
        if(!_shutdownStarted&&renamed&&_peopleRegister is not null)await _peopleRegister.RefreshAsync();
        if(refreshView&&!_shutdownStarted&&changed&&PersonOverviewTab.IsChecked==true&&_contactPanel?.Dirty!=true)
            await RefreshPersonViewAsync();
    }
    private async Task SyncCardDavAfterEditAsync(long id)
    {
        if(_shutdownStarted)return;
        try
        {
            var settings=CardDavSettings.Load();
            if(settings is not null)await SyncCardDavAsync(settings,true,_cardDavLifetime.Token,id);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("CardDAV.Sync",new InvalidOperationException(ex.GetType().Name));}
    }

    private static Dictionary<string,string> GenealogyValues(GedcomDocument.Person? person)
    {
        var result=new Dictionary<string,string>();
        if(person is null)return result;
        if(ContactProfile.ExactGedcomDate(person.Birth.Date) is string birth)result["BDAY"]=birth;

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
            // A linked contact must also get the explicit missing value.
            if(cardLink is not null)_=SyncCardDavAfterEditAsync(person.Id);
            return await Task.Run(()=>new PersonContactStore(_database).Read(person.Id,token),token);
        }
        return await Task.Run(()=>new PersonContactStore(_database).Read(person.Id,token),token);
    }

    private async Task SavePersonContactAsync(PersonRegister.Details person,PersonContactStore.State baseline,
        Dictionary<string,ContactValue[]> values,string given,string family,Dictionary<string,string> accepted,
        HashSet<string> resolved,CancellationToken token)
    {
        await _contactSyncGate.WaitAsync(token);
        try
        {
            var store=new PersonContactStore(_database);
            var latest=await Task.Run(()=>store.Read(person.Id,token),token);
            if(latest.Revision!=baseline.Revision)throw new InvalidOperationException(UiLanguage.T("Personendaten wurden zwischenzeitlich geändert."));
            var tag=PersonName.Compose(given,family);
            if(tag.Length==0)throw new InvalidOperationException(UiLanguage.T("Ungültiger Name."));
            var remote=new Dictionary<string,ContactValue[]>(latest.Remote,StringComparer.Ordinal);
            foreach(var key in resolved.Where(k=>k!="N"))
            {
                var actual=ContactProfile.Get(latest.CardCandidates,key);
                if(actual.Length==0)remote.Remove(key);else remote[key]=actual;
            }
            var next=latest with {Values=values,AcceptedGedcom=accepted,Remote=remote,
                RemoteName=resolved.Contains("N")?latest.CardNameCandidate:latest.RemoteName,
                LocalName=resolved.Contains("N")&&tag==latest.CardNameCandidate?tag:latest.LocalName,
                CardConflicts=latest.CardConflicts.Where(k=>!resolved.Contains(k)).ToArray()};
            var parts=PersonName.PartsForTag(person.Tag,person.GivenName,person.FamilyName);
            (string Given,string Family)? rename=tag!=person.Tag||given!=person.GivenName||family!=(person.FamilyName??"")?(given,family):null;
            if(!await CommitContactAsync(person.Id,next,person,rename,SchedulerPriority.ManualAction,token))
                throw new InvalidOperationException(UiLanguage.T("Personendaten wurden zwischenzeitlich geändert."));
        }
        finally{_contactSyncGate.Release();}
        if(_peopleRegister is not null&&CurrentPersonViewId==person.Id)
            await _peopleRegister.SelectRegisteredPersonAsync(person.Id);
        _contactPanel?.MarkSaved();
        await RefreshPersonViewAsync();
        await SyncCardDavAfterEditAsync(person.Id);
    }
}
