using System.Collections.Specialized;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using PCasa.App.Services;

namespace PCasa.App;

internal sealed class PhotoShareWindow : Window
{
    private readonly CheckBox _enabled=new(){Margin=new Thickness(0,0,0,8)};
    private readonly ComboBox _size=new(){ItemsSource=new[]{"Original","3840 px","1920 px","1280 px"},MinWidth=130};
    private readonly Slider _quality=new(){Minimum=1,Maximum=100,TickFrequency=1,IsSnapToTickEnabled=true,MinWidth=140};
    private readonly CheckBox _jpeg=new(){Margin=new Thickness(0,6,0,0)};
    private readonly CheckBox _gps=new(){Margin=new Thickness(0,8,0,0)};
    private readonly CheckBox _tags=new(){Margin=new Thickness(0,4,0,0)};
    private readonly CheckBox _clipboard=new(){Margin=new Thickness(0,12,0,0)};
    public PhotoShareWindow(PhotoShareSettings settings)
    {
        Title=UiLanguage.T("Teilen");Width=440;SizeToContent=SizeToContent.Height;MinWidth=360;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;ShowInTaskbar=false;ResizeMode=ResizeMode.NoResize;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        _size.SelectedIndex=Array.IndexOf(new[]{0,3840,1920,1280},settings.MaxEdge);
        if(_size.SelectedIndex<0)_size.SelectedIndex=0;
        _quality.Value=Math.Clamp(settings.JpegQuality,1,100);
        _enabled.IsChecked=settings.Enabled;_enabled.Content=UiLanguage.T("Teilen aktivieren");
        _jpeg.IsChecked=settings.AsJpeg;_gps.IsChecked=settings.RemoveGps;_tags.IsChecked=settings.RemoveTags;_clipboard.IsChecked=settings.Clipboard;
        _jpeg.Content=UiLanguage.T("Als JPEG teilen");_gps.Content=UiLanguage.T("GPS-Daten entfernen");
        _tags.Content=UiLanguage.T("Personen und Tags entfernen");_clipboard.Content=UiLanguage.T("Zwischenablage");
        var root=new DockPanel{Margin=new Thickness(16)};Content=root;
        var footer=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,14,0,0)};
        Button(footer,"Abbrechen",()=>DialogResult=false).IsCancel=true;
        Button(footer,"Übernehmen",Save).IsDefault=true;
        DockPanel.SetDock(footer,Dock.Bottom);root.Children.Add(footer);
        var form=new StackPanel();root.Children.Add(form);
        form.Children.Add(_enabled);form.Children.Add(_jpeg);
        var sizeRow=new DockPanel{Margin=new Thickness(0,8,0,0)};
        DockPanel.SetDock(_size,Dock.Right);sizeRow.Children.Add(_size);
        sizeRow.Children.Add(new TextBlock{Text=UiLanguage.T("Längste Bildseite"),VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,12,0)});
        form.Children.Add(sizeRow);
        var qualityRow=new DockPanel{Margin=new Thickness(0,8,0,0)};
        var value=new TextBlock{Width=48,TextAlignment=TextAlignment.Right,VerticalAlignment=VerticalAlignment.Center};
        value.SetBinding(TextBlock.TextProperty,new Binding("Value"){Source=_quality,StringFormat="{0:0} %"});
        DockPanel.SetDock(value,Dock.Right);qualityRow.Children.Add(value);
        var qualityLabel=new TextBlock{Text=UiLanguage.T("JPEG-Qualität"),VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,12,0)};
        DockPanel.SetDock(qualityLabel,Dock.Left);qualityRow.Children.Add(qualityLabel);
        qualityRow.Children.Add(_quality);form.Children.Add(qualityRow);
        form.Children.Add(_gps);form.Children.Add(_tags);form.Children.Add(_clipboard);
        void SyncJpeg()
        {
            if(_jpeg.IsChecked!=true)_size.SelectedIndex=0;
            bool enabled=_enabled.IsChecked==true;
            _jpeg.IsEnabled=_gps.IsEnabled=_tags.IsEnabled=_clipboard.IsEnabled=enabled;
            _size.IsEnabled=_quality.IsEnabled=enabled&&_jpeg.IsChecked==true;
        }
        _jpeg.Unchecked+=(_,_)=>SyncJpeg();_jpeg.Checked+=(_,_)=>SyncJpeg();
        _enabled.Checked+=(_,_)=>SyncJpeg();_enabled.Unchecked+=(_,_)=>SyncJpeg();SyncJpeg();
    }
    private static Button Button(Panel parent,string label,Action action)
    {
        var button=new Button{Content=UiLanguage.T(label),MinWidth=85,Padding=new Thickness(8,3,8,3),Margin=new Thickness(3)};
        button.Click+=(_,_)=>action();parent.Children.Add(button);return button;
    }
    private void Save()
    {
        try
        {
            new PhotoShareSettings{Enabled=_enabled.IsChecked==true,MaxEdge=new[]{0,3840,1920,1280}[_size.SelectedIndex],
                AsJpeg=_jpeg.IsChecked==true,JpegQuality=(int)_quality.Value,
                RemoveGps=_gps.IsChecked==true,RemoveTags=_tags.IsChecked==true,
                Clipboard=_clipboard.IsChecked==true}.Save();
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

// Classic Outlook exposes a documented COM object model for composing
// mail with attachments. No Office interop assembly is redistributed.
// No guessing from a share-sheet name, no Send(), and no auto fallback
// to the Windows dialog if a direct route fails.
internal sealed class OutlookClassicPhotoShareTarget:IPhotoShareTarget
{
    private const string ProgId="Outlook.Application";
    internal static bool IsRegistered()
    {
        try{return Type.GetTypeFromProgID(ProgId,throwOnError:false) is not null;}
        catch(Exception ex) when(ex is COMException or UnauthorizedAccessException or System.Security.SecurityException)
        {return false;}
    }

    public void Share(string directory,IReadOnlyList<string> files)
    {
        if(files.Count==0)return;
        var type=Type.GetTypeFromProgID(ProgId,throwOnError:true)!;
        object? app=null,mail=null,attachments=null;
        try
        {
            app=Activator.CreateInstance(type)??throw new InvalidOperationException("Classic Outlook activation failed.");
            mail=((dynamic)app).CreateItem(0); // olMailItem
            attachments=((dynamic)mail).Attachments;
            foreach(var path in files)
            {
                object? attachment=null;
                try{attachment=((dynamic)attachments).Add(path,1,Type.Missing,Type.Missing);} // olByValue
                finally{Release(attachment);}
            }
            ((dynamic)mail).Display(false); // user chooses recipients and Send
            try{PhotoShareRecentTargets.Record("Outlook (classic)");}
            catch(Exception ex){PCasaDiagnostics.Write("Share.RecentTarget",ex);}
        }
        finally
        {
            Release(attachments);
            Release(mail);
            Release(app);
        }
    }

    private static void Release(object? value)
    {
        if(value is not null&&Marshal.IsComObject(value))Marshal.ReleaseComObject(value);
    }
}

internal sealed class WindowsPhotoShareTarget:IPhotoShareTarget
{
    private readonly Window _owner;
    private bool _initialized;
    [UnmanagedFunctionPointer(CallingConvention.Winapi,CharSet=CharSet.Unicode)]
    private delegate void TargetChosen([MarshalAs(UnmanagedType.LPWStr)]string name);
    private readonly TargetChosen _targetChosen;

    public WindowsPhotoShareTarget(Window owner)
    {
        _owner=owner;
        _targetChosen=RememberTarget;
        owner.Closed+=(_,_)=>{if(_initialized){Clear();_initialized=false;}};
    }

    private void RememberTarget(string name)
    {
        // A callback must never throw across the native ABI.
        // No application is launched by this name.
        try
        {
            void Save()
            {
                try{PhotoShareRecentTargets.Record(name);}
                catch(Exception ex){PCasaDiagnostics.Write("Share.RecentTarget",ex);}
            }
            if(_owner.Dispatcher.CheckAccess())Save();
            else if(!_owner.Dispatcher.HasShutdownStarted)
                _=_owner.Dispatcher.BeginInvoke(new Action(Save));
        }
        catch(Exception ex){PCasaDiagnostics.Write("Share.TargetCallback",ex);}
    }

    public void Share(string directory,IReadOnlyList<string> files)
    {
        _owner.Dispatcher.VerifyAccess();
        if(files.Count==0)return;
        var hwnd=new WindowInteropHelper(_owner).EnsureHandle();
        Marshal.ThrowExceptionForHR(Show(hwnd,files.ToArray(),files.Count,
            UiLanguage.T("Bilder teilen"),UiLanguage.T("Bilder konnten nicht geteilt werden."),_targetChosen));
        _initialized=true;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory|DllImportSearchPath.System32)]
    [DllImport("PCasa.WindowsShare.dll",EntryPoint="PcasaShowShare",ExactSpelling=true,CharSet=CharSet.Unicode)]
    private static extern int Show(IntPtr hwnd,
        [MarshalAs(UnmanagedType.LPArray,ArraySubType=UnmanagedType.LPWStr,SizeParamIndex=2)]string[] paths,
        int count,string title,string failure,TargetChosen onTargetChosen);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory|DllImportSearchPath.System32)]
    [DllImport("PCasa.WindowsShare.dll",EntryPoint="PcasaClearShare",ExactSpelling=true)]
    private static extern void Clear();
}
