using System.Windows;
using System.Windows.Input;

namespace PCasa.App.Services;

// Presentation only. In particular, the cursor must never change the
// negotiated OLE effect or force materialization of the shell data object.
internal static class VirtualFolderDragFeedback
{
    private static readonly Lazy<Cursor?> Copy=new(()=>Load("copy"));
    private static readonly Lazy<Cursor?> Move=new(()=>Load("move"));
    private static readonly Lazy<Cursor?> None=new(()=>Load("none"));

    private static Cursor? Load(string name)
    {
        try
        {
            return LoadRequired(name);
        }
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("VirtualFolder.DragCursor",ex);
            return null;
        }
    }

    // Resolve against the assembly that owns the resource, not the
    // entry executable (which can also be the WPF acceptance test host).
    private static Cursor LoadRequired(string name)
    {
        var uri=new Uri($"pack://application:,,,/PCasa.App;component/Assets/VirtualFolderDrag-{name}.cur",
            UriKind.Absolute);
        var resource=Application.GetResourceStream(uri)
            ?? throw new System.IO.IOException($"Missing folder drag cursor resource: {uri}");
        using var stream=resource.Stream;
        return new Cursor(stream);
    }

    internal static void Show(object sender,GiveFeedbackEventArgs e)
    {
        var cursor=(e.Effects&DragDropEffects.Move)!=0?Move.Value:
            (e.Effects&DragDropEffects.Copy)!=0?Copy.Value:None.Value;
        e.UseDefaultCursors=cursor is null;
        if(cursor is not null)Mouse.SetCursor(cursor);
        e.Handled=true;
    }
}
