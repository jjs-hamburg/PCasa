using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using PCasa.App.Services;

namespace PCasa.App;

internal sealed class PhotoShareWindow : Window
{
    private readonly ComboBox _size=new(){ItemsSource=new[]{"Original","3840 px","1920 px","1280 px"},SelectedIndex=0,MinWidth=160};
    private readonly CheckBox _jpeg=new(){IsChecked=true};
    private readonly CheckBox _privacy=new(){IsChecked=true};
    public PhotoShareOptions Options=>new(new[]{0,3840,1920,1280}[_size.SelectedIndex],_jpeg.IsChecked==true,_privacy.IsChecked==true);
    public bool ClipboardOnly{get;private set;}
    public PhotoShareWindow(int count)
    {
        Title=UiLanguage.T("Bilder teilen");Width=470;SizeToContent=SizeToContent.Height;ResizeMode=ResizeMode.NoResize;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;ShowInTaskbar=false;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var root=new StackPanel{Margin=new Thickness(16)};Content=root;
        root.Children.Add(new TextBlock{Text=count.ToString()+" "+UiLanguage.T("Bilder")});
        root.Children.Add(new TextBlock{Text=UiLanguage.T("Längste Bildseite"),Margin=new Thickness(0,12,0,3)});
        root.Children.Add(_size);
        _jpeg.Content=UiLanguage.T("Als JPEG teilen");_jpeg.Margin=new Thickness(0,12,0,0);root.Children.Add(_jpeg);
        _privacy.Content=UiLanguage.T("Metadaten entfernen (inkl. GPS und Tags)");_privacy.Margin=new Thickness(0,8,0,0);root.Children.Add(_privacy);
        _jpeg.Unchecked+=(_,_)=>{_size.SelectedIndex=0;_privacy.IsChecked=false;_size.IsEnabled=false;_privacy.IsEnabled=false;};
        _jpeg.Checked+=(_,_)=>{_size.IsEnabled=true;_privacy.IsEnabled=true;};
        root.Children.Add(new TextBlock{Text=UiLanguage.T("Im Explorer können die vorbereiteten Dateien über das Windows-Teilen-Menü versendet werden. Alternativ in die Zielanwendung einfügen."),TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,12,0,12)});
        var footer=new WrapPanel{HorizontalAlignment=HorizontalAlignment.Right};
        void Button(string text,Action action,bool cancel=false)
        {
            var b=new Button{Content=UiLanguage.T(text),Margin=new Thickness(3),Padding=new Thickness(9,4,9,4),IsCancel=cancel};
            b.Click+=(_,_)=>action();footer.Children.Add(b);
        }
        Button("Abbrechen",()=>DialogResult=false,true);
        Button("Zwischenablage",()=>{ClipboardOnly=true;DialogResult=true;});
        Button("Im Explorer teilen",()=>DialogResult=true);
        root.Children.Add(footer);
    }
}

// The shell adapter uses the documented Explorer selection API, not an
// undocumented or application-specific share verb. No SDK package required.
internal sealed class WindowsPhotoShareTarget(bool clipboardOnly):IPhotoShareTarget
{
    [DllImport("shell32.dll",CharSet=CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name,IntPtr bind,out IntPtr pidl,uint sfgaoIn,out uint sfgaoOut);
    [DllImport("shell32.dll")]
    private static extern IntPtr ILFindLastID(IntPtr pidl);
    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(IntPtr folder,uint count,[MarshalAs(UnmanagedType.LPArray,SizeParamIndex=1)] IntPtr[] items,uint flags);
    public void Share(string directory,IReadOnlyList<string> files)
    {
        var list=new StringCollection();list.AddRange(files.ToArray());
        Clipboard.SetFileDropList(list);
        if(clipboardOnly)return;
        var full=new List<IntPtr>();
        IntPtr folder=IntPtr.Zero;
        try
        {
            Marshal.ThrowExceptionForHR(SHParseDisplayName(directory,IntPtr.Zero,out folder,0,out _));
            foreach(var path in files)
            {
                Marshal.ThrowExceptionForHR(SHParseDisplayName(path,IntPtr.Zero,out var pidl,0,out _));
                full.Add(pidl);
            }
            Marshal.ThrowExceptionForHR(SHOpenFolderAndSelectItems(folder,(uint)full.Count,full.Select(ILFindLastID).ToArray(),0));
        }
        finally
        {
            foreach(var item in full)Marshal.FreeCoTaskMem(item);
            if(folder!=IntPtr.Zero)Marshal.FreeCoTaskMem(folder);
        }
    }
}
