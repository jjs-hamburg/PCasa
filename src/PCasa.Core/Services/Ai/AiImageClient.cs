using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace PCasa.App.Services.Ai;

public enum AiProvider { OpenAI, Gemini }
public enum AiPhase { Sending, Processing, Receiving }
public sealed record AiModel(string Id, string Name);
public sealed record AiImageInput(byte[] Bytes, string MimeType);
public sealed record AiImageRequest(AiProvider Provider, string Model, string Prompt,
    AiImageInput? Input, string? AspectRatio = null, string? Resolution = null,
    string? Quality = null, IReadOnlyList<AiImageInput>? ContextImages = null);
public sealed record AiImageResult(byte[] Bytes, string MimeType, JsonElement? Usage);

/// <summary>Single stateless entry point for image generation and editing.
/// No automatic retry: a failed connection may already have incurred charges.</summary>
public sealed class AiImageClient(HttpClient http)
{
    private static readonly Uri OpenAI = new("https://api.openai.com/v1/");
    private static readonly Uri Gemini = new("https://generativelanguage.googleapis.com/v1beta/");
    private static readonly string[] SupportedMime = ["image/png", "image/jpeg", "image/webp"];

    public async Task<IReadOnlyList<AiModel>> ListModelsAsync(AiProvider provider, string key,
        CancellationToken token)
    {
        var models = new List<AiModel>();
        string? page = null;
        do
        {
            var path = "models" + (page is null ? "" : "?pageToken=" + Uri.EscapeDataString(page));
            using var request = Create(provider, key, HttpMethod.Get, path);
            using var response = await http.SendAsync(request, token).ConfigureAwait(false);
            using var json = await ReadAsync(response, provider, key, null, null, token).ConfigureAwait(false);
            if (provider == AiProvider.OpenAI)
            {
                foreach (var model in json.RootElement.GetProperty("data").EnumerateArray())
                {
                    var id = model.GetProperty("id").GetString()!;
                    if (id.StartsWith("gpt-image-", StringComparison.Ordinal))
                        models.Add(new(id, id));
                }
                page = null;
            }
            else
            {
                foreach (var model in json.RootElement.GetProperty("models").EnumerateArray())
                {
                    var name = model.GetProperty("name").GetString()!;
                    if (!name.StartsWith("models/", StringComparison.Ordinal)) continue;
                    var id = name[7..];
                    if (!id.StartsWith("gemini-", StringComparison.Ordinal) ||
                        !(id.Contains("-image", StringComparison.Ordinal) || id.Contains("nano-banana", StringComparison.Ordinal)) ||
                        !model.TryGetProperty("supportedGenerationMethods", out var methods) ||
                        !methods.EnumerateArray().Any(m => m.GetString() == "generateContent")) continue;
                    models.Add(new(id, model.TryGetProperty("displayName", out var label)
                        ? label.GetString() ?? id : id));
                }
                page = json.RootElement.TryGetProperty("nextPageToken", out var next) ? next.GetString() : null;
            }
        } while (!string.IsNullOrEmpty(page));
        return AiModelCatalog.Present(provider, models);
    }

    public async Task<AiImageResult> ExecuteAsync(AiImageRequest job, string key,
        IProgress<AiPhase>? progress, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(job.Model);
        ArgumentException.ThrowIfNullOrWhiteSpace(job.Prompt);
        if (job.Model.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_' and not '.'))
            throw new ArgumentException("Ungültige Modell-ID.");
        AiSeriesPlan.ValidateRequest(job);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        token = timeout.Token;
        var uploaded=new List<GeminiUpload>();
        try
        {
            if(job.Provider==AiProvider.Gemini&&RequiresGeminiFiles(job))
            {
                foreach(var image in AiSeriesPlan.Images(job))
                {
                    var file=await UploadGeminiFileAsync(job,key,image,token).ConfigureAwait(false);
                    uploaded.Add(file);
                    await WaitGeminiFileReadyAsync(job,key,file,token).ConfigureAwait(false);
                }
            }
            using var request = job.Provider == AiProvider.OpenAI
                ? OpenAiRequest(job, key) : GeminiRequest(job, key, uploaded);
            // Uploading through the free Files API is not a paid generation.
            token.ThrowIfCancellationRequested();
            progress?.Report(AiPhase.Sending);
            if (request.Content is { } content)
                request.Content = new UploadContent(content, () => progress?.Report(AiPhase.Processing));
            // No automatic paid-request retry. Headers mark the real transition.
            using var response = await http.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            progress?.Report(AiPhase.Receiving);
            using var json = await ReadAsync(response, job.Provider, key, job.Model, job.Prompt, token).ConfigureAwait(false);
            if(job.ContextImages is {Count:>0})
            {
                int images=job.Provider==AiProvider.OpenAI
                    ?json.RootElement.GetProperty("data").EnumerateArray().Count(i=>i.TryGetProperty("b64_json",out _))
                    :json.RootElement.GetProperty("candidates").EnumerateArray().Where(c=>c.TryGetProperty("content",out _))
                        .SelectMany(c=>c.GetProperty("content").GetProperty("parts").EnumerateArray())
                        .Count(p=>(!p.TryGetProperty("thought",out var thought)||thought.ValueKind!=JsonValueKind.True)&&p.TryGetProperty("inlineData",out _));
                if(images!=1)throw new InvalidDataException("KI hat nicht genau ein Zielbild zurückgegeben; keine automatische Zuordnung.");
            }
            return job.Provider == AiProvider.OpenAI ? ParseOpenAi(json.RootElement) : ParseGemini(json.RootElement);
        }
        finally
        {
            // Delete only files created by this request (including failure and
            // cancellation). Google expires any unreachable files after 48h.
            using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            foreach(var file in uploaded)
                try
                {
                    using var delete=Create(AiProvider.Gemini,key,HttpMethod.Delete,file.Name);
                    using var response=await http.SendAsync(delete,cleanup.Token).ConfigureAwait(false);
                }
                catch(HttpRequestException){} catch(OperationCanceledException){}
        }
    }


    private sealed class UploadContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly Action _sent;
        public UploadContent(HttpContent inner, Action sent)
        {
            _inner = inner; _sent = sent;
            foreach (var header in inner.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await _inner.CopyToAsync(stream, context, cancellationToken).ConfigureAwait(false);
            _sent();
        }
        protected override bool TryComputeLength(out long length)
        {
            length = _inner.Headers.ContentLength ?? 0;
            return _inner.Headers.ContentLength is not null;
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private static HttpRequestMessage Create(AiProvider provider, string key, HttpMethod method, string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var request = new HttpRequestMessage(method, new Uri(provider == AiProvider.OpenAI ? OpenAI : Gemini, path));
        if (provider == AiProvider.OpenAI)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        else
            request.Headers.Add("x-goog-api-key", key);
        return request;
    }

    private static HttpRequestMessage OpenAiRequest(AiImageRequest job, string key)
    {
        var request = Create(job.Provider, key, HttpMethod.Post,
            job.Input is null ? "images/generations" : "images/edits");
        var fields = new Dictionary<string, object> { ["model"] = job.Model,
            ["prompt"] = job.Prompt, ["n"] = 1, ["output_format"] = "png" };
        if (job.Resolution is { Length: > 0 }) fields["size"] = job.Resolution;
        if (job.Quality is { Length: > 0 }) fields["quality"] = job.Quality;
        if (job.Input is null)
            request.Content = JsonContent.Create(fields);
        else
        {
            var multipart = new MultipartFormDataContent();
            foreach (var field in fields)
                multipart.Add(new StringContent(field.Value.ToString()!), field.Key);
            var images=AiSeriesPlan.Images(job);
            for(int i=0;i<images.Length;i++)
            {
                var image=images[i];
                var file = new ByteArrayContent(image.Bytes);
                file.Headers.ContentType = new MediaTypeHeaderValue(image.MimeType);
                multipart.Add(file, images.Length==1?"image":"image[]",(i==0?"input":$"context-{i}")+"."+Extension(image.MimeType));
            }
            request.Content = multipart;
        }
        return request;
    }

    private sealed record GeminiUpload(string Name,string Uri,string? State);

    private static object GeminiPayload(AiImageRequest job,IReadOnlyList<GeminiUpload> uploaded,bool measure=false)
    {
        var parts = new List<object> { new { text = job.Prompt } };
        var images=AiSeriesPlan.Images(job);
        for(int i=0;i<images.Length;i++)
        {
            var image=images[i];
            if(uploaded.Count>0)parts.Add(new { fileData = new { mimeType=image.MimeType, fileUri=uploaded[i].Uri } });
            else parts.Add(new { inlineData = new { mimeType=image.MimeType, data=measure?Array.Empty<byte>():image.Bytes } });
        }
        var config = new Dictionary<string, object> { ["responseModalities"] = new[] { "TEXT", "IMAGE" } };
        var imageConfig = new Dictionary<string, string>();
        if (job.AspectRatio is { Length: > 0 }) imageConfig["aspectRatio"] = job.AspectRatio;
        if (job.Resolution is { Length: > 0 }) imageConfig["imageSize"] = job.Resolution;
        if (imageConfig.Count > 0) config["imageConfig"] = imageConfig;
        return new { contents = new[] { new { role = "user", parts } }, generationConfig = config };
    }

    // System.Text.Json writes byte[] as unescaped Base64. Measure the exact
    // envelope with empty arrays, then add the encoded byte counts without
    // allocating another potentially hundreds-of-megabytes JSON string.
    public static long GeminiInlineSize(AiImageRequest job)
        =>JsonSerializer.SerializeToUtf8Bytes(GeminiPayload(job,[],true),JsonSerializerOptions.Web).LongLength+
            AiSeriesPlan.Images(job).Sum(i=>4*((i.Bytes.LongLength+2)/3));

    public static bool RequiresGeminiFiles(AiImageRequest job)=>GeminiInlineSize(job)>AiSeriesPlan.GeminiInlineBytes;

    private static HttpRequestMessage GeminiRequest(AiImageRequest job, string key,IReadOnlyList<GeminiUpload> uploaded)
    {
        var request = Create(job.Provider, key, HttpMethod.Post,
            "models/" + Uri.EscapeDataString(job.Model) + ":generateContent");
        request.Content = JsonContent.Create(GeminiPayload(job,uploaded));
        return request;
    }

    private async Task<GeminiUpload> UploadGeminiFileAsync(AiImageRequest job,string key,AiImageInput image,CancellationToken token)
    {
        using var start=Create(AiProvider.Gemini,key,HttpMethod.Post,"/upload/v1beta/files");
        start.Headers.Add("X-Goog-Upload-Protocol","resumable");
        start.Headers.Add("X-Goog-Upload-Command","start");
        start.Headers.Add("X-Goog-Upload-Header-Content-Length",image.Bytes.LongLength.ToString(System.Globalization.CultureInfo.InvariantCulture));
        start.Headers.Add("X-Goog-Upload-Header-Content-Type",image.MimeType);
        start.Content=JsonContent.Create(new {file=new {display_name="PCasa"}});
        using var started=await http.SendAsync(start,token).ConfigureAwait(false);
        if(!started.IsSuccessStatusCode)
        {
            using var error=await ReadAsync(started,job.Provider,key,job.Model,job.Prompt,token).ConfigureAwait(false);
        }
        if(!started.Headers.TryGetValues("X-Goog-Upload-URL",out var values)||
            !Uri.TryCreate(values.FirstOrDefault(),UriKind.Absolute,out var uri)||uri.Scheme!="https"||uri.Host!=Gemini.Host)
            throw new InvalidDataException("Gemini: ungültige Upload-Adresse.");
        using var finish=new HttpRequestMessage(HttpMethod.Post,uri);
        finish.Headers.Add("X-Goog-Upload-Offset","0");
        finish.Headers.Add("X-Goog-Upload-Command","upload, finalize");
        finish.Content=new ByteArrayContent(image.Bytes);
        finish.Content.Headers.ContentType=new MediaTypeHeaderValue(image.MimeType);
        using var completed=await http.SendAsync(finish,token).ConfigureAwait(false);
        using var json=await ReadAsync(completed,job.Provider,key,job.Model,job.Prompt,token).ConfigureAwait(false);
        var file=json.RootElement.GetProperty("file");
        var name=file.GetProperty("name").GetString()??"";
        var fileUri=file.GetProperty("uri").GetString()??"";
        if(!name.StartsWith("files/",StringComparison.Ordinal)||name.Length<=6||
            name[6..].Any(c=>!char.IsAsciiLetterOrDigit(c)&&c!='-'&&c!='_')||
            !Uri.TryCreate(fileUri,UriKind.Absolute,out var parsed)||parsed.Scheme!="https"||parsed.Host!=Gemini.Host)
            throw new InvalidDataException("Gemini: ungültige Dateireferenz.");
        return new(name,fileUri,file.TryGetProperty("state",out var state)?state.GetString():null);
    }

    private async Task WaitGeminiFileReadyAsync(AiImageRequest job,string key,GeminiUpload file,CancellationToken token)
    {
        var state=file.State;
        while(state=="PROCESSING")
        {
            await Task.Delay(TimeSpan.FromSeconds(1),token).ConfigureAwait(false);
            using var request=Create(AiProvider.Gemini,key,HttpMethod.Get,file.Name);
            using var response=await http.SendAsync(request,token).ConfigureAwait(false);
            using var json=await ReadAsync(response,job.Provider,key,job.Model,job.Prompt,token).ConfigureAwait(false);
            state=json.RootElement.GetProperty("state").GetString();
        }
        if(state is not (null or "ACTIVE"))throw new InvalidDataException("Gemini: hochgeladene Datei nicht verfügbar.");
    }

    private static async Task<JsonDocument> ReadAsync(HttpResponseMessage response, AiProvider provider,
        string key, string? model, string? prompt, CancellationToken token)
    {
        if (!response.IsSuccessStatusCode)
        {
            var detail = "";
            // Only bounded, structured error fields; never echo the raw HTTP body.
            try
            {
                await using var errorStream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                var buffer = new byte[65537];
                int count = 0, read;
                while (count < buffer.Length && (read = await errorStream.ReadAsync(buffer.AsMemory(count), token)) > 0) count += read;
                if (count < buffer.Length)
                {
                    using var error = JsonDocument.Parse(buffer.AsMemory(0,count));
                    if (error.RootElement.TryGetProperty("error", out var fields) && fields.ValueKind == JsonValueKind.Object)
                    {
                        string Get(string field) => fields.TryGetProperty(field,out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                        string Clean(string value)
                        {
                            foreach(var secret in new[]{key,prompt is {Length: > 12}?prompt:null})
                                if(!string.IsNullOrEmpty(secret)) value=value.Replace(secret,"[entfernt]",StringComparison.Ordinal);
                            value=System.Text.RegularExpressions.Regex.Replace(value,@"(?i)sk-[a-z0-9_.*-]+|AIza[a-zA-Z0-9_.*-]+|Bearer\s+\S+|data:[^\s]+|[A-Za-z0-9+/=_-]{40,}","[entfernt]");
                            return new string(value.Where(c=>!char.IsControl(c)||c==' ').Take(700).ToArray());
                        }
                        var code=Clean(Get(provider==AiProvider.OpenAI?"code":"status"));
                        var message=Clean(Get("message"));
                        detail=string.Join(" – ",new[]{code,message}.Where(x=>x.Length>0));
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException) { }
            throw new HttpRequestException($"{provider} · {model ?? "Modellliste"} · HTTP {(int)response.StatusCode}"+
                (detail.Length>0?": "+detail:"."), null, response.StatusCode);
        }
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
    }

    private static AiImageResult ParseOpenAi(JsonElement root)
    {
        if (root.TryGetProperty("data", out var items))
            foreach (var item in items.EnumerateArray())
                if (item.TryGetProperty("b64_json", out var image))
                    return Result(image, "image/png", root, "usage");
        throw new InvalidDataException("OpenAI hat kein Bild zurückgegeben.");
    }

    private static AiImageResult ParseGemini(JsonElement root)
    {
        if (root.TryGetProperty("candidates", out var candidates))
            foreach (var candidate in candidates.EnumerateArray())
                if (candidate.TryGetProperty("content", out var content) &&
                    content.TryGetProperty("parts", out var parts))
                    foreach (var part in parts.EnumerateArray())
                        if ((!part.TryGetProperty("thought", out var thought) || thought.ValueKind != JsonValueKind.True) &&
                            part.TryGetProperty("inlineData", out var data) &&
                            data.TryGetProperty("mimeType", out var mime) &&
                            mime.GetString() is { } format && SupportedMime.Contains(format) &&
                            data.TryGetProperty("data", out var image))
                            return Result(image, format, root, "usageMetadata");
        throw new InvalidDataException("Gemini hat kein Bild zurückgegeben.");
    }

    private static AiImageResult Result(JsonElement encoded, string mime, JsonElement root, string usageName)
    {
        var bytes = encoded.GetBytesFromBase64();
        if (bytes.Length == 0) throw new InvalidDataException("Leeres KI-Ergebnis.");
        return new(bytes, mime, root.TryGetProperty(usageName, out var usage) ? usage.Clone() : null);
    }

    public static string Extension(string mime) => mime switch
    {
        "image/png" => "png", "image/jpeg" => "jpg", "image/webp" => "webp",
        _ => throw new ArgumentException("Nicht unterstütztes Bildformat.")
    };
}
