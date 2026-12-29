namespace PCasa.App.Services.Ai;

public static class AiModelCatalog
{
    public static string Family(string id) => System.Text.RegularExpressions.Regex.Replace(id,@"-\d{4}-\d{2}-\d{2}$","");
    public static IReadOnlyList<AiModel> Present(AiProvider provider,IEnumerable<AiModel> models)
    {
        var unique=models.DistinctBy(m=>m.Id).ToArray();
        var duplicateNames=unique.GroupBy(m=>m.Name,StringComparer.OrdinalIgnoreCase).Where(g=>g.Count()>1).Select(g=>g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return unique.OrderByDescending(m=>Family(m.Id),StringComparer.Ordinal).ThenBy(m=>m.Id.Length).ThenByDescending(m=>m.Id,StringComparer.Ordinal)
            .Select(m=>m with {Name=provider==AiProvider.OpenAI?m.Id.Replace("gpt-image-","",StringComparison.Ordinal):
                duplicateNames.Contains(m.Name)?m.Id:m.Name}).ToArray();
    }
    public static string Description(AiProvider provider,string id)
    {
        var family=Family(id);
        if(provider==AiProvider.OpenAI)
        {
            if(family is "gpt-image-2.6-sunburst" or "gpt-image-2.5-sunburst")return "Präzise Bildbearbeitung und anspruchsvolle Details · Qualität vor Geschwindigkeit.";
            if(family is "gpt-image-2.6-flare" or "gpt-image-2.5-flare")return "Schnelle Bildgenerierung und interaktive Bearbeitung.";
            if(family=="gpt-image-2")return "Bildgenerierung und Bearbeitung mit flexibler Bildgröße und hoher Eingabetreue; ältere Modellgeneration.";
        }
        else
        {
            if(family=="gemini-2.5-flash-image")return "Schnelle kreative Bildbearbeitung und Generierung mit geringer Latenz.";
            if(family=="gemini-3.1-flash-image")return "Allround-Modell für Bildgenerierung und Bearbeitung mit ausgewogenem Verhältnis von Qualität, Kosten und Latenz.";
            if(family=="gemini-3-pro-image")return "Professionelle Bildproduktion und komplexe Anweisungen.";
            if(family=="gemini-nano-banana-3")return "Bildgenerierung und Bearbeitung, Ausgabe bis 8K.";
            if(family=="gemini-nano-banana-2.1")return "Bildgenerierung und Bearbeitung, Ausgabe bis 4K.";
        }
        return "Keine geprüfte Kurzbeschreibung für diese Modell-ID verfügbar. Siehe Herstellerdokumentation.";
    }
    public static string Documentation(AiProvider provider)=>provider==AiProvider.OpenAI?
        "https://developers.openai.com/api/docs/guides/image-generation":"https://ai.google.dev/gemini-api/docs/image-generation";
}
