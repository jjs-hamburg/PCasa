using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace PCasa.App.Services;

// A stable application identity is stored in the existing program target
// field, tagged with the Shell AppsFolder prefix. No versioned WindowsApps
// directory, temporary shortcut, or executable search is persisted.
internal static class PackagedExternalProgram
{
    internal const string Prefix = @"shell:AppsFolder\";
    private const string ParsingPrefix=@"::{4234d49b-0245-4df3-b780-3893943456e1}\";
    private static readonly Regex AppIdPattern=new(@"\A[A-Za-z0-9][A-Za-z0-9.-]{0,49}_[A-Za-z0-9]{13}![A-Za-z0-9][A-Za-z0-9.-]{0,63}\z",
        RegexOptions.CultureInvariant);
    private static readonly byte[] AppsFolderId=new Guid("4234d49b-0245-4df3-b780-3893943456e1").ToByteArray();
    private static readonly byte[] AppModelStore=new Guid("9f4c2855-9f79-4b39-a8d0-e1d42de1d5f3").ToByteArray();

    internal static string? Normalize(string? value)
    {
        if(string.IsNullOrEmpty(value))return null;
        if(value.StartsWith(Prefix,StringComparison.OrdinalIgnoreCase))value=value[Prefix.Length..];
        if(value.StartsWith(ParsingPrefix,StringComparison.OrdinalIgnoreCase))value=value[ParsingPrefix.Length..];
        return AppIdPattern.IsMatch(value)?Prefix+value:null;
    }

    // AppsFolder shortcuts contain a serialized property store inside the
    // target ITEMIDLIST. Read only the AppUserModel.ID property (PID 5,
    // VT_LPWSTR); never scan arbitrary strings for something executable.
    internal static string? ReadShortcut(string path)
    {
        if(new FileInfo(path).Length>1024*1024)return null;
        var bytes=File.ReadAllBytes(path);
        if(bytes.Length<78||BitConverter.ToUInt32(bytes,0)!=76||
            new Guid(bytes.AsSpan(4,16))!=new Guid("00021401-0000-0000-c000-000000000046")||
            (BitConverter.ToUInt32(bytes,20)&1)==0)return null;
        var size=BitConverter.ToUInt16(bytes,76);
        if(size<2||size>bytes.Length-78)return null;
        return ReadAppsFolderIdList(bytes.AsSpan(78,size));
    }

    internal static string? ReadAppsFolderIdList(ReadOnlySpan<byte> list)
    {
        if(list.Length<22||list.IndexOf(AppsFolderId)<0)return null;
        for(int item=0;item+2<=list.Length;)
        {
            int length=BitConverter.ToUInt16(list.Slice(item,2));
            if(length<2||length>list.Length-item)break;
            var data=list.Slice(item,length);
            for(int offset=4;offset+20<=data.Length;offset++)
            {
                if(!data.Slice(offset,4).SequenceEqual("1SPS"u8)||!data.Slice(offset+4,16).SequenceEqual(AppModelStore))continue;
                int storageSize=BitConverter.ToInt32(data.Slice(offset-4,4));
                if(storageSize<24||storageSize>data.Length-(offset-4))continue;
                int end=offset-4+storageSize;
                for(int prop=offset+20;prop+4<=end;)
                {
                    int propertySize=BitConverter.ToInt32(data.Slice(prop,4));
                    if(propertySize<13||propertySize>end-prop)break;
                    if(BitConverter.ToUInt32(data.Slice(prop+4,4))==5&&
                        BitConverter.ToUInt16(data.Slice(prop+9,2))==31&&propertySize>=17)
                    {
                        int chars=BitConverter.ToInt32(data.Slice(prop+13,4));
                        if(chars>1&&chars<=(propertySize-17)/2)
                        {
                            var value=Encoding.Unicode.GetString(data.Slice(prop+17,chars*2)).TrimEnd('\0');
                            return Normalize(value);
                        }
                    }
                    prop+=propertySize;
                }
            }
            item+=length;
        }
        return null;
    }

    // Resolve the installed application's Shell icon by stable identity.
    // The existing icon-cache worker calls this only on a cache miss. Shell
    // extensions may require STA; do not run them on the viewer dispatcher.
    internal static BitmapSource CaptureIcon(string target)
    {
        var normalized=Normalize(target)??throw new InvalidDataException("Invalid package application identity.");
        var parsingName=ParsingPrefix+normalized[Prefix.Length..];
        if(Thread.CurrentThread.GetApartmentState()==ApartmentState.STA)
            return CaptureShellIcon(parsingName);
        var completion=new TaskCompletionSource<BitmapSource>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker=new Thread(()=>
        {
            try{completion.SetResult(CaptureShellIcon(parsingName));}
            catch(Exception ex){completion.SetException(ex);}
        }){IsBackground=true};
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return completion.Task.GetAwaiter().GetResult();
    }

    private static BitmapSource CaptureShellIcon(string parsingName)
    {
        var iid=typeof(IShellItemImageFactory).GUID;
        Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(parsingName,IntPtr.Zero,ref iid,out var factory));
        try
        {
            IntPtr bitmap=IntPtr.Zero;
            try
            {
                const uint iconOnly=0x4; // SIIGBF_ICONONLY
                Marshal.ThrowExceptionForHR(factory.GetImage(new NativeSize{Width=32,Height=32},iconOnly,out bitmap));
                if(bitmap==IntPtr.Zero)throw new InvalidDataException("Shell returned no application icon.");
                var image=Imaging.CreateBitmapSourceFromHBitmap(bitmap,IntPtr.Zero,Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                image.Freeze();
                return image;
            }
            finally{if(bitmap!=IntPtr.Zero)DeleteObject(bitmap);}
        }
        finally{Marshal.FinalReleaseComObject(factory);}
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize { public int Width,Height; }

    [ComImport,Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(NativeSize size,uint flags,out IntPtr bitmap);
    }

    [DllImport("shell32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern int SHCreateItemFromParsingName(string path,IntPtr binding,ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory factory);

    [DllImport("gdi32.dll",ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr handle);

    // Packaged desktop applications receive their explicitly staged local
    // files as activation arguments. No shell command or link arguments
    // are executed, and the same existing edit/review lifecycle is used.
    internal static Process Launch(ProcessStartInfo start)
    {
        var target=Normalize(start.FileName)??throw new InvalidDataException("Invalid package application identity.");
        // Windows file names cannot contain quotes. Escape only the staged
        // file arguments; reject arbitrary command-line strings.
        var args=string.Join(" ",start.ArgumentList.Select(arg=>
            Path.IsPathFullyQualified(arg)&&!arg.Contains('"')&&!arg.EndsWith('\\')
                ?"\""+arg+"\"":throw new InvalidDataException("Invalid application input path.")));
        var type=Type.GetTypeFromCLSID(new Guid("45ba127d-10a8-46ea-8ab7-56ea9078943c"),true)!;
        var activation=Activator.CreateInstance(type)!;
        try
        {
            Marshal.ThrowExceptionForHR(((IActivationManager)activation).ActivateApplication(target[Prefix.Length..],args,0,out uint pid));
            return Process.GetProcessById(checked((int)pid));
        }
        finally{Marshal.FinalReleaseComObject(activation);}
    }

    [ComImport,Guid("2e941141-7f97-4756-ba1d-9decde894a3d"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivationManager
    {
        [PreserveSig] int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [MarshalAs(UnmanagedType.LPWStr)] string arguments,uint options,out uint processId);
    }
}
