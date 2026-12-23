using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace PCasa.App.Services;

// A stable application identity is stored in the existing program target
// field, tagged with the Shell AppsFolder prefix. No versioned WindowsApps
// directory, temporary shortcut, or executable search is persisted.
internal static class PackagedExternalProgram
{
    internal const string Prefix = @"shell:AppsFolder\";
    private static readonly Regex AppIdPattern=new(@"\A[A-Za-z0-9][A-Za-z0-9.-]{0,49}_[A-Za-z0-9]{13}![A-Za-z0-9][A-Za-z0-9.-]{0,63}\z",
        RegexOptions.CultureInvariant);
    private static readonly byte[] AppsFolderId=new Guid("4234d49b-0245-4df3-b780-3893943456e1").ToByteArray();
    private static readonly byte[] AppModelStore=new Guid("9f4c2855-9f79-4b39-a8d0-e1d42de1d5f3").ToByteArray();

    internal static string? Normalize(string? value)
    {
        if(string.IsNullOrEmpty(value))return null;
        if(value.StartsWith(Prefix,StringComparison.OrdinalIgnoreCase))value=value[Prefix.Length..];
        const string parsing=@"::{4234d49b-0245-4df3-b780-3893943456e1}\";
        if(value.StartsWith(parsing,StringComparison.OrdinalIgnoreCase))value=value[parsing.Length..];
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
