using System.Text.Json;

namespace PCasa.App.Services.Ai;

/// <summary>Published standard-tier image output charges, not the total
/// request price or an invoice. Input and text/thinking can add charges.
/// Unknown/new model IDs do not inherit an assumed price.</summary>
public static class AiPricing
{
    // Checked 2026-12-29 against https://ai.google.dev/gemini-api/docs/pricing.
    public const string PriceDate = "29.12.2026";
    public static decimal? ImageOutputUsd(AiProvider provider, string model, string? resolution, string? quality = null)
    {
        if (provider == AiProvider.OpenAI)
            return OpenAiOutput(model,resolution,quality);
        if (provider != AiProvider.Gemini) return null;
        return (model, resolution ?? "1K") switch
        {
            ("gemini-nano-banana-3", "1K") or ("gemini-nano-banana-2.1", "1K") => .0336m,
            ("gemini-nano-banana-3", "2K") or ("gemini-nano-banana-2.1", "2K") => .0504m,
            ("gemini-nano-banana-3", "4K") or ("gemini-nano-banana-2.1", "4K") => .113m,
            ("gemini-nano-banana-3", "8K") => .3402m,
            ("gemini-3.1-flash-image", "512") => .045m,
            ("gemini-3.1-flash-image", "1K") => .067m,
            ("gemini-3.1-flash-image", "2K") => .101m,
            ("gemini-3.1-flash-image", "4K") => .151m,
            ("gemini-3.1-flash-lite-image", "1K") => .0336m,
            ("gemini-3-pro-image", "1K") or ("gemini-3-pro-image", "2K") => .134m,
            ("gemini-3-pro-image", "4K") => .24m,
            ("gemini-2.5-flash-image", "1K") => .039m,
            _ => null
        };
    }

    // Published OpenAI calculator (image generation guide, 29.12.2026).
    // Explicit size and quality are required; auto is not a fixed price.
    public static decimal? OpenAiOutput(string model,string? resolution,string? quality)
    {
        var family=AiModelCatalog.Family(model);
        bool old=family=="gpt-image-2";
        bool current=family is "gpt-image-2.6-flare" or "gpt-image-2.6-sunburst";
        if(!old&&!current&&family is not ("gpt-image-2.5-flare" or "gpt-image-2.5-sunburst"))return null;
        int grid=quality switch {"low"=>16,"medium"=>old?48:24,"high"=>old?96:48,"xhigh" when !old=>64,"max" when !old=>96,_=>0};
        var dimensions=resolution?.Split('x');
        if(grid==0||dimensions?.Length!=2||!int.TryParse(dimensions[0],out int width)||!int.TryParse(dimensions[1],out int height)||width<=0||height<=0)return null;
        long pixels=(long)width*height;
        if(width%16!=0||height%16!=0||pixels<655360||pixels>8294400||Math.Max(width,height)>3840||Math.Max(width,height)>3L*Math.Min(width,height))return null;
        var shortGrid=Math.Round((decimal)grid*Math.Min(width,height)/Math.Max(width,height),MidpointRounding.ToEven);
        var tokens=Math.Ceiling(grid*shortGrid*(2000000m+pixels)/4000000m);
        if(current)tokens=Math.Ceiling(tokens*(quality switch {"low"=>4.2m,"medium"=>3.3m,_=>1m}));
        return tokens*30m/1000000m;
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

    public static decimal? ReservationEstimate(AiImageRequest request)
    {
        if(request.Provider==AiProvider.OpenAI)
            return OpenAiOutput(request.Model,request.Resolution,request.Quality);
        return ImageOutputUsd(request.Provider,request.Model,request.Resolution);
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
            if(AiModelCatalog.Family(model) is not ("gpt-image-2.6-flare" or "gpt-image-2.6-sunburst" or "gpt-image-2.5-flare" or "gpt-image-2.5-sunburst"))
                return null;
            if(!usage.TryGetProperty("input_tokens_details",out var input)||
                Count(input,"image_tokens") is not long image||Count(input,"text_tokens") is not long text||
                Count(usage,"output_tokens") is not long output)
                return null;
            if(usage.TryGetProperty("output_tokens_details",out var details)&&Count(details,"text_tokens") is >0)return null;
            return (image*8m+text*5m+output*30m)/1_000_000m;
        }
        var rates=model switch
        {
            "gemini-nano-banana-3" or "gemini-nano-banana-2.1" => (1.5m,7.5m,30m),
            "gemini-3.1-flash-image" => (.5m,3m,60m),
            "gemini-3.1-flash-lite-image" => (.25m,1.5m,30m),
            "gemini-3-pro-image" => (2m,12m,120m),
            _ => (0m,0m,0m)
        };
        if(rates.Item1==0||Count(usage,"promptTokenCount") is not long prompt||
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
        return (prompt*rates.Item1+(texts+(Count(usage,"thoughtsTokenCount")??0))*rates.Item2+images*rates.Item3)/1_000_000m;
    }

    public static string[] GeminiSizes(string model) => model switch
    {
        "gemini-nano-banana-3" => ["1K","2K","4K","8K"],
        "gemini-nano-banana-2.1" or "gemini-3.1-flash-image" or "gemini-3-pro-image" => ["1K","2K","4K"],
        _ => []
    };
}
