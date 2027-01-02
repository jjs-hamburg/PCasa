using System.Net;
using System.Text;
using System.IO.Compression;
using PCasa.App.Data;
using PCasa.App.Services;
using PCasa.App.Services.Ai;

internal static class AiIntegrationTests
{
    private sealed class Transport(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => send(request);
    }
    private static HttpResponseMessage Reply(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static async Task Run(string directory)
    {
        const string template="20% mehr %Hintergrund%; %Licht Stimmung% und %Hintergrund%.";
        var fields=AiPromptParameters.Names(template);
        if(!fields.SequenceEqual(new[]{"Hintergrund","Licht Stimmung"})||
            AiPromptParameters.Names("20% mehr Kontrast, 40% weniger").Length!=0)
            throw new Exception("Prompt placeholder detection changed ordinary percentages or duplicate order.");
        var defaults=AiPromptParameters.EmptyValues(template);
        if(defaults.Count!=2||defaults.Values.Any(v=>v.Length!=0))
            throw new Exception("Prompt parameters must start empty.");
        if(AiPromptParameters.Expand(template,defaults)!="20% mehr ;  und .")
            throw new Exception("Empty prompt parameter was not replaced with empty text.");
        defaults["Hintergrund"]="   ";
        if(AiPromptParameters.Expand("%Hintergrund%",defaults)!="")
            throw new Exception("Whitespace-only prompt parameter was not omitted.");
        defaults["Hintergrund"]="%Nicht rekursiv%";
        defaults["Licht Stimmung"]="Morgen";
        if(AiPromptParameters.Expand(template,defaults)!="20% mehr %Nicht rekursiv%; Morgen und %Nicht rekursiv%.")
            throw new Exception("Prompt substitution must be literal and single pass.");
        if(AiPromptParameters.EmptyValues(template).Values.Any(v=>v.Length!=0))
            throw new Exception("Prompt values leaked into the next execution.");
        try{AiPromptParameters.Expand("%Fehlt%",defaults);throw new Exception("Missing parameter accepted.");}
        catch(ArgumentException){}
        var standard=AiPromptLibrary.Empty();
        var personal=standard.AddGroup("Meine Prompts");
        var custom=standard.AddPrompt(personal.Id,"Eigener Prompt","Mein Text");
        int importedCount=AiStandardPrompts.ImportInto(standard);
        if(importedCount!=43||standard.Groups.Count!=10||AiStandardPrompts.ImportInto(standard)!=0)
            throw new Exception("Standard prompt import is not idempotent.");
        var series=standard.Groups.Single(g=>g.Title=="Mehrfachverarbeitung");
        if(series.Prompts.Count!=8||series.Prompts.Count(p=>p.Mode==AiProcessingMode.References)!=2||
            series.Prompts.Count(p=>p.Mode==AiProcessingMode.Series)!=6)
            throw new Exception("Series standard prompts missing modes.");
        standard.RemoveGroup(series.Id);
        if(AiStandardPrompts.ImportInto(standard,seriesOnly:true)!=8||AiStandardPrompts.ImportInto(standard)!=0)
            throw new Exception("Series library upgrade is not additive.");
        var fun=standard.Groups.Single(g=>g.Title=="Fun");
        if(fun.Prompts.Count!=14||fun.Prompts.Any(p=>string.IsNullOrWhiteSpace(p.Description)))
            throw new Exception("Incomplete Fun prompt collection.");
        standard.RemoveGroup(fun.Id);
        if(AiStandardPrompts.ImportInto(standard)!=14||AiStandardPrompts.ImportInto(standard)!=0)
            throw new Exception("Upgrade from previous standard library did not append Fun exactly once.");
        var supplied=standard.Groups[1].Prompts[0];
        standard.ReplacePrompt(supplied with {Title="Meine Restaurierung",Text="Mein Ersatz"});
        standard.MovePrompt(supplied.Id,personal.Id,0);
        if(AiStandardPrompts.ImportInto(standard)!=0||standard.FindPrompt(supplied.Id).Text!="Mein Ersatz"||
            standard.FindPrompt(custom.Id).Text!="Mein Text")
            throw new Exception("Standard prompts overwrite personal edits or moved prompts.");
        standard.RemovePrompt(supplied.Id);
        if(AiStandardPrompts.ImportInto(standard)!=1)throw new Exception("Missing starter prompt not restored.");
        var library = AiPromptLibrary.Empty();
        var theme = library.AddGroup("Optimierung");
        var child = library.AddGroup("Farbe", theme.Id);
        var prompt = library.AddPrompt(theme.Id, "Titel", "Text", "Nur Beschreibung");
        library.MovePrompt(prompt.Id, child.Id, 0);
        library.ReplacePrompt(prompt with { Favorite = true });
        try { library.MoveGroup(theme.Id, child.Id, 0); throw new Exception("Cycle accepted."); }
        catch (InvalidOperationException) { }
        var path = Path.Combine(directory, "ai-prompts-test.json");
        library.Save(path);
        // Old exported libraries may contain an obsolete provider hint.
        // It must neither constrain the prompt nor survive a new export.
        var oldJson=File.ReadAllText(path).Replace("\"Favorite\": true","\"PreferredProvider\": 1, \"Favorite\": true");
        var oldNode=System.Text.Json.Nodes.JsonNode.Parse(oldJson)!;
        oldNode["Groups"]![0]!["Groups"]![0]!["Prompts"]![0]!.AsObject().Remove("Mode");
        var oldLibrary=AiPromptLibrary.Parse(oldNode.ToJsonString());
        if(oldLibrary.FindPrompt(prompt.Id).Mode!=AiProcessingMode.Individual)
            throw new Exception("Legacy prompt did not default to individual mode.");
        if(!oldLibrary.FindPrompt(prompt.Id).Favorite||
            System.Text.Json.JsonSerializer.Serialize(oldLibrary).Contains("PreferredProvider"))
            throw new Exception("Legacy prompt provider hint was not discarded safely.");
        var restored = AiPromptLibrary.Load(path);
        if (!restored.FindPrompt(prompt.Id).Favorite || restored.FindGroup(child.Id).Prompts.Count != 1 || restored.FindPrompt(prompt.Id).Description!="Nur Beschreibung")
            throw new Exception("Prompt persistence or move failed.");
        restored.Import(library);
        if (restored.Groups.Count != 2 || restored.AllGroups().SelectMany(g => g.Prompts).Count() != 2 || restored.AllGroups().SelectMany(g=>g.Prompts).Any(p=>p.Description!="Nur Beschreibung"))
            throw new Exception("Prompt import replaced existing data.");
        restored.Validate();
        restored.MoveGroupBefore(restored.Groups[1].Id,restored.Groups[0].Id);
        if(restored.Groups[1].Id!=theme.Id)throw new Exception("Topic reorder failed.");
        if(AiPricing.ImageOutputUsd(AiProvider.Gemini,"gemini-nano-banana-3","4K")!=.113m ||
            AiPricing.ImageOutputUsd(AiProvider.OpenAI,"unknown",null) is not null)
            throw new Exception("AI price estimate regression.");
        var catalog=Directory.CreateDirectory(Path.Combine(directory,"ai-backup")).FullName;
        var profile=Directory.CreateDirectory(Path.Combine(directory,"ai-profile")).FullName;
        var work=Directory.CreateDirectory(Path.Combine(directory,"ai-work")).FullName;
        new LocalDatabase(Path.Combine(catalog,"pcasa.db")).Initialize();
        library.Save(Path.Combine(profile,"ai-prompts.json"));
        File.WriteAllText(Path.Combine(profile,"ai-settings.json"),"""{"ProtectedKey":"not-a-real-key"}""");
        var maintenance=new DatabaseMaintenance(catalog,profile,work);
        var archive=Path.Combine(directory,"ai-backup.zip");
        maintenance.Backup(archive,settings:DatabaseMaintenance.SettingsSelection.Granular(["KI-Prompt-Bibliothek"]));
        using(var zip=ZipFile.OpenRead(archive))
            if(zip.GetEntry("settings/program/ai-prompts.json") is null||
                zip.Entries.Any(e=>e.FullName.Contains("ai-settings.json")))
                throw new Exception("AI library backup or credential exclusion failed.");
        if(!maintenance.InspectBackupDetails(archive).AvailableCategories!.SequenceEqual(new[]{"KI-Prompt-Bibliothek"}))
            throw new Exception("AI library archive category discovery failed.");
        var promptsPath=Path.Combine(profile,"ai-prompts.json");
        var credentialsPath=Path.Combine(profile,"ai-settings.json");
        AiPromptLibrary.Empty().Save(promptsPath);
        const string localCredentials="{\"ProtectedKey\":\"local-credential\"}";
        File.WriteAllText(credentialsPath,localCredentials);
        maintenance.Restore(archive,[],settings:DatabaseMaintenance.SettingsSelection.Granular([]),restoreCatalog:false);
        if(AiPromptLibrary.Load(promptsPath).Groups.Count!=0)
            throw new Exception("Unchecked AI library was restored.");
        maintenance.Restore(archive,[],settings:DatabaseMaintenance.SettingsSelection.Granular(["KI-Prompt-Bibliothek"]),restoreCatalog:false);
        var restoredBackup=AiPromptLibrary.Load(promptsPath);
        if(restoredBackup.FindPrompt(prompt.Id)!=library.FindPrompt(prompt.Id)||
            restoredBackup.FindGroup(child.Id).Prompts.Single().Id!=prompt.Id||
            File.ReadAllText(credentialsPath)!=localCredentials)
            throw new Exception("AI library restore lost prompts or changed local credentials.");
        using(var usage=System.Text.Json.JsonDocument.Parse("""{"input_tokens_details":{"image_tokens":100,"text_tokens":20},"output_tokens":1000}"""))
            if(AiPricing.FromUsage(AiProvider.OpenAI,"gpt-image-2.6-flare",usage.RootElement)!=.0309m)
                throw new Exception("Usage estimate rate regression.");
        if(AiPricing.OpenAiOutput("gpt-image-2.6-flare","1024x1024","low")!=.02472m ||
           AiPricing.OpenAiOutput("gpt-image-2.5-sunburst-2026-09-08","1024x1024","low")!=.00588m ||
           AiPricing.OpenAiOutput("unverified","1024x1024","low") is not null ||
           AiPricing.OpenAiOutput("gpt-image-2.6-flare","auto","low") is not null)
            throw new Exception("OpenAI published calculator or unknown-rate regression.");
        var modelCatalog=AiModelCatalog.Present(AiProvider.Gemini,[new("one","Nano Banana 2.0"),new("two","Nano Banana 2.0"),new("one","Nano Banana 2.0")]);
        if(modelCatalog.Count!=2||modelCatalog.Select(m=>m.Name).Distinct().Count()!=2)
            throw new Exception("Model identity deduplication/disambiguation failed.");
        var generated = AiFileName.Suggest(null, "NanoBanana", "Aquarell", "png", new DateTime(2026, 12, 29));
        if (!AiFileName.HasSuggestedSuffix(generated,"NanoBanana","Aquarell") || AiFileName.HasSuggestedSuffix("manueller-Name.png","NanoBanana","Aquarell"))throw new Exception("AI filename provenance failed.");
        if (generated != "20261229_NanoBanana_Aquarell.png") throw new Exception("AI naming failed.");
        var occupied=Path.Combine(directory,generated);
        File.WriteAllText(occupied,"collision");
        var nextName=AiFileName.NextAvailable(occupied);
        if(Path.GetFileName(nextName)!="20261229_NanoBanana_Aquarell-2.png"||
            !AiFileName.HasSuggestedSuffix(nextName,"NanoBanana","Aquarell")||
            !AiFileName.HasSuggestedSuffix("20261229_NanoBanana_Aquarell-Kopie-2.png","NanoBanana","Aquarell"))
            throw new Exception("AI collision names must use numbers, never -Kopie.");
        var reserved=new HashSet<string>(StringComparer.OrdinalIgnoreCase){nextName};
        if(Path.GetFileName(AiFileName.NextAvailable(occupied,reserved))!="20261229_NanoBanana_Aquarell-3.png")
            throw new Exception("AI batch copy must not reuse a reserved name.");
        var count = 0;
        using var http = new HttpClient(new Transport(async request =>
        {
            count++;
            var body = await request.Content!.ReadAsStringAsync();
            if (request.RequestUri!.Host == "api.openai.com")
            {
                if (request.Headers.Authorization?.Parameter != "test-key")throw new Exception("OpenAI auth failed.");
                if(request.RequestUri.AbsolutePath=="/v1/images/generations")
                {
                    if(body.Contains("image\":"))throw new Exception("Generation must not send source image.");
                }
                else if(request.RequestUri.AbsolutePath!="/v1/images/edits"||
                    !body.Contains("input.png")||!body.Contains("Content-Type: image/png",StringComparison.OrdinalIgnoreCase)||request.Content!.Headers.ContentType?.MediaType!="multipart/form-data")
                    throw new Exception("OpenAI edit transport mismatch.");
                return Reply("""{"data":[{"b64_json":"AQID"}],"usage":{"total_tokens":1}}""");
            }
            if (!request.Headers.Contains("x-goog-api-key") || request.RequestUri.Query.Length != 0 ||
                !body.Contains("inlineData") || !body.Contains("image/png") || !body.Contains("AQID"))
                throw new Exception("Gemini edit transport mismatch.");
            return Reply("""{"candidates":[{"content":{"parts":[{"inlineData":{"mimeType":"image/png","data":"AQID"}}]}}]}""");
        }));
        var client = new AiImageClient(http);
        var output = await client.ExecuteAsync(new(AiProvider.OpenAI, "gpt-image-2.6-flare", "new", null), "test-key", null, default);
        if (!output.Bytes.SequenceEqual(new byte[] {1,2,3}) || output.Usage is null)
            throw new Exception("OpenAI response decode failed.");
        output = await client.ExecuteAsync(new(AiProvider.Gemini, "gemini-nano-banana-3", "edit",
            new(new byte[] {1,2,3}, "image/png")), "test-key", null, default);
        if (output.Bytes.Length != 3 || count != 2) throw new Exception("Gemini response decode failed.");
        await client.ExecuteAsync(new(AiProvider.OpenAI,"gpt-image-2.6-flare","edit",new(new byte[]{1,2,3},"image/png")),
            "test-key",null,default);
        if(count!=3)throw new Exception("OpenAI edit not sent once.");
        var inputs=new AiImageInput[]{new([1],"image/png"),new([2],"image/png"),new([3],"image/jpeg")};
        var reference=new AiImageInput([4],"image/png");
        var multiTemplate=new AiImageRequest(AiProvider.OpenAI,"gpt-image-2.6-flare","series",null);
        var multi=AiSeriesPlan.ForTarget(multiTemplate,AiProcessingMode.References,inputs,1,[reference]);
        if(multi.Input!=inputs[1]||!multi.ContextImages!.SequenceEqual(new[]{inputs[0],inputs[2],reference}))
            throw new Exception("Series target/context association lost.");
        try{AiSeriesPlan.ValidateSelection(AiProcessingMode.Series,AiProvider.Gemini,"gemini-nano-banana-3",15,0);throw new Exception("Series limit not enforced.");}
        catch(ArgumentException){}
        try{AiSeriesPlan.ValidateSelection(AiProcessingMode.References,AiProvider.OpenAI,"gpt-image-2.6-flare",1,0);throw new Exception("Missing reference accepted.");}
        catch(ArgumentException){}
        if(AiSeriesPlan.ForTarget(multiTemplate,AiProcessingMode.Individual,inputs,1,[]).ContextImages is not null)
            throw new Exception("Individual mode sent unrelated targets.");
        using var multiHttp=new HttpClient(new Transport(async request=>
        {
            if(request.RequestUri!.Host=="api.openai.com")
            {
                var body=await request.Content!.ReadAsStringAsync();
                var previous=-1;
                foreach(var name in new[]{"input.png","context-1.png","context-2.jpg","context-3.png"})
                {
                    var pos=body.IndexOf(name,StringComparison.Ordinal);
                    if(pos<=previous)throw new Exception("OpenAI sent wrong image order.");
                    previous=pos;
                }
                if(request.Content.Headers.ContentType?.MediaType!="multipart/form-data"||!body.Contains("image[]"))
                    throw new Exception("OpenAI multipart array missing.");
                return Reply("""{"data":[{"b64_json":"AQID"}]}""");
            }
            var bytes=await request.Content!.ReadAsByteArrayAsync();
            if(bytes.LongLength!=AiImageClient.GeminiInlineSize(multi with {Provider=AiProvider.Gemini,Model="gemini-nano-banana-3"}))
                throw new Exception("Gemini inline size estimate does not equal wire bytes.");
            using var json=System.Text.Json.JsonDocument.Parse(bytes);
            var parts=json.RootElement.GetProperty("contents")[0].GetProperty("parts");
            if(parts.GetArrayLength()!=5||parts[1].GetProperty("inlineData").GetProperty("data").GetString()!="Ag==")
                throw new Exception("Gemini sent wrong target/context order.");
            return Reply("""{"candidates":[{"content":{"parts":[{"inlineData":{"mimeType":"image/png","data":"AQID"}}]}}]}""");
        }));
        var multiClient=new AiImageClient(multiHttp);
        await multiClient.ExecuteAsync(multi,"test-key",null,default);
        await multiClient.ExecuteAsync(multi with {Provider=AiProvider.Gemini,Model="gemini-nano-banana-3"},"test-key",null,default);
        var geminiSeries=multiTemplate with {Provider=AiProvider.Gemini,Model="gemini-nano-banana-3"};
        var runs=AiSeriesPlan.PlanRuns(geminiSeries,AiProcessingMode.Series,21,i=>new AiImageInput([(byte)i],"image/png"),[]);
        if(!runs.SequenceEqual(new[]{(0,14),(14,7)}))throw new Exception("21 Gemini targets must split into 14 + 7, without reordering.");
        if(!AiSeriesPlan.ReferenceIndices(14).SequenceEqual(new[]{0,6,13}))
            throw new Exception("Cross-run references must span the preceding run.");
        var finalSingleton=AiSeriesPlan.PlanRuns(geminiSeries,AiProcessingMode.Series,15,i=>inputs[0],[]);
        if(!finalSingleton.SequenceEqual(new[]{(0,14),(14,1)}))
            throw new Exception("A final singleton with paid anchors must not be discarded.");
        var withRefs=AiSeriesPlan.PlanRuns(geminiSeries,AiProcessingMode.References,21,i=>inputs[0],[reference]);
        if(!withRefs.SequenceEqual(new[]{(0,13),(13,8)}))
            throw new Exception("User reference and generated references must both consume provider slots.");
        var countFit=AiSeriesPlan.FitPrefix(multiTemplate,AiProcessingMode.Series,
            Enumerable.Repeat(inputs[0],17).ToArray(),[]);
        if(countFit.Count!=16||countFit.Reason is null)throw new Exception("Count limit did not retain the first 16 targets.");
        var tooLarge=new AiImageInput(new byte[(int)AiSeriesPlan.OpenAiImageBytes],"image/png");
        var sizeFit=AiSeriesPlan.FitPrefix(multiTemplate,AiProcessingMode.Series,
            new[]{inputs[0],inputs[1],tooLarge,inputs[2]},[]);
        if(sizeFit.Count!=2||sizeFit.Reason is null)throw new Exception("Size limit must omit an entire suffix, not reorder images.");
        if(AiSeriesPlan.FitPrefix(multiTemplate,AiProcessingMode.References,inputs,[tooLarge]).Count!=0)
            throw new Exception("Reference image must not be silently omitted.");
        var geminiLarge=multiTemplate with {Provider=AiProvider.Gemini,Model="gemini-nano-banana-3",Input=tooLarge,ContextImages=[tooLarge]};
        if(!AiImageClient.RequiresGeminiFiles(geminiLarge))throw new Exception("Gemini Files API fallback missing.");
        int uploads=0,deleted=0,generatedCount=0;
        using var fileHttp=new HttpClient(new Transport(async request=>
        {
            var path=request.RequestUri!.AbsolutePath;
            if(path=="/upload/v1beta/files")
            {
                var reply=Reply("{}");
                reply.Headers.Add("X-Goog-Upload-URL","https://generativelanguage.googleapis.com/upload/test");
                return reply;
            }
            if(path=="/upload/test")
            {
                uploads++;
                if(request.Content!.Headers.ContentLength!=AiSeriesPlan.OpenAiImageBytes)throw new Exception("Files API upload size mismatch.");
                return Reply(System.Text.Json.JsonSerializer.Serialize(new {file=new {name=$"files/f{uploads}",uri=$"https://generativelanguage.googleapis.com/v1beta/files/f{uploads}"}}));
            }
            if(request.Method==HttpMethod.Delete){deleted++;return Reply("{}");}
            var body=await request.Content!.ReadAsStringAsync();
            if(!body.Contains("fileData")||!body.Contains("/files/f1")||!body.Contains("/files/f2")||body.Contains("inlineData"))
                throw new Exception("Gemini uploaded references not used in paid request.");
            generatedCount++;
            return Reply("""{"candidates":[{"content":{"parts":[{"inlineData":{"mimeType":"image/png","data":"AQID"}}]}}]}""");
        }));
        await new AiImageClient(fileHttp).ExecuteAsync(geminiLarge,"test-key",null,default);
        if(uploads!=2||deleted!=2||generatedCount!=1)throw new Exception("Files API lifecycle mismatch.");
        using var ambiguousHttp=new HttpClient(new Transport(_=>Task.FromResult(Reply(
            """{"data":[{"b64_json":"AQID"},{"b64_json":"AQID"}]}"""))));
        try{await new AiImageClient(ambiguousHttp).ExecuteAsync(multi,"test-key",null,default);throw new Exception("Ambiguous outputs accepted.");}
        catch(InvalidDataException){}
        var attempts = 0;
        using var failedHttp = new HttpClient(new Transport(_ =>
        {
            attempts++;
            return Task.FromResult(Reply("{}", HttpStatusCode.ServiceUnavailable));
        }));
        try
        {
            await new AiImageClient(failedHttp).ExecuteAsync(new(AiProvider.OpenAI, "gpt-image-2.6-flare", "new", null), "test-key", null, default);
            throw new Exception("HTTP error ignored.");
        }
        catch (HttpRequestException) { }
        if (attempts != 1) throw new Exception("Paid API call retried.");
        using var rejectedHttp=new HttpClient(new Transport(_=>Task.FromResult(Reply(
            """{"error":{"message":"Incorrect API key: test-key; try again","code":"invalid_api_key"}}""",HttpStatusCode.Unauthorized))));
        try
        {
            await new AiImageClient(rejectedHttp).ExecuteAsync(new(AiProvider.OpenAI,"gpt-image-2.6-flare","new",null),"test-key",null,default);
            throw new Exception("Expected provider error.");
        }
        catch(HttpRequestException ex)
        {
            if(ex.StatusCode!=HttpStatusCode.Unauthorized||!ex.Message.Contains("Incorrect API key")||!ex.Message.Contains("invalid_api_key")||ex.Message.Contains("test-key"))
                throw new Exception("Provider error detail/redaction failed: "+ex.Message);
        }
        Console.WriteLine("AI prompt library, naming, transport and no-retry regressions passed.");
    }
}
