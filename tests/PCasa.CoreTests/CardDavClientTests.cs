using System.Net;
using System.Net.Http.Headers;
using PCasa.App.Services;

internal static class CardDavClientTests
{
    private sealed class Handler:HttpMessageHandler
    {
        public readonly Queue<Func<HttpRequestMessage,HttpResponseMessage>> Steps=new();
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls++;
            if(Steps.Count==0)throw new Exception("Unexpected CardDAV request.");
            return Task.FromResult(Steps.Dequeue()(request));
        }
    }

    private static void Check(bool condition,string message)
    {
        if(!condition)throw new Exception("CardDAV: "+message);
    }

    private static HttpResponseMessage Reply(HttpStatusCode status,string content="",string? etag=null)
    {
        var response=new HttpResponseMessage(status){Content=new StringContent(content)};
        if(etag is not null)response.Headers.ETag=EntityTagHeaderValue.Parse(etag);
        return response;
    }

    private static string Multi(string href,string props)=>$"""
        <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:carddav">
          <d:response><d:href>{href}</d:href><d:propstat><d:prop>{props}</d:prop>
          <d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
        </d:multistatus>
        """;

    public static async Task Run()
    {
        var handler=new Handler();
        var endpoint=new Uri("https://contacts.example/dav/");
        using var client=new CardDavClient(endpoint,"user","secret",handler);
        handler.Steps.Enqueue(r=>
        {
            Check(r.Method.Method=="PROPFIND"&&r.RequestUri==endpoint&&
                r.Headers.GetValues("Depth").Single()=="0"&&r.Headers.Authorization?.Scheme=="Basic","initial discovery");
            return Reply(HttpStatusCode.MultiStatus,Multi("/dav/","<d:current-user-principal><d:href>/principals/user/</d:href></d:current-user-principal>"));
        });
        handler.Steps.Enqueue(r=>
        {
            Check(r.RequestUri!.AbsolutePath=="/principals/user/","principal discovery");
            return Reply(HttpStatusCode.MultiStatus,Multi("/principals/user/","<c:addressbook-home-set><d:href>/books/user/</d:href></c:addressbook-home-set>"));
        });
        handler.Steps.Enqueue(r=>
        {
            Check(r.RequestUri!.AbsolutePath=="/books/user/"&&r.Headers.GetValues("Depth").Single()=="1","home listing");
            return Reply(HttpStatusCode.MultiStatus,Multi("/books/user/main/","<d:resourcetype><d:collection/><c:addressbook/></d:resourcetype><d:displayname>Personal</d:displayname>"));
        });
        var book=(await client.DiscoverAsync()).Single();
        Check(book.Name=="Personal"&&book.Uri.AbsolutePath=="/books/user/main/","address book");
        handler.Steps.Enqueue(r=>
        {
            Check(r.Method.Method=="REPORT"&&r.RequestUri==book.Uri,"read contacts");
            return Reply(HttpStatusCode.MultiStatus,Multi("/books/user/main/a.vcf","<d:getetag>&quot;v1&quot;</d:getetag><c:address-data>BEGIN:VCARD\nVERSION:3.0\nFN:Anna\nEND:VCARD</c:address-data>"));
        });
        var original=(await client.ReadContactsAsync(book.Uri)).Single();
        Check(original.ETag=="\"v1\""&&original.VCard.Contains("FN:Anna"),"vCard and ETag");
        // Empty REPORT is not proof of an empty address book.
        handler.Steps.Enqueue(r=>Reply(HttpStatusCode.MultiStatus,"<d:multistatus xmlns:d='DAV:'/>"));
        handler.Steps.Enqueue(r=>{Check(r.Method.Method=="PROPFIND","fallback collection listing");return Reply(HttpStatusCode.MultiStatus,Multi("/books/user/main/a.vcf","<d:getcontenttype>text/vcard</d:getcontenttype>"));});
        handler.Steps.Enqueue(r=>{
            Check(r.Method.Method=="REPORT"&&r.Content!.ReadAsStringAsync().GetAwaiter().GetResult().Contains("addressbook-multiget"),"fallback multiget");
            return Reply(HttpStatusCode.MultiStatus,Multi("/books/user/main/a.vcf","<d:getetag>&quot;v1&quot;</d:getetag><c:address-data>BEGIN:VCARD\nVERSION:3.0\nFN:Anna\nEND:VCARD</c:address-data>"));
        });
        Check((await client.ReadContactsAsync(book.Uri)).Single().Uri==original.Uri,"Fallback reads contact resources in batches");
        // When the server rejects REPORT, only the missing resource is fetched.
        handler.Steps.Enqueue(r=>Reply(HttpStatusCode.MethodNotAllowed));
        handler.Steps.Enqueue(r=>Reply(HttpStatusCode.MultiStatus,Multi("/books/user/main/a.vcf","<d:getcontenttype>text/vcard</d:getcontenttype>")));
        handler.Steps.Enqueue(r=>Reply(HttpStatusCode.MethodNotAllowed));
        handler.Steps.Enqueue(r=>{Check(r.Method==HttpMethod.Get,"bounded compatibility GET");return Reply(HttpStatusCode.OK,original.VCard,original.ETag);});
        Check((await client.ReadContactsAsync(book.Uri)).Single().Uri==original.Uri,"Unsupported REPORT remains readable");

        // Test a book containing several resources, but download at most one
        // sample vCard. The connection test must never issue a full REPORT.
        var probeHandler=new Handler();
        using var probeClient=new CardDavClient(book.Uri,"user","secret",probeHandler);
        probeHandler.Steps.Enqueue(r=>{
            Check(r.Method.Method=="PROPFIND"&&r.Headers.GetValues("Depth").Single()=="0","probe discovery");
            return Reply(HttpStatusCode.MultiStatus,Multi("/books/user/main/","<d:resourcetype><d:collection/><c:addressbook/></d:resourcetype><d:displayname>Personal</d:displayname>"));
        });
        probeHandler.Steps.Enqueue(r=>{
            Check(r.Method.Method=="PROPFIND"&&r.Headers.GetValues("Depth").Single()=="1","probe lists only member metadata");
            return Reply(HttpStatusCode.MultiStatus,Multi("/books/user/main/a.vcf","<d:getcontenttype>text/vcard</d:getcontenttype>") .Replace("</d:multistatus>",
                "<d:response><d:href>/books/user/main/extensionless</d:href><d:propstat><d:prop><d:getetag>&quot;v2&quot;</d:getetag></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>"));
        });
        probeHandler.Steps.Enqueue(r=>{Check(r.Method==HttpMethod.Get,"probe reads only one sample");return Reply(HttpStatusCode.OK,original.VCard,original.ETag);});
        var probe=await probeClient.TestConnectionAsync();
        Check(probe.Books.Count==1&&probe.ResourceCount==2&&probeHandler.Calls==3&&probeHandler.Steps.Count==0,"Connection test never downloads all contacts");
        using var cancelled=new CancellationTokenSource();
        cancelled.Cancel();
        try{await probeClient.TestConnectionAsync(token:cancelled.Token);throw new Exception("cancelled connection test completed");}
        catch(OperationCanceledException){}
        Check(probeHandler.Calls==3,"Cancelled probe does not send requests");
        var updated="BEGIN:VCARD\r\nVERSION:3.0\r\nFN:Anna Meyer\r\nEND:VCARD\r\n";
        handler.Steps.Enqueue(r=>
        {
            Check(r.Method==HttpMethod.Put&&r.RequestUri==original.Uri&&r.Headers.IfMatch.Single().Tag=="\"v1\"","conditional update");
            Check(r.Content!.ReadAsStringAsync().GetAwaiter().GetResult()==updated,"unmodified vCard payload");
            return Reply(HttpStatusCode.PreconditionFailed);
        });
        bool conflict=false;
        try{await client.UpdateAsync(original,updated);}catch(CardDavClient.ConflictException){conflict=true;}
        Check(conflict,"stale ETag must not overwrite remote data");
        handler.Steps.Enqueue(r=>Reply(HttpStatusCode.NoContent));
        handler.Steps.Enqueue(r=>Reply(HttpStatusCode.OK,updated,"\"v2\""));
        var saved=await client.UpdateAsync(original,updated);
        Check(saved.ETag=="\"v2\""&&saved.VCard==updated,"fresh server representation");
        int calls=handler.Calls;
        try{await client.UpdateAsync(original with {ETag="W/\"v1\""},updated);throw new Exception("weak ETag accepted");}
        catch(CardDavClient.ProtocolException){}
        Check(handler.Calls==calls,"missing/weak ETag does not send PUT");
        Uri? created=null;
        handler.Steps.Enqueue(r=>
        {
            Check(r.Method==HttpMethod.Put&&r.Headers.IfNoneMatch.Single().Tag=="*"&&
                r.RequestUri!.AbsolutePath.StartsWith("/books/user/main/"),"conditional create");
            created=r.RequestUri;
            return Reply(HttpStatusCode.Created);
        });
        handler.Steps.Enqueue(r=>
        {
            Check(r.Method==HttpMethod.Get&&r.RequestUri==created,"read created contact");
            return Reply(HttpStatusCode.OK,updated,"\"new\"");
        });
        Check((await client.CreateAsync(book.Uri,updated)).ETag=="\"new\"","create");
        handler.Steps.Enqueue(r=>
        {
            var response=Reply(HttpStatusCode.Redirect);
            response.Headers.Location=new Uri("https://other.example/collect");
            return response;
        });
        bool blocked=false;
        try{await client.GetAsync(original.Uri);}catch(CardDavClient.ProtocolException){blocked=true;}
        Check(blocked&&handler.Steps.Count==0,"cross-origin redirect blocked");
        bool insecure=false;
        try{using var invalid=new CardDavClient(new Uri("http://contacts.example/"),"user","secret");}
        catch(ArgumentException){insecure=true;}
        Check(insecure,"plaintext URL rejected");
    }
}
