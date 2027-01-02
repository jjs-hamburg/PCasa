namespace PCasa.App.Services.Ai;

public sealed class AiRequestLimitException(string message) : ArgumentException(message) { }

/// <summary>One explicitly identified target per paid request. Additional
/// images are read-only visual context, never independent output slots.</summary>
public static class AiSeriesPlan
{
    // Provider documentation, 2027-01-02. Gemini 2.5's recommendation of
    // three images is not a hard API limit. Unknown limits are not invented.
    public static long OpenAiImageBytes=>AiProviderCatalog.Current.OpenAiImageBytes;
    public static long GeminiInlineBytes=>AiProviderCatalog.Current.GeminiInlineBytes;
    public static long GeminiFileBytes=>AiProviderCatalog.Current.GeminiFileBytes;
    public static long GeminiProjectBytes=>AiProviderCatalog.Current.GeminiProjectBytes;
    public static int MaxImages(AiProvider provider,string model) =>
        AiProviderCatalog.Find(model)?.MaxImages??(provider==AiProvider.OpenAI?AiProviderCatalog.Current.OpenAiMaxImages:int.MaxValue);

    public static void ValidateSelection(AiProcessingMode mode,AiProvider provider,string model,int targets,int references,bool enforceLimit=true)
    {
        if(targets<1||references<0||!Enum.IsDefined(mode))throw new ArgumentException("Ungültige Bildauswahl.");
        if(mode==AiProcessingMode.Series&&targets<2)throw new ArgumentException("Bitte mindestens zwei Zielbilder auswählen.");
        if(mode==AiProcessingMode.References&&references<1)throw new ArgumentException("Bitte mindestens ein Referenzbild auswählen.");
        if(mode!=AiProcessingMode.References&&references!=0)throw new ArgumentException("Dieser Prompt verwendet keine Referenzbilder.");
        int count=mode==AiProcessingMode.Individual?1:checked(targets+references);
        if(enforceLimit&&count>MaxImages(provider,model))throw new AiRequestLimitException($"Anbieterlimit: {count} Bilder ausgewählt, höchstens {MaxImages(provider,model)} Bilder pro Anfrage zulässig (einschließlich Referenzen).");
    }

    public static AiImageRequest ForTarget(AiImageRequest template,AiProcessingMode mode,
        IReadOnlyList<AiImageInput> targets,int index,IReadOnlyList<AiImageInput> references)
    {
        ValidateSelection(mode,template.Provider,template.Model,targets.Count,references.Count);
        if(index<0||index>=targets.Count)throw new ArgumentOutOfRangeException(nameof(index));
        if(mode==AiProcessingMode.Individual)return template with {Input=targets[index],ContextImages=null};
        var others=targets.Where((_,i)=>i!=index).ToArray();
        var context=others.Concat(references).ToArray();
        var instruction=$"BILDROLLEN: Bild 1 ist das einzige Zielbild. Die folgenden {others.Length} Bilder sind weitere Aufnahmen der Serie; die letzten {references.Count} Bilder sind reine Referenzbilder. Erzeuge ausschließlich EIN bearbeitetes Bild von Bild 1. Keine Collage, keine Kombination der Motive, keine separaten Ausgaben der Kontextbilder. Berücksichtige die anderen Bilder nur als visuellen Kontext.";
        return template with {Input=targets[index],ContextImages=context,Prompt=template.Prompt+"\n\n"+instruction};
    }

    internal static AiImageInput[] Images(AiImageRequest job)
    {
        if(job.Input is not { } target)
        {
            if(job.ContextImages is {Count:>0})throw new ArgumentException("Kontextbilder benötigen ein Zielbild.");
            return [];
        }
        return new[]{target}.Concat(job.ContextImages??Array.Empty<AiImageInput>()).ToArray();
    }

    public static void ValidateRequest(AiImageRequest job)
    {
        var images=Images(job);
        if(images.Length>MaxImages(job.Provider,job.Model))throw new AiRequestLimitException($"Anbieterlimit: {images.Length} Bilder, höchstens {MaxImages(job.Provider,job.Model)} zulässig.");
        if(images.Any(i=>i.Bytes.Length==0||i.MimeType is not ("image/jpeg" or "image/png" or "image/webp")))
            throw new ArgumentException("Nicht unterstütztes KI-Eingabeformat.");
        long limit=job.Provider==AiProvider.OpenAI?OpenAiImageBytes:GeminiFileBytes;
        var largest=images.Length==0?0:images.Max(i=>i.Bytes.LongLength);
        if(job.Provider==AiProvider.OpenAI?largest>=limit:largest>limit)
            throw new AiRequestLimitException($"Anbieterlimit: Bildgröße {largest/1_000_000.0:F2} MB, Dateilimit {(job.Provider==AiProvider.OpenAI?"unter ":"")}{limit/1_000_000} MB.");
        if(job.Provider==AiProvider.Gemini&&images.Sum(i=>i.Bytes.LongLength)>GeminiProjectBytes)
            throw new AiRequestLimitException($"Die Bilddaten überschreiten das Gemini-Dateispeicherlimit von {GeminiProjectBytes/1_000_000_000.0:F2} GB pro Projekt.");
    }

    public static int ReferenceCount(int previousCount,int maxImages,int userReferences)
        => Math.Max(0,Math.Min(Math.Min(3,previousCount),maxImages-userReferences-1));

    public static int[] ReferenceIndices(int processed,int count=3)
    {
        count=Math.Min(processed,count);
        if(count<=0)return [];
        if(count==1)return [0];
        return Enumerable.Range(0,count).Select(i=>(int)((long)i*(processed-1)/(count-1))).ToArray();
    }

    public static List<(int Start,int Count)> PlanRuns(AiImageRequest template,AiProcessingMode mode,
        int targetCount,Func<int,AiImageInput> read,IReadOnlyList<AiImageInput> references,bool allowPrefix=false)
    {
        ValidateSelection(mode,template.Provider,template.Model,targetCount,references.Count,false);
        var groups=new List<(int Start,int Count)>();
        if(mode==AiProcessingMode.Individual){groups.Add((0,targetCount));return groups;}
        int max=MaxImages(template.Provider,template.Model);
        for(int start=0;start<targetCount;)
        {
            var previous=start==0?(Start:0,Count:0):groups[^1];
            int reserved=ReferenceCount(previous.Count,max,references.Count);
            int capacity=Math.Min(targetCount-start,max-references.Count-reserved);
            if(capacity<=0)
            {if(allowPrefix&&groups.Count>0)break;throw new AiRequestLimitException("Anbieterlimit lässt keinen weiteren Run zu.");}
            var runMode=mode==AiProcessingMode.Series&&start>0?AiProcessingMode.References:mode;
            var fit=FitPrefix(template,runMode,Enumerable.Range(start,capacity).Select(read).ToArray(),
                references.Concat(ReferenceIndices(previous.Count,reserved).Select(j=>read(previous.Start+j))).ToArray());
            if(fit.Count==0)
            {if(allowPrefix&&groups.Count>0)break;throw new AiRequestLimitException(fit.Reason??"Keine gültige Bildauswahl möglich.");}
            groups.Add((start,fit.Count));start+=fit.Count;
        }
        return groups;
    }

    // Never reorder the user's gallery selection or remove reference images.
    // Return the longest valid prefix and the reason the next image did not fit.
    public static (int Count,string? Reason) FitPrefix(AiImageRequest template,AiProcessingMode mode,
        IReadOnlyList<AiImageInput> targets,IReadOnlyList<AiImageInput> references)
    {
        ValidateSelection(mode,template.Provider,template.Model,targets.Count,references.Count,false);
        int minimum=mode==AiProcessingMode.Series?2:1;
        if(mode==AiProcessingMode.Individual)
        {
            for(int i=0;i<targets.Count;i++)
                try{ValidateRequest(ForTarget(template,mode,targets,i,references));}
                catch(AiRequestLimitException ex){return (i,ex.Message);}
            return (targets.Count,null);
        }
        string? reason=null;
        for(int count=targets.Count;count>=minimum;count--)
        {
            try
            {
                var prefix=targets.Take(count).ToArray();
                ValidateRequest(ForTarget(template,mode,prefix,0,references));
                return (count,reason);
            }
            catch(AiRequestLimitException ex){reason=ex.Message;}
        }
        return (0,reason);
    }
}
