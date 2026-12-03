using System.Net;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace PCasa.App.Services;

// Portable CardDAV transport. A host owns credentials and lifetime.
// All writes are explicit conditional PUTs, never background overwrites.
public sealed class CardDavClient : IDisposable
{
    private static readonly XNamespace Dav="DAV:";
    private static readonly XNamespace Card="urn:ietf:params:xml:ns:carddav";
    private readonly HttpClient _http;
    private readonly Uri _origin;
    private readonly string _user,_password;
    private readonly Action<string>? _diagnostics;
    public static readonly TimeSpan ConnectionTestTimeout=TimeSpan.FromSeconds(15);
    public static readonly TimeSpan ContactReadTimeout=TimeSpan.FromSeconds(90);
    public sealed record AddressBook(Uri Uri,string Name);
    public sealed record Contact(Uri Uri,string? ETag,string VCard);
    public sealed class ConflictException():IOException("The CardDAV contact has changed on the server.") { }
    public sealed class ProtocolException(string message):IOException(message) { }

    public CardDavClient(Uri endpoint,string user,string password,HttpMessageHandler? handler=null,Action<string>? diagnostics=null)
    {
        ValidateEndpoint(endpoint);
        _origin=endpoint;_user=user;_password=password;_diagnostics=diagnostics;
        _http=new HttpClient(handler??new HttpClientHandler
        {
            AllowAutoRedirect=false,
            PreAuthenticate=false,
            Credentials=new NetworkCredential(user,password),
            UseCookies=false
        },disposeHandler:true){Timeout=TimeSpan.FromSeconds(45),MaxResponseContentBufferSize=32*1024*1024};
    }

    private static void ValidateEndpoint(Uri endpoint)
    {
        if(!endpoint.IsAbsoluteUri||endpoint.Scheme!=Uri.UriSchemeHttps||
            endpoint.UserInfo.Length!=0||endpoint.Fragment.Length!=0)
            throw new ArgumentException("CardDAV requires an HTTPS URL without embedded credentials.");
    }

    private Uri Resolve(Uri reference,string href)
    {
        var uri=new Uri(reference,href);
        ValidateEndpoint(uri);
        if(!string.Equals(uri.Host,_origin.Host,StringComparison.OrdinalIgnoreCase)||uri.Port!=_origin.Port)
            throw new ProtocolException("CardDAV returned an address outside the configured server.");
        return uri;
    }

    private Uri Checked(Uri uri)=>Resolve(_origin,uri.AbsoluteUri);

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method,Uri uri,
        string? body,string? contentType,string? depth,string? match,bool create,CancellationToken token)
    {
        uri=Checked(uri);
        for(int redirects=0;redirects<=5;redirects++)
        {
            using var request=new HttpRequestMessage(method,uri);
            // Credentials are sent only to the same validated HTTPS origin.
            // Use Basic over TLS; never forward credentials to a different origin.
            request.Headers.Authorization=new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(_user+":"+_password)));
            if(body is not null)request.Content=new StringContent(body,Encoding.UTF8,contentType!);
            if(depth is not null)request.Headers.TryAddWithoutValidation("Depth",depth);
            if(match is not null)request.Headers.TryAddWithoutValidation("If-Match",match);
            if(create)request.Headers.TryAddWithoutValidation("If-None-Match","*");
            var clock=Stopwatch.StartNew();
            HttpResponseMessage response;
            try
            {
                response=await _http.SendAsync(request,HttpCompletionOption.ResponseContentRead,token).ConfigureAwait(false);
                _diagnostics?.Invoke($"HTTP {method.Method} depth={depth??"-"} status={(int)response.StatusCode} elapsedMs={clock.ElapsedMilliseconds}");
            }
            catch(Exception ex)
            {
                _diagnostics?.Invoke($"HTTP {method.Method} depth={depth??"-"} failure={ex.GetType().Name} elapsedMs={clock.ElapsedMilliseconds}");
                throw;
            }
            if((int)response.StatusCode is 301 or 302 or 307 or 308 && response.Headers.Location is { } location)
            {
                response.Dispose();
                // Never replay a mutation on a redirected URI.
                if(method==HttpMethod.Put)throw new ProtocolException("CardDAV redirected a write.");
                uri=Resolve(uri,location.OriginalString);continue;
            }
            if(response.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
            {response.Dispose();throw new ConflictException();}
            if(!response.IsSuccessStatusCode)
            {
                var status=(int)response.StatusCode;response.Dispose();
                throw new ProtocolException($"CardDAV HTTP {status}.");
            }
            return response;
        }
        throw new ProtocolException("Too many CardDAV redirects.");
    }

    private static async Task<string> ReadTextAsync(HttpResponseMessage response,int maxBytes,CancellationToken token)
    {
        if(response.Content.Headers.ContentLength>maxBytes)throw new ProtocolException("CardDAV response too large.");
        using var stream=await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var memory=new MemoryStream();
        var buffer=new byte[16384];
        while(true)
        {
            var n=await stream.ReadAsync(buffer.AsMemory(),token).ConfigureAwait(false);
            if(n==0)break;
            if(memory.Length+n>maxBytes)throw new ProtocolException("CardDAV response too large.");
            memory.Write(buffer,0,n);
        }
        return new UTF8Encoding(false,true).GetString(memory.ToArray()).TrimStart('\uFEFF');
    }

    private async Task<XDocument> XmlAsync(HttpMethod method,Uri uri,XElement query,string depth,CancellationToken token)
    {
        using var response=await SendAsync(method,uri,query.ToString(SaveOptions.DisableFormatting),
            "application/xml",depth,null,false,token).ConfigureAwait(false);
        var text=await ReadTextAsync(response,32*1024*1024,token).ConfigureAwait(false);
        using var input=new StringReader(text);
        using var reader=XmlReader.Create(input,new XmlReaderSettings
        {DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=32*1024*1024});
        var doc=XDocument.Load(reader);
        if(doc.Root?.Name!=Dav+"multistatus")throw new ProtocolException("Invalid CardDAV multistatus.");
        return doc;
    }

    private static IEnumerable<XElement> Responses(XDocument doc)=>doc.Root!.Elements(Dav+"response");
    private static IEnumerable<XElement> Props(XElement response)=>response.Elements(Dav+"propstat")
        .Where(p=>((string?)p.Element(Dav+"status"))?.Split(' ',StringSplitOptions.RemoveEmptyEntries)
            .ElementAtOrDefault(1)=="200").SelectMany(p=>p.Elements(Dav+"prop")).SelectMany(p=>p.Elements());
    private static XElement? Property(XElement response,XName name)=>Props(response).FirstOrDefault(p=>p.Name==name);
    private static string? Href(XElement response)=>(string?)response.Element(Dav+"href");
    private static XElement Propfind(params XName[] names)=>new(Dav+"propfind",
        new XElement(Dav+"prop",names.Select(n=>new XElement(n))));
    private Task<XDocument> Find(Uri uri,string depth,CancellationToken token,params XName[] names)=>
        XmlAsync(new HttpMethod("PROPFIND"),uri,Propfind(names),depth,token);

    public async Task<IReadOnlyList<AddressBook>> DiscoverAsync(CancellationToken token=default)
    {
        var resource=await Find(_origin,"0",token,Dav+"resourcetype",Dav+"displayname",
            Dav+"current-user-principal",Card+"addressbook-home-set").ConfigureAwait(false);
        var self=Responses(resource).FirstOrDefault()??throw new ProtocolException("Empty CardDAV discovery.");
        AddressBook? Book(XElement r,Uri relative)
        {
            if(Property(r,Dav+"resourcetype")?.Element(Card+"addressbook") is null||Href(r) is not { } href)return null;
            var uri=Resolve(relative,href);
            return new(uri,(string?)Property(r,Dav+"displayname")??uri.AbsolutePath);
        }
        if(Book(self,_origin) is { } direct)return new[]{direct};
        var home=(string?)Property(self,Card+"addressbook-home-set")?.Element(Dav+"href");
        var reference=_origin;
        if(home is null && (string?)Property(self,Dav+"current-user-principal")?.Element(Dav+"href") is { } principal)
        {
            reference=Resolve(_origin,principal);
            var result=await Find(reference,"0",token,Card+"addressbook-home-set").ConfigureAwait(false);
            home=Responses(result).Select(r=>(string?)Property(r,Card+"addressbook-home-set")?.Element(Dav+"href")).FirstOrDefault(h=>h is not null);
        }
        var collection=home is null?_origin:Resolve(reference,home);
        var listing=await Find(collection,"1",token,Dav+"resourcetype",Dav+"displayname").ConfigureAwait(false);
        return Responses(listing).Select(r=>Book(r,collection)).OfType<AddressBook>()
            .DistinctBy(b=>b.Uri).OrderBy(b=>b.Name,StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private async Task<Uri[]> ListContactResourcesAsync(Uri book,CancellationToken token)
    {
        var listing=await Find(book,"1",token,Dav+"resourcetype",Dav+"getcontenttype",Dav+"getetag").ConfigureAwait(false);
        var resources=new HashSet<Uri>();
        var memberBase=new UriBuilder(Checked(book)){Path=book.AbsolutePath.TrimEnd('/')+"/",Query=""}.Uri;
        foreach(var r in Responses(listing))
        {
            token.ThrowIfCancellationRequested();
            if(Href(r) is not { } href)continue;
            var uri=Resolve(memberBase,href);
            if(uri.AbsolutePath.TrimEnd('/')==book.AbsolutePath.TrimEnd('/')||
                Property(r,Dav+"resourcetype")?.Element(Dav+"collection") is not null)continue;
            var type=(string?)Property(r,Dav+"getcontenttype");
            // Some CardDAV servers expose extensionless member resources and
            // omit content-type; an ETag on a non-collection is sufficient.
            if(uri.AbsolutePath.EndsWith(".vcf",StringComparison.OrdinalIgnoreCase)||
                type?.Contains("vcard",StringComparison.OrdinalIgnoreCase)==true||
                Property(r,Dav+"getetag") is not null||Property(r,Dav+"resourcetype") is not null)resources.Add(uri);
        }
        _diagnostics?.Invoke($"PROPFIND member resources={resources.Count}");
        return resources.ToArray();
    }

    // One bounded operation: discover, list lightweight resource metadata
    // and read at most one contact, never download the whole address book.
    public async Task<(IReadOnlyList<AddressBook> Books,int ResourceCount)> TestConnectionAsync(Uri? preferred=null,CancellationToken token=default)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(ConnectionTestTimeout);
        var ct=deadline.Token;
        var clock=Stopwatch.StartNew();
        var books=await DiscoverAsync(ct).ConfigureAwait(false);
        if(books.Count==0)return (books,0);
        var book=books.FirstOrDefault(b=>b.Uri==preferred)??books[0];
        var resources=await ListContactResourcesAsync(book.Uri,ct).ConfigureAwait(false);
        if(resources.Length>0)
        {
            var sample=await GetAsync(resources[0],ct).ConfigureAwait(false);
            if(!sample.VCard.TrimStart().StartsWith("BEGIN:VCARD",StringComparison.OrdinalIgnoreCase))
                throw new ProtocolException("CardDAV sample is not a vCard.");
        }
        _diagnostics?.Invoke($"Connection test books={books.Count} resources={resources.Length} elapsedMs={clock.ElapsedMilliseconds}");
        return (books,resources.Length);
    }

    private List<Contact> ExtractContacts(XDocument doc,Uri book,CancellationToken token)
    {
        var contacts=new List<Contact>();
        var memberBase=new UriBuilder(Checked(book)){Path=book.AbsolutePath.TrimEnd('/')+"/",Query=""}.Uri;
        foreach(var r in Responses(doc))
        {
            token.ThrowIfCancellationRequested();
            var card=(string?)Property(r,Card+"address-data");
            if(string.IsNullOrWhiteSpace(card)||Href(r) is not { } href)continue;
            contacts.Add(new(Resolve(memberBase,href),(string?)Property(r,Dav+"getetag"),card));
        }
        return contacts;
    }

    private static bool UnsupportedReport(ProtocolException ex)=>
        ex.Message is "CardDAV HTTP 400." or "CardDAV HTTP 403." or "CardDAV HTTP 405." or
            "CardDAV HTTP 415." or "CardDAV HTTP 422." or "CardDAV HTTP 501.";

    public async Task<IReadOnlyList<Contact>> ReadContactsAsync(Uri book,CancellationToken token=default)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(ContactReadTimeout);
        var ct=deadline.Token;
        var clock=Stopwatch.StartNew();
        var query=new XElement(Card+"addressbook-query",
            new XElement(Dav+"prop",new XElement(Dav+"getetag"),new XElement(Card+"address-data")),
            new XElement(Card+"filter",new XElement(Card+"prop-filter",new XAttribute("name","FN"))));
        var contacts=new Dictionary<Uri,Contact>();
        try
        {
            var doc=await XmlAsync(new HttpMethod("REPORT"),Checked(book),query,"1",ct).ConfigureAwait(false);
            foreach(var c in ExtractContacts(doc,book,ct))contacts[c.Uri]=c;
        }
        catch(ProtocolException ex)when(UnsupportedReport(ex))
        { _diagnostics?.Invoke("addressbook-query unsupported; using member listing"); }
        _diagnostics?.Invoke($"addressbook-query contacts={contacts.Count}");
        // Use the advertised member list when the query returned no cards.
        // Batch multiget instead of issuing one sequential GET per resource.
        if(contacts.Count==0)
        {
            var resources=await ListContactResourcesAsync(book,ct).ConfigureAwait(false);
            bool multigetSupported=true;
            foreach(var batch in resources.Chunk(50))
            {
                ct.ThrowIfCancellationRequested();
                if(multigetSupported)
                {
                    var multiget=new XElement(Card+"addressbook-multiget",
                        new XElement(Dav+"prop",new XElement(Dav+"getetag"),new XElement(Card+"address-data")),
                        batch.Select(uri=>new XElement(Dav+"href",uri.PathAndQuery)));
                    try
                    {
                        var doc=await XmlAsync(new HttpMethod("REPORT"),Checked(book),multiget,"1",ct).ConfigureAwait(false);
                        foreach(var c in ExtractContacts(doc,book,ct))
                            if(batch.Contains(c.Uri))contacts[c.Uri]=c;
                    }
                    catch(ProtocolException ex)when(UnsupportedReport(ex))
                    {multigetSupported=false;_diagnostics?.Invoke("addressbook-multiget unsupported; using bounded GET fallback");}
                }
                var missing=batch.Where(uri=>!contacts.ContainsKey(uri)).ToArray();
                _diagnostics?.Invoke($"multiget requested={batch.Length} missing={missing.Length}");
                // Compatibility fallback, bounded concurrency and one global deadline.
                foreach(var group in missing.Chunk(6))
                {
                    var fetched=await Task.WhenAll(group.Select(uri=>GetAsync(uri,ct))).ConfigureAwait(false);
                    foreach(var c in fetched)contacts[c.Uri]=c;
                }
            }
        }
        _diagnostics?.Invoke($"Contact read contacts={contacts.Count} elapsedMs={clock.ElapsedMilliseconds}");
        return contacts.Values.ToArray();
    }

    public async Task<Contact> GetAsync(Uri uri,CancellationToken token=default)
    {
        using var response=await SendAsync(HttpMethod.Get,uri,null,null,null,null,false,token).ConfigureAwait(false);
        return new(Checked(uri),response.Headers.ETag?.ToString(),
            await ReadTextAsync(response,4*1024*1024,token).ConfigureAwait(false));
    }

    private static string StrongETag(string? etag)
    {
        if(!EntityTagHeaderValue.TryParse(etag,out var parsed)||parsed.IsWeak||parsed.Tag=="*")
            throw new ProtocolException("A strong CardDAV ETag is required for editing.");
        return parsed.ToString();
    }

    public async Task<Contact> UpdateAsync(Contact original,string vcard,CancellationToken token=default)
    {
        ValidateCard(vcard);
        using(var response=await SendAsync(HttpMethod.Put,original.Uri,vcard,"text/vcard",null,
            StrongETag(original.ETag),false,token).ConfigureAwait(false)){}
        return await GetAsync(original.Uri,token).ConfigureAwait(false);
    }

    public async Task<Contact> CreateAsync(Uri book,string vcard,CancellationToken token=default)
    {
        ValidateCard(vcard);
        var baseUri=Checked(book);
        var builder=new UriBuilder(baseUri){Path=baseUri.AbsolutePath.TrimEnd('/')+"/",Query=""};
        var uri=Resolve(builder.Uri,Guid.NewGuid().ToString("N")+".vcf");
        using(var response=await SendAsync(HttpMethod.Put,uri,vcard,"text/vcard",null,null,true,token).ConfigureAwait(false)){}
        return await GetAsync(uri,token).ConfigureAwait(false);
    }

    private static void ValidateCard(string vcard)
    {
        if(string.IsNullOrWhiteSpace(vcard)||Encoding.UTF8.GetByteCount(vcard)>4*1024*1024||
            !vcard.Trim().StartsWith("BEGIN:VCARD",StringComparison.OrdinalIgnoreCase)||
            !vcard.Trim().EndsWith("END:VCARD",StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Invalid vCard.");
    }

    public void Dispose()=>_http.Dispose();
}
