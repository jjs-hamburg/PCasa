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
        if (job.Input is { } input &&
            (!SupportedMime.Contains(input.MimeType) || input.Bytes.Length == 0))
            throw new ArgumentException("Nicht unterstütztes KI-Eingabeformat.");
        AiSeriesPlan.ValidateRequest(job);
        using var request = job.Provider == AiProvider.OpenAI
            ? OpenAiRequest(job, key) : GeminiRequest(job, key);
        progress?.Report(AiPhase.Sending);
        if (request.Content is { } content)
            request.Content = new UploadContent(content, () => progress?.Report(AiPhase.Processing));
        // No automatic paid-request retry. Headers mark the real transition
        // from waiting for the API to receiving its response.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        token = timeout.Token;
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
        if (job.Input is not { } input)
            request.Content = JsonContent.Create(fields);
        else if(job.ContextImages is {Count:>0} context)
        {
            // The documented JSON image-array form avoids ambiguous multipart field names.
            fields["images"]=new[]{input}.Concat(context).Select(image=>new
                {image_url="data:"+image.MimeType+";base64,"+Convert.ToBase64String(image.Bytes)}).ToArray();
            request.Content=JsonContent.Create(fields);
        }
        else
        {
            var multipart = new MultipartFormDataContent();
            foreach (var field in fields)
                multipart.Add(new StringContent(field.Value.ToString()!), field.Key);
            var file = new ByteArrayContent(input.Bytes);
            file.Headers.ContentType = new MediaTypeHeaderValue(input.MimeType);
            multipart.Add(file, "image", "input." + Extension(input.MimeType));
            request.Content = multipart;
        }
        return request;
    }

    private static HttpRequestMessage GeminiRequest(AiImageRequest job, string key)
    {
        var request = Create(job.Provider, key, HttpMethod.Post,
            "models/" + Uri.EscapeDataString(job.Model) + ":generateContent");
        var parts = new List<object> { new { text = job.Prompt } };
        if (job.Input is { } input)
            parts.Add(new { inlineData = new { mimeType = input.MimeType,
                data = Convert.ToBase64String(input.Bytes) } });
        foreach(var image in job.ContextImages??Array.Empty<AiImageInput>())
            parts.Add(new { inlineData = new { mimeType=image.MimeType, data=Convert.ToBase64String(image.Bytes) } });
        var config = new Dictionary<string, object> { ["responseModalities"] = new[] { "TEXT", "IMAGE" } };
        var imageConfig = new Dictionary<string, string>();
        if (job.AspectRatio is { Length: > 0 }) imageConfig["aspectRatio"] = job.AspectRatio;
        if (job.Resolution is { Length: > 0 }) imageConfig["imageSize"] = job.Resolution;
        if (imageConfig.Count > 0) config["imageConfig"] = imageConfig;
        request.Content = JsonContent.Create(new { contents = new[] { new { role = "user", parts } },
            generationConfig = config });
        return request;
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
