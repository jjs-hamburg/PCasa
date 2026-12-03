using System.IO;
using System.Net.Http;
using PCasa.App.Services;

namespace PCasa.App.Services;

// Session-local snapshots; no contact data persisted and no scheduler ownership.
internal static class CardDavSourceCache
{
    internal sealed record Entry(CardDavClient.Contact Contact,CardDavVCard Card,string Identity,string Label);
    internal sealed record Snapshot(Entry[] Entries,int Total,int Skipped);
    private static readonly SemaphoreSlim Gate=new(1,1);
    private static CardDavSettings? _settings;
    private static Snapshot? _snapshot;
    private static DateTime _expires;
    private static long _revision,_snapshotRevision;
    internal static void Invalidate()=>Interlocked.Increment(ref _revision);
    internal static string Identity(CardDavClient.Contact contact,CardDavVCard card)=>
        string.IsNullOrWhiteSpace(card.Uid)?"href:"+contact.Uri.AbsoluteUri:card.Uid!;
    internal static async Task<Snapshot> ReadAsync(CardDavSettings settings,bool refresh,CancellationToken token)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(CardDavClient.ContactReadTimeout);
        token=deadline.Token;
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var revision=Interlocked.Read(ref _revision);
            if(!refresh&&settings==_settings&&_snapshot is not null&&_snapshotRevision==revision&&DateTime.UtcNow<_expires)return _snapshot;
            using var client=settings.Connect();
            var contacts=await client.ReadContactsAsync(settings.BookUri,token).ConfigureAwait(false);
            var entries=new List<Entry>();
            foreach(var contact in contacts)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var card=CardDavVCard.Parse(contact.VCard);
                    var name=card.DisplayName;
                    if(string.IsNullOrWhiteSpace(name)&&card.NameParts is { } parts)name=parts.Given+" "+parts.Family;
                    var email=card.Fields.FirstOrDefault(f=>f.Name=="EMAIL")?.Value;
                    if(!string.IsNullOrWhiteSpace(email))name+=" · "+email;
                    entries.Add(new(contact,card,Identity(contact,card),name));
                }
                catch(Exception ex) when(ex is ArgumentException or FormatException or InvalidOperationException){}
            }
            var unique=entries.GroupBy(e=>e.Identity,StringComparer.Ordinal).Where(g=>g.Count()==1)
                .Select(g=>g.Single()).OrderBy(e=>e.Label,StringComparer.CurrentCultureIgnoreCase).ToArray();
            token.ThrowIfCancellationRequested();
            PCasaDiagnostics.WriteMessage("CardDAV.Contacts",$"loaded={contacts.Count}; usable={unique.Length}; skipped={contacts.Count-unique.Length}");
            _snapshot=new(unique,contacts.Count,contacts.Count-unique.Length);
            _settings=settings;_snapshotRevision=revision;_expires=DateTime.UtcNow.AddMinutes(5);
            return _snapshot;
        }
        finally{Gate.Release();}
    }
    internal static bool Matches(Entry entry,string term)
    {
        var words=term.Split(new[]{' ',',',';','\t'},StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        var names=entry.Card.NameParts;
        var value=entry.Label+" "+names?.Given+" "+names?.Family;
        return words.All(word=>value.Contains(word,StringComparison.CurrentCultureIgnoreCase));
    }
    internal static string ErrorText(Exception ex)=>ex switch
    {
        CardDavClient.ProtocolException p when p.Message.Contains("HTTP 401")||p.Message.Contains("HTTP 403")=>UiLanguage.T("Anmeldung oder Zugriff abgelehnt."),
        CardDavClient.ProtocolException p when p.Message.StartsWith("CardDAV HTTP ",StringComparison.Ordinal)=>p.Message,
        HttpRequestException=>UiLanguage.T("Server nicht erreichbar."),
        OperationCanceledException=>UiLanguage.T("Zeitüberschreitung."),
        ArgumentException=>UiLanguage.T("Ungültige CardDAV-Konfiguration."),
        _=>UiLanguage.T("Adressbuch konnte nicht gelesen werden.")
    };
}

internal static class GedcomSourceCache
{
    private static readonly SemaphoreSlim Gate=new(1,1);
    private static string? _path;
    private static long _size;
    private static DateTime _modified;
    private static GedcomDocument? _document;
    internal static async Task<GedcomDocument> ReadAsync(GedcomSettings settings,bool refresh,CancellationToken token)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(()=>
            {
                var info=new FileInfo(settings.FilePath);
                if(!refresh&&_path==info.FullName&&_size==info.Length&&_modified==info.LastWriteTimeUtc&&_document is not null)return _document;
                var size=info.Length;var modified=info.LastWriteTimeUtc;
                var doc=GedcomDocument.ReadFile(info.FullName,token);
                info.Refresh();
                if(info.Length!=size||info.LastWriteTimeUtc!=modified)throw new IOException("GEDCOM changed while reading.");
                _path=info.FullName;_size=size;_modified=modified;_document=doc;
                return doc;
            },token).ConfigureAwait(false);
        }
        finally{Gate.Release();}
    }
}
