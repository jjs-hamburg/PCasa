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
        try{if(new GedcomOptionsWindow(GedcomSettings.LoadConfigured()){Owner=this}.ShowDialog()==true){_contactPanel=null;_personViewLoad?.Cancel();_=RefreshPersonViewAsync();}}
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
    private readonly GedcomSettings? _previous;
    private readonly TextBlock _active=new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,10)};
    private bool _busy,_closed;
    private readonly CancellationTokenSource _lifetime=new();
    public GedcomOptionsWindow(GedcomSettings? previous)
    {
        _previous=previous;
        Title="GEDCOM";Width=560;SizeToContent=SizeToContent.Height;
        ResizeMode=ResizeMode.NoResize;WindowStartupLocation=WindowStartupLocation.CenterOwner;ShowInTaskbar=false;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var root=new StackPanel{Margin=new Thickness(14)};Content=root;
        _enabled.Content=UiLanguage.T("GEDCOM aktiviert");_enabled.IsChecked=previous?.Enabled==true;
        root.Children.Add(_enabled);
        root.Children.Add(new TextBlock{Text=UiLanguage.T("GEDCOM-Verzeichnis"),Margin=new Thickness(0,0,0,4)});
        var row=new DockPanel{Margin=new Thickness(0,0,0,12)};
        _browse.Content=UiLanguage.T("Durchsuchen…");_browse.Margin=new Thickness(6,0,0,0);
        DockPanel.SetDock(_browse,Dock.Right);row.Children.Add(_browse);
        _path.Text=previous?.FolderPath??"";row.Children.Add(_path);root.Children.Add(row);
        root.Children.Add(_active);
        if(previous is not null)_active.Text=UiLanguage.T("Aktuelle GEDCOM-Datei")+": "+GedcomSourceCache.ActiveFile(previous);
        var actions=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        actions.Children.Add(new Button{Content=UiLanguage.T("Abbrechen"),IsCancel=true,MinWidth=85,Margin=new Thickness(0,0,6,0)});
        _ok.Content=UiLanguage.T("OK");actions.Children.Add(_ok);root.Children.Add(actions);
        _enabled.Checked+=(_,_)=>Sync();_enabled.Unchecked+=(_,_)=>Sync();
        _path.TextChanged+=(_,_)=>{_active.Text="";Sync();};
        _browse.Click+=(_,_)=>{
            var standard=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PCasa","GEDCOM");
            Directory.CreateDirectory(standard);
            var previousDirectory=Path.IsPathFullyQualified(_path.Text.Trim())?_path.Text.Trim():null;
            var picker=new OpenFolderDialog{InitialDirectory=Directory.Exists(previousDirectory)?previousDirectory:standard};
            if(picker.ShowDialog(this)==true)_path.Text=picker.FolderName;
        };
        Loaded+=async (_,_)=>
        {
            if(_previous?.Enabled!=true)return;
            try
            {
                await GedcomSourceCache.ReadAsync(_previous,false,_lifetime.Token);
                if(!_closed&&!_busy&&string.Equals(_path.Text,_previous.FolderPath,StringComparison.OrdinalIgnoreCase))
                    _active.Text=UiLanguage.T("Aktuelle GEDCOM-Datei")+": "+GedcomSourceCache.ActiveFile(_previous);
            }
            catch(OperationCanceledException){}
            catch(Exception){if(!_closed&&!_busy)_active.Text=UiLanguage.T("GEDCOM-Datei konnte nicht gelesen werden.");}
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
            if(_enabled.IsChecked!=true)
            {
                if(_previous is not null)(_previous with {Enabled=false}).Save();
            }
            else
            {
                var path=Path.GetFullPath(_path.Text.Trim());
                // Validate explicitly before replacing the configured source.
                var token=_lifetime.Token;
                var settings=await Task.Run(()=>
                {
                    var same=_previous is not null&&string.Equals(Path.GetFullPath(_previous.FolderPath),path,StringComparison.OrdinalIgnoreCase);
                    var anchor=same?_previous!.FilePath:GedcomSourceCache.InitialFile(path,token);
                    return GedcomSettings.ForFolder(path,anchor,_previous);
                },token).WaitAsync(token);
                settings=settings with {Enabled=true};
                // An unchanged source can be switched on again even when
                // the source folder is temporarily offline.
                if(_previous is null||settings.SourceKey!=_previous.SourceKey)
                    await GedcomSourceCache.ReadAsync(settings,true,token).WaitAsync(token);
                if(_closed)return;
                settings.Save();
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
