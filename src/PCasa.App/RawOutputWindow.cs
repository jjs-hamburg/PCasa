using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using PCasa.App.Services;

namespace PCasa.App;

// One settings surface, also used when the user explicitly requests a
// per-result destination dialog.
internal sealed class RawOutputWindow : Window
{
    public RawOutputOptions? Selection { get; private set; }

    public RawOutputWindow(RawOutputOptions previous, bool settings = false, string? exampleSource = null,
        string? exampleOutput = null, bool panorama = false, int panoramaCount = 5,
        string? panoramaStem = null, Action<string,string>? linkDevelopedFolders = null, string? linkSourceFolder = null)
    {
        Title = UiLanguage.T("RAW / Panorama");
        Width = 600;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        SetResourceReference(BackgroundProperty, "PcasaPanelBrush");
        SetResourceReference(ForegroundProperty, "PcasaTextBrush");
        var panel = new StackPanel { Margin = new Thickness(16) };
        Content = panel;
        CheckBox Check(string label, bool value) => new()
        { Content = UiLanguage.T(label), IsChecked = value, Margin = new Thickness(0,4,0,4) };
        void Heading(string label) => panel.Children.Add(new TextBlock
        { Text = UiLanguage.T(label), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0,8,0,4) });
        var greenRaw = Check("Entwickelte Originale grün kennzeichnen", previous.ShowDeveloped);
        var greenPan = Check("Panorama-Ausgangsbilder grün kennzeichnen", previous.ShowPanoramaSources);
        var ask = Check("Speicherdialog anzeigen", previous.AskLocation);
        if (settings)
        {
            panel.Children.Add(greenRaw); panel.Children.Add(greenPan); panel.Children.Add(ask);
        }
        Heading("Speicherart");
        var modes = new[]
        {
            new RadioButton { Content = UiLanguage.T("Gleiches Verzeichnis"), GroupName = "raw-location" },
            new RadioButton { Content = UiLanguage.T("Parallelverzeichnis"), GroupName = "raw-location" },
            new RadioButton { Content = UiLanguage.T("Festes Zielverzeichnis"), GroupName = "raw-location" }
        };
        foreach (var mode in modes) { mode.Margin = new Thickness(0,3,0,3); panel.Children.Add(mode); }
        modes[Enum.IsDefined(previous.Location) ? (int)previous.Location : 0].IsChecked = true;
        var extensions = new Grid { Margin = new Thickness(0,6,0,6) };
        extensions.ColumnDefinitions.Add(new ColumnDefinition());
        extensions.ColumnDefinitions.Add(new ColumnDefinition());
        var rawExtension = new TextBox { Text = previous.RawExtension ?? ".jpg", MinHeight = 24 };
        var panExtension = new TextBox { Text = previous.PanoramaExtension ?? ".Panorama", MinHeight = 24 };
        var rawFormat = Check("Ausgabeformat verwenden", previous.RawFormatExtension);
        var panFormat = Check("Ausgabeformat verwenden", previous.PanoramaFormatExtension);
        void ExtensionColumn(int column, string title, TextBox field, CheckBox format)
        {
            var box = new StackPanel { Margin = new Thickness(0,0,10,0) };
            box.Children.Add(new TextBlock { Text = UiLanguage.T(title) });
            box.Children.Add(field); box.Children.Add(format);
            Grid.SetColumn(box,column); extensions.Children.Add(box);
        }
        ExtensionColumn(0, "Extension RAW", rawExtension, rawFormat);
        ExtensionColumn(1, "Extension Panorama", panExtension, panFormat);
        panel.Children.Add(extensions);
        var prefix = FolderField(this,panel,"Ziel-Prefix (optional)",previous.Prefix);
        var custom = FolderField(this,panel,"Zielverzeichnis",previous.CustomDirectory);
        Heading("Bei vorhandener Zieldatei");
        var choices = new[] { RawOutputCollision.Ask, RawOutputCollision.Overwrite,
            RawOutputCollision.Skip, RawOutputCollision.Copy };
        var captions = new[] { "Nachfragen", "Überschreiben", "Überspringen", "Weitere Kopie erzeugen" };
        var collision = new ComboBox { ItemsSource = captions.Select(UiLanguage.T).ToArray(),
            SelectedIndex = Math.Max(0,Array.IndexOf(choices,previous.Collision)), MinHeight = 25 };
        panel.Children.Add(collision);
        Heading("Beispiel");
        var preview = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,2,0,6) };
        panel.Children.Add(preview);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,12,0,0) };
        var ok = new Button { Content = UiLanguage.T("Speichern"), IsDefault = true, MinWidth = 100 };
        var cancel = new Button { Content = UiLanguage.T("Abbrechen"), IsCancel = true, MinWidth = 100,
            Margin = new Thickness(8,0,0,0) };
        buttons.Children.Add(ok); buttons.Children.Add(cancel); panel.Children.Add(buttons);
        if(settings && linkDevelopedFolders is not null)
        {
            var link=new Button { Content=UiLanguage.T("Bildentwicklungen verknüpfen …"),
                HorizontalAlignment=HorizontalAlignment.Stretch,Margin=new Thickness(0,12,0,0) };
            link.Click+=(_,_)=>ShowDevelopmentLinkDialog(this,linkDevelopedFolders,linkSourceFolder);
            panel.Children.Add(link);
        }
        RawOutputOptions Read() => previous with
        {
            Location = (RawOutputLocation)Array.FindIndex(modes,m => m.IsChecked == true),
            CustomDirectory = custom.Field.Text.Trim(), Prefix = prefix.Field.Text.Trim(),
            AskLocation = ask.IsChecked == true, Collision = choices[Math.Max(0,collision.SelectedIndex)],
            RawExtension = rawExtension.Text, PanoramaExtension = panExtension.Text,
            RawFormatExtension = rawFormat.IsChecked == true, PanoramaFormatExtension = panFormat.IsChecked == true,
            ShowDeveloped = greenRaw.IsChecked == true, ShowPanoramaSources = greenPan.IsChecked == true,
            SchemaVersion = 1
        };
        void Update()
        {
            extensions.Visibility = modes[1].IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            rawExtension.IsEnabled = rawFormat.IsChecked != true;
            panExtension.IsEnabled = panFormat.IsChecked != true;
            prefix.Panel.Visibility = modes[2].IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
            custom.Panel.Visibility = modes[2].IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            try
            {
                var options = Read();
                var source = exampleSource ?? @"G:\2026\Portugal\DSC01234.ARW";
                var output = exampleOutput ?? "result.jpg";
                var raw = RawDevelopment.DestinationCore(source,output,options,"",false);
                var pan = RawDevelopment.DestinationCore(source,output,options,"-"+panoramaCount+"px-Panorama",true,panoramaStem);
                preview.Text = settings ? "RAW: " + raw + Environment.NewLine + "PAN: " + pan
                    : panorama ? pan : raw;
                ok.IsEnabled = true;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or NotSupportedException)
            { preview.Text = UiLanguage.T("Ungültiges Ausgabeverzeichnis."); ok.IsEnabled = false; }
        }
        foreach (var mode in modes) mode.Checked += (_,_) => Update();
        foreach (var field in new[]{rawExtension,panExtension,prefix.Field,custom.Field})
            field.TextChanged += (_,_) => Update();
        foreach (var check in new[]{rawFormat,panFormat})
        { check.Checked += (_,_) => Update(); check.Unchecked += (_,_) => Update(); }
        Update();
        ok.Click += (_,_) => { Selection = Read(); DialogResult = true; };
    }

    private static void ShowDevelopmentLinkDialog(Window owner, Action<string,string> submit, string? sourceFolder)
    {
        var dialog=new Window { Owner=owner,Title=UiLanguage.T("Bildentwicklungen verknüpfen …"),
            Width=560,SizeToContent=SizeToContent.Height,ResizeMode=ResizeMode.NoResize,
            WindowStartupLocation=WindowStartupLocation.CenterOwner };
        dialog.SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        dialog.SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var panel=new StackPanel { Margin=new Thickness(16) };dialog.Content=panel;
        var raw=FolderField(dialog,panel,"Originalverzeichnis (RAW/JPG)",sourceFolder).Field;
        var output=FolderField(dialog,panel,"Verzeichnis der entwickelten Bilder",null,()=>raw.Text).Field;
        var buttons=new StackPanel { Orientation=Orientation.Horizontal,
            HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,12,0,0) };
        var ok=new Button { Content=UiLanguage.T("Verknüpfen"),IsDefault=true,MinWidth=100,IsEnabled=false };
        var cancel=new Button { Content=UiLanguage.T("Abbrechen"),IsCancel=true,MinWidth=100,Margin=new Thickness(8,0,0,0) };
        buttons.Children.Add(ok);buttons.Children.Add(cancel);panel.Children.Add(buttons);
        void Update()=>ok.IsEnabled=Path.IsPathFullyQualified(raw.Text.Trim()) &&
            Path.IsPathFullyQualified(output.Text.Trim());
        raw.TextChanged+=(_,_)=>Update();output.TextChanged+=(_,_)=>Update();Update();
        ok.Click+=(_,_)=>dialog.DialogResult=true;
        if(dialog.ShowDialog()==true)submit(raw.Text.Trim(),output.Text.Trim());
    }

    private static (StackPanel Panel, TextBox Field) FolderField(Window owner, StackPanel panel, string label, string? value, Func<string>? initialDirectory=null)
        {
            var group = new StackPanel { Margin = new Thickness(0,4,0,4) };
            group.Children.Add(new TextBlock { Text = UiLanguage.T(label) });
            var field = new TextBox { Text = value ?? "", Margin = new Thickness(0,3,6,0) };
            var browse = new Button { Content = "…", Width = 36, Margin = new Thickness(0,3,0,0) };
            var row = new DockPanel();
            DockPanel.SetDock(browse,Dock.Right);
            row.Children.Add(browse); row.Children.Add(field); group.Children.Add(row);
            browse.Click += (_,_) =>
            {
                var picker = new OpenFolderDialog();
                var start=initialDirectory?.Invoke()??field.Text;
                if(Path.IsPathFullyQualified(start.Trim()))picker.InitialDirectory=start.Trim();
                if (picker.ShowDialog(owner) == true) field.Text = picker.FolderName;
            };
            panel.Children.Add(group);
            return (group,field);
        }
}

