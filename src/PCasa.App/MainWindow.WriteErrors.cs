using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private string? GetOriginalImagePath(long imageId)
    {
        using var db = _database.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT local_path FROM images WHERE id=$id;";
        cmd.Parameters.AddWithValue("$id", imageId);
        return cmd.ExecuteScalar() as string;
    }

    // Every original-file edit shares this ONE error/retry boundary.
    // The existing scheduler still owns priority, package cursor and retry.
    private bool TryWriteOriginal(string kind, string packageKey, long imageId,
        string? path, CancellationToken token, Action write)
    {
        var errors = _originalWriteFailures;
        if (errors.IsParked(kind, imageId,
                kind == OriginalWriteFailureRepository.Tags ? null : packageKey))
            return false;
        try
        {
            if (!string.IsNullOrWhiteSpace(path) &&
                !_scheduler.SourceAvailability.CanAccess(path, token))
                throw new DurablePackageRetryException(
                    "Original-Quelle vorübergehend nicht verfügbar: " +
                    SourceAvailabilityGate.RootOf(path));
            // Tag/GPS original steps have been audited: their SQLite commits
            // are short and do not hold admission during native source I/O.
            // Keep the scope through verification; never detach the file lock.
            using var remote = !string.IsNullOrWhiteSpace(path) &&
                kind is (OriginalWriteFailureRepository.Tags or OriginalWriteFailureRepository.Gps)
                ? _scheduler.EnterRemoteOriginalStep(path, token) : null;
            write();
            // A tag write returning with pending newer revisions is not
            // necessarily a completed intent; do not clear its error then.
            if (kind != OriginalWriteFailureRepository.Tags)
                errors.ClearIfOwned(kind, imageId, packageKey);
            else if (new ImageTagRepository(_database)
                .PendingEditsForImage(imageId).Count == 0)
                errors.Clear(kind, imageId);
            return true;
        }
        // Only the scheduler's OWN cancellation means yield/stop.
        // ExifTool and EXIF readers may throw OperationCanceledException from
        // an internal timeout/cancellation token while our scheduler token
        // remains active. Such a broken file attempt MUST be journaled on
        // the first occurrence, not silently retried forever.
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (DurablePackageRetryException) { throw; }
        catch (Exception ex)
        {
            // Every failed file attempt is recorded BEFORE the scheduler
            // defers its durable package. The review dialog includes attempts
            // 1 and 2, while attempt 3 parks only the faulty original.
            // Normal priority preemption/shutdown is not a failed write.
            token.ThrowIfCancellationRequested();
            // A newer GPS package supersedes the failed immutable intent.
            if (kind == OriginalWriteFailureRepository.Gps &&
                errors.HasNewerGpsIntent(packageKey, imageId))
            {
                errors.ClearIfOwned(kind, imageId, packageKey);
                return false;
            }
            // This is the root availability gate, not an individual-file
            // probe loop. A disconnected share does not consume 3 attempts.
            var decision=OriginalWriteFailurePolicy.Classify(ex,path,_scheduler.SourceAvailability,token);
            if(decision.Disposition==OriginalWriteDisposition.DeferSource)
                throw new DurablePackageRetryException(
                    "Original-Quelle vorübergehend nicht verfügbar: " +
                    SourceAvailabilityGate.RootOf(path!));
            var attempt = errors.RecordFailure(kind, packageKey, imageId, decision.Error,
                permanent: decision.Disposition==OriginalWriteDisposition.Park);
            PCasaDiagnostics.Write("OriginalWrite." + kind + ":" + imageId, decision.Error);
            if (attempt < OriginalWriteFailureRepository.MaximumAttempts)
                throw new DurablePackageRetryException(
                    "Originaldatei " + imageId + ": Versuch " + attempt +
                    "/" + OriginalWriteFailureRepository.MaximumAttempts +
                    " fehlgeschlagen. Erneuter Versuch durch den Scheduler.");
            // This original is parked for explicit manual action. Returning
            // advances only this step, never marks the failed file as written.
            return false;
        }
    }

    // One existing error list and action implementation, hosted in the
    // taskmanager instead of a separate modal window.
    private (FrameworkElement View,Action Refresh) CreateWriteErrorsView(Window dialog)
    {
        var errors = _originalWriteFailures;
        var root = new Grid { Margin = new Thickness(15) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var caption = new TextBlock { Margin = new Thickness(0,0,0,12) };
        caption.SetResourceReference(TextBlock.ForegroundProperty,"PcasaTextBrush");
        Grid.SetRow(caption, 0);
        root.Children.Add(caption);

        var table = new DataGrid
        {
            AutoGenerateColumns = false,
            IsReadOnly = true,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            SelectionMode = DataGridSelectionMode.Extended,
            SelectionUnit = DataGridSelectionUnit.FullRow
        };
        table.Columns.Add(new DataGridTextColumn
        { Header=UiLanguage.T("Art"), Binding=new Binding("Kind"), Width=new DataGridLength(65) });
        table.Columns.Add(new DataGridTextColumn
        { Header=UiLanguage.T("Datei"), Binding=new Binding("Path"), Width=new DataGridLength(3, DataGridLengthUnitType.Star) });
        table.Columns.Add(new DataGridTextColumn
        { Header=UiLanguage.T("Versuche"), Binding=new Binding("AttemptDisplay"), Width=new DataGridLength(85) });
        table.Columns.Add(new DataGridTextColumn
        { Header=UiLanguage.T("Letzter Fehler"), Binding=new Binding("Error"), Width=new DataGridLength(2, DataGridLengthUnitType.Star) });
        table.Columns.Add(new DataGridTextColumn
        { Header=UiLanguage.T("Zeitpunkt"), Binding=new Binding("LastAttemptUtc"), Width=new DataGridLength(155) });

        // Declared before DataTemplate's routed handlers capture Perform().
        Button retrySelected = null!, retryAll = null!;
        Button discardSelected = null!, discardAll = null!;
        // Actions belong visibly to the individual failed file, not only to
        // an ambiguously enabled toolbar at the bottom of a large dialog.
        DataTemplate ActionTemplate(string caption, bool retry)
        {
            var button = new FrameworkElementFactory(typeof(Button));
            button.SetValue(Button.ContentProperty, UiLanguage.T(caption));
            button.SetValue(Button.PaddingProperty, new Thickness(8,3,8,3));
            button.SetValue(Button.MarginProperty, new Thickness(3,2,3,2));
            button.SetValue(Button.MinWidthProperty, 84d);
            button.SetBinding(Button.IsEnabledProperty, new Binding("Attempts")
            {
                Converter = OriginalWriteActionEnabledConverter.Instance
            });
            button.AddHandler(Button.ClickEvent,
                new RoutedEventHandler(async (sender, args) =>
                {
                    args.Handled = true;
                    if (sender is Button { DataContext:
                        OriginalWriteFailureRepository.FailedFile entry })
                        await Perform(retry, false, [entry]);
                }));
            return new DataTemplate { VisualTree = button };
        }
        table.Columns.Add(new DataGridTemplateColumn
        {
            Header = UiLanguage.T("Erneut"),
            CellTemplate = ActionTemplate("Erneut", true),
            Width = new DataGridLength(100)
        });
        table.Columns.Add(new DataGridTemplateColumn
        {
            Header = UiLanguage.T("Verwerfen"),
            CellTemplate = ActionTemplate("Verwerfen", false),
            Width = new DataGridLength(110)
        });
        // Put both actions first so long paths/error messages cannot clip them.
        table.Columns[table.Columns.Count-2].DisplayIndex=0;
        table.Columns[table.Columns.Count-1].DisplayIndex=1;
        table.FrozenColumnCount=2;
        table.SetResourceReference(DataGrid.BackgroundProperty, "PcasaPanelBrush");
        table.SetResourceReference(DataGrid.ForegroundProperty, "PcasaTextBrush");
        Grid.SetRow(table, 1);
        root.Children.Add(table);

        var buttons = new StackPanel
        { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
          Margin = new Thickness(0,12,0,0) };
        Button Add(string label)
        {
            var b = new Button { Content = UiLanguage.T(label), MinWidth = 125,
                Margin = new Thickness(7,0,0,0), Padding = new Thickness(9,5,9,5) };
            buttons.Children.Add(b);
            return b;
        }
        retrySelected = Add("Ausgewählte erneut versuchen");
        retryAll = Add("Alle erneut versuchen");
        discardSelected = Add("Ausgewählte verwerfen");
        discardAll = Add("Alle verwerfen");
        Grid.SetRow(buttons, 2);
        root.Children.Add(buttons);

        bool acting=false;
        void UpdateButtons()
        {
            var selected=!acting&& table.SelectedItems
                .Cast<OriginalWriteFailureRepository.FailedFile>()
                .Any(entry => entry.Attempts >= OriginalWriteFailureRepository.MaximumAttempts);
            var all = !acting&&errors.Unresolved()
                .Any(entry => entry.Attempts >= OriginalWriteFailureRepository.MaximumAttempts);
            retrySelected.IsEnabled = discardSelected.IsEnabled = selected;
            retryAll.IsEnabled = discardAll.IsEnabled = all;
        }
        table.SelectionChanged += (_,_) => UpdateButtons();

        void Refresh()
        {
            var list = errors.Unresolved(includeRetrying: true).ToList();
            foreach (var deferred in errors.DeferredGpsSteps())
                if (!list.Any(entry => entry.Kind == deferred.Kind &&
                    entry.ImageId == deferred.ImageId))
                    list.Add(deferred);
            if(table.ItemsSource is not IEnumerable<OriginalWriteFailureRepository.FailedFile> previous||
                !previous.SequenceEqual(list))
            {
                var selected=table.SelectedItems.Cast<OriginalWriteFailureRepository.FailedFile>()
                    .Select(entry=>(entry.Kind,entry.ImageId,entry.PackageKey)).ToHashSet();
                table.ItemsSource = list;
                foreach(var entry in list.Where(e=>selected.Contains((e.Kind,e.ImageId,e.PackageKey))))
                    table.SelectedItems.Add(entry);
            }
            caption.Text = UiLanguage.Format("{0} Schreibfehler (GPS und Tags)", list.Count) +
                " · " + UiLanguage.T("Zurückgestellte Fehler: Erneut oder Verwerfen direkt in der Zeile wählen.");
            UpdateButtons();
        }
        OriginalWriteFailureRepository.FailedFile[] Selected(bool all) =>
            (all ? errors.Unresolved(includeRetrying: true)
                : table.SelectedItems.Cast<OriginalWriteFailureRepository.FailedFile>())
            .Where(entry => entry.Attempts >= OriginalWriteFailureRepository.MaximumAttempts)
            .ToArray();

        async Task Perform(bool retry, bool all,
            OriginalWriteFailureRepository.FailedFile[]? individual = null)
        {
            if(acting)return;
            var selected = individual ?? Selected(all);
            if (selected.Length == 0) return;
            if (!retry && PcasaDialog.Show(dialog,
                    UiLanguage.Format("{0} ausstehende Änderungen wirklich verwerfen?", selected.Length),
                    UiLanguage.T("Schreibfehler"), MessageBoxButton.YesNo,
                    MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
            acting=true;
            UpdateButtons();
            table.IsEnabled=false;
            var errorsDuringReview = new List<string>();
            foreach (var entry in selected)
            {
                try
                {
                    if (retry) await RetryOriginalWriteAsync(entry);
                    else await DiscardOriginalWriteAsync(entry);
                }
                catch (Exception ex)
                {
                    PCasaDiagnostics.Write("OriginalWrite.ManualReview", ex);
                    errorsDuringReview.Add(entry.Path + ": " + ex.Message);
                }
            }
            acting=false;table.IsEnabled=true;
            Refresh();
            if (errorsDuringReview.Count > 0)
                PcasaDialog.Show(dialog,
                    string.Join(Environment.NewLine, errorsDuringReview.Take(12)),
                    UiLanguage.T("Schreibfehler"), MessageBoxButton.OK,
                    MessageBoxImage.Warning);
        }
        retrySelected.Click += async (_,_) => await Perform(true,false);
        retryAll.Click += async (_,_) => await Perform(true,true);
        discardSelected.Click += async (_,_) => await Perform(false,false);
        discardAll.Click += async (_,_) => await Perform(false,true);
        return (root,Refresh);
    }

    private sealed class OriginalWriteActionEnabledConverter :
        System.Windows.Data.IValueConverter
    {
        internal static readonly OriginalWriteActionEnabledConverter Instance = new();
        public object Convert(object value, Type targetType, object parameter,
            System.Globalization.CultureInfo culture)
            => value is int attempts &&
               attempts >= OriginalWriteFailureRepository.MaximumAttempts;
        public object ConvertBack(object value, Type targetType, object parameter,
            System.Globalization.CultureInfo culture)
            => System.Windows.Data.Binding.DoNothing;
    }

    private async Task RetryOriginalWriteAsync(OriginalWriteFailureRepository.FailedFile issue)
    {
        var errors = _originalWriteFailures;
        if (!errors.Unresolved().Any(entry => entry.Kind == issue.Kind &&
            entry.ImageId == issue.ImageId && entry.PackageKey == issue.PackageKey))
            return; // The row changed while the review dialog was open.
        if (issue.Kind == OriginalWriteFailureRepository.Tags)
        {
            // The latest pending_tag_edits revisions are the only intent.
            // Old retry recipes are never recreated from an obsolete tag set.
            await Task.Run(()=>errors.ClearIfOwned(issue.Kind, issue.ImageId, issue.PackageKey));
            StartPendingTagDrain();
            return;
        }

        if (issue.Kind == OriginalWriteFailureRepository.CaptureDate)
        {
            var stored = errors.OriginalRecipe(issue.PackageKey);
            if (stored is null || stored.Value.Type != "capture-date-from-name-v1")
                throw new InvalidDataException("Originaler Datumsauftrag nicht mehr vorhanden.");
            var originalDate = JsonSerializer.Deserialize<CaptureDateRecipe>(stored.Value.Payload)
                ?? throw new InvalidDataException("Datumsrezept nicht lesbar.");
            var index = Array.IndexOf(originalDate.ImageIds, issue.ImageId);
            if (index < 0) return;
            await QueueCaptureDateRecipe(new CaptureDateRecipe([issue.ImageId],
                [originalDate.Dates[index]], originalDate.MissingOnly));
            await Task.Run(()=>errors.ClearIfOwned(issue.Kind, issue.ImageId, issue.PackageKey));
            return;
        }

        if (errors.HasNewerGpsIntent(issue.PackageKey, issue.ImageId))
        {
            await Task.Run(()=>errors.ClearIfOwned(issue.Kind, issue.ImageId, issue.PackageKey));
            return; // The newer request already superseded this one.
        }
        var recipe = errors.OriginalRecipe(issue.PackageKey);
        if (recipe is null || recipe.Value.Type != "gps-edit-v1")
            throw new InvalidDataException("Originaler GPS-Auftrag nicht mehr vorhanden.");
        var original = JsonSerializer.Deserialize<GpsEditRecipe>(recipe.Value.Payload)
            ?? throw new InvalidDataException("GPS-Rezept nicht lesbar.");
        var retry = new GpsEditRecipe([issue.ImageId], original.Latitude,
            original.Longitude, original.Mode);
        var payload = JsonSerializer.Serialize(retry);
        var key = "gps:retry:" + Guid.NewGuid().ToString("N");
        var task = await _scheduler.AdmitDurablePackageAsync(
            BuildGpsEditPackage(key, payload), "gps-edit-v1", payload,
            SchedulerPriority.ManualAction);
        await Task.Run(()=>errors.ClearIfOwned(issue.Kind, issue.ImageId, issue.PackageKey));
        BeginVisibleManualOperation(key, "GPS in Originaldateien schreiben", 1);
        _ = ObserveGpsEditAsync(task, key,retry.ImageIds);
        await Task.CompletedTask;
    }

    private async Task DiscardOriginalWriteAsync(
        OriginalWriteFailureRepository.FailedFile issue)
    {
        var errors = _originalWriteFailures;
        if (!errors.Unresolved().Any(entry => entry.Kind == issue.Kind &&
            entry.ImageId == issue.ImageId && entry.PackageKey == issue.PackageKey))
            return;
        if (issue.Kind == OriginalWriteFailureRepository.Tags)
        {
            // Tag intents have already changed the DB's gallery projection.
            // Restore the ORIGINAL's keywords before discarding the pending
            // revisions. Never silently leave a false tag in the catalog.
            await _scheduler.RunSessionWriteAsync(
                "tags:discard:" + issue.ImageId + ":" + Guid.NewGuid().ToString("N"),
                token => new ImageTagRepository(_database)
                    .DiscardPendingImageEdits(issue.ImageId, token));
            _ = RefreshPendingTagDotsAsync();
        }
        await Task.Run(()=>errors.ClearIfOwned(issue.Kind, issue.ImageId, issue.PackageKey));
    }
}

