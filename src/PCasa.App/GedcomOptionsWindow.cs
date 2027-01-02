using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Diagnostics;
using PCasa.App.Services;
using PCasa.App.Data;

namespace PCasa.App;

public partial class MainWindow
{
    private bool _gedcomOptionsOpen;
    private async void GedcomOptions_Click(object sender,RoutedEventArgs e)
    {
        if(_shutdownStarted||_gedcomOptionsOpen)return;
        _gedcomOptionsOpen=true;
        try
        {
            var sources=await Task.Run(()=>new PersonRegister(_database).GedcomSources());
            if(_shutdownStarted)return;
            if(new GedcomOptionsWindow(GedcomSettings.LoadConfigured(),sources){Owner=this}.ShowDialog()==true)
            {
                _contactPanel=null;_personViewLoad?.Cancel();_=RefreshPersonViewAsync();
            }
        }
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("GEDCOM.Options",new InvalidOperationException(ex.GetType().Name));
            if(!_shutdownStarted)PcasaDialog.Show(this,UiLanguage.T("GEDCOM-Einstellungen konnten nicht geöffnet werden."),
                "GEDCOM",MessageBoxButton.OK,MessageBoxImage.Error);
        }
        finally{_gedcomOptionsOpen=false;}
    }
}

internal sealed class GedcomOptionsWindow : Window
{
    private readonly TextBox _path=new();
    private readonly Button _ok=new(){MinWidth=85,IsDefault=true};
    private readonly Button _browse=new(){MinWidth=85};
    private readonly CheckBox _enabled=new(){Margin=new Thickness(0,0,0,10)};
    private readonly GedcomSettings? _previous;
    private sealed record SourceChoice(string? Key,string Label,string[] Ids);
    private readonly ComboBox _source=new(){DisplayMemberPath="Label",Margin=new Thickness(0,0,0,10)};
    private readonly TextBlock _sourceHint=new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,8)};
    private readonly TextBlock _active=new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,10)};
    private bool _busy,_closed;
    private int _previewRevision;
    private readonly CancellationTokenSource _lifetime=new();
    public GedcomOptionsWindow(GedcomSettings? previous,IReadOnlyList<PersonRegister.GedcomSource> sources)
    {
        _previous=previous;
        Directory.CreateDirectory(GedcomSettings.StandardFolder);
        Title="GEDCOM";Width=560;SizeToContent=SizeToContent.Height;
        ResizeMode=ResizeMode.NoResize;WindowStartupLocation=WindowStartupLocation.CenterOwner;ShowInTaskbar=false;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var root=new StackPanel{Margin=new Thickness(14)};Content=root;
        _enabled.Content=UiLanguage.T("GEDCOM aktiviert");_enabled.IsChecked=previous?.Enabled==true;
        root.Children.Add(_enabled);
        root.Children.Add(new TextBlock{Text=UiLanguage.T("Stammbaum"),Margin=new Thickness(0,0,0,4)});
        var saved=sources.Where(x=>x.Key.Length is 32 or 64&&x.Key.All(Uri.IsHexDigit)).ToArray();
        var choices=saved.Select(x=>new SourceChoice(x.Key,
            UiLanguage.Format("Bestehender Stammbaum ({0} Zuordnungen)",x.ExternalIds.Length)+
            (x.ExampleNames.Length>0?" – "+string.Join(", ",x.ExampleNames):"")+" ["+x.Key[..8]+"]",
            x.ExternalIds)).ToList();
        var configured=choices.FirstOrDefault(x=>x.Key==previous?.SourceKey);
        if(previous is not null&&configured is null)
        {
            configured=new SourceChoice(previous.SourceKey,UiLanguage.T("Aktuell eingestellter Stammbaum"),Array.Empty<string>());
            choices.Add(configured);
        }
        var fresh=new SourceChoice(null,UiLanguage.T("Neuer Stammbaum"),Array.Empty<string>());
        choices.Add(fresh);_source.ItemsSource=choices;
        // A previous erroneous path change may have selected an empty new
        // identity. Offer the sole existing linked tree by default, but
        // never guess between several historical trees.
        _source.SelectedItem=configured is not null&&(configured.Ids.Length>0||previous?.TreeSelectionConfirmed==true)?configured:
            saved.Length==1?choices.First(x=>x.Key==saved[0].Key):
            saved.Length==0?configured??fresh:null;
        root.Children.Add(_source);
        _sourceHint.Text=UiLanguage.T("Für einen anderen Speicherort den bestehenden Stammbaum auswählen. Die Zuordnungen bleiben erhalten.");
        root.Children.Add(_sourceHint);
        root.Children.Add(new TextBlock{Text=UiLanguage.T("GEDCOM-Verzeichnis"),Margin=new Thickness(0,0,0,4)});
        var row=new DockPanel{Margin=new Thickness(0,0,0,12)};
        _browse.Content=UiLanguage.T("Ordner öffnen");_browse.Margin=new Thickness(6,0,0,0);
        DockPanel.SetDock(_browse,Dock.Right);row.Children.Add(_browse);
        _path.Text=GedcomSettings.StandardFolder;_path.IsReadOnly=true;_path.ToolTip=_path.Text;row.Children.Add(_path);root.Children.Add(row);
        root.Children.Add(_active);
        if(previous is not null&&(_source.SelectedItem as SourceChoice)?.Key==previous.SourceKey)
            _active.Text=UiLanguage.T("Aktuelle GEDCOM-Datei")+": "+GedcomSourceCache.ActiveFile(previous);
        var actions=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        actions.Children.Add(new Button{Content=UiLanguage.T("Abbrechen"),IsCancel=true,MinWidth=85,Margin=new Thickness(0,0,6,0)});
        _ok.Content=UiLanguage.T("OK");actions.Children.Add(_ok);root.Children.Add(actions);
        _enabled.Checked+=(_,_)=>{Sync();_=RefreshPreviewAsync();};_enabled.Unchecked+=(_,_)=>{Sync();_=RefreshPreviewAsync();};
        _path.TextChanged+=(_,_)=>{Sync();_=RefreshPreviewAsync();};
        _source.SelectionChanged+=(_,_)=>{Sync();_=RefreshPreviewAsync();};
        _browse.Click+=(_,_)=>{
            try
            {
                Directory.CreateDirectory(GedcomSettings.StandardFolder);
                Process.Start(new ProcessStartInfo(GedcomSettings.StandardFolder){UseShellExecute=true});
            }
            catch(Exception ex){PcasaDialog.Show(this,ex.Message,"GEDCOM",MessageBoxButton.OK,MessageBoxImage.Error);}
        };
        Activated+=(_,_)=>_=RefreshPreviewAsync();
        Loaded+=(_,_)=>_=RefreshPreviewAsync();
        _ok.Click+=async (_,_)=>await SaveAsync();
        Closed+=async (_,_)=>{_closed=true;await _lifetime.CancelAsync();};
        Sync();
    }

    private async Task RefreshPreviewAsync()
    {
        var revision=++_previewRevision;
        _active.Text="";
        if(_closed||_busy||_enabled.IsChecked!=true||
            _source.SelectedItem is not SourceChoice choice||!Path.IsPathFullyQualified(_path.Text.Trim()))return;
        var path=_path.Text.Trim();
        try
        {
            await Task.Delay(250,_lifetime.Token);
            if(revision!=_previewRevision||_closed||_busy)return;
            var settings=await GedcomSourceCache.PreviewAsync(path,choice.Key,_previous,choice.Ids,
                _lifetime.Token);
            if(revision==_previewRevision&&!_closed&&!_busy)
                _active.Text=UiLanguage.T("Aktuelle GEDCOM-Datei")+": "+settings.FilePath;
        }
        catch(OperationCanceledException){}
        catch(Exception)
        {
            if(revision==_previewRevision&&!_closed&&!_busy)
                _active.Text=UiLanguage.T("GEDCOM-Datei konnte nicht gelesen werden.");
        }
    }

    private void Sync()
    {
        if(_closed)return;
        bool enabled=_enabled.IsChecked==true;
        _enabled.IsEnabled=!_busy;_path.IsEnabled=_browse.IsEnabled=!_busy;_source.IsEnabled=enabled&&!_busy;
        _ok.IsEnabled=!_busy&&(!enabled||(_path.Text.Trim().Length>0&&_source.SelectedItem is SourceChoice));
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
                var token=_lifetime.Token;
                var choice=(SourceChoice)_source.SelectedItem;
                GedcomSettings settings;
                if(_previous is not null&&choice.Key==_previous.SourceKey&&
                    string.Equals(Path.GetFullPath(_previous.FolderPath),path,StringComparison.OrdinalIgnoreCase)&&
                    !await Task.Run(()=>Directory.Exists(path),token))
                {
                    // Enabling an unchanged source while offline retains its
                    // identity and last-good snapshot; no path was replaced.
                    settings=_previous with {Enabled=true,TreeSelectionConfirmed=true};
                }
                else
                    settings=await GedcomSourceCache.ConfigureAsync(path,choice.Key,_previous,choice.Ids,token);
                if(_closed)return;
                settings.Save();
            }
            _busy=false;DialogResult=true;
        }
        catch(OperationCanceledException)when(_closed){}
        catch(InvalidDataException ex)
        {
            PCasaDiagnostics.Write("GEDCOM.Options",new InvalidOperationException(ex.GetType().Name));
            if(!_closed)PcasaDialog.Show(this,UiLanguage.T("Kein passender GEDCOM-Export gefunden. Die bestehenden Zuordnungen bleiben erhalten."),
                "GEDCOM",MessageBoxButton.OK,MessageBoxImage.Warning);
        }
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("GEDCOM.Options",new InvalidOperationException(ex.GetType().Name));
            if(!_closed)PcasaDialog.Show(this,UiLanguage.T("GEDCOM-Datei konnte nicht gelesen werden."),
                "GEDCOM",MessageBoxButton.OK,MessageBoxImage.Error);
        }
        finally{_busy=false;Sync();}
    }
}
