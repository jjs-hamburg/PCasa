using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using PCasa.App.Services;

namespace PCasa.App;

internal sealed class PhotoShareWindow : Window
{
    private readonly ComboBox _size=new(){ItemsSource=new[]{ "Original","3840 px","1920 px","1280 px" },MinWidth=130};
    private readonly CheckBox _jpeg=new(){Margin=new Thickness(0,6,0,0)};
    private readonly CheckBox _gps=new(){Margin=new Thickness(0,4,0,0)};
    private readonly CheckBox _tags=new(){Margin=new Thickness(0,4,0,0)};
    private readonly CheckBox _clipboard=new(){Margin=new Thickness(0,8,0,0)};
    private readonly ListBox _list=new(){DisplayMemberPath=nameof(PhotoShareProgram.Name)};
    private readonly TextBox _name=new(),_exe=new(),_args=new(){AcceptsReturn=true,MinHeight=85,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
    private readonly CheckBox _enabled=new(){Margin=new Thickness(0,6,0,0)};
    private readonly Button _select=new(){Margin=new Thickness(5,0,0,0)};
    private readonly List<PhotoShareProgram> _programs;
    private int _index=-1;
    private bool _changing;
    public PhotoShareWindow(PhotoShareSettings settings)
    {
        Title=UiLanguage.T("Teilen");Width=800;Height=560;MinWidth=660;MinHeight=480;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;ShowInTaskbar=false;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        _programs=settings.Programs.ToList();
        _size.SelectedIndex=Array.IndexOf(new[]{0,3840,1920,1280},settings.MaxEdge);
        if(_size.SelectedIndex<0)_size.SelectedIndex=0;
        _jpeg.IsChecked=settings.AsJpeg;_gps.IsChecked=settings.RemoveGps;_tags.IsChecked=settings.RemoveTags;_clipboard.IsChecked=settings.Clipboard;
        _jpeg.Content=UiLanguage.T("Als JPEG teilen");_gps.Content=UiLanguage.T("GPS-Daten entfernen");
        _tags.Content=UiLanguage.T("Personen und Tags entfernen");_clipboard.Content=UiLanguage.T("Zwischenablage");
        _enabled.Content=UiLanguage.T("Im Menü anzeigen");
        var root=new DockPanel{Margin=new Thickness(12)};Content=root;
        var footer=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        Button(footer,"Abbrechen",()=>DialogResult=false);Button(footer,"Übernehmen",Save);
        DockPanel.SetDock(footer,Dock.Bottom);root.Children.Add(footer);
        var common=new StackPanel{Margin=new Thickness(0,0,0,12)};
        var sizeRow=new StackPanel{Orientation=Orientation.Horizontal};
        sizeRow.Children.Add(new TextBlock{Text=UiLanguage.T("Längste Bildseite"),VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,10,0)});
        sizeRow.Children.Add(_size);common.Children.Add(sizeRow);
        common.Children.Add(_jpeg);common.Children.Add(_gps);common.Children.Add(_tags);common.Children.Add(_clipboard);
        _jpeg.Unchecked+=(_,_)=>{_size.SelectedIndex=0;_size.IsEnabled=false;};
        _jpeg.Checked+=(_,_)=>_size.IsEnabled=true;
        _size.IsEnabled=_jpeg.IsChecked==true;
        DockPanel.SetDock(common,Dock.Top);root.Children.Add(common);
        var columns=new Grid();columns.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(250)});
        columns.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        root.Children.Add(columns);
        var left=new DockPanel{Margin=new Thickness(0,0,12,0)};
        var commands=new StackPanel{Orientation=Orientation.Horizontal};
        Button(commands,"+",()=>{Commit();_programs.Add(new("", "", "",true));Refresh(_programs.Count-1);_name.Focus();});
        Button(commands,"−",()=>{if(_index<0)return;int n=_index;_index=-1;_programs.RemoveAt(n);Refresh(n);});
        Button(commands,"↑",()=>Move(-1));Button(commands,"↓",()=>Move(1));
        DockPanel.SetDock(commands,Dock.Bottom);left.Children.Add(commands);left.Children.Add(_list);
        columns.Children.Add(left);
        var right=new StackPanel();Grid.SetColumn(right,1);columns.Children.Add(right);
        Field(right,"Name im Menü",_name);
        var browse=new DockPanel();
        _select.Content=UiLanguage.T("Durchsuchen …");
        _select.Click+=(_,_)=>{if(_index<0)return;var dialog=new OpenFileDialog{CheckFileExists=true,Filter="Programme (*.exe)|*.exe|Alle Dateien (*.*)|*.*"};if(dialog.ShowDialog(this)==true)_exe.Text=dialog.FileName;};
        DockPanel.SetDock(_select,Dock.Right);browse.Children.Add(_select);browse.Children.Add(_exe);
        Field(right,"Programmdatei (*.exe)",browse);Field(right,"Parameter (einer pro Zeile, {files} für Dateiliste)",_args);right.Children.Add(_enabled);
        _list.SelectionChanged+=(_,_)=>{if(_changing)return;int selected=_list.SelectedIndex;Commit();LoadFields(selected);};
        Refresh(0);
    }
    private static void Button(Panel parent,string label,Action action)
    {
        var button=new Button{Content=UiLanguage.T(label),MinWidth=35,Padding=new Thickness(8,3,8,3),Margin=new Thickness(3)};
        button.Click+=(_,_)=>action();parent.Children.Add(button);
    }
    private static void Field(Panel parent,string caption,UIElement editor)
    {parent.Children.Add(new TextBlock{Text=UiLanguage.T(caption),Margin=new Thickness(0,6,0,3)});parent.Children.Add(editor);}
    private void Commit()
    {
        if(_changing||_index<0||_index>=_programs.Count)return;
        _programs[_index]=new(_name.Text.Trim(),_exe.Text.Trim().Trim('"'),_args.Text,_enabled.IsChecked==true);
    }
    private void LoadFields(int n)
    {
        _index=n;var entry=n>=0?_programs[n]:new PhotoShareProgram("","");
        _name.Text=entry.Name;_exe.Text=entry.ExecutablePath;_args.Text=entry.Arguments;_enabled.IsChecked=entry.Enabled;
        _name.IsEnabled=_exe.IsEnabled=_args.IsEnabled=_enabled.IsEnabled=_select.IsEnabled=n>=0;
    }
    private void Refresh(int n)
    {
        // A first integration is editable immediately; an untouched draft is never persisted.
        if(_programs.Count==0)_programs.Add(new("","","",true));
        _changing=true;_list.ItemsSource=null;_list.ItemsSource=_programs;
        _list.SelectedIndex=_programs.Count==0?-1:Math.Clamp(n,0,_programs.Count-1);
        _changing=false;LoadFields(_list.SelectedIndex);
    }
    private void Move(int delta)
    {
        Commit();int n=_index+delta;if(_index<0||n<0||n>=_programs.Count)return;
        (_programs[n],_programs[_index])=(_programs[_index],_programs[n]);Refresh(n);
    }
    private void Save()
    {
        try
        {
            Commit();
            new PhotoShareSettings{MaxEdge=new[]{0,3840,1920,1280}[_size.SelectedIndex],AsJpeg=_jpeg.IsChecked==true,
                RemoveGps=_gps.IsChecked==true,RemoveTags=_tags.IsChecked==true,Clipboard=_clipboard.IsChecked==true,Programs=_programs.Where(p=>
                    !string.IsNullOrWhiteSpace(p.Name)||!string.IsNullOrWhiteSpace(p.ExecutablePath)||
                    !string.IsNullOrWhiteSpace(p.Arguments)).ToList()}.Save();
            DialogResult=true;
        }
        catch(Exception ex){PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Warning);}
    }
}

internal sealed class WindowsClipboardPhotoShareTarget:IPhotoShareTarget
{
    public void Share(string directory,IReadOnlyList<string> files)
    {
        var list=new StringCollection();list.AddRange(files.ToArray());Clipboard.SetFileDropList(list);
    }
}
