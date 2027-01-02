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
        var prompt=library.AddPrompt(group.Id,"Legacy Gemini prompt","test","Tooltip");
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
        if(settingsType.GetProperty("SaveFormat")!.GetValue(settings)?.ToString()!="Ask")
            throw new Exception("Existing settings must default to asking for AI output format.");
        var disabled=JsonSerializer.Deserialize(config.Insert(1,"\"Enabled\":false,"),settingsType)!;
        if(!Equals(settingsType.GetProperty("AnyEnabled")!.GetValue(disabled),false))
            throw new Exception("Global AI disable must override configured providers.");

        VerifyOptions(assembly,settingsType);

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
            if(settingsType.Assembly.GetType("PCasa.App.Services.AiProviderSettings")?.GetProperty("MonthlyLimitUsd") is not null)
                throw new Exception("Obsolete local monthly limit is still configured.");
            var groups=(StackPanel)Read("_groups")!;
            var tile=groups.Children.OfType<WrapPanel>().SelectMany(row=>row.Children.OfType<PcasaCapsuleButton>()).Single();
            if(!Equals(tile.ToolTip,"Tooltip"))throw new Exception("Prompt description missing from tile.");
            tile.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(!Equals(Read("_provider"),AiProvider.OpenAI)||!Equals(Read("_model"),"gpt-image-2.6-flare")||
                !Equals(Read("_resolution"),"1536x1024")||!Equals(Read("_quality"),"high")||
                Read("_selected") is not AiPrompt selected||selected.Id!=prompt.Id)
                throw new Exception("Prompt selection changed AI provider, model or output parameters.");
            dialogType.GetMethod("ToggleEditor",instance)!.Invoke(dialog,null);
            var edit=(TextBox)Read("_text")!;
            if(edit.IsReadOnly||edit.Text!="test"||((TextBox)Read("_description")!).Text!="Tooltip")throw new Exception("Selected prompt not editable.");
            var editorPanel=(StackPanel)Read("_editor")!;
            var modePanel=(StackPanel)Read("_modeControls")!;
            if(editorPanel.Children.IndexOf(modePanel)>=editorPanel.Children.IndexOf(edit)||editorPanel.Parent is not DockPanel)
                throw new Exception("Processing mode must be above the prompt, outside the scrolling library.");
            var layout=(Grid)dialog.Content;
            var footer=layout.Children.OfType<StackPanel>().Single(p=>Grid.GetRow(p)==1);
            var promptActions=footer.Children.OfType<WrapPanel>().Single(p=>p.Name=="PromptSaveButtons");
            if(promptActions.Children.Count!=3||promptActions.Visibility!=Visibility.Visible)
                throw new Exception("Prompt actions not pinned outside the scrollable editor.");
            if(groups.Parent is not StackPanel libraryPanel||
                libraryPanel.Children.IndexOf(libraryPanel.Children.OfType<Border>().Single(b=>b.Name=="PromptLibraryTools"))>=libraryPanel.Children.IndexOf(groups)||
                groups.Children.OfType<Button>().Any(b=>b.HorizontalContentAlignment!=HorizontalAlignment.Left))
                throw new Exception("Library actions must precede the left-aligned group headings.");
            var dropSection=groups.Children.OfType<WrapPanel>().Single();
            if(!dropSection.AllowDrop||dropSection.Background is null)
                throw new Exception("Prompt section does not accept drops outside tiles.");

            edit.Text="Changed for execution";
            if(prompt.Text!="test")throw new Exception("Draft changed library before saving.");
        }
        finally
        {
            dialog?.Close();
            if(original is null)File.Delete(settingsPath);
            else File.WriteAllBytes(settingsPath,original);
        }
        var standalone=(Window)Activator.CreateInstance(dialogType,BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic,
            null,[library],null)!;
        try
        {
            if(dialogType.GetField("_client",instance)!.GetValue(standalone) is not null||
                ((Button)dialogType.GetField("_execute",instance)!.GetValue(standalone)!).Parent is not null)
                throw new Exception("Standalone editor contains API or execution controls.");
            var standaloneBody=((Grid)standalone.Content).Children.OfType<DockPanel>().Single();
            var management=standaloneBody.Children.OfType<Border>().Single(b=>b.Name=="PromptLibraryTools");
            if(DockPanel.GetDock(management)!=Dock.Top)throw new Exception("Standalone management toolbar must remain visible above scrolling groups.");
            var groups=(StackPanel)dialogType.GetField("_groups",instance)!.GetValue(standalone)!;
            var tile=groups.Children.OfType<WrapPanel>().SelectMany(row=>row.Children.OfType<PcasaCapsuleButton>()).Single();
            tile.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(((TextBox)dialogType.GetField("_text",instance)!.GetValue(standalone)!).Text!="test")
                throw new Exception("Standalone editor does not open selected prompt.");
        }
        finally{standalone.Close();}
        Console.WriteLine("PASS: Legacy prompt selection does not switch providers/models, and global AI enable is independent.");
    }

    private static void VerifyOptions(Assembly assembly,Type settingsType)
    {
        var optionsType=assembly.GetType("PCasa.App.AiOptionsWindow")!;
        static IEnumerable<FrameworkElement> Elements(object node)
        {
            if(node is FrameworkElement element)yield return element;
            if(node is DependencyObject dependency)
                foreach(var child in LogicalTreeHelper.GetChildren(dependency).OfType<DependencyObject>())
                    foreach(var nested in Elements(child))yield return nested;
        }
        for(int count=0;count<=2;count++)
        {
            var providers=new Dictionary<string,object>();
            if(count>=1)providers["OpenAI"]=new {Enabled=true,ProtectedKey="not-a-real-key",MonthlyLimitUsd=20};
            if(count>=2)providers["Gemini"]=new {Enabled=true,ProtectedKey="not-a-real-key",MonthlyLimitUsd=5};
            var settings=JsonSerializer.Deserialize(JsonSerializer.Serialize(new{Providers=providers}),settingsType)!;
            var options=(Window)Activator.CreateInstance(optionsType,settings)!;
            try
            {
                var elements=Elements(options.Content).ToArray();
                FrameworkElement Find(string name)=>elements.Single(e=>e.Name==name);
                if(Find("AiSetupHint").Visibility!=(count==0?Visibility.Visible:Visibility.Collapsed))
                    throw new Exception("AI setup hint visibility does not match configured providers.");
                foreach(var provider in Enum.GetValues<AiProvider>())
                {
                    bool configured=provider==AiProvider.OpenAI?count>=1:count>=2;
                    var key=(PasswordBox)Find(provider+"KeyInput");
                    if(key.Visibility!=Visibility.Collapsed||key.Password.Length!=0)
                        throw new Exception("Unentered API key field must not expose a credential or mask as a password.");
                    if(Find(provider+"BalanceButton").Visibility!=(configured?Visibility.Visible:Visibility.Collapsed))throw new Exception("Provider billing button visibility incorrect.");
                    if(configured)
                    {
                        if(Find(provider+"StoredKey") is not TextBox mask||!mask.IsReadOnly||mask.Text.Length==0||mask.Text.Any(c=>c!='•')||
                            elements.Any(e=>e.Name==provider+"CreateKey"))
                            throw new Exception("Configured API key is not safely masked.");
                    }
                    else if(Find(provider+"CreateKey") is not Button)
                        throw new Exception("Missing provider key creation link.");
                    ((Button)Find(provider+"EnterKey")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if(key.Visibility!=Visibility.Visible||key.Password.Length!=0)
                        throw new Exception("Existing/replacement key cannot be entered.");
                }
            }
            finally{options.Close();}
        }
        Console.WriteLine("PASS: AI options zero, one and two configured provider layouts; masked keys and replacement.");
    }

    private sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
            =>throw new Exception("Prompt selection must never access the provider.");
    }
}
