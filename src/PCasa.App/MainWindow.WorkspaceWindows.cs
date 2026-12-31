using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Controls;
using System.Windows.Input;
using System.IO;
using System.Windows.Threading;
using PCasa.App.Services;
using PCasa.App.Models;

namespace PCasa.App;

public partial class MainWindow
{
    // One dispatcher and service owner for every work window.
    private readonly MainWindow _workspaceHost;
    private bool IsWorkspaceHost => ReferenceEquals(_workspaceHost, this);
    private readonly List<MainWindow> _workspaceWindows = new();
    private List<MainWindow> WorkspaceWindows => _workspaceHost._workspaceWindows;
    private Dictionary<MainWindow, WindowPlacement>? _workspacePlacements;
    private DispatcherTimer? _workspaceRefreshTimer;
    private MainWindow? _lastWorkspaceExternalOwner;
    private bool _workspaceChromeUpdateQueued;
    private bool _workspaceChromeClosed;
    private HwndSource? _workspaceChromeSource;

    private object? _pendingWorkspaceFolder;
    private event Action<string?>? WorkspaceFolderPicked;

    private void SubscribeWorkspaceFolderPicker(Window dialog, Action<string?> picked)
    {
        _workspaceHost.WorkspaceFolderPicked += picked;
        dialog.Closed += (_, _) => _workspaceHost.WorkspaceFolderPicked -= picked;
    }

    private void PublishWorkspaceFolderPick(object sender, object? item)
    {
        if (_syncingFolderSelection || _rebuildingFolderTree || !ReferenceEquals(sender, SelectedGalleryNavigationTree)) return;
        _workspaceHost.WorkspaceFolderPicked?.Invoke(item is TreeViewItem { Tag: FolderTreeTag tag }
            && Path.IsPathFullyQualified(tag.FullPath) ? tag.FullPath : null);
    }

    private void RegisterWorkspaceFolderPicker(TreeView tree)
    {
        tree.SelectedItemChanged += (sender, e) => PublishWorkspaceFolderPick(sender, e.NewValue);
        tree.PreviewMouseLeftButtonDown += (sender, e) =>
        {
            var row = FindInlineRenameAncestor<TreeViewItem>(e.OriginalSource as DependencyObject);
            if (row is not null && row.IsSelected &&
                FindInlineRenameAncestor<System.Windows.Controls.Primitives.ToggleButton>(e.OriginalSource as DependencyObject) is null)
                PublishWorkspaceFolderPick(sender, row);
        };
    }

    private void OpenPendingWorkspaceFolder()
    {
        if (_pendingWorkspaceFolder is not { } target) return;
        _pendingWorkspaceFolder = null;
        var tree = SelectedGalleryNavigationTree;
        TreeViewItem? Find(TreeView t) => target switch
        {
            FolderTreeTag physical => FindFolderTreeItemByPath(t, physical.FullPath),
            VirtualFolderTag collection => FindVirtualFolderNode(t, collection.Id),
            VirtualFavoriteTag favorite => FindVirtualFavoriteNode(t, favorite.SourceId),
            _ => null
        };
        var row = Find(tree);
        if (row is null && tree == FlatFoldersTree && Find(FoldersTree) is { } physicalRow)
        {
            FolderTreeViewRadio.IsChecked = true;
            tree = FoldersTree; row = physicalRow;
        }
        if (row is null)
        {
            PublishPassiveStatus(UiLanguage.T("Ordner nicht verfügbar."));
            return;
        }
        FolderTreeNavigation.ExpandAncestors(tree, row);
        if (row.IsSelected)
            BrowseFoldersTree_SelectedItemChanged(tree, new RoutedPropertyChangedEventArgs<object>(null!, row));
        else row.IsSelected = true;
        if (FindTreeScrollViewer(tree) is { } scroll) FolderTreeNavigation.RevealHeader(tree, row, scroll);
    }

    private void FolderContext_OpenWorkspace_Click(object sender, RoutedEventArgs e)
    {
        if (ContextFolder() is { } folder) OpenWorkspaceWindow(folder);
    }

    private MenuItem WorkspaceFolderMenuItem(object tag)
    {
        var item = new MenuItem { Header = UiLanguage.T("In neuem Fenster öffnen") };
        item.Click += (_, _) => OpenWorkspaceWindow(tag);
        return item;
    }

    private sealed record WindowPlacement(Rect Bounds, WindowState State, double MinWidth, double MinHeight);

    private void RegisterWorkspaceWindow()
    {
        WorkspaceWindows.Add(this);
        RegisterWorkspaceFolderPicker(FoldersTree);
        RegisterWorkspaceFolderPicker(FlatFoldersTree);
        // The approved application icon is restored by packaging CI; source
        // builds without the optional resource must still open normally.
        try
        {
            var uri=new Uri("pack://application:,,,/PCasa.App;component/Assets/PCasa.ico");
            if(Application.GetResourceStream(uri) is { } iconResource)
            {
                using var stream=iconResource.Stream;
                Icon=System.Windows.Media.Imaging.BitmapFrame.Create(stream,
                    System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
                    System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            }
        }
        catch(System.IO.IOException) { }
        RegisterWorkspaceChrome();
        UpdateWorkspaceCaption();
        CaptureAppearanceBaseline();
        IsVisibleChanged += (_, _) => _workspaceHost.RefreshWorkspaceButtons();
        Closed += (_, _) =>
        {
            _workspaceHost.RestoreWorkspacePlacement();
            WorkspaceWindows.Remove(this);
            _workspaceHost.RefreshWorkspaceButtons();
            if (!IsWorkspaceHost && !_workspaceHost.IsVisible &&
                !WorkspaceWindows.Any(window => window != _workspaceHost && window.IsVisible))
                Dispatcher.BeginInvoke(new Action(_workspaceHost.Close));
            if (IsWorkspaceHost) _workspaceRefreshTimer?.Stop();
        };
        if (IsWorkspaceHost)
        {
            _workspaceRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _workspaceRefreshTimer.Tick += (_, _) =>
            {
                var owner = WorkspaceWindows.FirstOrDefault(WorkspaceExternalActive);
                if (owner == _lastWorkspaceExternalOwner) return;
                _lastWorkspaceExternalOwner = owner;
                foreach (var window in WorkspaceWindows.ToArray())
                    if (window._cropToolsReady) window.UpdateEditControls();
            };
            _workspaceRefreshTimer.Start();
        }
        _workspaceHost.RefreshWorkspaceButtons();
    }

    private static bool WorkspaceExternalActive(MainWindow window) =>
        window._aiBusy || window._externalEditLaunchPending || window._panoramaLaunchPending ||
        window._externalEditReview is not null || window.HasInteractiveExternalBatch ||
        window._panoramaSession is not null || window._externalEditSchedulerLease is not null ||
        window._stoppingExternalSession || window._discardingExternalSession;

    private bool ExternalOwnedByOtherWorkspace =>
        WorkspaceWindows.Any(window => window != this && WorkspaceExternalActive(window));

    private void NewWorkspaceWindow_Click(object sender, RoutedEventArgs e) => OpenWorkspaceWindow();

    private void OpenWorkspaceWindow(object? folder = null)
    {
        if (_workspaceHost._shutdownStarted || !_workspaceHost._startupRecoveryComplete || _workspaceHost._databaseMaintenancePending) return;
        _workspaceHost.RestoreWorkspacePlacement();
        if (folder is null && !_workspaceHost.IsVisible)
        {
            _workspaceHost.Show();
            _workspaceHost.Activate();
            return;
        }
        var window = new MainWindow(_workspaceHost) { _pendingWorkspaceFolder = folder };
        window.Show();
        window.Activate();
    }

    private void RefreshWorkspaceButtons()
    {
        int count = WorkspaceWindows.Count(window => window.IsVisible);
        foreach (var window in WorkspaceWindows)
        {
            window._browsePageCache?.SetWorkspaceShare(WorkspaceWindows.Count);
            if (window.WorkspaceTileButton is null) continue;
            window.WorkspaceTileButton.IsEnabled = count > 1;
            window.DatabaseManagementMenuItem.IsEnabled = WorkspaceWindows.Count == 1 && window.IsWorkspaceHost;
            window.WorkspaceTileButton.ToolTip = UiLanguage.T(_workspaceHost._workspacePlacements is null
                ? "PCasa-Fenster nebeneinander anordnen" : "Ursprüngliche Fensterpositionen wiederherstellen");
        }
    }

    private void WorkspaceMinimize_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void WorkspaceMaximize_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }
    private void WorkspaceClose_Click(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void UpdateWorkspaceCaption()
    {
        if (WorkspaceMaximizeIcon is null) return;
        bool maximized = WindowState == WindowState.Maximized;
        WorkspaceMaximizeIcon.Data = System.Windows.Media.Geometry.Parse(maximized
            ? "M3,0 L10,0 10,7 M0,3 L7,3 7,10 0,10 Z"
            : "M0,0 L10,0 10,10 0,10 Z");
        var caption = UiLanguage.T(maximized ? "Wiederherstellen" : "Maximieren");
        WorkspaceMaximizeButton.ToolTip = caption;
        System.Windows.Automation.AutomationProperties.SetName(WorkspaceMaximizeButton,caption);
    }

    private void RegisterWorkspaceChrome()
    {
        SourceInitialized += (_, _) =>
        {
            _workspaceChromeSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            _workspaceChromeSource?.AddHook(WorkspaceChromeMessage);
        };
        StateChanged += (_, _) =>
        {
            UpdateWorkspaceCaption();
            // Restored and tiled windows must not inherit maximized padding.
            if (WindowState != WindowState.Maximized)
                WorkspaceClientBounds.Padding = default;
            QueueWorkspaceChromeLayout();
        };
        WorkspaceClientBounds.Loaded += (_, _) => QueueWorkspaceChromeLayout();
        WorkspaceClientBounds.SizeChanged += (_, _) => QueueWorkspaceChromeLayout();
        LocationChanged += (_, _) => QueueWorkspaceChromeLayout();
        DpiChanged += (_, _) => QueueWorkspaceChromeLayout();
        SystemParameters.StaticPropertyChanged += WorkspaceChromeSystemParametersChanged;
        Closed += (_, _) =>
        {
            _workspaceChromeClosed = true;
            if (_workspaceChromeSource is { IsDisposed: false } source)
                source.RemoveHook(WorkspaceChromeMessage);
            _workspaceChromeSource = null;
            SystemParameters.StaticPropertyChanged -= WorkspaceChromeSystemParametersChanged;
        };
        QueueWorkspaceChromeLayout();
    }

    private IntPtr WorkspaceChromeMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WmGetMinMaxInfo = 0x0024;
        if (message == WmGetMinMaxInfo && lParam != IntPtr.Zero &&
            TryWorkspaceMonitorInfo(hwnd, out var monitor))
        {
            var info = Marshal.PtrToStructure<NativeMinMaxInfo>(lParam);
            ApplyWorkspaceMaximizeBounds(ref info, monitor);
            Marshal.StructureToPtr(info, lParam, false);
            // Leave WPF's normal minimum/maximum tracking-size processing intact.
        }
        return IntPtr.Zero;
    }

    private static void ApplyWorkspaceMaximizeBounds(ref NativeMinMaxInfo info, MonitorInfo monitor)
    {
        // Win32 expects a monitor-relative position and physical pixel size,
        // not an absolute virtual-desktop coordinate or a WPF DIP rectangle.
        info.MaxPosition = new NativePoint
        {
            X = monitor.Work.Left - monitor.Monitor.Left,
            Y = monitor.Work.Top - monitor.Monitor.Top
        };
        info.MaxSize = new NativePoint
        {
            X = monitor.Work.Right - monitor.Work.Left,
            Y = monitor.Work.Bottom - monitor.Work.Top
        };
    }

    private void WorkspaceChromeSystemParametersChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // Taskbar placement/visibility and display configuration can change
        // the work area even while the native window keeps its bounds.
        QueueWorkspaceChromeLayout();
    }

    private void QueueWorkspaceChromeLayout()
    {
        if (Dispatcher.HasShutdownStarted) return;
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(QueueWorkspaceChromeLayout));
            return;
        }
        if (_workspaceChromeClosed || _workspaceChromeUpdateQueued || WindowState != WindowState.Maximized) return;
        _workspaceChromeUpdateQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _workspaceChromeUpdateQueued = false;
            if (_workspaceChromeClosed || WindowState != WindowState.Maximized || !IsVisible ||
                !WorkspaceClientBounds.IsLoaded || WorkspaceClientBounds.ActualWidth <= 0 ||
                WorkspaceClientBounds.ActualHeight <= 0 ||
                PresentationSource.FromVisual(WorkspaceClientBounds)?.CompositionTarget is not { } target ||
                !TryWorkspaceMonitorInfo(new WindowInteropHelper(this).Handle, out var monitor)) return;

            // Also cover a work-area change while already maximized, and
            // native startup before SourceInitialized registered the hook.
            // Unlike content insets, this actually frees the taskbar region.
            var hwnd = new WindowInteropHelper(this).Handle;
            if (IsZoomed(hwnd) && GetWindowRect(hwnd, out var bounds) && !bounds.Equals(monitor.Work))
            {
                const uint NoZOrder = 0x0004, NoActivate = 0x0010, NoOwnerZOrder = 0x0200;
                SetWindowPos(hwnd, IntPtr.Zero, monitor.Work.Left, monitor.Work.Top,
                    monitor.Work.Right - monitor.Work.Left, monitor.Work.Bottom - monitor.Work.Top,
                    NoZOrder | NoActivate | NoOwnerZOrder);
            }
            var workArea = WorkspaceWorkAreaInDips(monitor, target.TransformFromDevice);

            // WindowChrome can expose the invisible maximized resize frame
            // and/or taskbar-covered area as client space. Measure the REAL
            // outer visual in screen coordinates, then inset only the portion
            // outside this monitor's work area. No DPI/taskbar constants.
            var fromDevice = target.TransformFromDevice;
            var client = new Rect(
                fromDevice.Transform(WorkspaceClientBounds.PointToScreen(new Point())),
                fromDevice.Transform(WorkspaceClientBounds.PointToScreen(new Point(
                    WorkspaceClientBounds.ActualWidth, WorkspaceClientBounds.ActualHeight))));
            var padding = MaximizedWorkspaceInsets(client, workArea);
            if (WorkspaceClientBounds.Padding != padding)
                WorkspaceClientBounds.Padding = padding;
        }));
    }

    private static Thickness MaximizedWorkspaceInsets(Rect client, Rect workArea)
    {
        // During a monitor/state transition an obsolete rectangle must never
        // collapse the window. A subsequent size/location/DPI event retries.
        if (client.IsEmpty || workArea.IsEmpty || !client.IntersectsWith(workArea)) return default;
        return new Thickness(
            Math.Max(0, workArea.Left - client.Left),
            Math.Max(0, workArea.Top - client.Top),
            Math.Max(0, client.Right - workArea.Right),
            Math.Max(0, client.Bottom - workArea.Bottom));
    }

    private void TileWorkspaceWindows_Click(object sender, RoutedEventArgs e)
    {
        if (_workspaceHost._workspacePlacements is not null)
        {
            _workspaceHost.RestoreWorkspacePlacement();
            return;
        }
        var windows = WorkspaceWindows.Where(window => window.IsVisible).ToArray();
        if (windows.Length < 2) return;
        var area = WorkspaceWorkArea(this);
        _workspaceHost._workspacePlacements = windows.ToDictionary(window => window,
            window => new WindowPlacement(window.WindowState == WindowState.Normal
                ? new Rect(window.Left, window.Top, window.ActualWidth, window.ActualHeight)
                : window.RestoreBounds, window.WindowState, window.MinWidth, window.MinHeight));
        for (int i = 0; i < windows.Length; i++)
        {
            var window = windows[i];
            double left = area.Left + area.Width * i / windows.Length;
            double right = area.Left + area.Width * (i + 1) / windows.Length;
            window.WindowState = WindowState.Normal;
            window.MinWidth = Math.Min(window.MinWidth, right - left);
            window.MinHeight = Math.Min(window.MinHeight, area.Height);
            window.Left = left;
            window.Top = area.Top;
            window.Width = right - left;
            window.Height = area.Height;
        }
        _workspaceHost.RefreshWorkspaceButtons();
    }

    private void RestoreWorkspacePlacement()
    {
        var placements = _workspaceHost._workspacePlacements;
        if (placements is null) return;
        _workspaceHost._workspacePlacements = null;
        foreach (var (window, placement) in placements)
        {
            if (!window.IsVisible) continue;
            window.WindowState = WindowState.Normal;
            window.MinWidth = placement.MinWidth;
            window.MinHeight = placement.MinHeight;
            window.Left = placement.Bounds.Left;
            window.Top = placement.Bounds.Top;
            window.Width = placement.Bounds.Width;
            window.Height = placement.Bounds.Height;
            window.WindowState = placement.State;
        }
        _workspaceHost.RefreshWorkspaceButtons();
    }

    private static Rect WorkspaceWorkArea(Window window) =>
        TryWorkspaceWorkArea(window, out var area) ? area : SystemParameters.WorkArea;

    private static bool TryWorkspaceWorkArea(Window window, out Rect area)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var source = PresentationSource.FromVisual(window);
        if (TryWorkspaceMonitorInfo(handle, out var info) && source?.CompositionTarget is { } target)
        {
            area = WorkspaceWorkAreaInDips(info, target.TransformFromDevice);
            return true;
        }
        area = Rect.Empty;
        return false;
    }

    private static Rect WorkspaceWorkAreaInDips(MonitorInfo info, System.Windows.Media.Matrix matrix) =>
        new(matrix.Transform(new Point(info.Work.Left, info.Work.Top)),
            matrix.Transform(new Point(info.Work.Right, info.Work.Bottom)));

    private static bool TryWorkspaceMonitorInfo(IntPtr hwnd, out MonitorInfo info)
    {
        info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (hwnd == IntPtr.Zero) return false;
        var monitor = MonitorFromWindow(hwnd, 2);
        return monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info) &&
            info.Work.Right > info.Work.Left && info.Work.Bottom > info.Work.Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public int Flags; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMinMaxInfo
    {
        public NativePoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
