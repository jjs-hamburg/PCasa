using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace PCasa.App;

// One window-level policy. Keep WPF's native Return/Escape dispatch;
// never simulate clicks or select an arbitrary destructive action.
internal static class DialogInteraction
{
    private static readonly ConditionalWeakTable<Window,object> Attached=new();

    internal static void WindowLoaded(object sender,RoutedEventArgs args)
    {
        if(sender is not Window dialog||!ReferenceEquals(args.OriginalSource,dialog)||
            Attached.TryGetValue(dialog,out _))return;
        Attached.Add(dialog,new object());

        bool modal=ComponentDispatcher.IsThreadModal;
        var owner=dialog.Owner;
        // ShowDialog can establish a native owner even when a caller forgot
        // Window.Owner. Resolve only another PCasa window, never an external
        // foreground process, and do not change ownership after showing.
        if(owner is null&&modal&&Application.Current is { } app)
        {
            var ownerHandle=GetWindow(new WindowInteropHelper(dialog).Handle,4); // GW_OWNER
            if(ownerHandle!=IntPtr.Zero)
                owner=app.Windows.OfType<Window>().FirstOrDefault(w=>
                    !ReferenceEquals(w,dialog)&&new WindowInteropHelper(w).Handle==ownerHandle);
        }
        if(modal)EnsureSafeDefault(dialog);
        if(owner is null||ReferenceEquals(owner,dialog))return;

        bool restore=false;
        dialog.Closing+=(_,_) =>
        {
            // Closing a background window must not bring PCasa over another
            // application. Capture activation BEFORE WPF destroys the HWND.
            var handle=new WindowInteropHelper(dialog).Handle;
            var foreground=GetForegroundWindow();
            restore=handle!=IntPtr.Zero&&(foreground==handle||
                (foreground==IntPtr.Zero&&dialog.IsActive));
        };
        dialog.Closed+=(_,_) =>
        {
            if(!restore||owner.Dispatcher.HasShutdownStarted)return;
            _=owner.Dispatcher.BeginInvoke(new Action(()=>
            {
                if(owner.Dispatcher.HasShutdownStarted||!owner.IsVisible||
                    !owner.IsEnabled||owner.WindowState==WindowState.Minimized)return;
                // WPF normally restores activation itself. If another PCasa
                // window already received it, respect that newer decision.
                if(owner.IsActive||
                    Application.Current?.Windows.OfType<Window>().Any(w=>
                        !ReferenceEquals(w,owner)&&w.IsVisible&&w.IsActive)==true)return;
                owner.Activate();
            }),DispatcherPriority.Normal);
        };
    }

    internal static void EnsureSafeDefault(Window dialog)
    {
        var buttons=Buttons(dialog).Where(b=>b.Visibility==Visibility.Visible).ToArray();
        if(buttons.Any(b=>b.IsDefault))return;
        // A sole explicit cancel/close button is a safe fallback. A chooser
        // with no default must not launch its first item merely on Return.
        var cancel=buttons.Where(b=>b.IsCancel).ToArray();
        if(cancel.Length==1)cancel[0].IsDefault=true;
    }

    private static IEnumerable<Button> Buttons(DependencyObject node)
    {
        if(node is Button button){yield return button;yield break;}
        foreach(var child in LogicalTreeHelper.GetChildren(node))
            if(child is FrameworkElement element)
                foreach(var descendant in Buttons(element))yield return descendant;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window,uint command);
}
