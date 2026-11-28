using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using PCasa.App.Services;

namespace PCasa.App;

internal sealed class RawOutputWindow : Window
{
    public RawOutputOptions? Selection { get; private set; }

    public RawOutputWindow(RawOutputOptions previous)
    {
        Title = UiLanguage.T("RAW-Entwicklung");
        Width = 520;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        SetResourceReference(BackgroundProperty, "PcasaPanelBrush");
        SetResourceReference(ForegroundProperty, "PcasaTextBrush");
        var panel = new StackPanel { Margin = new Thickness(16) };
        Content = panel;
        var modes = new[]
        {
            new RadioButton { Content = UiLanguage.T("Originalverzeichnis"), GroupName = "raw-location" },
            new RadioButton { Content = UiLanguage.T("Parallelverzeichnis (z. B. Portugal.JPG)"), GroupName = "raw-location" },
            new RadioButton { Content = UiLanguage.T("Zielverzeichnis"), GroupName = "raw-location" }
        };
        foreach (var mode in modes) { mode.Margin = new Thickness(0, 4, 0, 4); panel.Children.Add(mode); }
        modes[Enum.IsDefined(previous.Location) ? (int)previous.Location : 0].IsChecked = true;
        var path = new TextBox { Text = previous.CustomDirectory ?? "", IsReadOnly = true,
            Margin = new Thickness(0, 4, 6, 4) };
        var browse = new Button { Content = "…", Width = 36, Margin = new Thickness(0, 4, 0, 4) };
        var row = new DockPanel();
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(browse); row.Children.Add(path); panel.Children.Add(row);
        browse.Click += (_, _) =>
        {
            var picker = new OpenFolderDialog();
            if (System.IO.Directory.Exists(path.Text)) picker.InitialDirectory = path.Text;
            if (picker.ShowDialog(this) == true) { path.Text = picker.FolderName; modes[2].IsChecked = true; }
        };
        panel.Children.Add(new TextBlock { Text = UiLanguage.T("Wenn Zieldateien bereits vorhanden sind:"),
            Margin = new Thickness(0, 14, 0, 4) });
        var conflict = new ComboBox { ItemsSource = new[] { UiLanguage.T("Überspringen"),
            UiLanguage.T("Überschreiben"), UiLanguage.T("Als Kopie speichern") },
            SelectedIndex = Enum.IsDefined(previous.Collision) ? (int)previous.Collision : 0 };
        panel.Children.Add(conflict);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var ok = new Button { Content = UiLanguage.T("Speichern"), IsDefault = true, MinWidth = 100 };
        var cancel = new Button { Content = UiLanguage.T("Abbrechen"), IsCancel = true, MinWidth = 100,
            Margin = new Thickness(8, 0, 0, 0) };
        buttons.Children.Add(ok); buttons.Children.Add(cancel); panel.Children.Add(buttons);
        void Update() => ok.IsEnabled = modes[2].IsChecked != true ||
            System.IO.Path.IsPathFullyQualified(path.Text);
        foreach (var mode in modes) mode.Checked += (_, _) => Update();
        path.TextChanged += (_, _) => Update();
        Update();
        ok.Click += (_, _) =>
        {
            Selection = new RawOutputOptions((RawOutputLocation)Array.FindIndex(modes, m => m.IsChecked == true),
                path.Text, (RawOutputCollision)conflict.SelectedIndex);
            DialogResult = true;
        };
    }
}
