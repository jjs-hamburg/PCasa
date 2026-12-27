using System.Windows;
using System.Windows.Controls;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private readonly DuplicateKeepSelection _duplicateKeep = new();
    private bool _duplicateKeepBusy;
    private bool _duplicateKeepPublished;

    private void ResetDuplicateKeep()
    {
        if (!_duplicateKeepPublished) return;
        _duplicateKeep.Clear();
        _duplicateKeep.Publish(Array.Empty<BrowseThumbnailIndexEntry>());
        _duplicateKeepPublished = false;
        UpdateDuplicateKeepControls();
    }

    private void PublishDuplicateKeep(bool active, IReadOnlyList<BrowseThumbnailIndexEntry> entries)
    {
        if (!active)
        {
            ResetDuplicateKeep();
            return;
        }
        _duplicateKeep.Publish(entries);
        _duplicateKeepPublished = true;
        UpdateDuplicateKeepControls();
    }

    private void ToggleDuplicateKeep(long id)
    {
        if (!_duplicateKeepPublished || _duplicateKeepBusy || !IsDuplicateAttribute(CurrentAttributeFilter)) return;
        _duplicateKeep.Toggle(id);
        UpdateDuplicateKeepControls();
    }

    private void ToggleDuplicateDeleteAll(long id)
    {
        if (!_duplicateKeepPublished || _duplicateKeepBusy || !IsDuplicateAttribute(CurrentAttributeFilter)) return;
        _duplicateKeep.ToggleDeleteAll(id);
        UpdateDuplicateKeepControls();
    }

    private void UpdateDuplicateKeepControls()
    {
        if (DuplicateKeepPanel is null) return;
        var active = _duplicateKeepPublished && IsDuplicateAttribute(CurrentAttributeFilter);
        var plan = active ? _duplicateKeep.Plan() : Array.Empty<DuplicateKeepSelection.Deletion>();
        BrowseSurface.SetDuplicateKeepMarks(_duplicateKeep.Kept,
            plan.Select(x => x.Target.ImageId).ToHashSet());
        DuplicateKeepPanel.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        DuplicateKeepPanel.IsEnabled = !_duplicateKeepBusy;
        DuplicateKeepDeleteButton.IsEnabled = plan.Length > 0;
        DuplicateKeepSummary.Text = UiLanguage.Format("{0:N0} Gruppen · {1:N0} Dateien · {2}",
            plan.Select(x => x.Target.DuplicateGroupId).Distinct().Count(),
            plan.Length, GalleryInformationSize(plan.Sum(x => x.Target.FileSize)));
    }

    private void DuplicateKeepPreset_Click(object sender, RoutedEventArgs e)
    {
        var menu = DuplicateKeepPresetButton.ContextMenu;
        menu.PlacementTarget = DuplicateKeepPresetButton;
        menu.IsOpen = true;
    }

    private void DuplicateKeepShortest_Click(object sender, RoutedEventArgs e)
    {
        if (!_duplicateKeepPublished || _duplicateKeepBusy) return;
        _duplicateKeep.SelectShortestNames();
        UpdateDuplicateKeepControls();
    }

    private void DuplicateKeepDirectories_Click(object sender, RoutedEventArgs e)
    {
        if (!_duplicateKeepPublished || _duplicateKeepBusy) return;
        var directories = _duplicateKeep.Directories();
        if (directories.Length == 0) return;
        var dialog = new Window
        {
            Owner = this, Title = UiLanguage.T("Ordner behalten"), Width = 760,
            Height = Math.Min(650,SystemParameters.WorkArea.Height - 60),
            MinWidth = 440, MinHeight = 250, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false
        };
        dialog.SetResourceReference(Window.BackgroundProperty,"PcasaPanelBrush");
        dialog.SetResourceReference(Window.ForegroundProperty,"PcasaTextBrush");
        var panel = new DockPanel { Margin = new Thickness(14) };
        dialog.Content = panel;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,12,0,0) };
        var cancel = new Button { Content = UiLanguage.T("Abbrechen"), IsCancel = true, MinWidth = 100, Margin = new Thickness(0,0,8,0) };
        var accept = new Button { Content = UiLanguage.T("Übernehmen"), IsDefault = true, MinWidth = 100 };
        accept.Click += (_,_) => dialog.DialogResult = true;
        buttons.Children.Add(cancel); buttons.Children.Add(accept);
        DockPanel.SetDock(buttons,Dock.Bottom); panel.Children.Add(buttons);
        var rows = new StackPanel();
        var boxes = directories.Select(path => new CheckBox { Content = path, ToolTip = path,
            Margin = new Thickness(3,4,3,4) }).ToArray();
        foreach (var box in boxes) rows.Children.Add(box);
        var scroll = new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
        CalmDialogScroll.Attach(scroll);
        panel.Children.Add(scroll);
        if (dialog.ShowDialog() != true) return;
        _duplicateKeep.SelectDirectories(boxes.Where(box => box.IsChecked == true).Select(box => (string)box.Content));
        UpdateDuplicateKeepControls();
    }

    private void DuplicateKeepReset_Click(object sender, RoutedEventArgs e)
    {
        if (_duplicateKeepBusy) return;
        _duplicateKeep.Clear();
        UpdateDuplicateKeepControls();
    }

    private static bool ShouldExitResolvedDuplicateFilter(bool duplicateDeletion,
        int deleted,int errors,bool sameSearch,bool active,bool published,int remaining)
        => duplicateDeletion && deleted>0 && errors==0 && sameSearch && active && published && remaining==0;

    private async void DuplicateKeepDelete_Click(object sender, RoutedEventArgs e)
    {
        if (!_duplicateKeepPublished || _duplicateKeepBusy || !IsDuplicateAttribute(CurrentAttributeFilter)) return;
        var plan = _duplicateKeep.Plan();
        if (plan.Length == 0) return;
        _duplicateKeepBusy = true;
        UpdateDuplicateKeepControls();
        try
        {
            await DeleteSelectedImagesAsync("DuplicateKeep",plan.Select(x => x.Target.ImageId).ToArray(), plan);
        }
        finally
        {
            _duplicateKeepBusy = false;
            UpdateDuplicateKeepControls();
        }
    }
}

