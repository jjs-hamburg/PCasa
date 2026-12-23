using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;

namespace PCasa.App.Services;

// A drag from the Windows Shell may contain a CIDA (relative PIDLs) or a
// virtual shortcut rather than CF_HDROP. Only real EXE paths or LNK metadata
// can become an external program; no Shell object is executed.
internal static class ExternalProgramShellDrop
{
    internal const string ShellIdList = "Shell IDList Array";
    private const string Descriptor = "FileGroupDescriptorW";
    private const string AnsiDescriptor = "FileGroupDescriptor";
    private const string Contents = "FileContents";
    private const int Limit = 1024 * 1024;

    private static bool HasFormat(IDataObject data,string name,int index=-1)
    {
        if (data.GetDataPresent(name,false)) return true;
        if (data is not System.Runtime.InteropServices.ComTypes.IDataObject native) return false;
        try
        {
            var format = NativeFormat(name,index);
            return native.QueryGetData(ref format)==0;
        }
        catch (COMException) { return false; }
    }

    private static System.Runtime.InteropServices.ComTypes.FORMATETC NativeFormat(string name,int index)
        => new()
        {
            cfFormat=unchecked((short)DataFormats.GetDataFormat(name).Id),
            dwAspect=System.Runtime.InteropServices.ComTypes.DVASPECT.DVASPECT_CONTENT,
            lindex=index,
            tymed=System.Runtime.InteropServices.ComTypes.TYMED.TYMED_ISTREAM |
                  System.Runtime.InteropServices.ComTypes.TYMED.TYMED_HGLOBAL
        };

    internal static bool HasShellData(IDataObject data) =>
        HasFormat(data,ShellIdList) ||
        ((HasFormat(data,Descriptor) || HasFormat(data,AnsiDescriptor)) &&
            HasFormat(data,Contents,0)) ||
        HasFormat(data,"FileNameW") || HasFormat(data,"UniformResourceLocatorW");

    internal sealed record Payload(byte[]? IdList, byte[]? Shortcut)
    {
        public string? Target { get; init; }
    }

    private static byte[]? ReadFormat(IDataObject data,string name,int index=-1)
    {
        try
        {
            var managed=ReadBytes(data.GetData(name,false));
            if(managed is not null)return managed;
        }
        catch(Exception ex) when (ex is COMException or InvalidOperationException or NotSupportedException or ArgumentException) { }
        return ReadNativeBytes(data,name,index);
    }

    private static string? ReadTarget(IDataObject data,string name)
    {
        try
        {
            var value=data.GetData(name,false);
            if(value is string text)return text.TrimEnd('\0');
            if(value is string[] {Length:1} paths)return paths[0];
        }
        catch(Exception ex) when (ex is COMException or InvalidOperationException or NotSupportedException or ArgumentException) { }
        var bytes=ReadFormat(data,name);
        return bytes is {Length:>0} ? Encoding.Unicode.GetString(bytes).TrimEnd('\0') : null;
    }

    internal static Payload Capture(IDataObject data)
    {
        var ids = HasFormat(data,ShellIdList) ? ReadFormat(data,ShellIdList) : null;
        byte[]? link = null;
        foreach(var (format,unicode) in new[]{(Descriptor,true),(AnsiDescriptor,false)})
        {
            if(!HasFormat(data,format))continue;
            var descriptor=ReadFormat(data,format);
            if(descriptor is null || descriptor.Length<4)continue;
            if(BitConverter.ToUInt32(descriptor,0)!=1)return new(null,null);
            int length=unicode?520:260;
            if(descriptor.Length<76+length)continue;
            var name=(unicode?Encoding.Unicode:Encoding.Default).GetString(descriptor,76,length).Split('\0')[0];
            if(string.Equals(Path.GetExtension(name),".lnk",StringComparison.OrdinalIgnoreCase))
                link=ReadNativeBytes(data,Contents,0)??ReadFormat(data,Contents,0);
            if(link is not null)break;
        }
        // Only a typed path or a canonical AppsFolder identity is accepted.
        // Do not execute arbitrary text or a dropped web URL.
        var target=HasFormat(data,"FileNameW")?ReadTarget(data,"FileNameW"):null;
        if(target is null && HasFormat(data,"UniformResourceLocatorW"))
        {
            var url=ReadTarget(data,"UniformResourceLocatorW");
            if(url?.StartsWith(PackagedExternalProgram.Prefix,StringComparison.OrdinalIgnoreCase)==true)
                target=PackagedExternalProgram.Normalize(url);
        }
        return new(ids,link){Target=target};
    }

    private static byte[]? ReadBytes(object? value)
    {
        if (value is byte[] bytes) return bytes.Length <= Limit ? bytes : null;
        if (value is not Stream stream) return null;
        if (stream.CanSeek) stream.Position = 0;
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (buffer.Length + read > Limit) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static byte[]? ReadNativeBytes(IDataObject data,string name,int index)
    {
        // WPF's GetData uses lindex -1. FileContents is indexed by the
        // descriptor, so request item zero through the native IDataObject.
        if (data is System.Runtime.InteropServices.ComTypes.IDataObject native)
        {
            var format=NativeFormat(name,index);
            try
            {
                native.GetData(ref format, out var medium);
                try
                {
                    if (medium.tymed == System.Runtime.InteropServices.ComTypes.TYMED.TYMED_HGLOBAL)
                    {
                        var size = GlobalSize(medium.unionmember).ToUInt64();
                        if (size == 0 || size > Limit) return null;
                        var pointer = GlobalLock(medium.unionmember);
                        if (pointer == IntPtr.Zero) return null;
                        try
                        {
                            var result = new byte[(int)size];
                            Marshal.Copy(pointer, result, 0, result.Length);
                            return result;
                        }
                        finally { GlobalUnlock(medium.unionmember); }
                    }
                    if (medium.tymed == System.Runtime.InteropServices.ComTypes.TYMED.TYMED_ISTREAM)
                    {
                        var stream = (System.Runtime.InteropServices.ComTypes.IStream)
                            Marshal.GetObjectForIUnknown(medium.unionmember);
                        var readPtr = Marshal.AllocHGlobal(sizeof(int));
                        try
                        {
                            using var output = new MemoryStream();
                            var bytes = new byte[8192];
                            while (true)
                            {
                                Marshal.WriteInt32(readPtr, 0);
                                stream.Read(bytes, bytes.Length, readPtr);
                                int count = Marshal.ReadInt32(readPtr);
                                if (count < 0 || count > bytes.Length || output.Length + count > Limit) return null;
                                if (count == 0) return output.ToArray();
                                output.Write(bytes, 0, count);
                            }
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(readPtr);
                            Marshal.ReleaseComObject(stream);
                        }
                    }
                }
                finally { ReleaseStgMedium(ref medium); }
            }
            catch (COMException) { /* A managed stream may still be available. */ }
        }
        return null;
    }

    internal static string? Resolve(Payload payload, Func<string, string?> resolveFile)
    {
        if (payload.IdList is { } ids)
        {
            var path = ResolveIdList(ids);
            if (path is not null && resolveFile(path) is { } executable) return executable;
        }
        if (payload.Target is { } target && resolveFile(target) is { } resolved) return resolved;
        if (payload.Shortcut is not { Length: > 0 } bytes) return null;
        var directory = Path.Combine(Path.GetTempPath(), "PCasa-program-drop-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            var file = Path.Combine(directory, "program.lnk");
            File.WriteAllBytes(file, bytes);
            return resolveFile(file);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    internal static string? ResolveIdList(byte[] bytes)
    {
        // CIDA: cidl, parent offset, child offset, then terminated ITEMIDLISTs.
        if (bytes.Length is < 16 or > Limit || BitConverter.ToUInt32(bytes, 0) != 1)
            return null;
        var parent = BitConverter.ToInt32(bytes, 4);
        var child = BitConverter.ToInt32(bytes, 8);
        if (!ValidIdList(bytes, parent) || !ValidIdList(bytes, child)) return null;
        var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var basePtr = pin.AddrOfPinnedObject();
            var absolute = ILCombine(IntPtr.Add(basePtr, parent), IntPtr.Add(basePtr, child));
            if (absolute == IntPtr.Zero) return null;
            try
            {
                // For an AppsFolder child the combined native PIDL carries
                // the same typed application identity as a saved shortcut.
                int size=checked((int)ILGetSize(absolute));
                if(size>0&&size<=Limit)
                {
                    var serialized=new byte[size];
                    Marshal.Copy(absolute,serialized,0,size);
                    if(PackagedExternalProgram.ReadAppsFolderIdList(serialized) is { } packaged)return packaged;
                }
                var path = new StringBuilder(32768);
                if (SHGetPathFromIDListEx(absolute, path, (uint)path.Capacity, 0))
                    return path.ToString();
                // Virtual Start/AppsFolder links may have a real executable
                // recorded as System.Link.TargetParsingPath instead.
                var iid = typeof(IPropertyStore).GUID;
                if (SHGetPropertyStoreFromIDList(absolute, 0, ref iid, out var store) < 0 || store is null)
                    return null;
                try
                {
                    var key = new PropertyKey { Format = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = 5 };
                    var hr = store.GetValue(ref key,out var value);
                    try
                    {
                        if(hr>=0&&value.Type==31&&PackagedExternalProgram.Normalize(Marshal.PtrToStringUni(value.Pointer)) is { } app)
                            return app;
                    }
                    finally { PropVariantClear(ref value); }
                    key=new PropertyKey{Format=new Guid("B9B4B3FC-2B51-4A42-B5D8-324146AFCF25"),Id=2};
                    hr=store.GetValue(ref key,out value);
                    try { if(hr>=0&&value.Type==31&&Marshal.PtrToStringUni(value.Pointer) is { } target)return PackagedExternalProgram.Normalize(target)??target; }
                    finally { PropVariantClear(ref value); }
                    return null;
                }
                finally { Marshal.ReleaseComObject(store); }
            }
            finally { ILFree(absolute); }
        }
        finally { pin.Free(); }
    }

    internal static string? ReadShortcutAppIdentity(object link)
    {
        if(link is not IPropertyStore store)return null;
        var key=new PropertyKey{Format=new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"),Id=5};
        var hr=store.GetValue(ref key,out var value);
        try { return hr>=0&&value.Type==31?PackagedExternalProgram.Normalize(Marshal.PtrToStringUni(value.Pointer)):null; }
        finally { PropVariantClear(ref value); }
    }

    private static bool ValidIdList(byte[] bytes, int offset)
    {
        if (offset < 12 || offset > bytes.Length - 2) return false;
        while (offset <= bytes.Length - 2)
        {
            int length = BitConverter.ToUInt16(bytes, offset);
            if (length == 0) return true;
            if (length < 2 || length > bytes.Length - offset) return false;
            offset += length;
        }
        return false;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey { public Guid Format; public uint Id; }
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
    }
    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }
    [DllImport("shell32.dll")] private static extern IntPtr ILCombine(IntPtr parent, IntPtr child);
    [DllImport("shell32.dll")] private static extern uint ILGetSize(IntPtr pidl);
    [DllImport("shell32.dll")] private static extern void ILFree(IntPtr pidl);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHGetPathFromIDListEx(IntPtr pidl, StringBuilder path, uint length, uint options);
    [DllImport("shell32.dll")] private static extern int SHGetPropertyStoreFromIDList(IntPtr pidl,
        uint flags, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? store);
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);
    [DllImport("ole32.dll")] private static extern void ReleaseStgMedium(ref System.Runtime.InteropServices.ComTypes.STGMEDIUM medium);
    [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr memory);
}


