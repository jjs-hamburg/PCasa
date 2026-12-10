using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using PCasa.App.Data;

namespace PCasa.App;

public partial class MainWindow
{
    private HwndSource? _gpsClipboardSource;
    [DllImport("user32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    private void InitializeGpsClipboard()
    {
        SourceInitialized+=(_,_)=>{
            _gpsClipboardSource=HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            if(_gpsClipboardSource is { } source)
            {
                source.AddHook(GpsClipboardMessage);
                AddClipboardFormatListener(source.Handle);
            }
            RefreshGpsPasteState();
        };
        Activated+=(_,_)=>RefreshGpsPasteState();
        Closed+=(_,_)=>{
            if(_gpsClipboardSource is {IsDisposed:false} source)
            {
                RemoveClipboardFormatListener(source.Handle);
                source.RemoveHook(GpsClipboardMessage);
            }
            _gpsClipboardSource=null;
        };
    }

    private IntPtr GpsClipboardMessage(IntPtr hwnd,int message,IntPtr wParam,IntPtr lParam,ref bool handled)
    {
        if(message==0x031D&&!_shutdownStarted)
            _=Dispatcher.BeginInvoke(new Action(RefreshGpsPasteState));
        return IntPtr.Zero;
    }

    internal static bool TryParseGpsClipboard(string value,out (double Lat,double Lon) point)
    {
        point=default;
        if(string.IsNullOrWhiteSpace(value)||value.Length>200)return false;
        // Accept decimal degrees copied from Maps or PCasa. A comma inside
        // a decimal number is accepted only with an unambiguous separator.
        const string n=@"[+-]?\d{1,3}(?:[.,]\d+)?";
        var match=Regex.Match(value.Trim(),@"^("+n+@")\s*°?\s*(?:;\s*|,\s+|°\s+|\s+)("+n+@")\s*°?$",RegexOptions.CultureInvariant);
        if(!match.Success)
            match=Regex.Match(value.Trim(),@"^([+-]?\d{1,3}(?:\.\d+)?)\s*,\s*([+-]?\d{1,3}(?:\.\d+)?)$",RegexOptions.CultureInvariant);
        if(!match.Success||
           !double.TryParse(match.Groups[1].Value.Replace(',','.'),NumberStyles.Float,CultureInfo.InvariantCulture,out double lat)||
           !double.TryParse(match.Groups[2].Value.Replace(',','.'),NumberStyles.Float,CultureInfo.InvariantCulture,out double lon)||
           !double.IsFinite(lat)||!double.IsFinite(lon)||lat is <-90 or >90||lon is <-180 or >180)return false;
        point=(lat,lon);return true;
    }

    private bool ReadGpsClipboard(out (double Lat,double Lon) point)
    {
        point=default;
        try{return Clipboard.ContainsText()&&TryParseGpsClipboard(Clipboard.GetText(),out point);}
        catch(ExternalException){return false;}
    }

    private void RefreshGpsPasteState()
    {
        if(GpsReplaceButton is not null)
            GpsReplaceButton.IsEnabled=_sidebarMode=="GPS"&&_selectedImageIds.Count>0&&
                (_gpsDraft.HasValue||ReadGpsClipboard(out _));
    }

    private void GpsPaste_Click(object sender,RoutedEventArgs e)
    {
        if(_sidebarMode!="GPS"||_selectedImageIds.Count==0)
        {RefreshGpsPasteState();return;}
        // An explicitly picked map target wins over the clipboard. Both
        // coordinate sources use the very same durable replace operation.
        if(_gpsDraft is { } draft)
            _=CommitGpsEditAsync(GpsMetadataRepository.EditMode.Replace,draft);
        else if(ReadGpsClipboard(out var point))
            _=CommitGpsEditAsync(GpsMetadataRepository.EditMode.Replace,point,showPastedTarget:true);
        else RefreshGpsPasteState();
    }
}
