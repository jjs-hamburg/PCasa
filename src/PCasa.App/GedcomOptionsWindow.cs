using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private void GedcomOptions_Click(object sender,RoutedEventArgs e)
    {
        if(_shutdownStarted)return;
        try{new GedcomOptionsWindow(GedcomSettings.Load()){Owner=this}.ShowDialog();}
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("GEDCOM.Options",new InvalidOperationException(ex.GetType().Name));
            PcasaDialog.Show(this,UiLanguage.T("GEDCOM-Einstellungen konnten nicht geöffnet werden."),
                "GEDCOM",MessageBoxButton.OK,MessageBoxImage.Error);
        }
    }
}

internal sealed class GedcomOptionsWindow : Window
{
    private readonly TextBox _path=new();
    private readonly Button _ok=new(){MinWidth=85,IsDefault=true};
    private readonly Button _browse=new(){MinWidth=85};
    private readonly CheckBox _enabled=new(){Margin=new Thickness(0,0,0,10)};
    private bool _busy,_closed;
    private readonly CancellationTokenSource _lifetime=new();
    public GedcomOptionsWindow(GedcomSettings? previous)
    {
        Title="GEDCOM";Width=560;SizeToContent=SizeToContent.Height;
        ResizeMode=ResizeMode.NoResize;WindowStartupLocation=WindowStartupLocation.CenterOwner;ShowInTaskbar=false;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var root=new StackPanel{Margin=new Thickness(14)};Content=root;
        _enabled.Content=UiLanguage.T("GEDCOM aktiviert");_enabled.IsChecked=previous is not null;
        root.Children.Add(_enabled);
        root.Children.Add(new TextBlock{Text=UiLanguage.T("GEDCOM-Datei"),Margin=new Thickness(0,0,0,4)});
        var row=new DockPanel{Margin=new Thickness(0,0,0,12)};
        _browse.Content=UiLanguage.T("Durchsuchen…");_browse.Margin=new Thickness(6,0,0,0);
        DockPanel.SetDock(_browse,Dock.Right);row.Children.Add(_browse);
        _path.Text=previous?.FilePath??"";row.Children.Add(_path);root.Children.Add(row);
        var actions=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        actions.Children.Add(new Button{Content=UiLanguage.T("Abbrechen"),IsCancel=true,MinWidth=85,Margin=new Thickness(0,0,6,0)});
        _ok.Content=UiLanguage.T("OK");actions.Children.Add(_ok);root.Children.Add(actions);
        _enabled.Checked+=(_,_)=>Sync();_enabled.Unchecked+=(_,_)=>Sync();
        _path.TextChanged+=(_,_)=>Sync();
        _browse.Click+=(_,_)=>{
            var standard=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PCasa","GEDCOM");
            Directory.CreateDirectory(standard);
            var previousDirectory=Path.IsPathFullyQualified(_path.Text.Trim())?Path.GetDirectoryName(_path.Text.Trim()):null;
            var picker=new OpenFileDialog{InitialDirectory=Directory.Exists(previousDirectory)?previousDirectory:standard,Filter="GEDCOM (*.ged;*.gedcom)|*.ged;*.gedcom|"+UiLanguage.T("Alle Dateien")+" (*.*)|*.*",CheckFileExists=true};
            if(picker.ShowDialog(this)==true)_path.Text=picker.FileName;
        };
        _ok.Click+=async (_,_)=>await SaveAsync();
        Closed+=async (_,_)=>{_closed=true;await _lifetime.CancelAsync();};
        Sync();
    }

    private void Sync()
    {
        if(_closed)return;
        bool enabled=_enabled.IsChecked==true;
        _enabled.IsEnabled=!_busy;_path.IsEnabled=_browse.IsEnabled=enabled&&!_busy;
        _ok.IsEnabled=!_busy&&(!enabled||_path.Text.Trim().Length>0);
    }

    private async Task SaveAsync()
    {
        if(_busy||!_ok.IsEnabled)return;
        _busy=true;Sync();
        try
        {
            if(_enabled.IsChecked!=true)GedcomSettings.Remove();
            else
            {
                var path=Path.GetFullPath(_path.Text.Trim());
                // Validate explicitly before replacing the configured source.
                var token=_lifetime.Token;
                await Task.Run(()=>GedcomDocument.ReadFile(path,token),token).WaitAsync(token);
                if(_closed)return;
                new GedcomSettings(path).Save();
            }
            _busy=false;DialogResult=true;
        }
        catch(OperationCanceledException)when(_closed){}
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("GEDCOM.Options",new InvalidOperationException(ex.GetType().Name));
            if(!_closed)PcasaDialog.Show(this,UiLanguage.T("GEDCOM-Datei konnte nicht gelesen werden."),
                "GEDCOM",MessageBoxButton.OK,MessageBoxImage.Error);
        }
        finally{_busy=false;Sync();}
    }
}
