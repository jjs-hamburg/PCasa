using System.Windows;
using System.Windows.Media;

internal static class ProgressPlacementContract
{
    private static Point Screen(Window owner, FrameworkElement element, Point point)
        => (PresentationSource.FromVisual(owner)?.CompositionTarget?.TransformFromDevice
            ?? Matrix.Identity).Transform(element.PointToScreen(point));

    public static double ExpectedLeft(Window owner, Window progress)
    {
        var workspace = (FrameworkElement)owner.FindName("BrowseWorkspaceGrid");
        var left = Screen(owner, workspace, new Point()).X;
        var right = Screen(owner, workspace, new Point(workspace.ActualWidth, 0)).X - 12;
        if (owner.FindName("InfoSidebarPanel") is not FrameworkElement { IsVisible: true } &&
            owner.FindName("PicasaGalleryScrollBar") is FrameworkElement
                { IsVisible: true, ActualWidth: > 0 } bar)
            right = Math.Min(right, Screen(owner, bar, new Point()).X - 4);
        return Math.Max(left, right - progress.ActualWidth);
    }

    public static void Check(Window owner, Window progress)
    {
        var expected = ExpectedLeft(owner, progress);
        if (Math.Abs(progress.Left - expected) > 3)
            throw new Exception($"Progress anchor missed the workspace edge: expected={expected:F1}; actual={progress.Left:F1}.");
        var workspace = (FrameworkElement)owner.FindName("BrowseWorkspaceGrid");
        var top = Screen(owner, workspace, new Point()).Y;
        var bottom = Screen(owner, workspace, new Point(0, workspace.ActualHeight)).Y;
        if (progress.Top < top - 1 || progress.Top + progress.ActualHeight > bottom + 1)
            throw new Exception("Progress escaped the workspace vertically.");
    }
}
