using System.Windows;
using System.Windows.Media;

internal static class ProgressPlacementContract
{
    // Independent WPF measurement on the runner's desktop. The minimum
    // horizontal distance is measured against the actual gallery scrollbar.
    public static double ExpectedLeft(Window owner, Window progress)
    {
        var work = SystemParameters.WorkArea;
        var width = progress.ActualWidth;
        var maxLeft = Math.Max(work.Left, work.Right - width);
        var left = Math.Clamp(Math.Min(owner.Left + owner.ActualWidth, work.Right)
            - width - 12, work.Left, maxLeft);
        if (owner.FindName("PicasaGalleryScrollBar") is not FrameworkElement
            { IsVisible: true, ActualWidth: > 0 } bar)
            return left;
        var transform = PresentationSource.FromVisual(owner)?
            .CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var barLeft = transform.Transform(bar.PointToScreen(new Point(0, 0))).X;
        var barRight = transform.Transform(bar.PointToScreen(new Point(bar.ActualWidth, 0))).X;
        if (left + width <= barLeft - 4 || left >= barRight + 4)
            return left;
        if (barLeft - width - 4 >= work.Left)
            return barLeft - width - 4;
        if (barRight + 4 <= maxLeft)
            return barRight + 4;
        throw new Exception("Test desktop cannot fit a progress window beside the gallery scrollbar.");
    }

    public static void Check(Window owner, Window progress)
    {
        var expected = ExpectedLeft(owner, progress);
        if (Math.Abs(progress.Left - expected) > 3)
            throw new Exception($"Progress anchor covers the scrollbar or missed the owner: expected={expected:F1}; actual={progress.Left:F1}.");
        if (owner.FindName("PicasaGalleryScrollBar") is FrameworkElement
            { IsVisible: true, ActualWidth: > 0 } bar)
        {
            var transform = PresentationSource.FromVisual(owner)?
                .CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
            var left = transform.Transform(bar.PointToScreen(new Point(0, 0))).X;
            var right = transform.Transform(bar.PointToScreen(new Point(bar.ActualWidth, 0))).X;
            if (progress.Left + progress.ActualWidth > left + 0.5 &&
                progress.Left < right - 0.5)
                throw new Exception("Progress window obscures the gallery scrollbar.");
        }
    }
}
