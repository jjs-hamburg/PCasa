using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Win32.SafeHandles;

namespace PCasa.App.Services;

// Presentation only. Never change OLE's negotiated drop effect or force
// materialization of deferred shell data. Native SetCursor works even when
// the mouse is over Explorer and has no WPF mouse input provider.
internal static class VirtualFolderDragFeedback
{
    private static readonly Lazy<NativeCursor?> Copy=new(()=>Load("copy"));
    private static readonly Lazy<NativeCursor?> Move=new(()=>Load("move"));
    private static readonly Lazy<NativeCursor?> None=new(()=>Load("none"));

    private sealed class NativeCursor : SafeHandleZeroOrMinusOneIsInvalid
    {
        public NativeCursor(IntPtr cursor):base(true)=>SetHandle(cursor);
        protected override bool ReleaseHandle()=>DestroyCursor(handle);
    }

    private static NativeCursor? Load(string name)
    {
        try{return LoadRequired(name);}
        catch(Exception ex){PCasaDiagnostics.Write("VirtualFolder.DragCursor",ex);return null;}
    }

    private static NativeCursor LoadRequired(string name)
    {
        var uri=new Uri($"pack://application:,,,/PCasa.App;component/Assets/VirtualFolderDrag-{name}.cur",UriKind.Absolute);
        var resource=Application.GetResourceStream(uri)
            ??throw new IOException($"Missing folder drag cursor resource: {uri}");
        // Windows expects a cursor file; the lifetime of the loaded cursor
        // does not depend on the temporary file. No user files are accessed.
        var file=Path.Combine(Path.GetTempPath(),"pcasa-cursor-"+Guid.NewGuid().ToString("N")+".cur");
        try
        {
            using(var stream=resource.Stream)
            using(var destination=File.Create(file))stream.CopyTo(destination);
            var handle=LoadCursorFromFile(file);
            if(handle==IntPtr.Zero)throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            return new NativeCursor(handle);
        }
        finally{File.Delete(file);}
    }

    internal static string CursorKind(DragDropEffects effects,bool shellFolderTarget)=>
        (effects&DragDropEffects.Move)!=0?"move":
        (effects&DragDropEffects.Copy)!=0||shellFolderTarget?"copy":"none";

    // Explorer can report None provisionally while the deferred shell
    // folder is being negotiated. Only change the cursor over a Shell
    // folder view (including Desktop), never the OLE drop effect.
    private static bool IsShellFolderTarget()
    {
        if(!GetCursorPos(out var point))return false;
        for(var window=WindowFromPoint(point);window!=IntPtr.Zero;window=GetParent(window))
        {
            var name=new System.Text.StringBuilder(256);
            if(GetClassName(window,name,name.Capacity)>0&&name.ToString()=="SHELLDLL_DefView")
                return true;
        }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X,Y; }
    [DllImport("user32.dll")]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint point);
    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr window);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window,System.Text.StringBuilder name,int count);

    internal static void Show(object sender,GiveFeedbackEventArgs e)
    {
        var cursor=CursorKind(e.Effects,(e.Effects&(DragDropEffects.Copy|DragDropEffects.Move))==0&&IsShellFolderTarget()) switch {"move"=>Move.Value,"copy"=>Copy.Value,_=>None.Value};
        e.UseDefaultCursors=cursor is null||cursor.IsInvalid;
        if(!e.UseDefaultCursors)SetCursor(cursor!.DangerousGetHandle());
        e.Handled=true;
    }

    [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true,EntryPoint="LoadCursorFromFileW")]
    private static extern IntPtr LoadCursorFromFile(string file);
    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr cursor);
    [DllImport("user32.dll")]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyCursor(IntPtr cursor);
}
