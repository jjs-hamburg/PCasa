using System.Net;
using System.Text;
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
        var library = AiPromptLibrary.Empty();
        var theme = library.AddGroup("Optimierung");
        var child = library.AddGroup("Farbe", theme.Id);
        var prompt = library.AddPrompt(theme.Id, "Titel", "Text", AiProvider.Gemini);
        library.MovePrompt(prompt.Id, child.Id, 0);
        library.ReplacePrompt(prompt with { Favorite = true });
        try { library.MoveGroup(theme.Id, child.Id, 0); throw new Exception("Cycle accepted."); }
        catch (InvalidOperationException) { }
        var path = Path.Combine(directory, "ai-prompts-test.json");
        library.Save(path);
        var restored = AiPromptLibrary.Load(path);
        if (!restored.FindPrompt(prompt.Id).Favorite || restored.FindGroup(child.Id).Prompts.Count != 1)
            throw new Exception("Prompt persistence or move failed.");
        restored.Import(library);
        if (restored.Groups.Count != 2 || restored.AllGroups().SelectMany(g => g.Prompts).Count() != 2)
            throw new Exception("Prompt import replaced existing data.");
        restored.Validate();
        var generated = AiFileName.Suggest(null, "NanoBanana", "Aquarell", "png", new DateTime(2026, 12, 29));
        if (generated != "20261229_NanoBanana_Aquarell.png") throw new Exception("AI naming failed.");
        var count = 0;
        using var http = new HttpClient(new Transport(async request =>
        {
            count++;
            var body = await request.Content!.ReadAsStringAsync();
            if (request.RequestUri!.Host == "api.openai.com")
            {
                if (request.Headers.Authorization?.Parameter != "test-key" ||
                    request.RequestUri.AbsolutePath != "/v1/images/generations" || body.Contains("image\":"))
                    throw new Exception("Generation must not send source image.");
                return Reply("""{"data":[{"b64_json":"AQID"}],"usage":{"total_tokens":1}}""");
            }
            if (!request.Headers.Contains("x-goog-api-key") || request.RequestUri.Query.Length != 0 ||
                !body.Contains("inlineData") || !body.Contains("AQID"))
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
        Console.WriteLine("AI prompt library, naming, transport and no-retry regressions passed.");
    }
}
