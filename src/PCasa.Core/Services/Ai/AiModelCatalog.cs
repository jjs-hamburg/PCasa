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
    public static string Description(AiProvider provider,string id)=>
        AiProviderCatalog.Find(id)?.Description??"Keine geprüfte Kurzbeschreibung für diese Modell-ID verfügbar. Siehe Herstellerdokumentation.";
    public static string Documentation(AiProvider provider)=>provider==AiProvider.OpenAI?
        "https://developers.openai.com/api/docs/guides/image-generation":"https://ai.google.dev/gemini-api/docs/image-generation";
}
