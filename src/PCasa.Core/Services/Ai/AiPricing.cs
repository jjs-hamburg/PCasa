using System.Text.Json;

namespace PCasa.App.Services.Ai;

/// <summary>Published standard-tier image output charges, not the total
/// request price or an invoice. Input and text/thinking can add charges.
/// Unknown/new model IDs do not inherit an assumed price.</summary>
public static class AiPricing
{
    // Checked 2026-12-29 against https://ai.google.dev/gemini-api/docs/pricing.
    public static string PriceDate=>AiProviderCatalog.Current.Date;
    public static decimal? ImageOutputUsd(AiProvider provider, string model, string? resolution, string? quality = null)
    {
        if (provider == AiProvider.OpenAI)
            return OpenAiOutput(model,resolution,quality);
        if (provider != AiProvider.Gemini) return null;
        var values=AiProviderCatalog.Find(model)?.Output;
        return values is not null&&values.TryGetValue(resolution??"1K",out var price)?price:null;
    }

    // Published OpenAI calculator (image generation guide, 29.12.2026).
    // Explicit size and quality are required; auto is not a fixed price.
    public static decimal? OpenAiOutput(string model,string? resolution,string? quality)
    {
        var policy=AiProviderCatalog.Find(model)?.Grid;
        bool old=policy=="old",current=policy=="current";
        if(policy is not ("old" or "current" or "standard"))return null;
        int grid=quality switch {"low"=>16,"medium"=>old?48:24,"high"=>old?96:48,"xhigh" when !old=>64,"max" when !old=>96,_=>0};
        var dimensions=resolution?.Split('x');
        if(grid==0||dimensions?.Length!=2||!int.TryParse(dimensions[0],out int width)||!int.TryParse(dimensions[1],out int height)||width<=0||height<=0)return null;
        long pixels=(long)width*height;
        if(width%16!=0||height%16!=0||pixels<655360||pixels>8294400||Math.Max(width,height)>3840||Math.Max(width,height)>3L*Math.Min(width,height))return null;
        var shortGrid=Math.Round((decimal)grid*Math.Min(width,height)/Math.Max(width,height),MidpointRounding.ToEven);
        var tokens=Math.Ceiling(grid*shortGrid*(2000000m+pixels)/4000000m);
        if(current)tokens=Math.Ceiling(tokens*(quality switch {"low"=>4.2m,"medium"=>3.3m,_=>1m}));
        return tokens*AiProviderCatalog.Current.OpenAiOutputRate/1000000m;
    }

    public static string OutputDescription(AiProvider provider,string model,string? size,string? quality)
    {
        var price=ImageOutputUsd(provider,model,size,quality);
        if(price is decimal p)return $"Bild-Ausgabe ca. {p:0.00000} USD + Eingabe/Text";
        if(provider==AiProvider.OpenAI)
        {
            var referenceSize=string.IsNullOrEmpty(size)||size=="auto"?"1024x1024":size;
            var referenceQuality=string.IsNullOrEmpty(quality)||quality=="auto"?"medium":quality;
            if(OpenAiOutput(model,referenceSize,referenceQuality) is decimal reference)
                return $"Auto: Referenz {referenceSize}/{referenceQuality} ca. {reference:0.00000} USD + Eingabe/Text; tatsächlicher Preis offen.";
        }
        return "Preis nicht zuverlässig vorab ermittelbar.";
    }

    // Estimates only when all required billed modalities can be identified.
    // Unknown rates, missing token breakdowns or nonstandard service tiers
    // are deliberately not priced as zero.
    public static decimal? FromUsage(AiProvider provider, string model, JsonElement usage)
    {
        if(usage.ValueKind!=JsonValueKind.Object)return null;
        static long? Count(JsonElement element,string name) =>
            element.ValueKind==JsonValueKind.Object&&element.TryGetProperty(name,out var v)&&
            v.ValueKind==JsonValueKind.Number&&v.TryGetInt64(out long n)&&n>=0?n:null;
        if(provider==AiProvider.OpenAI)
        {
            if(AiProviderCatalog.Find(model)?.Grid is not ("current" or "standard"))
                return null;
            if(!usage.TryGetProperty("input_tokens_details",out var input)||
                Count(input,"image_tokens") is not long image||Count(input,"text_tokens") is not long text||
                Count(usage,"output_tokens") is not long output)
                return null;
            if(usage.TryGetProperty("output_tokens_details",out var details)&&Count(details,"text_tokens") is >0)return null;
            return (image*AiProviderCatalog.Current.OpenAiImageInputRate+text*AiProviderCatalog.Current.OpenAiTextRate+output*AiProviderCatalog.Current.OpenAiOutputRate)/1_000_000m;
        }
        var rates=AiProviderCatalog.Find(model)?.Rates;
        if(rates is null||Count(usage,"promptTokenCount") is not long prompt||
            Count(usage,"candidatesTokenCount") is not long candidates||
            Count(usage,"toolUsePromptTokenCount") is >0||
            !usage.TryGetProperty("candidatesTokensDetails",out var modalities)||
            modalities.ValueKind!=JsonValueKind.Array)return null;
        if(usage.TryGetProperty("serviceTier",out var tier)&&tier.ValueKind==JsonValueKind.String&&
            !string.Equals(tier.GetString(),"standard",StringComparison.OrdinalIgnoreCase)&&
            !string.Equals(tier.GetString(),"unspecified",StringComparison.OrdinalIgnoreCase))return null;
        long images=0,texts=0;
        foreach(var modality in modalities.EnumerateArray())
        {
            if(modality.ValueKind!=JsonValueKind.Object||!modality.TryGetProperty("modality",out var kind)||kind.ValueKind!=JsonValueKind.String||Count(modality,"tokenCount") is not long count)return null;
            if(string.Equals(kind.GetString(),"IMAGE",StringComparison.OrdinalIgnoreCase))images+=count;
            else if(string.Equals(kind.GetString(),"TEXT",StringComparison.OrdinalIgnoreCase))texts+=count;
            else return null;
        }
        if(images+texts!=candidates)return null;
        return (prompt*rates[0]+(texts+(Count(usage,"thoughtsTokenCount")??0))*rates[1]+images*rates[2])/1_000_000m;
    }

    public static string[] GeminiSizes(string model)=>AiProviderCatalog.Find(model)?.Sizes??[];
}
