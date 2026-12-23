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
            if(!refresh&&settings==_settings&&_snapshot is not null&&_snapshotRevision==revision&&(settings.SyncMinutes==0||DateTime.UtcNow<_expires))return _snapshot;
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
            _settings=settings;_snapshotRevision=revision;_expires=DateTime.UtcNow.AddMinutes(Math.Max(1,settings.SyncMinutes));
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

// Read-only sources, with a private last-good snapshot in the user's data
// directory. Never overwrite or remove any export in the chosen directory.
internal static class GedcomSourceCache
{
    private sealed record Stamp(string Path,long Size,DateTime Modified,DateTime Date);
    // The metadata and source bytes are replaced as one atomic snapshot.
    private static readonly SemaphoreSlim Gate=new(1,1);
    private static string? _key;
    private static Stamp? _active;
    private static GedcomDocument? _document;
    private static DateTime _nextCheck;
    internal static string ActiveFile(GedcomSettings settings)
    {
        var active=_active;
        return _key==settings.SourceKey&&active is not null?active.Path:settings.FilePath;
    }
    private static string CacheDirectory=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PCasa","GEDCOM-cache");

    private static DateTime HeaderDate(FileInfo info)
    {
        using var stream=new FileStream(info.FullName,FileMode.Open,FileAccess.Read,FileShare.Read);
        using var reader=new StreamReader(stream,true);
        string? date=null,time=null;bool inDate=false;
        for(int i=0;i<10000&&reader.ReadLine() is { } line;i++)
        {
            if(i>0&&line.StartsWith("0 ",StringComparison.Ordinal))break;
            if(line.StartsWith("1 ",StringComparison.Ordinal))inDate=line.StartsWith("1 DATE ",StringComparison.Ordinal);
            if(inDate&&line.StartsWith("1 DATE ",StringComparison.Ordinal))date=line[7..].Trim();
            if(inDate&&line.StartsWith("2 TIME ",StringComparison.Ordinal))time=line[7..].Trim().TrimEnd('Z');
        }
        if(DateTime.TryParseExact(date,"d MMM yyyy",System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AllowWhiteSpaces,out var day))
            return TimeSpan.TryParse(time,System.Globalization.CultureInfo.InvariantCulture,out var clock)&&clock>=TimeSpan.Zero&&clock<TimeSpan.FromDays(1)?day.Date+clock:day.Date;
        return info.LastWriteTime> DateTime.MinValue?info.LastWriteTime:info.CreationTime;
    }
    private static Stamp ReadStamp(FileInfo info)
    {
        var length=info.Length;var modified=info.LastWriteTimeUtc;
        if(length>128L*1024*1024)throw new InvalidDataException("GEDCOM file exceeds limit.");
        var date=HeaderDate(info);
        info.Refresh();
        if(info.Length!=length||info.LastWriteTimeUtc!=modified)throw new IOException("GEDCOM changed while reading header.");
        return new(info.FullName,length,modified,date);
    }
    private static Stamp[] Candidates(string folder,CancellationToken token)
    {
        var result=new List<Stamp>();
        foreach(var file in new DirectoryInfo(folder).EnumerateFiles())
        {
            token.ThrowIfCancellationRequested();
            if(!file.Extension.Equals(".ged",StringComparison.OrdinalIgnoreCase)&&!file.Extension.Equals(".gedcom",StringComparison.OrdinalIgnoreCase))continue;
            try{result.Add(ReadStamp(file));}
            catch(Exception ex)when(ex is IOException or InvalidDataException or UnauthorizedAccessException or FormatException){}
        }
        return result.OrderByDescending(x=>x.Date).ThenByDescending(x=>x.Modified).ThenBy(x=>x.Path,StringComparer.OrdinalIgnoreCase).ToArray();
    }
    private static (GedcomDocument Doc,byte[] Bytes) ReadValidated(Stamp stamp,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stream=new FileStream(stamp.Path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(stream.Length!=stamp.Size||stream.Length>128L*1024*1024)throw new IOException("GEDCOM changed while reading.");
        using var memory=new MemoryStream();
        var buffer=new byte[65536];
        int read;
        while((read=stream.Read(buffer,0,buffer.Length))>0){token.ThrowIfCancellationRequested();memory.Write(buffer,0,read);}
        var bytes=memory.ToArray();
        using var reader=new StreamReader(new MemoryStream(bytes),new System.Text.UTF8Encoding(false,true),true);
        var doc=GedcomDocument.Read(reader,token);
        var info=new FileInfo(stamp.Path);
        if(info.Length!=stamp.Size||info.LastWriteTimeUtc!=stamp.Modified)throw new IOException("GEDCOM changed while reading.");
        return (doc,bytes);
    }
    internal static bool SameTree(GedcomDocument baseline,GedcomDocument candidate)
        =>baseline.IsSameTree(candidate);

    private static void Persist(string key,Stamp stamp,byte[] bytes)
    {
        Directory.CreateDirectory(CacheDirectory);
        var data=Path.Combine(CacheDirectory,key+".snapshot");
        var temp=data+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                using var writer=new BinaryWriter(stream,System.Text.Encoding.UTF8,true);
                writer.Write("PCASA-GEDCOM-1");writer.Write(stamp.Path);writer.Write(stamp.Size);
                writer.Write(stamp.Modified.ToBinary());writer.Write(stamp.Date.ToBinary());
                writer.Write(bytes);writer.Flush();stream.Flush(true);
            }
            File.Move(temp,data,true);
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
    }

    private static (GedcomDocument Doc,Stamp Stamp) Restore(string path,CancellationToken token)
    {
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        using var reader=new BinaryReader(stream,System.Text.Encoding.UTF8,true);
        if(reader.ReadString()!="PCASA-GEDCOM-1")throw new InvalidDataException("Invalid GEDCOM snapshot.");
        var stamp=new Stamp(reader.ReadString(),reader.ReadInt64(),DateTime.FromBinary(reader.ReadInt64()),DateTime.FromBinary(reader.ReadInt64()));
        if(stamp.Size<0||stamp.Size>128L*1024*1024||stream.Length-stream.Position!=stamp.Size)throw new InvalidDataException("Incomplete GEDCOM snapshot.");
        using var text=new StreamReader(stream,new System.Text.UTF8Encoding(false,true),true);
        return (GedcomDocument.Read(text,token),stamp);
    }

    private static GedcomDocument Read(GedcomSettings settings,bool refresh,CancellationToken token)
    {
        var key=settings.SourceKey;
        if(_key!=key)
        {
            _key=key;_active=null;_document=null;_nextCheck=DateTime.MinValue;
        }
        if(_document is null)
        {
            var data=Path.Combine(CacheDirectory,key+".snapshot");
            if(File.Exists(data))
            {
                try{(_document,_active)=Restore(data,token);}
                catch(Exception ex)when(ex is IOException or InvalidDataException or UnauthorizedAccessException or FormatException or ArgumentException)
                {_document=null;_active=null;}
            }
        }
        if(!refresh&&_document is not null&&DateTime.UtcNow<_nextCheck)return _document;
        // Anchor an existing configured source to its original file or
        // persisted last-good snapshot, never to an unrelated newest file.
        if(_document is null)
        {
            var anchor=ReadStamp(new FileInfo(settings.FilePath));
            var validated=ReadValidated(anchor,token);
            Persist(key,anchor,validated.Bytes);
            _document=validated.Doc;_active=anchor;
        }
        try
        {
            foreach(var candidate in Candidates(settings.FolderPath,token))
            {
                if(_active is not null&&candidate.Date<_active.Date)break;
                if(candidate==_active)break;
                if(_active is not null&&candidate.Date==_active.Date&&candidate.Modified<_active.Modified)continue;
                try
                {
                    var validated=ReadValidated(candidate,token);
                    if(!SameTree(_document!,validated.Doc))
                    {PCasaDiagnostics.WriteMessage("GEDCOM.Refresh","New export rejected: insufficient matching identities.");continue;}
                    token.ThrowIfCancellationRequested();
                    Persist(key,candidate,validated.Bytes);
                    _document=validated.Doc;_active=candidate;break;
                }
                catch(Exception ex)when(ex is IOException or InvalidDataException or UnauthorizedAccessException or FormatException or ArgumentException)
                {PCasaDiagnostics.Write("GEDCOM.Refresh",new InvalidOperationException(ex.GetType().Name));}
            }
        }
        catch(Exception ex)when(ex is IOException or UnauthorizedAccessException)
        {PCasaDiagnostics.Write("GEDCOM.Refresh",new InvalidOperationException(ex.GetType().Name));}
        _nextCheck=DateTime.UtcNow.AddSeconds(5);
        return _document!;
    }

    internal static bool MatchesLinkedIdentities(GedcomDocument document,IReadOnlyList<string> ids)
        => ids.Count>0&&ids.Count(id=>document.Find(id) is not null)>ids.Count/2;

    internal static Task<GedcomSettings> ConfigureAsync(string folder,string? sourceKey,GedcomSettings? previous,
        IReadOnlyList<string> linkedIds,CancellationToken token)
        => ResolveSelectionAsync(folder,sourceKey,previous,linkedIds,token,previewOnly:false);

    internal static Task<GedcomSettings> PreviewAsync(string folder,string? sourceKey,GedcomSettings? previous,
        IReadOnlyList<string> linkedIds,CancellationToken token)
        => ResolveSelectionAsync(folder,sourceKey,previous,linkedIds,token,previewOnly:true);

    private static async Task<GedcomSettings> ResolveSelectionAsync(string folder,string? sourceKey,GedcomSettings? previous,
        IReadOnlyList<string> linkedIds,CancellationToken token,bool previewOnly)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(()=>
            {
                GedcomDocument? baseline=null;
                if(sourceKey is not null)
                {
                    if(sourceKey.Length is not (32 or 64)||!sourceKey.All(Uri.IsHexDigit))
                        throw new InvalidDataException("Invalid GEDCOM source identity.");
                    var snapshot=Path.Combine(CacheDirectory,sourceKey+".snapshot");
                    if(File.Exists(snapshot))
                    {
                        try{baseline=Restore(snapshot,token).Doc;}
                        catch(Exception ex)when(ex is IOException or InvalidDataException or UnauthorizedAccessException or FormatException or ArgumentException){}
                    }
                    if(baseline is null&&previous is not null&&previous.SourceKey==sourceKey&&File.Exists(previous.FilePath))
                    {
                        try{baseline=ReadValidated(ReadStamp(new FileInfo(previous!.FilePath)),token).Doc;}
                        catch(Exception ex)when(ex is IOException or InvalidDataException or UnauthorizedAccessException or FormatException or ArgumentException){}
                    }
                }
                foreach(var candidate in Candidates(folder,token))
                {
                    (GedcomDocument Doc,byte[] Bytes) validated;
                    try{validated=ReadValidated(candidate,token);}
                    catch(Exception ex)when(ex is IOException or InvalidDataException or UnauthorizedAccessException or FormatException or ArgumentException){continue;}
                    // Exact IDs only; a matching name or filename is never
                    // evidence for activating historic person assignments.
                    if((baseline is not null||linkedIds.Count>0)&&
                        !(baseline is not null&&SameTree(baseline,validated.Doc))&&
                        !MatchesLinkedIdentities(validated.Doc,linkedIds))continue;
                    var identity=sourceKey is null?null:new GedcomSettings(candidate.Path){TreeId=sourceKey};
                    var settings=GedcomSettings.ForFolder(folder,candidate.Path,identity) with {Enabled=true,TreeSelectionConfirmed=true};
                    token.ThrowIfCancellationRequested();
                    if(!previewOnly)
                    {
                        Persist(settings.SourceKey,candidate,validated.Bytes);
                        _key=settings.SourceKey;_active=candidate;_document=validated.Doc;
                        _nextCheck=DateTime.UtcNow.AddSeconds(5);
                    }
                    return settings;
                }
                throw new InvalidDataException("No matching GEDCOM export.");
            },token).ConfigureAwait(false);
        }
        finally{Gate.Release();}
    }

    internal static async Task<GedcomDocument> ReadAsync(GedcomSettings settings,bool refresh,CancellationToken token)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try{return await Task.Run(()=>Read(settings,refresh,token),token).ConfigureAwait(false);}
        finally{Gate.Release();}
    }
}
