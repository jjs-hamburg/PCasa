using System.Diagnostics;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using PCasa.App.Services;
using PCasa.App.Controls;
using PCasa.App.Services.Ai;

namespace PCasa.App;

internal sealed class AiOptionsWindow : Window
{
    private readonly Dictionary<AiProvider,(CheckBox Enabled,PasswordBox Key)> _controls = [];
    public AiSettings? SavedSettings { get; private set; }

    public AiOptionsWindow(AiSettings settings)
    {
        Title = "PCasa – KI-Bildbearbeitung";
        Width = 530; SizeToContent = SizeToContent.Height; MaxHeight=SystemParameters.WorkArea.Height-70; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var root = new StackPanel { Margin = new Thickness(12,9,12,9) };
        Content = new ScrollViewer{Content=root,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        var global=new CheckBox{Content=UiLanguage.T("KI-Bildbearbeitung aktivieren"),IsChecked=settings.Enabled,Margin=new Thickness(0,0,0,8)};
        root.Children.Add(global);root.Children.Add(Divider());
        var setup=new TextBlock{Text=UiLanguage.T("Für die KI-Bildbearbeitung benötigst du ein API-Konto mit aktivierter Abrechnung und einen API-Schlüssel. Kein kostenpflichtiges Chat-Abonnement erforderlich. Die Abrechnung erfolgt nach Verbrauch."),
            TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,2,0,6),Name="AiSetupHint"};
        root.Children.Add(setup);
        void UpdateSetup()=>setup.Visibility=Enum.GetValues<AiProvider>().Any(p=>
            !string.IsNullOrWhiteSpace(settings.For(p).ProtectedKey)||
            (_controls.TryGetValue(p,out var control)&&!string.IsNullOrWhiteSpace(control.Key.Password)))
            ?Visibility.Collapsed:Visibility.Visible;
        bool first=true;
        foreach (var provider in Enum.GetValues<AiProvider>())
        {
            if(!first)root.Children.Add(Divider());first=false;
            var value = settings.For(provider);
            var name=provider==AiProvider.OpenAI?"ChatGPT":"Gemini";
            bool configured=!string.IsNullOrWhiteSpace(value.ProtectedKey);
            var active = new CheckBox { Content = UiLanguage.T("Anbieter aktivieren"), IsChecked = value.Enabled,VerticalAlignment=VerticalAlignment.Center };
            var key = new PasswordBox { Margin = new Thickness(0,2,0,2),Visibility=Visibility.Collapsed,Name=provider+"KeyInput" };
            key.PasswordChanged+=(_,_)=>UpdateSetup();
            var test = new Button { Content = UiLanguage.T("Verbindung testen"), HorizontalAlignment = HorizontalAlignment.Right };
            test.Click += async (_,_) =>
            {
                test.IsEnabled = false;
                try
                {
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                    var models = await new AiImageClient(http).ListModelsAsync(provider,
                        string.IsNullOrWhiteSpace(key.Password) ? value.ReadKey() : key.Password.Trim(), default);
                    PcasaDialog.Show(this, $"{models.Count} Bildmodelle verfügbar.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
                }
                catch (Exception ex) { PcasaDialog.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error); }
                finally { test.IsEnabled = true; }
            };
            var panel = new StackPanel { Margin = new Thickness(0,2,0,3) };
            var heading=new DockPanel{Margin=new Thickness(0,0,0,4)};
            DockPanel.SetDock(active,Dock.Right);heading.Children.Add(active);
            var providerHeader=new StackPanel{Orientation=Orientation.Horizontal};
            providerHeader.Children.Add(new TextBlock{Text=name,FontSize=14,FontWeight=FontWeights.SemiBold,VerticalAlignment=VerticalAlignment.Center});
            var balance=AiBalanceButton.Create(this,provider);
            balance.Width=balance.Height=19;
            balance.FontSize=10;
            balance.Margin=new Thickness(7,0,0,0);
            balance.Visibility=configured?Visibility.Visible:Visibility.Collapsed;
            key.PasswordChanged+=(_,_)=>balance.Visibility=configured||!string.IsNullOrWhiteSpace(key.Password)?Visibility.Visible:Visibility.Collapsed;
            providerHeader.Children.Add(balance);heading.Children.Add(providerHeader);
            panel.Children.Add(heading);
            var keyRow=new DockPanel{Margin=new Thickness(0,0,0,3)};
            var enter=new Button{Content=UiLanguage.T(configured?"Schlüssel ersetzen":"Vorhandenen Schlüssel eingeben"),
                Margin=new Thickness(4,0,0,0),Name=provider+"EnterKey"};
            DockPanel.SetDock(enter,Dock.Right);keyRow.Children.Add(enter);
            if(configured)
            {
                // Never assign the mask (or decrypted credential) to PasswordBox.
                // A blank replacement field leaves the original DPAPI blob intact.
                var mask=new TextBox{Text="••••••••••••••••",IsReadOnly=true,IsTabStop=false,
                    Name=provider+"StoredKey",ToolTip=UiLanguage.T("API-Schlüssel gespeichert")};
                keyRow.Children.Add(mask);
            }
            else
            {
                var create=new Button{Content=name+" – "+UiLanguage.T("API-Schlüssel erstellen"),Name=provider+"CreateKey"};
                create.Click+=(_,_)=>{RevealKey();OpenKeyPage(provider);};
                keyRow.Children.Add(create);
            }
            void RevealKey()
            {
                keyRow.Visibility=Visibility.Collapsed;key.Visibility=Visibility.Visible;key.Focus();
            }
            enter.Click+=(_,_)=>RevealKey();
            panel.Children.Add(keyRow);panel.Children.Add(key);panel.Children.Add(test);
            root.Children.Add(panel);
            _controls[provider] = (active,key);
        }
        UpdateSetup();
        root.Children.Add(Divider());
        root.Children.Add(new TextBlock{Text=UiLanguage.T("KI-Ergebnisse speichern im"),FontWeight=FontWeights.SemiBold});
        var format=settings.SaveFormat;
        foreach(var (value,label) in new[]{(AiSaveFormat.Source,"Quellformat"),(AiSaveFormat.Output,"KI-Ausgabeformat"),(AiSaveFormat.Ask,"Nachfragen")})
        {
            var choice=new RadioButton{Content=UiLanguage.T(label),GroupName="AiSaveFormat",IsChecked=format==value,Margin=new Thickness(0,3,0,0)};
            choice.Checked+=(_,_)=>format=value;root.Children.Add(choice);
        }
        root.Children.Add(Divider());
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = UiLanguage.T("Abbrechen"), IsCancel = true, Margin = new Thickness(4) };
        var save = new Button { Content = UiLanguage.T("Speichern"), IsDefault = true, Margin = new Thickness(4) };
        buttons.Children.Add(cancel); buttons.Children.Add(save); root.Children.Add(buttons);
        save.Click += (_,_) =>
        {
            try
            {
                var providers = new Dictionary<AiProvider,AiProviderSettings>();
                foreach (var (provider, control) in _controls)
                {
                    var existing = settings.For(provider);
                    var encrypted = string.IsNullOrWhiteSpace(control.Key.Password) ? existing.ProtectedKey
                        : WindowsUserSecret.Protect(control.Key.Password.Trim());
                    var enabled = control.Enabled.IsChecked == true;
                    if (enabled && encrypted.Length == 0) throw new InvalidOperationException("API-Schlüssel fehlt.");
                    providers[provider] = existing with { Enabled = enabled, ProtectedKey = encrypted };
                }
                SavedSettings = settings with { Providers = providers, Enabled=global.IsChecked==true,SaveFormat=format };
                SavedSettings.Save(); DialogResult = true;
            }
            catch (Exception ex) { PcasaDialog.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error); }
        };
    }

    private static Border Divider()
    {
        var line=new Border{BorderThickness=new Thickness(0,0,0,1),Margin=new Thickness(0,4,0,5)};
        line.SetResourceReference(Border.BorderBrushProperty,"PcasaDividerBrush");
        return line;
    }

    private void OpenKeyPage(AiProvider provider)
    {
        try
        {
            var url=provider==AiProvider.OpenAI?"https://platform.openai.com/api-keys":"https://aistudio.google.com/apikey";
            Process.Start(new ProcessStartInfo(url){UseShellExecute=true});
        }
        catch(Exception ex){PcasaDialog.Show(this,ex.Message,Title,MessageBoxButton.OK,MessageBoxImage.Error);}
    }

}
