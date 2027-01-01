using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Markup;
using System.Windows.Input;
using System.Windows.Threading;
using PCasa.App.Data;
using PCasa.App.Services;
using TaskRow = PCasa.App.Services.SchedulerTaskViewItem;

namespace PCasa.App;

/// <summary>
/// Read-only view of the ONE scheduler/journal plus three commands routed
/// back into that same owner. No local task queue, priority list or retry
/// executor exists in this window.
/// </summary>
public sealed class TaskManagerWindow : Window
{
    private readonly PCasaScheduler _scheduler;
    private readonly SchedulerTaskView _taskView;
    private readonly Func<OriginalWriteFailureRepository.FailedFile, Task>? _retryFailedFile;
    private readonly Func<OriginalWriteFailureRepository.FailedFile, Task>? _discardFailedFile;
    private readonly Func<IReadOnlyList<AutomaticScanTask>>? _automaticScans;
    private readonly Func<SchedulerTaskViewItem?>? _externalBatch;
    private readonly Func<string, Task<bool>>? _stopAutomaticScan;
    private readonly Func<IReadOnlyCollection<string>,Task<bool>>? _stopFilePackages;
    private readonly Func<string>? _idleScanStatus;
    private readonly Func<string,Task<bool>>? _resumeAutomaticScan;
    private readonly Func<string,Task<bool>>? _startAutomaticNow;
    private readonly Func<string,Task<bool>>? _pauseInitialImport;
    private readonly Func<string,Task<bool>>? _resumePausedTask;
    private readonly Func<string,Task<bool>> _deleteDurableTask;
    private readonly Func<string,string,IReadOnlyList<SchedulerTaskOrderItem>,Task<bool>>
        _moveGlobalTask;
    private readonly Func<IReadOnlyCollection<string>,string,IReadOnlyList<SchedulerTaskOrderItem>,Task<bool>> _moveGlobalTasks;
    private Dictionary<string, IReadOnlyList<OriginalWriteFailureRepository.FailedFile>> _failedRows = new();
    private readonly DataGrid _list = new();
    private readonly ObservableCollection<TaskRow> _visible = new();
    private readonly DispatcherTimer _refreshTimer;
    private readonly CheckBox _running = new(), _waiting = new(), _failures = new();
    private readonly TabControl _views = new();
    private readonly TabItem _errorView = new();
    private readonly TabItem _completedView=new();
    private readonly Action? _refreshWriteErrors;
    private readonly FrameworkElement? _writeErrorPanel;
    private readonly FrameworkElement _taskListFrame;
    private readonly FrameworkElement _taskDetailFrame;
    private readonly FrameworkElement _taskFilterFrame;
    private readonly Button[] _taskButtons;
    private bool _showErrors => _views.SelectedIndex==2;
    private bool _showCompleted => _views.SelectedIndex==1;
    private readonly Button _up = new(), _down = new(),
        _startNow = new(), _pauseResume = new(), _delete = new();
    private readonly TextBlock _detail = new();
    private List<TaskRow> _all = [];
    private bool _reading;
    private bool _acting;
    private bool _deleteBatchActive;
    private readonly HashSet<string> _deleting = new(StringComparer.Ordinal);
    private bool _refreshRequested;
    // A one-shot coalescer, never a polling loop. Each tick is caused by
    // an actual scheduler change notification.
    private Point? _dragOrigin;
    private string? _dragKey;
    private TaskRow? _pendingSingleClick;
    private string[] _dragKeys=Array.Empty<string>();

    private void TaskRightMouseDown(object sender,MouseButtonEventArgs e)
    {
        var row=TaskAt(e.OriginalSource as DependencyObject);
        if(row is null){_list.UnselectAll();return;}
        if(!_list.SelectedItems.Contains(row))
        {
            _list.UnselectAll();_list.SelectedItem=row;
        }
        // Keep the Explorer selection when opening a row's context menu.
        e.Handled=true;
    }

    private void TaskMouseUp(object sender,MouseButtonEventArgs e)
    {
        if(_pendingSingleClick is not { } row)return;
        _pendingSingleClick=null;_dragOrigin=null;_dragKey=null;
        var current=_visible.FirstOrDefault(x=>x.Key==row.Key);
        if(current is not null){_list.UnselectAll();_list.SelectedItem=current;}
        e.Handled=true;
    }
    private const string TaskDragFormat = "PCasa.TaskManager.TaskKey";

    public TaskManagerWindow(PCasaScheduler scheduler, LocalDatabase database,
        Func<OriginalWriteFailureRepository.FailedFile, Task>? retryFailedFile = null,
        Func<OriginalWriteFailureRepository.FailedFile, Task>? discardFailedFile = null,
        Func<IReadOnlyList<AutomaticScanTask>>? automaticScans = null,
        Func<string, Task<bool>>? stopAutomaticScan = null,
        Func<string>? idleScanStatus = null,
        Func<string,string,Task<bool>>? moveAutomaticScan = null,
        Func<string,Task<bool>>? resumeAutomaticScan = null,
        Func<string,Task<bool>>? startAutomaticNow = null,
        Func<string,Task<bool>>? pauseInitialImport = null,
        Func<string,Task<bool>>? resumePausedTask = null,
        Func<string,string,IReadOnlyList<SchedulerTaskOrderItem>,Task<bool>>?
            moveGlobalTask = null,
        Func<string,Task<bool>>? deleteDurableTask = null,
        Func<IReadOnlyCollection<string>,string,IReadOnlyList<SchedulerTaskOrderItem>,Task<bool>>? moveGlobalTasks = null,
        Func<IReadOnlyCollection<string>,Task<bool>>? stopFilePackages=null,
        Func<Window,(FrameworkElement View,Action Refresh)>? createWriteErrorsView=null,
        Func<SchedulerTaskViewItem?>? externalBatch=null)
    {
        _scheduler = scheduler;
        _taskView = scheduler.CreateTaskView(database,
            true, resumeAutomaticScan is not null,
            stopAutomaticScan is not null, retryFailedFile is not null,
            discardFailedFile is not null);
        _retryFailedFile = retryFailedFile;
        _discardFailedFile = discardFailedFile;
        _automaticScans = automaticScans;
        _externalBatch=externalBatch;
        _stopAutomaticScan = stopAutomaticScan;
        _stopFilePackages=stopFilePackages;
        _idleScanStatus = idleScanStatus;
        _resumeAutomaticScan = resumeAutomaticScan;
        _startAutomaticNow = startAutomaticNow;
        _pauseInitialImport = pauseInitialImport;
        _resumePausedTask = resumePausedTask;
        _deleteDurableTask = deleteDurableTask ??
            (key => Task.Run(() => scheduler.DeleteDurableTaskAsync(key)));
        _moveGlobalTask = moveGlobalTask ?? ((key, target, accepted) =>
            Task.Run(() => scheduler.MoveTaskGlobally(key, target, accepted)));
        _moveGlobalTasks=moveGlobalTasks??((keys,target,accepted)=>
            Task.Run(()=>scheduler.MoveTasksGlobally(keys,target,accepted)));
        Title = "PCasa – " + UiLanguage.T("Taskmanager");
        Width = 940; Height = 465;
        MinWidth = 760; MinHeight = 330;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "PcasaPanelBrush");
        SetResourceReference(ForegroundProperty, "PcasaTextBrush");

        var outer = new Grid { Margin = new Thickness(14, 10, 14, 11) };
        outer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        outer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        outer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        outer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        outer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Content = outer;

        outer.Children.Add(new TextBlock
        {
            Text = UiLanguage.T("Taskmanager"), FontSize = 19,
            FontWeight = FontWeights.SemiBold, Margin = new Thickness(5, 0, 0, 10)
        });

        var filters = new WrapPanel { Margin = new Thickness(12, 7, 8, 7) };
        ConfigureFilter(_running, "Läuft", true, filters);
        ConfigureFilter(_waiting, "Wartet", true, filters);
        ConfigureFilter(_failures,"Fehler",true,filters);
        _views.SetResourceReference(StyleProperty,"PcasaSectionTabsStyle");
        var normalView=new TabItem{Header=UiLanguage.T("Laufende Aufträge")};
        _completedView.Header=UiLanguage.T("Abgearbeitete Aufträge");
        _completedView.SetResourceReference(StyleProperty,"PcasaSectionTabItemStyle");
        normalView.SetResourceReference(StyleProperty,"PcasaSectionTabItemStyle");
        _errorView.SetResourceReference(StyleProperty,"PcasaSectionTabItemStyle");
        _views.Items.Add(normalView);
        _views.Items.Add(_completedView);
        _errorView.Header=UiLanguage.T("Schreibfehler (GPS/Tags)")+" (0)";
        _views.Items.Add(_errorView);
        _views.Height=38;_views.SelectedIndex=0;
        var filterFrame = Frame(filters);
        _taskFilterFrame=filterFrame;
        var selector=new StackPanel();
        selector.Children.Add(_views);selector.Children.Add(filterFrame);
        Grid.SetRow(selector, 1);
        outer.Children.Add(selector);

        _list.AutoGenerateColumns = false;
        _list.IsReadOnly = true;
        _list.CanUserAddRows = false;
        _list.CanUserDeleteRows = false;
        _list.CanUserReorderColumns = false;
        _list.CanUserSortColumns = false; // actual scheduler dispatch order
        _list.ItemsSource = _visible;
        _list.SelectionMode = DataGridSelectionMode.Extended;
        _list.SelectionUnit = DataGridSelectionUnit.FullRow;
        _list.HeadersVisibility = DataGridHeadersVisibility.Column;
        _list.RowHeaderWidth = 0;
        _list.GridLinesVisibility = DataGridGridLinesVisibility.None;
        _list.RowHeight = 41;
        _list.FontSize = 12;
        ConfigureTaskTiles();
        _list.EnableRowVirtualization = true;
        _list.EnableColumnVirtualization = true;
        _list.Margin = new Thickness(7);
        AddColumn("Aufgabe", nameof(TaskRow.Title), new DataGridLength(220));
        AddColumn("Verzeichnis", nameof(TaskRow.Directory),
            new DataGridLength(1, DataGridLengthUnitType.Star));
        AddColumn("Fortschritt", nameof(TaskRow.Progress), new DataGridLength(92));
        AddColumn("Status", nameof(TaskRow.LocalizedStatus), new DataGridLength(92));
        _list.SelectionChanged += (_, _) => UpdateActions();
        // Reordering changes the scheduler's persisted dispatch sequence,
        // never merely the DataGrid's visual sort order.
        _list.AllowDrop = true;
        _list.PreviewMouseLeftButtonDown += TaskMouseDown;
        _list.PreviewMouseLeftButtonUp += TaskMouseUp;
        _list.PreviewMouseRightButtonDown += TaskRightMouseDown;
        _list.ContextMenu = new ContextMenu();
        _list.ContextMenuOpening += (_,e)=>
        {
            if(SelectedRows().Length==0){e.Handled=true;return;}
            UpdateActions();
            var menu=_list.ContextMenu;menu.Items.Clear();
            foreach(var button in new[]{_up,_down,_startNow,_pauseResume,_delete})
            {
                var item=new MenuItem{Header=button.Content,IsEnabled=button.IsEnabled};
                item.Click+=(_,_)=>button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent,button));
                menu.Items.Add(item);
            }
        };
        _list.PreviewMouseMove += TaskMouseMove;
        _list.DragOver += TaskDragOver;
        _list.Drop += TaskDrop;
        var listFrame = Frame(_list);
        _taskListFrame=listFrame;
        Grid.SetRow(listFrame, 2);
        outer.Children.Add(listFrame);

        // The complete error is visible without fighting the action buttons
        // for horizontal space. The original source path remains in ToolTip.
        _detail.VerticalAlignment = VerticalAlignment.Center;
        _detail.TextWrapping = TextWrapping.Wrap;
        _detail.MaxHeight = 48;
        _detail.FontSize = 11;
        _detail.Margin = new Thickness(8, 5, 8, 5);
        _detail.SetResourceReference(TextBlock.ForegroundProperty, "PcasaTextBrush");
        var detailFrame = Frame(_detail);
        _taskDetailFrame=detailFrame;
        detailFrame.MinHeight = 30;
        Grid.SetRow(detailFrame, 3);
        outer.Children.Add(detailFrame);
        var footer = new Grid { Margin = new Thickness(4, 7, 4, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        Button(_up, "Nach oben", () => Move(-1), actions);
        Button(_down, "Nach unten", () => Move(1), actions);
        Button(_startNow, "Jetzt ausführen", StartNow, actions);
        Button(_pauseResume, "Pausieren", PauseResume, actions);
        Button(_delete, "Löschen", Delete, actions);
        var close = new Button
        {
            Content = UiLanguage.T("Schließen"), MinWidth = 94,
            Height = 30, Padding = new Thickness(9, 3, 9, 3),
            Margin = new Thickness(6, 0, 0, 0), IsCancel = true
        };
        close.Click += (_, _) => Close();
        actions.Children.Add(close);
        Grid.SetColumn(actions, 1);
        footer.Children.Add(actions);
        Grid.SetRow(footer, 4);
        outer.Children.Add(footer);
        _taskButtons=[_up,_down,_startNow,_pauseResume,_delete];
        if(createWriteErrorsView is not null)
        {
            var view=createWriteErrorsView(this);
            _writeErrorPanel=view.View;_refreshWriteErrors=view.Refresh;
            _writeErrorPanel.Visibility=Visibility.Collapsed;
            Grid.SetRow(_writeErrorPanel,2);Grid.SetRowSpan(_writeErrorPanel,2);
            outer.Children.Add(_writeErrorPanel);
        }

        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        // Single-shot: never periodically query SQLite without a change.
        _refreshTimer.Tick += (_, _) =>
        {
            _refreshTimer.Stop();
            RequestRefresh();
        };
        Loaded += (_, _) =>
        {
            _scheduler.TaskViewChanged += SchedulerTaskViewChanged;
            RequestRefresh();
        };
        Closed += (_, _) =>
        {
            _refreshTimer.Stop();
            _scheduler.TaskViewChanged -= SchedulerTaskViewChanged;
        };
        _views.SelectionChanged+=(_,e)=>
        {
            if(!ReferenceEquals(e.Source,_views))return;
            ApplyFilters();RequestRefresh();
        };
        UpdateActions();
    }

    private void SchedulerTaskViewChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted)
                _ = Dispatcher.BeginInvoke(new Action(SchedulerTaskViewChanged));
            return;
        }
        if (!IsLoaded || Dispatcher.HasShutdownStarted) return;
        // Debounce bursty progress callbacks without dropping the FINAL event.
        // The timer does not run unless the scheduler actually changed.
        if (!_refreshTimer.IsEnabled)
            _refreshTimer.Start();
    }

    // On accepting a durable manual job the journal entry already exists.
    // This is an immediate read of scheduler state, not a new WPF queue.
    public void RequestRefresh()
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted)
                _ = Dispatcher.BeginInvoke(new Action(RequestRefresh));
            return;
        }
        if (!IsLoaded || Dispatcher.HasShutdownStarted) return;
        if (_reading || _acting || _deleteBatchActive)
        {
            _refreshRequested = true;
            return;
        }
        _ = RefreshAsync();
    }

    private static Border Frame(UIElement child)
    {
        var border = new Border
        {
            Child = child, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(3, 2, 3, 3)
        };
        border.SetResourceReference(Border.BorderBrushProperty, "PcasaDividerBrush");
        border.SetResourceReference(Border.BackgroundProperty, "PcasaPanelAltBrush");
        return border;
    }

    private void ConfigureFilter(CheckBox box, string title, bool value, Panel parent)
    {
        box.Content = UiLanguage.T(title);
        box.IsChecked = value;
        box.FontSize = 12;
        box.MinHeight = 27;
        box.VerticalContentAlignment = VerticalAlignment.Center;
        box.Margin = new Thickness(0, 0, 18, 0);
        box.Checked += (_, _) => ApplyFilters();
        box.Unchecked += (_, _) => ApplyFilters();
        parent.Children.Add(box);
    }

    private void AddColumn(string label, string property, DataGridLength width)
    {
        var column = new DataGridTextColumn
        {
            Header = UiLanguage.T(label),
            Binding = new Binding(property),
            Width = width
        };
        var textStyle = new Style(typeof(TextBlock));
        textStyle.Setters.Add(new Setter(TextBlock.VerticalAlignmentProperty,
            VerticalAlignment.Center));
        textStyle.Setters.Add(new Setter(TextBlock.TextTrimmingProperty,
            TextTrimming.CharacterEllipsis));
        if (property is nameof(TaskRow.Directory) or nameof(TaskRow.Progress) or nameof(TaskRow.LocalizedStatus))
            textStyle.Setters.Add(new Setter(FrameworkElement.ToolTipProperty,new Binding(property)));
        column.ElementStyle = textStyle;
        _list.Columns.Add(column);
    }

    private void ConfigureTaskTiles()
    {
        // A row is one raised, compact tile. Reuse the application's theme
        // brushes and button-depth overlay instead of hardcoded dark colors.
        // The DataGrid is only the virtualized layout and selection owner.
        _list.RowStyle = (Style)XamlReader.Parse("""
            <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                   xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                   TargetType="{x:Type DataGridRow}">
              <Setter Property="MinHeight" Value="39"/>
              <Setter Property="Template">
                <Setter.Value>
                  <ControlTemplate TargetType="{x:Type DataGridRow}">
                    <Grid Margin="2,2,2,2">
                      <Border x:Name="Tile" CornerRadius="5" BorderThickness="1"
                              BorderBrush="{DynamicResource PcasaDividerBrush}"
                              Background="{DynamicResource PcasaPanelAltBrush}"
                              Effect="{DynamicResource PcasaButtonShadow}">
                        <Border Background="{DynamicResource PcasaButtonDepthBrush}"
                                CornerRadius="4" IsHitTestVisible="False"/>
                      </Border>
                      <Border BorderThickness="1">
                        <DataGridCellsPresenter/>
                      </Border>
                    </Grid>
                    <ControlTemplate.Triggers>
                      <Trigger Property="IsMouseOver" Value="True">
                        <Setter TargetName="Tile" Property="BorderBrush"
                                Value="{DynamicResource PcasaToolbarFrameBrush}"/>
                      </Trigger>
                      <Trigger Property="IsSelected" Value="True">
                        <Setter TargetName="Tile" Property="BorderBrush"
                                Value="{DynamicResource PcasaAccentBrush}"/>
                        <Setter TargetName="Tile" Property="Background"
                                Value="{DynamicResource PcasaSelectionBrush}"/>
                      </Trigger>
                    </ControlTemplate.Triggers>
                  </ControlTemplate>
                </Setter.Value>
              </Setter>
            </Style>
            """);
        _list.CellStyle = (Style)XamlReader.Parse("""
            <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                   xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                   TargetType="{x:Type DataGridCell}">
              <Setter Property="Background" Value="Transparent"/>
              <Setter Property="BorderThickness" Value="0"/>
              <Setter Property="Padding" Value="7,0,5,0"/>
              <Setter Property="VerticalContentAlignment" Value="Center"/>
              <Setter Property="Foreground" Value="{DynamicResource PcasaTextBrush}"/>
              <Style.Triggers>
                <Trigger Property="IsSelected" Value="True">
                  <Setter Property="Background" Value="Transparent"/>
                  <Setter Property="Foreground" Value="{DynamicResource PcasaTextBrush}"/>
                </Trigger>
              </Style.Triggers>
            </Style>
            """);
    }

    private static void Button(Button control, string title, Action click, Panel parent)
    {
        control.Content = UiLanguage.T(title);
        control.Height = 30;
        control.MinWidth = title.StartsWith("Nach", StringComparison.Ordinal) ? 85 : 96;
        control.Margin = new Thickness(0, 0, 6, 0);
        control.Padding = new Thickness(8, 3, 8, 3);
        control.Click += (_, _) => click();
        parent.Children.Add(control);
    }

    // Dragging a tile changes the ACTUAL persisted scheduler order. An
    // existing worker must yield before the promoted task starts; simply
    // sorting a visual collection would misrepresent what is executing.
    private static TaskRow? TaskAt(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is DataGridRow { Item: TaskRow row }) return row;
            source = source is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source)
                : (source as FrameworkContentElement)?.Parent;
        }
        return null;
    }

    private void TaskMouseDown(object sender, MouseButtonEventArgs e)
    {
        var row = TaskAt(e.OriginalSource as DependencyObject);
        _pendingSingleClick=null;
        if(Keyboard.Modifiers!=ModifierKeys.None){_dragOrigin=null;_dragKey=null;return;}
        if(row is not null&&_list.SelectedItems.Contains(row)&&_list.SelectedItems.Count>1)
        {
            _pendingSingleClick=row;e.Handled=true;
        }
        _dragKeys=row is null?Array.Empty<string>():
            _list.SelectedItems.Contains(row)?SelectedRows().Select(x=>x.Key).ToArray():new[]{row.Key};
        _dragOrigin = row is not null && !InformationalExternal(row) &&
            !IsContinuousReview(row) &&
            row.Status != "Abgeschlossen"
            ? e.GetPosition(_list) : null;
        _dragKey = _dragOrigin is not null ? row?.Key : null;
    }

    private void TaskMouseMove(object sender, MouseEventArgs e)
    {
        if (_acting || _deleteBatchActive || _dragOrigin is not Point origin || _dragKey is null ||
            _deleting.Contains(_dragKey))
            return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _dragOrigin = null;
            _dragKey = null;
            return;
        }
        var now = e.GetPosition(_list);
        if (Math.Abs(now.X - origin.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(now.Y - origin.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        var key = _dragKey;
        _pendingSingleClick=null;
        var keys=_dragKeys.Length>0?_dragKeys:new[]{key};
        _dragOrigin = null;
        _dragKey = null;
        _refreshTimer.Stop();
        try
        {
            System.Windows.DragDrop.DoDragDrop(_list,
                new DataObject(TaskDragFormat, keys), DragDropEffects.Move);
        }
        finally
        {
            if (IsLoaded)
                RequestRefresh();
        }
    }

    private void TaskDragOver(object sender, DragEventArgs e)
    {
        var keys = e.Data.GetDataPresent(TaskDragFormat)
            ? e.Data.GetData(TaskDragFormat) as string[] : null;
        var target = TaskAt(e.OriginalSource as DependencyObject);
        var sources=_all.Where(row=>keys?.Contains(row.Key)==true).ToArray();
        e.Effects = !_acting && !_deleteBatchActive && keys is {Length:>0}&&sources.Length==keys.Length&&
            sources.All(CanReorder)&&target is not null&&CanReorder(target)&&!keys.Contains(target.Key)
                ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void TaskDrop(object sender, DragEventArgs e)
    {
        TaskDragOver(sender, e);
        if (e.Effects != DragDropEffects.Move) return;
        var keys = e.Data.GetData(TaskDragFormat) as string[];
        var target = TaskAt(e.OriginalSource as DependencyObject);
        if(keys is not {Length:>0}||target is null)return;
        MoveSelection(keys,target.Key);
    }

    private SchedulerTaskOrderItem[] AcceptedOrder() =>
        _all.Where(row => row.Status is not ("Abgeschlossen" or "Fehler") &&
                !InformationalExternal(row) && !IsContinuousReview(row))
            .Select(row => new SchedulerTaskOrderItem(
                row.Key, (SchedulerPriority)row.Priority)).ToArray();

    private static bool InformationalExternal(TaskRow? row)
        => row is not null &&
           (row.Key.StartsWith("external:session:", StringComparison.Ordinal) ||
            row.Key == "external:cleanup:pending" ||
            row.Key.StartsWith("external:cleanup:", StringComparison.Ordinal));

    private static bool IsContinuousReview(TaskRow? row)
        => row?.Key == PCasaScheduler.ContinuousReviewKey;

    private static bool IsInitialImport(string key)
        => key.StartsWith("initial:", StringComparison.Ordinal);

    private bool CanMove(TaskRow row, int direction)
    {
        if (InformationalExternal(row) || IsContinuousReview(row) ||
            (row.Status is "Abgeschlossen" or "Fehler")) return false;
        // Visible neighbors determine the target, but the full accepted
        // sequence is always sent to the scheduler.
        var visible = MovableVisibleRows();
        var index = Array.FindIndex(visible, item => item.Key == row.Key);
        return index >= 0 && index + direction >= 0 &&
            index + direction < visible.Length;
    }

    private TaskRow[] MovableVisibleRows() => _visible.Where(item =>
        item.Status is not ("Abgeschlossen" or "Fehler") &&
        !InformationalExternal(item) && !IsContinuousReview(item)).ToArray();

    private TaskRow? Selection => _list.SelectedItem as TaskRow;
    private TaskRow[] SelectedRows()
    {
        var selected=_list.SelectedItems.Cast<TaskRow>().Select(row=>row.Key).ToHashSet(StringComparer.Ordinal);
        return _visible.Where(row=>selected.Contains(row.Key)).ToArray();
    }
    private bool CanReorder(TaskRow row)=>!_deleting.Contains(row.Key)&&
        !InformationalExternal(row)&&!IsContinuousReview(row)&&row.Status is not ("Abgeschlossen" or "Fehler");
    private TaskRow? MoveTarget(TaskRow[] rows,int direction)
    {
        if(rows.Length==0||rows.Any(row=>!CanReorder(row)))return null;
        var visible=MovableVisibleRows();
        var keys=rows.Select(row=>row.Key).ToHashSet(StringComparer.Ordinal);
        int edge=direction<0?Array.FindIndex(visible,row=>keys.Contains(row.Key)):
            Array.FindLastIndex(visible,row=>keys.Contains(row.Key));
        int target=edge+direction;
        return edge>=0&&target>=0&&target<visible.Length?visible[target]:null;
    }
    private void MoveSelection(string[] keys,string target)
    {
        var accepted=AcceptedOrder();
        _=PerformAsync(keys[0],()=>keys.Length==1?_moveGlobalTask(keys[0],target,accepted):
            _moveGlobalTasks(keys,target,accepted));
    }
    private bool CanStart(TaskRow row)=>!_deleting.Contains(row.Key)&&!InformationalExternal(row)&&
        (row is {Status:"Fehler" or "Wartet" or "Nicht erreichbar",Retryable:true}||
        (row is {Status:"Wartet" or TaskRow.WaitingForNextSlice or "Angehalten"}&&(_startAutomaticNow is not null||row.Durable)));
    private bool CanResume(TaskRow row)=>!_deleting.Contains(row.Key)&&!InformationalExternal(row)&&
        row.Status=="Angehalten"&&(row.Durable||_resumePausedTask is not null||
        IsInitialImport(row.Key)&&_resumeAutomaticScan is not null);
    private bool CanPause(TaskRow row)=>!_deleting.Contains(row.Key)&&!InformationalExternal(row)&&
        (row.Status is "Läuft" or "Wartet" or TaskRow.WaitingForNextSlice)&&(row.Durable||_scheduler.CanPauseSessionTask(row.Key)||
        _pauseInitialImport is not null&&(IsInitialImport(row.Key)||row.Key.StartsWith("automatic:",StringComparison.Ordinal)));

    private void ApplyFilters()
    {
        var keys=SelectedRows().Select(row=>row.Key).ToHashSet(StringComparer.Ordinal);
        // A separate view over the same scheduler-owned projection. Parked
        // errors never enter the ordinary work list or its ordering commands.
        var errorCount = _failedRows.Values.Sum(files=>files.Count);
        _errorView.Header = UiLanguage.T("Schreibfehler (GPS/Tags)") + $" ({errorCount:N0})";
        bool embedded=_showErrors&&_writeErrorPanel is not null;
        _taskFilterFrame.Visibility=!_showErrors&&!_showCompleted?Visibility.Visible:Visibility.Collapsed;
        _taskListFrame.Visibility=_taskDetailFrame.Visibility=embedded?Visibility.Collapsed:Visibility.Visible;
        if(_writeErrorPanel is not null)
            _writeErrorPanel.Visibility=embedded?Visibility.Visible:Visibility.Collapsed;
        foreach(var button in _taskButtons)button.Visibility=embedded?Visibility.Collapsed:Visibility.Visible;
        var filtered = _all.Where(row => _showErrors
            ? row.Status=="Fehler"&&_failedRows.ContainsKey(row.Key)
            : _showCompleted ? row.Status=="Abgeschlossen"
            : IsContinuousReview(row) || (row.Status switch
            {
                "Läuft" or "Pause angefordert" => _running.IsChecked == true,
                "Wartet" or TaskRow.WaitingForNextSlice or "Angehalten" or "Nicht erreichbar" => _waiting.IsChecked == true,
                "Fehler" => _failures.IsChecked==true&&!_failedRows.ContainsKey(row.Key),
                _ => false
            })).ToArray();
        if(embedded)_refreshWriteErrors?.Invoke();

        // Preserve the DataGrid's scroll position and row selection when
        // only the progress or error text changes. Reassigning ItemsSource
        // on every polling tick made large task lists jump unexpectedly.
        var sameKeys = filtered.Length == _visible.Count;
        if (sameKeys)
            for (var i = 0; i < filtered.Length; i++)
                if (!string.Equals(filtered[i].Key, _visible[i].Key,
                    StringComparison.Ordinal))
                {
                    sameKeys = false;
                    break;
                }
        if (sameKeys)
        {
            for (var i = 0; i < filtered.Length; i++)
                if (!_visible[i].Equals(filtered[i]))
                    _visible[i] = filtered[i];
        }
        else
        {
            _visible.Clear();
            foreach (var row in filtered)
                _visible.Add(row);
        }
        var current=SelectedRows().Select(row=>row.Key).ToHashSet(StringComparer.Ordinal);
        var wanted=_visible.Where(row=>keys.Contains(row.Key)).ToArray();
        if(!current.SetEquals(wanted.Select(row=>row.Key)))
        {
            _list.UnselectAll();
            foreach(var row in wanted)_list.SelectedItems.Add(row);
        }
        UpdateActions();
    }

    private void UpdateActions()
    {
        var row = Selection;
        var selected=SelectedRows();
        var busy=_acting||_deleteBatchActive||selected.Any(r=>_deleting.Contains(r.Key));
        _up.IsEnabled=!busy&&MoveTarget(selected,-1) is not null;
        _down.IsEnabled=!busy&&MoveTarget(selected,1) is not null;
        _startNow.IsEnabled=!busy&&selected.Length>0&&selected.All(CanStart);
        var canResume=selected.Length>0&&selected.All(CanResume);
        var canPause=selected.Length>0&&selected.All(CanPause);
        _pauseResume.Content=UiLanguage.T(canResume?"Fortsetzen":"Pausieren");
        _pauseResume.IsEnabled=!busy&&(canResume||canPause);
        _delete.IsEnabled=!busy&&!_deleteBatchActive&&selected.Length>0&&selected.All(r=>r.Deletable);
        const string moveInfo =
            "Aufträge frei verschieben. Die neue Reihenfolge wird im Scheduler gespeichert; " +
            "laufende Dateischreibvorgänge geben ihren Platz am nächsten sicheren Schritt frei.";
        _up.ToolTip = _down.ToolTip = UiLanguage.T(moveInfo);
        ToolTipService.SetShowOnDisabled(_up, true);
        ToolTipService.SetShowOnDisabled(_down, true);
        _detail.Text = row is null
            ? !_showErrors && _visible.Count == 0 ? _idleScanStatus?.Invoke() ?? "" : ""
            : row.Error is { Length: > 0 }
            ? UiLanguage.T("Fehler") + ": " + row.Error
            : row.Status == "Abgeschlossen"
                ? UiLanguage.T("Abgeschlossen")+
                    (row.Key.StartsWith("gallery:file-transfer:",StringComparison.Ordinal)?" · "+row.Progress:"")
                : row.Status == "Läuft"
                    ? UiLanguage.T("Läuft; Änderungen der Reihenfolge werden am nächsten sicheren Übergabepunkt wirksam.")
                    : row.Status == TaskRow.WaitingForNextSlice
                        ? row.LocalizedStatus + (row.WaitReason is {Length:>0} ? " · " + row.WaitReason : "")
                    : row.Status=="Wartet"&&(row.WaitReason is {Length:>0}||IsContinuousReview(row))
                        ? row.WaitReason??row.Progress : row.Directory;
        _detail.ToolTip = row is null ? null :
            _detail.Text + Environment.NewLine + row.Directory;
    }

    private async Task RefreshAsync()
    {
        if (_reading || _acting || _deleteBatchActive || !IsLoaded || Dispatcher.HasShutdownStarted) return;
        _reading = true;
        try
        {
            // The window reads ONE scheduler-owned projection and applies
            // filters only. No independent journal/scan/error joins here.
            var automaticScans = _automaticScans?.Invoke() ??
                Array.Empty<AutomaticScanTask>();
            var showCompleted = _showCompleted;
            var batch=_externalBatch?.Invoke();
            var prepared = await Task.Run(() =>
                _taskView.Snapshot(automaticScans, showCompleted,batch));
            if (!IsLoaded || Dispatcher.HasShutdownStarted) return;
            _all = prepared.Rows;
            _failedRows = prepared.Failed;
            ApplyFilters();
        }
        catch (Exception ex)
        {
            _detail.Text = ex.Message;
            PCasaDiagnostics.Write("Taskmanager.Read", ex);
        }
        finally
        {
            _reading = false;
            if (_refreshRequested && !_acting && !_deleteBatchActive && IsLoaded &&
                !Dispatcher.HasShutdownStarted)
            {
                _refreshRequested = false;
                RequestRefresh();
            }
        }
    }

    private void StartNow()
    {
        var rows=SelectedRows();
        if(rows.Length==0||!rows.All(CanStart))return;
        // Promotion is LIFO: promote in reverse visible order.
        _=PerformAsync(rows[0].Key,async ()=>
        {
            foreach(var row in rows.Reverse())
            {
                if(row is {Status:"Fehler" or "Wartet" or "Nicht erreichbar",Retryable:true})
                {
                    if(_scheduler.IsSessionTask(row.Key))
                    {
                        if(!await _scheduler.CancelActiveTaskAsync(row.Key))return false;
                    }
                    else if(_failedRows.TryGetValue(row.Key,out var files))
                        foreach(var file in files)await _retryFailedFile!(file);
                    else if(!await Task.Run(()=>_scheduler.PromoteTaskNow(row.Key)&&_scheduler.RetryDurableTask(row.Key)))
                        return false;
                }
                else if(_scheduler.IsSessionTask(row.Key))
                {
                    if(!await Task.Run(()=>_scheduler.SetSessionTaskPaused(row.Key,false)&&_scheduler.PromoteTaskNow(row.Key)))return false;
                }
                else if(row.Durable)
                {
                    if(!await Task.Run(()=>_scheduler.PromoteTaskNow(row.Key)&&
                        (row.Status!="Angehalten"||_scheduler.ResumeDurableTask(row.Key))))return false;
                }
                else if(_startAutomaticNow is not null&&!await _startAutomaticNow(row.Key))return false;
            }
            return true;
        },reportRejection:true);
    }

    private void Move(int direction)
    {
        var rows=SelectedRows();var target=MoveTarget(rows,direction);
        if(target is not null)MoveSelection(rows.Select(row=>row.Key).ToArray(),target.Key);
    }

    private void PauseResume()
    {
        var rows=SelectedRows();
        if(rows.Length==0)return;
        bool resume=rows.All(CanResume);
        if(!resume&&!rows.All(CanPause))return;
        _=PerformAsync(rows[0].Key,async ()=>
        {
            bool success=true;
            foreach(var row in rows)
            {
                if(_scheduler.IsSessionTask(row.Key))
                    success&=await Task.Run(()=>_scheduler.SetSessionTaskPaused(row.Key,!resume));
                else if(row.Durable)
                    success&=resume?await Task.Run(()=>_scheduler.ResumeDurableTask(row.Key)):
                        await _scheduler.PauseDurableTaskAsync(row.Key, waitForSettlement: false);
                else if(resume&&_resumePausedTask is not null)
                    success&=await _resumePausedTask(row.Key);
                else if(resume&&_resumeAutomaticScan is not null&&IsInitialImport(row.Key))
                    success&=await _resumeAutomaticScan(row.Key);
                else if(!resume&&_pauseInitialImport is not null)
                    success&=await _pauseInitialImport(row.Key);
            }
            return success;
        });
    }

    private void Delete()
    {
        var rows=SelectedRows();
        if(_deleteBatchActive||rows.Length==0||rows.Any(row=>!row.Deletable||_deleting.Contains(row.Key)))return;
        var row=rows[0];
        var prompt=rows.Length == 1 && row.WorkKind == SchedulerWorkKind.DatabaseBackup
            ? UiLanguage.T("Datenbanksicherung abbrechen? Die unvollständige Sicherung wird entfernt.")
            : rows.Length>1?UiLanguage.Format(
            "{0} ausgewählte Aufträge wirklich löschen? Bereits eingelesene Fotos und erfolgreich geschriebene Dateien bleiben erhalten.",rows.Length):
            IsInitialImport(row.Key)?UiLanguage.Format(
                "Scanauftrag '{0}' aus der Warteschlange löschen? Bereits eingelesene Fotos, Katalogeinträge und bestätigte Scanpositionen bleiben erhalten.",row.Title):
            !row.Durable&&!_scheduler.IsSessionTask(row.Key)&&!_failedRows.ContainsKey(row.Key)?UiLanguage.Format(
                "Auftrag '{0}' stoppen? Der bestätigte Einlesefortschritt bleibt erhalten.",row.Title):
            UiLanguage.Format("Auftrag '{0}' wirklich löschen? Bereits erfolgreich geschriebene Dateien werden nicht zurückgesetzt.",row.Title);
        if(PcasaDialog.Show(this,prompt,UiLanguage.T("Task löschen"),MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)return;
        if(rows.Length==1)
            _=PerformDeleteAsync(row.Key,()=>DeleteSelectedRowAsync(row));
        else _=PerformDeleteBatchAsync(rows);
    }

    private async Task<bool> DeleteSelectedRowAsync(TaskRow selected)
    {
        if (selected.WorkKind == SchedulerWorkKind.DatabaseBackup)
            return await _scheduler.CancelActiveTaskAsync(selected.Key);
        if(_failedRows.TryGetValue(selected.Key,out var failedFiles))
        {
            foreach(var file in failedFiles)await _discardFailedFile!(file);
            return true;
        }
        if(!selected.Durable&&selected.Status=="Fehler")return await _scheduler.CancelActiveTaskAsync(selected.Key);
        if(selected.Key.StartsWith("external:session:",StringComparison.Ordinal)||
            selected.Durable||_stopAutomaticScan is null)
            return await _deleteDurableTask(selected.Key);
        return await _stopAutomaticScan(selected.Key);
    }

    private async Task PerformDeleteBatchAsync(TaskRow[] rows)
    {
        if(_acting||_deleteBatchActive||rows.Any(row=>_deleting.Contains(row.Key)))return;
        foreach(var row in rows)_deleting.Add(row.Key);
        _deleteBatchActive=true;UpdateActions();
        var failures=new List<string>();
        // Keep failure-file intents distinct from automatic scan identities.
        var packages=rows.Where(row=>!row.Durable&&!_failedRows.ContainsKey(row.Key)&&
            FolderRepository.IsFilePackageKey(row.Key)&&_stopFilePackages is not null).ToArray();
        var packageKeys=packages.Select(r=>r.Key).ToHashSet(StringComparer.Ordinal);
        try
        {
            if(packages.Length>0)
            {
                try
                {
                    if(!await _stopFilePackages!(packageKeys))
                        failures.Add(UiLanguage.T("Automatische Aufträge konnten nicht gelöscht werden."));
                }
                catch(Exception ex){PCasaDiagnostics.Write("Taskmanager.Delete",ex);failures.Add(UiLanguage.T(ex.Message));}
            }
            foreach(var selected in rows.Where(row=>!packageKeys.Contains(row.Key)))
            {
                try{await DeleteSelectedRowAsync(selected);}
                catch(Exception ex){PCasaDiagnostics.Write("Taskmanager.Delete",ex);failures.Add(UiLanguage.T(ex.Message));}
            }
        }
        finally
        {
            foreach(var row in rows)_deleting.Remove(row.Key);
            _deleteBatchActive=false;_refreshRequested=false;UpdateActions();RequestRefresh();
        }
        if(failures.Count>0)
            PcasaDialog.Show(this,string.Join(Environment.NewLine,failures.Distinct().Take(5)),
                UiLanguage.T("Taskmanager"),MessageBoxButton.OK,MessageBoxImage.Information);
    }

    // A single stop may wait for an uncancellable SMB call. Unrelated
    // rows and the live task view remain usable.
    private async Task PerformDeleteAsync(string key, Func<Task<bool>> action)
    {
        if (!_deleting.Add(key)) return;
        UpdateActions();
        try { await action(); }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Taskmanager.Delete", ex);
            PcasaDialog.Show(this, ex.Message, UiLanguage.T("Taskmanager"),
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            _deleting.Remove(key);
            UpdateActions();
            RequestRefresh();
        }
    }

    private async Task PerformAsync(string key, Func<Task<bool>> action,bool reportRejection=false)
    {
        if (_acting || _deleteBatchActive || _deleting.Contains(key)) return;
        _acting = true;
        UpdateActions();
        try
        {
            if(!await action()&&reportRejection)
                PcasaDialog.Show(this,UiLanguage.T("Der Auftrag kann momentan nicht ausgeführt werden."),UiLanguage.T("Taskmanager"),
                    MessageBoxButton.OK,MessageBoxImage.Information);
            // ApplyFilters already preserves the currently selected task
            // by its stable key. Do NOT forcibly reselect the task whose
            // action just completed: another row may have been clicked
            // while an asynchronous SQLite update was in flight.
            await RefreshAsyncAfterAction();
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Taskmanager.Action", ex);
            PcasaDialog.Show(this, ex.Message, UiLanguage.T("Taskmanager"),
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            _acting = false;
            UpdateActions();
            // A task-view query may already have been in flight when a
            // reordering action committed. Its snapshot can predate that
            // commit. Do not drop the follow-up refresh just because the
            // older query finished while the action was still active.
            if (_refreshRequested && IsLoaded && !Dispatcher.HasShutdownStarted)
            {
                _refreshRequested = false;
                RequestRefresh();
            }
        }
    }

    private async Task RefreshAsyncAfterAction()
    {
        _acting = false;
        try
        {
            if (_reading)
            {
                // RefreshAsync would otherwise return without scheduling
                // anything. The in-flight snapshot might be stale, so ask
                // its completion (or PerformAsync finally) to read again.
                _refreshRequested = true;
                return;
            }
            await RefreshAsync();
        }
        finally { _acting = true; }
    }
}

