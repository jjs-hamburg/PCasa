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

    private void DuplicateKeepReset_Click(object sender, RoutedEventArgs e)
    {
        if (_duplicateKeepBusy) return;
        _duplicateKeep.Clear();
        UpdateDuplicateKeepControls();
    }

    private async void DuplicateKeepDelete_Click(object sender, RoutedEventArgs e)
    {
        if (!_duplicateKeepPublished || _duplicateKeepBusy || !IsDuplicateAttribute(CurrentAttributeFilter)) return;
        var plan = _duplicateKeep.Plan();
        if (plan.Length == 0) return;
        _duplicateKeepBusy = true;
        UpdateDuplicateKeepControls();
        try
        {
            await DeleteSelectedImagesAsync(plan.Select(x => x.Target.ImageId).ToArray(), plan);
        }
        finally
        {
            _duplicateKeepBusy = false;
            UpdateDuplicateKeepControls();
        }
    }
}
