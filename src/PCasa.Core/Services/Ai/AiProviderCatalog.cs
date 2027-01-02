using System.Text.Json;
using System.Globalization;

namespace PCasa.App.Services.Ai;

/// <summary>One public, version-independent provider table. The authenticated
/// provider model-list APIs remain authoritative for availability; they do not
/// publish image count or byte quotas. Never send provider keys to GitHub.</summary>
public static class AiProviderCatalog
{
    internal sealed record Model(int? MaxImages=null,string? Description=null,string? Grid=null,
        string[]? Sizes=null,Dictionary<string,decimal>? Output=null,decimal[]? Rates=null);
    internal sealed record Catalog(string Date,int OpenAiMaxImages,long OpenAiImageBytes,
        long GeminiInlineBytes,long GeminiFileBytes,long GeminiProjectBytes,
        decimal OpenAiImageInputRate,decimal OpenAiTextRate,decimal OpenAiOutputRate,
        Dictionary<string,Model> Models);
    private static readonly Catalog BuiltIn=ReadEmbedded();
    private static Catalog _current=BuiltIn;
    internal static Catalog Current=>Volatile.Read(ref _current);
    private static readonly SemaphoreSlim RefreshGate=new(1,1);
    private static DateTime _nextRefresh;
    private static Catalog ReadEmbedded()
    {
        using var stream=typeof(AiProviderCatalog).Assembly.GetManifestResourceStream("PCasa.Ai.ProviderCatalog.json")
            ??throw new InvalidDataException("Missing provider catalog.");
        return Parse(JsonSerializer.Deserialize<Catalog>(stream));
    }
    private static Catalog Parse(Catalog? c)
    {
        if(c is null||!DateTime.TryParseExact(c.Date,"dd.MM.yyyy",CultureInfo.InvariantCulture,DateTimeStyles.None,out _)||
            c.OpenAiMaxImages<=0||c.OpenAiImageBytes<=0||c.GeminiInlineBytes<=0||
            c.GeminiFileBytes<c.GeminiInlineBytes||c.GeminiProjectBytes<c.GeminiFileBytes||
            c.OpenAiImageInputRate<=0||c.OpenAiTextRate<=0||c.OpenAiOutputRate<=0||
            c.Models is null||c.Models.Count==0||c.Models.Any(x=>x.Value is null||
                x.Value.MaxImages is <=0||x.Value.Output?.Values.Any(v=>v<=0)==true||
                x.Value.Rates is { } rates&&(rates.Length!=3||rates.Any(v=>v<=0))))
            throw new InvalidDataException("Invalid provider catalog.");
        return c;
    }
    internal static Model? Find(string model)=>Current.Models.GetValueOrDefault(AiModelCatalog.Family(model));
    public static async Task RefreshAsync(string profile,CancellationToken token=default)
    {
        await RefreshGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if(DateTime.UtcNow<_nextRefresh)return;
            _nextRefresh=DateTime.UtcNow.AddHours(6);
            var cache=Path.Combine(profile,"ai-provider-catalog.json");
            try
            {
                if(File.Exists(cache))
                {
                    var local=Parse(JsonSerializer.Deserialize<Catalog>(await File.ReadAllTextAsync(cache,token).ConfigureAwait(false)));
                    if(IsAtLeastAsRecent(local,Current))Volatile.Write(ref _current,local);
                }
            }
            catch(Exception ex) when(ex is not OperationCanceledException){}
            try
            {
                using var http=new HttpClient{Timeout=TimeSpan.FromSeconds(4)};
                var json=await http.GetStringAsync("https://raw.githubusercontent.com/jjs-hamburg/PCasa/main/src/PCasa.Core/Services/Ai/provider-catalog.json",token).ConfigureAwait(false);
                var remote=Parse(JsonSerializer.Deserialize<Catalog>(json));
                if(!IsAtLeastAsRecent(remote,Current))return;
                Volatile.Write(ref _current,remote);
                Directory.CreateDirectory(profile);
                var temp=cache+"."+Guid.NewGuid().ToString("N")+".tmp";
                try{await File.WriteAllTextAsync(temp,json,token).ConfigureAwait(false);File.Move(temp,cache,true);}
                finally{if(File.Exists(temp))File.Delete(temp);}
            }
            catch(Exception ex) when(ex is not OperationCanceledException||!token.IsCancellationRequested){}
        }
        finally{RefreshGate.Release();}
    }
    private static bool IsAtLeastAsRecent(Catalog a,Catalog b)=>
        DateTime.ParseExact(a.Date,"dd.MM.yyyy",CultureInfo.InvariantCulture)>=DateTime.ParseExact(b.Date,"dd.MM.yyyy",CultureInfo.InvariantCulture);
}
