using System.Net.Http;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using PCasa.App.Services;
using PCasa.App.Services.Ai;

namespace PCasa.App;

internal sealed class AiOptionsWindow : Window
{
    private readonly Dictionary<AiProvider,(CheckBox Enabled,PasswordBox Key,TextBox Limit)> _controls = [];
    public AiSettings? SavedSettings { get; private set; }

    public AiOptionsWindow(AiSettings settings)
    {
        Title = "PCasa – KI-Bildbearbeitung";
        Width = 530; SizeToContent = SizeToContent.Height; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var root = new StackPanel { Margin = new Thickness(14) }; Content = root;
        var global=new CheckBox{Content=UiLanguage.T("KI-Bildbearbeitung aktivieren"),IsChecked=settings.Enabled,Margin=new Thickness(0,0,0,8)};
        root.Children.Add(global);
        foreach (var provider in Enum.GetValues<AiProvider>())
        {
            var value = settings.For(provider);
            var active = new CheckBox { Content = provider == AiProvider.OpenAI ? "ChatGPT" : "Gemini", IsChecked = value.Enabled };
            var key = new PasswordBox { Margin = new Thickness(0,3,0,3) };
            var limit = new TextBox { Text = value.MonthlyLimitUsd?.ToString(CultureInfo.CurrentCulture) ?? "" };
            var test = new Button { Content = "Verbindung testen", HorizontalAlignment = HorizontalAlignment.Right };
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
            var panel = new StackPanel { Margin = new Thickness(0,0,0,8) };
            panel.Children.Add(active);
            panel.Children.Add(new TextBlock { Text = value.ProtectedKey.Length > 0 ? "API-Schlüssel (leer = beibehalten)" : "API-Schlüssel" });
            panel.Children.Add(key); panel.Children.Add(test);
            panel.Children.Add(new TextBlock { Text = "Monatliches PCasa-Limit USD (leer = kein Limit)" }); panel.Children.Add(limit);
            var usage = AiUsageLedger.Summary(provider);
            var budget = new ProgressBar { Height=7,Minimum=0,Maximum=100,Margin=new Thickness(0,4,0,2) };
            var budgetText = new TextBlock { TextWrapping=TextWrapping.Wrap };
            void UpdateBudget()
            {
                decimal? cap=null;
                try{cap=Parse(limit.Text);}catch(FormatException){}
                budget.Visibility=cap is null?Visibility.Collapsed:Visibility.Visible;
                budget.Value=cap is decimal max?(double)Math.Clamp(100*usage.Reserved/max,0,100):0;
                budgetText.Text=$"Diesen Monat: {usage.Count} Aufträge · erfasster Verbrauch {usage.Estimated:F4} USD · mit Schätzungen {usage.Reserved:F4} USD"+
                    (cap is decimal c?$" · verbleibend ca. {Math.Max(0,c-usage.Reserved):F4} USD":"")+
                    (usage.Unknown>0?$" · {usage.Unknown} nicht vollständig bepreist":"")+". Keine Anbieterabrechnung.";
            }
            limit.TextChanged+=(_,_)=>UpdateBudget();UpdateBudget();
            panel.Children.Add(budget);panel.Children.Add(budgetText);
            root.Children.Add(panel);
            _controls[provider] = (active,key,limit);
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "Abbrechen", IsCancel = true, Margin = new Thickness(4) };
        var save = new Button { Content = "Speichern", IsDefault = true, Margin = new Thickness(4) };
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
                    var cap = Parse(control.Limit.Text);
                    providers[provider] = existing with { Enabled = enabled, ProtectedKey = encrypted,
                        MonthlyLimitUsd = cap };
                }
                SavedSettings = settings with { Providers = providers, Enabled=global.IsChecked==true };
                SavedSettings.Save(); DialogResult = true;
            }
            catch (Exception ex) { PcasaDialog.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error); }
        };
    }

    private static decimal? Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (!decimal.TryParse(text, NumberStyles.Number, CultureInfo.CurrentCulture, out var value) || value <= 0)
            throw new FormatException("Bitte einen positiven Betrag eingeben.");
        return value;
    }
}
