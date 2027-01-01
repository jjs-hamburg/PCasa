namespace PCasa.App.Services.Ai;

/// <summary>One explicitly identified target per paid request. Additional
/// images are read-only visual context, never independent output slots.</summary>
public static class AiSeriesPlan
{
    // OpenAI images/edits: 16 images. Gemini image generation guide:
    // current Nano Banana models: 14 reference images; 2.5 Flash: 3 recommended.
    // Unknown Gemini models use a conservative PCasa limit of three.
    public static int MaxImages(AiProvider provider,string model) => provider==AiProvider.OpenAI?16:
        model is "gemini-nano-banana-3" or "gemini-nano-banana-2.1" or "gemini-3.1-flash-image" or "gemini-3-pro-image"?14:3;

    public static void ValidateSelection(AiProcessingMode mode,AiProvider provider,string model,int targets,int references)
    {
        if(targets<1||references<0||!Enum.IsDefined(mode))throw new ArgumentException("Ungültige Bildauswahl.");
        if(mode==AiProcessingMode.Series&&targets<2)throw new ArgumentException("Bitte mindestens zwei Zielbilder auswählen.");
        if(mode==AiProcessingMode.References&&references<1)throw new ArgumentException("Bitte mindestens ein Referenzbild auswählen.");
        if(mode!=AiProcessingMode.References&&references!=0)throw new ArgumentException("Dieser Prompt verwendet keine Referenzbilder.");
        int count=mode==AiProcessingMode.Individual?1:checked(targets+references);
        if(count>MaxImages(provider,model))throw new ArgumentException($"Für dieses Modell sind in PCasa höchstens {MaxImages(provider,model)} Bilder pro gemeinsamer Anfrage zulässig (einschließlich Referenzen).");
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

    public static void ValidateRequest(AiImageRequest job)
    {
        if(job.ContextImages is not {Count:>0} context)return;
        var target=job.Input??throw new ArgumentException("Kontextbilder benötigen ein Zielbild.");
        if(context.Count+1>MaxImages(job.Provider,job.Model))throw new ArgumentException("Zu viele KI-Eingabebilder.");
        var inputs=new[]{target}.Concat(context).ToArray();
        if(inputs.Any(i=>i.Bytes.Length==0||i.MimeType is not ("image/jpeg" or "image/png" or "image/webp")))
            throw new ArgumentException("Nicht unterstütztes KI-Eingabeformat.");
        // PCasa inline budget: 14 MiB decoded per Gemini request (base64
        // overhead stays below the documented 20 MB inline limit). OpenAI's
        // JSON data URL field is limited to 20 MiB per URL.
        const long inline=14L*1024*1024;
        if(job.Provider==AiProvider.Gemini?inputs.Sum(i=>(long)i.Bytes.Length)>inline:inputs.Any(i=>i.Bytes.Length>inline))
            throw new ArgumentException("Die Bilddaten überschreiten das PCasa-Limit für gemeinsame Inline-Anfragen. Bitte kleinere Bilder verwenden.");
    }
}
