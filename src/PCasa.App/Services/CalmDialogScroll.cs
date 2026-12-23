using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace PCasa.App.Services;

// These long path lists scroll in pixels, independently of WPF's logical
// three-items-per-wheel-event default. Fine touchpad deltas are proportional.
internal static class CalmDialogScroll
{
    internal const double PixelsPerNotch = 32;
    internal static void Attach(FrameworkElement element)
    {
        ScrollViewer.SetCanContentScroll(element,false);
        ScrollViewer? viewer = null;
        double? requested = null;
        ScrollViewer? Find(DependencyObject node)
        {
            if (node is ScrollViewer scroll) return scroll;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                if (Find(VisualTreeHelper.GetChild(node,i)) is { } child) return child;
            return null;
        }
        element.PreviewMouseWheel += (_, e) =>
        {
            var current = Find(element);
            if (current is null) return;
            if (!ReferenceEquals(current,viewer))
            {
                viewer = current;
                requested = null;
                viewer.CanContentScroll = false;
                viewer.ScrollChanged += (_, _) => requested = null;
            }
            // Several high-resolution events can arrive before arrange.
            requested = Math.Clamp((requested ?? viewer.VerticalOffset) -
                e.Delta * PixelsPerNotch / 120d,0,viewer.ScrollableHeight);
            viewer.ScrollToVerticalOffset(requested.Value);
            e.Handled = true;
        };
    }
}
