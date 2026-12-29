using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using PCasa.App;
using PCasa.App.Controls;
using PCasa.App.Services.Ai;

internal static class AiDialogFlow
{
    internal static void Run()
    {
        const BindingFlags instance=BindingFlags.NonPublic|BindingFlags.Instance;
        var assembly=typeof(MainWindow).Assembly;
        var settingsType=assembly.GetType("PCasa.App.Services.AiSettings")!;
        var dialogType=assembly.GetType("PCasa.App.AiPromptWindow")!;
        var library=AiPromptLibrary.Empty();
        var group=library.AddGroup("Regression");
        var prompt=library.AddPrompt(group.Id,"Legacy Gemini prompt","test");
        // Verify old libraries migrate without any executable model preference.
        var legacy=JsonSerializer.Serialize(library).Replace("\"Favorite\":false","\"PreferredProvider\":1,\"Favorite\":false");
        library=AiPromptLibrary.Parse(legacy);
        var config=JsonSerializer.Serialize(new
        {
            Providers=new Dictionary<string,object>
            {
                ["OpenAI"]=new {Enabled=true,ProtectedKey="not-a-real-key",LastModel="gpt-image-2.6-flare"},
                ["Gemini"]=new {Enabled=true,ProtectedKey="not-a-real-key",LastModel="gemini-nano-banana-3"}
            },
            LastProvider=0,ExpandedGroups=new[]{group.Id}
        });
        var settings=JsonSerializer.Deserialize(config,settingsType)!;
        if(!Equals(settingsType.GetProperty("Enabled")!.GetValue(settings),true)||
            !Equals(settingsType.GetProperty("AnyEnabled")!.GetValue(settings),true))
            throw new Exception("Existing AI provider configuration must stay enabled after upgrade.");
        var disabled=JsonSerializer.Deserialize(config.Insert(1,"\"Enabled\":false,"),settingsType)!;
        if(!Equals(settingsType.GetProperty("AnyEnabled")!.GetValue(disabled),false))
            throw new Exception("Global AI disable must override configured providers.");

        // Neither the dialog nor a prompt click is allowed to make a paid
        // network call. Show/Loaded are unnecessary for this selection flow.
        using var http=new HttpClient(new NoNetwork());
        var settingsPath=(string)settingsType.GetProperty("PathName",BindingFlags.Static|BindingFlags.NonPublic)!.GetValue(null)!;
        var original=File.Exists(settingsPath)?File.ReadAllBytes(settingsPath):null;
        Window? dialog=null;
        try
        {
            dialog=(Window)Activator.CreateInstance(dialogType,BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic,
                null,[settings,library,new AiImageClient(http)],null)!;
            void Set(string name,object value)=>dialogType.GetField(name,instance)!.SetValue(dialog,value);
            object? Read(string name)=>dialogType.GetField(name,instance)!.GetValue(dialog);
            Set("_provider",AiProvider.OpenAI);Set("_model","gpt-image-2.6-flare");
            Set("_resolution","1536x1024");Set("_quality","high");
            var groups=(StackPanel)Read("_groups")!;
            var tile=groups.Children.OfType<WrapPanel>().SelectMany(row=>row.Children.OfType<PcasaCapsuleButton>()).Single();
            tile.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(!Equals(Read("_provider"),AiProvider.OpenAI)||!Equals(Read("_model"),"gpt-image-2.6-flare")||
                !Equals(Read("_resolution"),"1536x1024")||!Equals(Read("_quality"),"high")||
                Read("_selected") is not AiPrompt selected||selected.Id!=prompt.Id)
                throw new Exception("Prompt selection changed AI provider, model or output parameters.");
        }
        finally
        {
            dialog?.Close();
            if(original is null)File.Delete(settingsPath);
            else File.WriteAllBytes(settingsPath,original);
        }
        Console.WriteLine("PASS: Legacy prompt selection does not switch providers/models, and global AI enable is independent.");
    }

    private sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
            =>throw new Exception("Prompt selection must never access the provider.");
    }
}
