using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PCasa.App.Services;

namespace PCasa.App.Controls;

/// <summary>
/// Picasa-style, rate-controlled gallery scrollbar. The central grip is a
/// velocity joystick, not a second scroll-position authority. All movement
/// goes through the existing ScrollViewer and its ScrollChanged pipeline.
/// No database, scheduler, gallery layout or thumbnail state is owned here.
/// </summary>
public sealed class PicasaGalleryScrollBar : UserControl
{
    private readonly Grid _track;
    private readonly Thumb _grip;
    private readonly DispatcherTimer _clock;
    private readonly TranslateTransform _gripOffset = new();
    private ScrollViewer? _viewer;
    private BrowseGallerySurface? _gallery;
    private bool _dragging;
    private double _dragDisplacement;
    private double _pageStart;
    private double _pageTarget;
    private double _pageElapsed;
    private bool _paging;
    private readonly GalleryWheelMotion _wheel = new();
    private double? _wheelTarget;
    private long _wheelTargetIssued;
    private long _lastTick;
    private const double AnimationSeconds = 0.27;
    // Fine control near center; full speed requires deliberate travel.
    private const double SpeedDeadZone = 9;
    private const double SpeedRange = 165;

    public PicasaGalleryScrollBar()
    {
        Width = 22;
        HorizontalAlignment = HorizontalAlignment.Right;
        SetResourceReference(BackgroundProperty, "PcasaPanelAltBrush");
        var surface = new Grid();
        surface.SetResourceReference(BackgroundProperty, "PcasaPanelAltBrush");
        surface.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        surface.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        surface.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        surface.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        surface.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Content = surface;
        // A narrow theme-aware separator makes the scrollbar read as its
        // own control, without introducing a heavy bright panel.
        var separator = new Border
        {
            Width = 1,
            HorizontalAlignment = HorizontalAlignment.Left,
            IsHitTestVisible = false
        };
        separator.SetResourceReference(Border.BackgroundProperty, "PcasaDividerBrush");
        Grid.SetRowSpan(separator, 5);
        System.Windows.Controls.Panel.SetZIndex(separator, 10);
        surface.Children.Add(separator);

        // Outside buttons page; inside buttons move by one short step.
        // All four buttons and their blue Picasa-style pictograms share
        // exactly the same dimensions, unlike the larger center joystick.
        AddArrow(surface, 0, "page-up", "Eine Seite nach oben", () => MovePages(-1));
        AddArrow(surface, 1, "line-up", "Eine Zeile nach oben", () => MoveLines(-1));

        _track = new Grid { MinHeight = 54, Cursor = Cursors.Hand };
        _track.SetResourceReference(BackgroundProperty, "PcasaPanelBrush");
        Grid.SetRow(_track, 2);
        surface.Children.Add(_track);
        _track.MouseLeftButtonDown += Track_MouseLeftButtonDown;

        _grip = new Thumb
        {
            Height = 86,
            Margin = new Thickness(1, 0, 1, 0),
            RenderTransform = _gripOffset,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Cursor = Cursors.SizeNS,
        };
        _grip.SetBinding(FrameworkElement.ToolTipProperty,
            UiLanguage.BindingFor("Ziehen: Scrollgeschwindigkeit steuern"));
        var gripTemplate = new ControlTemplate(typeof(Thumb));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        border.SetResourceReference(Border.BackgroundProperty, "PcasaSelectionBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "PcasaDividerBrush");
        border.SetResourceReference(UIElement.EffectProperty, "PcasaButtonShadow");
        // Large center control has Picasa's opposed blue arrows, not
        // a conventional scrollbar position thumb / three-line glyph.
        var symbols = new FrameworkElementFactory(typeof(Grid));
        var depth = new FrameworkElementFactory(typeof(Border));
        depth.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
        depth.SetValue(UIElement.IsHitTestVisibleProperty, false);
        depth.SetResourceReference(Border.BackgroundProperty, "PcasaButtonDepthBrush");
        border.AppendChild(depth);
        symbols.SetValue(FrameworkElement.MarginProperty,new Thickness(1));
        var up = new FrameworkElementFactory(typeof(System.Windows.Shapes.Path));
        up.SetValue(System.Windows.Shapes.Path.DataProperty,
            Geometry.Parse("M 6,0 L 0,9 H 12 Z"));
        up.SetValue(System.Windows.Shapes.Path.StretchProperty, Stretch.Uniform);
        up.SetValue(FrameworkElement.WidthProperty, 12d);
        up.SetValue(FrameworkElement.HeightProperty, 9d);
        up.SetValue(FrameworkElement.HorizontalAlignmentProperty,
            HorizontalAlignment.Center);
        up.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Top);
        up.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 12, 0, 0));
        up.SetValue(UIElement.OpacityProperty, 0.72d);
        up.SetResourceReference(System.Windows.Shapes.Path.FillProperty, "PcasaMutedTextBrush");
        symbols.AppendChild(up);
        var down = new FrameworkElementFactory(typeof(System.Windows.Shapes.Path));
        down.SetValue(System.Windows.Shapes.Path.DataProperty,
            Geometry.Parse("M 0,0 H 12 L 6,9 Z"));
        down.SetValue(System.Windows.Shapes.Path.StretchProperty, Stretch.Uniform);
        down.SetValue(FrameworkElement.WidthProperty, 12d);
        down.SetValue(FrameworkElement.HeightProperty, 9d);
        down.SetValue(FrameworkElement.HorizontalAlignmentProperty,
            HorizontalAlignment.Center);
        down.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Bottom);
        down.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 0, 12));
        down.SetValue(UIElement.OpacityProperty, 0.72d);
        down.SetResourceReference(System.Windows.Shapes.Path.FillProperty, "PcasaMutedTextBrush");
        symbols.AppendChild(down);
        var gripRoot=new FrameworkElementFactory(typeof(Grid));
        gripRoot.AppendChild(border);
        gripRoot.AppendChild(symbols);
        gripTemplate.VisualTree = gripRoot;
        _grip.Template = gripTemplate;
        _grip.DragStarted += Grip_DragStarted;
        _grip.DragDelta += Grip_DragDelta;
        _grip.DragCompleted += Grip_DragCompleted;
        _track.Children.Add(_grip);

        AddArrow(surface, 3, "line-down", "Eine Zeile nach unten", () => MoveLines(1));
        AddArrow(surface, 4, "page-down", "Eine Seite nach unten", () => MovePages(1));

        _clock = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _clock.Tick += Clock_Tick;
        Unloaded += (_, _) => StopMotion();
    }

    private static void AddArrow(Grid parent, int row, string symbol,
        string tooltip, Action action)
    {
        // Same smaller 12x12 icon box and visual weight on all four buttons.
        // A page symbol has an end-stop bar; a line symbol only a chevron.
        var shape = symbol switch
        {
            "page-up" => "M 8,4 L 2,11 H 14 Z M 2,1 H 14 V 2.8 H 2 Z",
            "line-up" => "M 8,3 L 2,11 H 14 Z",
            "line-down" => "M 2,5 H 14 L 8,13 Z",
            "page-down" => "M 2,5 H 14 L 8,12 Z M 2,13.2 H 14 V 15 H 2 Z",
            _ => throw new ArgumentOutOfRangeException(nameof(symbol))
        };
        var icon = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(shape),
            Stretch = Stretch.Uniform,
            Width = 12,
            Height = 12,
            Opacity = 0.68,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        icon.SetResourceReference(System.Windows.Shapes.Path.FillProperty,
            "PcasaMutedTextBrush");
        var arrow = new RepeatButton
        {
            Height = 23,
            Margin = new Thickness(1),
            Padding = new Thickness(0),
            Content = icon,
            Delay = 360,
            Interval = 95,
            Focusable = false
        };
        arrow.SetBinding(FrameworkElement.ToolTipProperty,
            UiLanguage.BindingFor(tooltip));
        arrow.SetResourceReference(BackgroundProperty, "PcasaPanelAltBrush");
        arrow.SetResourceReference(StyleProperty, "PcasaGalleryArrowStyle");
        arrow.Click += (_, _) => action();
        Grid.SetRow(arrow, row);
        parent.Children.Add(arrow);
    }

    // Notify the owner before issuing a real user scroll, not after WPF's
    // asynchronous ScrollChanged. A pending layout anchor must not undo it.
    public event Action? UserScrollStarting;

    public void Attach(ScrollViewer scrollViewer, BrowseGallerySurface gallery)
    {
        _viewer = scrollViewer;
        _gallery = gallery;
    }

    public void StopMotion()
    {
        _paging = false;
        _dragging = false;
        _dragDisplacement = 0;
        _gripOffset.Y = 0;
        StopWheelMotion();
    }

    public void StopWheelMotion()
    {
        _wheel.Stop();
        _wheelTarget = null;
        if (!_paging && !_dragging) _clock.Stop();
    }

    // Wheel, page buttons and grip share one clock and one ScrollViewer.
    // The disabled option retains the previous exact 96px/notch behaviour.
    public void ScrollWheel(int delta, bool enabled)
    {
        if (_viewer is null || delta == 0) return;
        if (!enabled)
        {
            StopMotion();
            ScrollBy(-delta / 120d * GalleryWheelMotion.PixelsPerNotch);
            return;
        }
        if (_paging || _dragging) StopMotion();
        if (!TryScrollTarget(_viewer.VerticalOffset, _viewer.ScrollableHeight,
                -delta / 120d * GalleryWheelMotion.PixelsPerNotch, out _))
        {
            StopWheelMotion();
            return;
        }
        UserScrollStarting?.Invoke();
        var wasMoving = _wheel.IsMoving;
        _wheel.AddImpulse(delta, Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
        if (!wasMoving)
        {
            StartClock();
            AdvanceWheel(0.016); // immediate response even before the first timer tick
        }
    }

    public void ObserveScrollChanged(ScrollChangedEventArgs e)
    {
        if (!_wheel.IsMoving) return;
        if (e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0 ||
            (e.VerticalChange != 0 && (_wheelTarget is not double expected ||
                Math.Abs(e.VerticalOffset - expected) > 0.5)))
            StopWheelMotion(); // geometry or other navigation owns the offset
        else if (_wheelTarget is double target && Math.Abs(e.VerticalOffset - target) <= 0.5)
            _wheelTarget = null;
    }

    private void AdvanceWheel(double dt)
    {
        if (_viewer is null || !_viewer.IsVisible || !_viewer.IsHitTestVisible)
        {
            StopWheelMotion();
            return;
        }
        // Don't queue a second scroll while WPF is still applying the first.
        if (_wheelTarget is double pending && Math.Abs(_viewer.VerticalOffset - pending) > 0.5)
        {
            if (Stopwatch.GetElapsedTime(_wheelTargetIssued).TotalMilliseconds > 200)
                StopWheelMotion();
            return;
        }
        var target = _wheel.Advance(_viewer.VerticalOffset, _viewer.ScrollableHeight, dt);
        if (target != _viewer.VerticalOffset)
        {
            _wheelTarget = target;
            _wheelTargetIssued = Stopwatch.GetTimestamp();
            _viewer.ScrollToVerticalOffset(target);
        }
        if (!_wheel.IsMoving) StopWheelMotion();
    }

    private void MoveLines(int direction)
    {
        StopMotion();
        if (_viewer is null || _gallery is null) return;
        var target = direction > 0
            ? _gallery.GetNextImageRowCaptionOffset(
                _viewer.VerticalOffset, _viewer.ViewportHeight)
            : _gallery.GetAdjacentImageRowOffset(
                _viewer.VerticalOffset, direction);
        // At the last caption there can still be trailing layout space.
        // A downward arrow must reach the physical end in that case.
        if (direction > 0 && target <= _viewer.VerticalOffset)
            target = _viewer.ScrollableHeight;
        if (direction < 0 && target >= _viewer.VerticalOffset)
            target = 0;
        if (TryScrollTarget(_viewer.VerticalOffset, _viewer.ScrollableHeight,
                target - _viewer.VerticalOffset, out var offset))
        {
            UserScrollStarting?.Invoke();
            _viewer.ScrollToVerticalOffset(offset);
        }
    }

    private void MovePages(int direction)
    {
        if (_viewer is null) return;
        // Repeated page arrows use the same smooth motion as track clicks.
        StartPage(direction);
    }

    private void Track_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_viewer is null || e.OriginalSource is Thumb ||
            IsFromGrip(e.OriginalSource as DependencyObject))
            return;
        var location = e.GetPosition(_track).Y;
        var center = _track.ActualHeight / 2;
        if (Math.Abs(location - center) <= _grip.ActualHeight / 2) return;
        StartPage(location < center ? -1 : 1);
        e.Handled = true;
    }

    private bool IsFromGrip(DependencyObject? element)
    {
        while (element is not null)
        {
            if (ReferenceEquals(element, _grip)) return true;
            element = VisualTreeHelper.GetParent(element);
        }
        return false;
    }

    private void Grip_DragStarted(object sender, DragStartedEventArgs e)
    {
        StopMotion();
        _dragging = true;
        _dragDisplacement = 0;
        _gripOffset.Y = 0;
        StartClock();
    }

    private void Grip_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (!_dragging) return;
        // Thumb captures the mouse, so the grip really moves while held.
        // The travel range depends on the track, never on catalog position.
        // Clamping prevents the large grip covering the four arrow buttons.
        var maxTravel = Math.Max(0,
            (_track.ActualHeight - _grip.ActualHeight) / 2);
        _dragDisplacement = Math.Clamp(
            _dragDisplacement + e.VerticalChange, -maxTravel, maxTravel);
        _gripOffset.Y = _dragDisplacement;
    }

    private void Grip_DragCompleted(object sender, DragCompletedEventArgs e)
        => StopMotion();

    private void StartPage(int direction)
    {
        if (_viewer is null) return;
        StopMotion();
        _pageStart = _viewer.VerticalOffset;
        if (!TryScrollTarget(_pageStart, _viewer.ScrollableHeight,
                direction * Math.Max(1, _viewer.ViewportHeight * 0.9), out _pageTarget))
            return;
        UserScrollStarting?.Invoke();
        _paging = true;
        _pageElapsed = 0;
        StartClock();
    }

    private void StartClock()
    {
        _lastTick = Stopwatch.GetTimestamp();
        _clock.Start();
    }

    private void Clock_Tick(object? sender, EventArgs e)
    {
        if (_viewer is null || _viewer.ScrollableHeight <= 0)
        {
            StopMotion();
            return;
        }
        var now = Stopwatch.GetTimestamp();
        // Cap delta after a blocked UI frame: no overshoot or giant jumps.
        var dt = Math.Clamp((now - _lastTick) / (double)Stopwatch.Frequency,
            0, 0.05);
        _lastTick = now;

        if (_dragging)
        {
            var distance = _dragDisplacement;
            if (Math.Abs(distance) < SpeedDeadZone) return;
            // Precise near center, increasingly fast when pulled away.
            // Speed is measured in viewports/second, not image counts.
            var pixelsPerSecond = SpeedPixelsPerSecond(distance,
                _viewer.ViewportHeight, _viewer.ScrollableHeight);
            ScrollBy(Math.Sign(distance) * pixelsPerSecond * dt);
        }
        else if (_wheel.IsMoving)
        {
            AdvanceWheel(dt);
        }
        else if (_paging)
        {
            _pageElapsed += dt;
            var t = Math.Clamp(_pageElapsed / AnimationSeconds, 0, 1);
            var eased = 1 - Math.Pow(1 - t, 3);
            var desired = _pageStart + (_pageTarget - _pageStart) * eased;
            if (TryScrollTarget(_viewer.VerticalOffset, _viewer.ScrollableHeight,
                    desired - _viewer.VerticalOffset, out var target))
                _viewer.ScrollToVerticalOffset(target);
            if (t >= 1)
            {
                _paging = false;
                _clock.Stop();
            }
        }
        else
        {
            _clock.Stop();
        }
    }

    // Pure movement curve: exposed for a deterministic regression test.
    public static double SpeedInViewportsPerSecond(double displacement)
    {
        if (!double.IsFinite(displacement) ||
            Math.Abs(displacement) < SpeedDeadZone)
            return 0;
        var normalized = Math.Clamp(
            (Math.Abs(displacement) - SpeedDeadZone) / SpeedRange, 0, 1);
        return 0.2 + 10 * normalized * normalized;
    }

    // Enormous libraries need a fast traversal mode: a fully displaced
    // grip can cross the catalog in seconds, rather than needing thousands
    // of viewport-sized steps. Fine movement near center stays precise.
    public static double SpeedPixelsPerSecond(double displacement,
        double viewportHeight, double scrollableHeight)
    {
        if (!double.IsFinite(displacement) ||
            !double.IsFinite(viewportHeight) ||
            !double.IsFinite(scrollableHeight) ||
            Math.Abs(displacement) < SpeedDeadZone) return 0;
        var viewport = Math.Max(1, viewportHeight);
        var normalized = Math.Clamp(
            (Math.Abs(displacement) - SpeedDeadZone) / SpeedRange, 0, 1);
        return 0.2 * viewport + normalized * normalized *
            Math.Max(10 * viewport, 0.05 * Math.Max(0, scrollableHeight));
    }

    // A no-op at either physical edge must not enqueue a WPF scroll command.
    // The next input in the reverse direction remains immediately effective.
    public static bool TryScrollTarget(double offset, double extent, double delta,
        out double target)
    {
        target = offset;
        if (!double.IsFinite(offset) || !double.IsFinite(extent) ||
            !double.IsFinite(delta) || extent <= 0 || delta == 0) return false;
        target = Math.Clamp(offset + delta, 0, extent);
        return target != offset;
    }

    private void ScrollBy(double pixels)
    {
        if (_viewer is null || !double.IsFinite(pixels)) return;
        if (TryScrollTarget(_viewer.VerticalOffset, _viewer.ScrollableHeight, pixels, out var target))
        {
            UserScrollStarting?.Invoke();
            _viewer.ScrollToVerticalOffset(target);
        }
    }
}
