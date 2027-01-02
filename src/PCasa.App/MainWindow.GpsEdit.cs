using CefSharp;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private sealed record GpsEditRecipe(long[] ImageIds, double? Latitude,
        double? Longitude, GpsMetadataRepository.EditMode Mode,
        string? AcceptedUtc = null);
    private sealed record PlaceHit(string Name, double Lat, double Lon)
    {
        public override string ToString() => Name;
    }

    private static readonly HttpClient GpsPlaceClient = CreateGpsPlaceClient();
    // Nominatim public API policy: max one explicitly triggered request/sec
    // across all windows; never call it from autocomplete or map movement.
    private static readonly SemaphoreSlim GpsPlaceRequestGate = new(1, 1);
    private static DateTimeOffset _lastGpsPlaceRequest = DateTimeOffset.MinValue;
    private static HttpClient CreateGpsPlaceClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(18) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "PCasa/0.1 (open-source GPS photo manager; https://github.com/jjs-hamburg/PCasa)");
        return client;
    }

    private (double Lat, double Lon)? _gpsDraft;
    private string? _gpsPastedPreviewKey;
    private CancellationTokenSource? _gpsPlaceSearchCancellation;
    private long _gpsPlaceSearchRevision;
    private long _gpsAreaRevision;
    private CancellationTokenSource? _gpsAreaCancellation;
    private HashSet<long>? _gpsAreaFilterIds;
    private readonly HashSet<long> _gpsEditSelectionIds = new();
    private long? _gpsEditFocusedImageId;

    // Called synchronously before the selected photo's async GPS lookup.
    // The draft belongs to the previous photo selection, NOT to the map
    // camera or to the newly focused photo.
    private void ResetGpsEditorOnSelectionChange(IReadOnlyCollection<long> selectedIds)
    {
        // A new focused image within an unchanged multi-selection is also
        // a different photo for location editing. Do not reuse its draft.
        if (_gpsEditSelectionIds.SetEquals(selectedIds) &&
            _gpsEditFocusedImageId == _gallerySelection.FocusedId) return;
        _gpsEditSelectionIds.Clear();
        _gpsEditSelectionIds.UnionWith(selectedIds);
        _gpsEditFocusedImageId = _gallerySelection.FocusedId;
        ClearGpsEditorDraft();
        GpsCoordinatesText.Text = UiLanguage.T("GPS-Positionen werden geladen");
    }

    private void ClearGpsEditorDraft()
    {
        ++_gpsPlaceSearchRevision;
        _gpsPlaceSearchCancellation?.Cancel();
        GpsPlaceResultsPopup.IsOpen = false;
        GpsPlaceResults.ItemsSource = null;
        GpsPlaceSearchBox.Clear();
        GpsPlaceSearchButton.IsEnabled = true;
        _gpsPastedPreviewKey = null;
        _gpsDraft = null;
        GpsDraftCoordinates.Text = string.Empty;
        GpsEditStatus.Text = string.Empty;
        RefreshGpsPasteState();
        GpsPickPositionToggle.IsChecked = false;
        if (_gpsBrowserReady && !_gpsGoogleWebsiteActive &&
            _gpsBrowser is { IsDisposed: false } browser)
            browser.ExecuteScriptAsync("window.pcasaClearDraft?.()");
    }

    private void GpsPlaceSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && GpsPlaceResultsPopup.IsOpen)
        {
            e.Handled = true;
            GpsPlaceResultsPopup.IsOpen = false;
            return;
        }
        if (e.Key == Key.Down && GpsPlaceResultsPopup.IsOpen &&
            GpsPlaceResults.Items.Count > 0)
        {
            e.Handled = true;
            GpsPlaceResults.SelectedIndex = 0;
            GpsPlaceResults.Focus();
            return;
        }
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _ = SearchGpsPlacesAsync();
    }

    private void GpsPlaceSearchClear_Click(object sender, RoutedEventArgs e)
    {
        GpsPlaceSearchBox.Clear();
        GpsPlaceSearchBox.Focus();
    }

    private void GpsPlaceSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        // The clear icon is visual state derived from text, not search state.
        if (GpsPlaceSearchClearButton is not null)
            GpsPlaceSearchClearButton.Visibility =
                string.IsNullOrEmpty(GpsPlaceSearchBox.Text)
                    ? Visibility.Collapsed : Visibility.Visible;
        // A result belongs to the exact search text which produced it.
        // Editing the query invalidates the old list and any in-flight HTTP
        // response, so a stale hit cannot accidentally reposition the map.
        if (GpsPlaceResultsPopup is null || GpsPlaceResults is null) return;
        ++_gpsPlaceSearchRevision;
        _gpsPlaceSearchCancellation?.Cancel();
        GpsPlaceResultsPopup.IsOpen = false;
        GpsPlaceResults.ItemsSource = null;
        GpsPlaceSearchButton.IsEnabled = true;
    }

    private void GpsPlaceSearch_Click(object sender, RoutedEventArgs e)
        => _ = SearchGpsPlacesAsync();

    private async Task SearchGpsPlacesAsync()
    {
        var query = GpsPlaceSearchBox.Text.Trim();
        if (query.Length < 2)
        {
            GpsEditStatus.Text = UiLanguage.T("Mindestens zwei Zeichen für die Ortssuche eingeben.");
            return;
        }
        var version = ++_gpsPlaceSearchRevision;
        GpsPlaceResultsPopup.IsOpen = false;
        GpsPlaceResults.ItemsSource = null;
        // Cancel the previous request; its own finally owns disposal.
        // Disposing a token source while HttpClient still uses its token
        // can break the ongoing cancellation path.
        _gpsPlaceSearchCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _gpsPlaceSearchCancellation = cancellation;
        var stopwatch = Stopwatch.StartNew();
        PCasaDiagnostics.WriteMessage("GPS.PlaceSearch.Start",
            "Request=" + version + "; QueryLength=" + query.Length);
        GpsEditStatus.Text = UiLanguage.T("Ort wird gesucht …");
        GpsPlaceSearchButton.IsEnabled = false;
        try
        {
            // Explicit searches only: no autocomplete requests to Nominatim.
            var url = "https://nominatim.openstreetmap.org/search?format=jsonv2&limit=6&accept-language=" +
                Uri.EscapeDataString(_appearance.Language) + "&q=" +
                Uri.EscapeDataString(query);
            string json;
            await GpsPlaceRequestGate.WaitAsync(cancellation.Token);
            try
            {
                var pause = TimeSpan.FromSeconds(1) -
                    (DateTimeOffset.UtcNow - _lastGpsPlaceRequest);
                if (pause > TimeSpan.Zero)
                    await Task.Delay(pause, cancellation.Token);
                _lastGpsPlaceRequest = DateTimeOffset.UtcNow;
                using var response = await GpsPlaceClient.GetAsync(url, cancellation.Token);
                PCasaDiagnostics.WriteMessage("GPS.PlaceSearch.Http",
                    "Request=" + version + "; Status=" + (int)response.StatusCode +
                    "; ElapsedMs=" + stopwatch.ElapsedMilliseconds);
                response.EnsureSuccessStatusCode();
                json = await response.Content.ReadAsStringAsync(cancellation.Token);
            }
            finally { GpsPlaceRequestGate.Release(); }
            using var doc = JsonDocument.Parse(json);
            var hits = new List<PlaceHit>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (!double.TryParse(item.GetProperty("lat").GetString(),
                    NumberStyles.Float, CultureInfo.InvariantCulture, out var lat) ||
                    !double.TryParse(item.GetProperty("lon").GetString(),
                    NumberStyles.Float, CultureInfo.InvariantCulture, out var lon))
                    continue;
                hits.Add(new PlaceHit(item.GetProperty("display_name").GetString() ??
                    query, lat, lon));
            }
            PCasaDiagnostics.WriteMessage("GPS.PlaceSearch.Success",
                "Request=" + version + "; Hits=" + hits.Count +
                "; ElapsedMs=" + stopwatch.ElapsedMilliseconds);
            if (version != _gpsPlaceSearchRevision || _sidebarMode != "GPS") return;
            GpsPlaceResults.ItemsSource = hits;
            GpsPlaceResultsPopup.IsOpen = hits.Count > 0;
            GpsEditStatus.Text = hits.Count == 0
                ? UiLanguage.T("Kein Ort gefunden.") : UiLanguage.T("Ort auswählen oder auf Karte klicken.");
        }
        catch (OperationCanceledException ex)
        {
            // HttpClient.Timeout throws TaskCanceledException too. It is
            // NOT a user cancellation: leaving "Ort wird gesucht" visible
            // indefinitely made a finite timeout look like a frozen app.
            var superseded = cancellation.IsCancellationRequested ||
                version != _gpsPlaceSearchRevision;
            PCasaDiagnostics.WriteMessage("GPS.PlaceSearch." +
                (superseded ? "Canceled" : "Timeout"),
                "Request=" + version + "; ElapsedMs=" +
                stopwatch.ElapsedMilliseconds + "; " + ex.GetType().Name);
            if (!superseded)
                GpsEditStatus.Text =
                    UiLanguage.T("Ortssuche hat zu lange gedauert. Bitte erneut versuchen.");
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("GPS.PlaceSearch", ex);
            if (version == _gpsPlaceSearchRevision)
                GpsEditStatus.Text = UiLanguage.T("Ortssuche nicht verfügbar (Internetverbindung prüfen).");
        }
        finally
        {
            if (version == _gpsPlaceSearchRevision)
                GpsPlaceSearchButton.IsEnabled = true;
            if (ReferenceEquals(_gpsPlaceSearchCancellation, cancellation))
                _gpsPlaceSearchCancellation = null;
            // Each request owns and releases its token source, including
            // requests superseded while a newer search is already running.
            cancellation.Dispose();
        }
    }

    private void GpsPlaceResults_PreviewMouseLeftButtonUp(object sender,
        MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(GpsPlaceResults, source)
                is not ListBoxItem item ||
            item.DataContext is not PlaceHit hit)
            return;
        e.Handled = true;
        ChooseGpsPlace(hit);
    }

    private void GpsPlaceResults_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            GpsPlaceResultsPopup.IsOpen = false;
            GpsPlaceSearchBox.Focus();
        }
        else if (e.Key == Key.Enter &&
                 GpsPlaceResults.SelectedItem is PlaceHit hit)
        {
            e.Handled = true;
            ChooseGpsPlace(hit);
        }
    }

    private void ChooseGpsPlace(PlaceHit hit)
    {
        GpsPlaceResultsPopup.IsOpen = false;
        GpsPlaceResults.SelectedItem = null;
        GpsPickPositionToggle.IsChecked = true;
        SetGpsDraft(hit.Lat, hit.Lon, recenter: true);
    }

    private void GpsPickPosition_Changed(object sender, RoutedEventArgs e)
    {
        if (!_gpsBrowserReady || _gpsBrowser is null || _gpsGoogleWebsiteActive) return;
        _gpsBrowser.ExecuteScriptAsync("window.pcasaEnablePlacement?.(" +
            (GpsPickPositionToggle.IsChecked == true ? "true" : "false") + ")");
    }

    private void SetGpsDraft(double lat, double lon, bool recenter)
    {
        // A delayed Chromium drag from an inactive GPS sidebar must never
        // create an editable target for another selection.
        if (_sidebarMode != "GPS") return;
        if (!double.IsFinite(lat) || !double.IsFinite(lon) ||
            lat < -90 || lat > 90 || lon < -180 || lon > 180) return;
        _gpsPastedPreviewKey = null;
        _gpsDraft = (lat, lon);
        GpsDraftCoordinates.Text = UiLanguage.Format(
            "Neues GPS-Ziel: {0:F6}°, {1:F6}°", lat, lon);
        GpsEditStatus.Text = UiLanguage.T("Position bereit – GPS einsetzen.");
        RefreshGpsPasteState();
        if (!_gpsBrowserReady || _gpsBrowser is null || _gpsGoogleWebsiteActive) return;
        _gpsBrowser.ExecuteScriptAsync("window.pcasaSetDraft?.(" +
            lat.ToString("R", CultureInfo.InvariantCulture) + "," +
            lon.ToString("R", CultureInfo.InvariantCulture) + "," +
            (recenter ? "true" : "false") + ")");
    }

    private void GpsRemove_Click(object sender, RoutedEventArgs e)
        => _ = CommitGpsEditAsync(GpsMetadataRepository.EditMode.Remove);

    private async Task CommitGpsEditAsync(GpsMetadataRepository.EditMode mode,
        (double Lat, double Lon)? coordinatesOverride = null,
        IReadOnlyCollection<long>? explicitTargetIds = null,
        string? operationKey = null,bool showPastedTarget=false)
    {
        // Gallery and GPS Filmstrip may initiate the SAME durable P0 writer,
        // but they own independent selections. Never mutate one to reuse
        // the other's writing path.
        var ids = (explicitTargetIds ?? _selectedImageIds).Distinct().ToArray();
        if (ids.Length == 0)
        {
            const string reason = "GPS-Auftrag nicht angenommen: Keine Zielfotos ausgewählt.";
            GpsEditStatus.Text = UiLanguage.T(reason);
            StatusText.Text = UiLanguage.T(reason);
            PCasaDiagnostics.WriteMessage("GPS.Edit.Rejected", "No targets selected");
            return;
        }
        GpsWriteError.Visibility=Visibility.Collapsed;
        var draftAtAdmission=_gpsDraft;
        var coordinates = coordinatesOverride ?? draftAtAdmission;
        if (mode != GpsMetadataRepository.EditMode.Remove && coordinates is null)
        {
            GpsEditStatus.Text = UiLanguage.T("Zuerst einen Ort suchen oder auf die Karte klicken.");
            StatusText.Text = GpsEditStatus.Text;
            PCasaDiagnostics.WriteMessage("GPS.Edit.Rejected",
                $"Missing coordinates; TargetCount={ids.Length}; Mode={mode}");
            return;
        }
        try
        {
            // The durable GPS write must be ACCEPTED before any catalog
            // validation or old-error cleanup. A blocked NAS scan must never
            // delay the appearance of this P0 intent in Taskmanager.
            // Eligibility and error cleanup now belong to the v2 recipe.
            var request = new GpsEditRecipe(ids, coordinates?.Lat,
                coordinates?.Lon, mode,
                DateTimeOffset.UtcNow.ToString("O"));
            var key = operationKey ?? "gps:edit:" + Guid.NewGuid().ToString("N");
            var payload = JsonSerializer.Serialize(request);
            BeginVisibleManualOperation(key, "GPS in Originaldateien schreiben", ids.Length);
            Task completion;
            try
            {
                var admissionWatch = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    completion = await _scheduler.AdmitDurableRecipeAsync(
                            key, "gps-edit-v2", payload,
                            SchedulerPriority.ManualAction, SchedulerWorkKind.Catalog);
                }
                finally
                {
                    admissionWatch.Stop();
                    PCasaDiagnostics.WriteMessage("GPS.Edit.Admission",
                        $"Key={key}; Targets={ids.Length}; Mode={mode}; " +
                        $"AdmissionMs={admissionWatch.ElapsedMilliseconds}");
                }
                PCasaDiagnostics.WriteMessage("GPS.Edit.Accepted",
                    $"Key={key}; Targets={ids.Length}; Mode={mode}; Priority=P0");
                // The journal row is now committed: notify the
                // Taskmanager before the worker prepares its many file steps.
                _taskManagerWindow?.RequestRefresh();
            }
            catch
            {
                EndVisibleManualOperation(key);
                throw;
            }
            if (ids.Length > 1)
                StatusText.Text = UiLanguage.Format(
                    "GPS-Auftrag für {0} Bilder gespeichert.", ids.Length);
            // An accepted persistent package owns an immutable coordinate
            // snapshot; keeping its draft in the editor is misleading.
            // An intervening map click belongs to a newer draft.
            bool sameDraft=_gpsDraft==draftAtAdmission;
            if(sameDraft)ClearGpsEditorDraft();
            if(sameDraft&&showPastedTarget&&coordinates is { } target&&_sidebarMode=="GPS")
            {
                _gpsPastedPreviewKey=key;
                GpsDraftCoordinates.Text=UiLanguage.Format("Neues GPS-Ziel: {0:F6}°, {1:F6}°",target.Lat,target.Lon);
                GpsEditStatus.Text=UiLanguage.Format("GPS-Auftrag für {0} Bilder gespeichert.",ids.Length);
                if(_gpsBrowserReady&&_gpsBrowser is not null&&!_gpsGoogleWebsiteActive)
                    _gpsBrowser.ExecuteScriptAsync("window.pcasaSetDraft?.("+target.Lat.ToString("R",CultureInfo.InvariantCulture)+","+target.Lon.ToString("R",CultureInfo.InvariantCulture)+",true)");
            }
            _ = RefreshPendingTagDotsAsync();
            _ = ObserveGpsEditAsync(completion, key, ids);
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("GPS.Edit.Queue", ex);
            GpsEditStatus.Text = ex.Message;
            StatusText.Text = UiLanguage.T("GPS-Auftrag konnte nicht eingereiht werden: ") +
                ex.Message;
        }
    }

    // The v1 factory stays unchanged for old persisted jobs; v2 reserves a
    // step zero for validation and batched failure-ledger reconciliation.
    // A crash can replay that idempotent step without losing any photo intent.
    private SchedulerTaskPackage BuildGpsEditPackageV2(string key, string payload)
        => BuildGpsEditPackageCore(key, payload, validateBeforeWriting: true);

    private SchedulerTaskPackage BuildGpsEditPackage(string key, string payload)
        => BuildGpsEditPackageCore(key, payload, validateBeforeWriting: false);

    private SchedulerTaskPackage BuildGpsEditPackageCore(string key, string payload,
        bool validateBeforeWriting)
    {
        var request = JsonSerializer.Deserialize<GpsEditRecipe>(payload)
            ?? throw new InvalidDataException("GPS-Paket enthält ungültige Daten.");
        if (request.ImageIds.Length == 0 ||
            request.ImageIds.Distinct().Count() != request.ImageIds.Length ||
            request.ImageIds.Any(id => id <= 0) ||
            (request.Mode != GpsMetadataRepository.EditMode.Remove &&
              (request.Latitude is not double lat || request.Longitude is not double lon ||
               !double.IsFinite(lat) || !double.IsFinite(lon) ||
               lat is < -90 or > 90 || lon is < -180 or > 180)))
            throw new InvalidDataException("GPS-Auftrag enthält ungültige Koordinaten.");
        var package = new SchedulerTaskPackage(key);
        if (validateBeforeWriting)
        {
            package.AddStep(token =>
            {
                var unsupported = new List<string>();
                using (var db = _database.OpenConnection())
                {
                    foreach (var chunk in request.ImageIds.Chunk(300))
                    {
                        token.ThrowIfCancellationRequested();
                        using var cmd = db.CreateCommand();
                        var parameters = chunk.Select((_, i) => "$i" + i).ToArray();
                        cmd.CommandText = "SELECT local_path FROM images WHERE id IN (" +
                            string.Join(",", parameters) + ")";
                        for (var i = 0; i < chunk.Length; i++)
                            cmd.Parameters.AddWithValue(parameters[i], chunk[i]);
                        using var rows = cmd.ExecuteReader();
                        while (rows.Read())
                        {
                            var path = rows.GetString(0);
                            var ext = Path.GetExtension(path).ToLowerInvariant();
                            if (!GpsCatalogOperations.SupportsEdit(path))
                                unsupported.Add(Path.GetFileName(path) + " (" + ext + ")");
                        }
                    }
                }
                if (unsupported.Count > 0)
                    throw new InvalidDataException(
                        "Keine Sidecars: GPS-Direktschreiben für diese Formate nicht freigegeben:\n" +
                        string.Join("\n", unsupported.Take(12)));
                // A newer GPS job may have failed after THIS package was
                // accepted. Never discard the newer failure when an older
                // accepted package eventually reaches its preparation step.
                _originalWriteFailures.ClearMany(
                    OriginalWriteFailureRepository.Gps, request.ImageIds,
                    token, request.AcceptedUtc);
                _scheduler.ReportProgress(key, "GPS-Auftrag geprüft",
                    0, request.ImageIds.Length);
                return Task.CompletedTask;
            });
        }
        for (var i = 0; i < request.ImageIds.Length; i++)
        {
            var id = request.ImageIds[i];
            var completed = i + 1;
            package.AddStep(token =>
            {
                string? path = null;
                System.Diagnostics.Stopwatch? firstOriginalWatch = null;
                if (completed == 1)
                {
                    firstOriginalWatch = System.Diagnostics.Stopwatch.StartNew();
                    PCasaDiagnostics.WriteMessage("GPS.Edit.FirstOriginal.Start",
                        $"Key={key}; ImageId={id}");
                }
                var success = TryWriteOriginal(
                    OriginalWriteFailureRepository.Gps, key, id,
                    GetOriginalImagePath(id), token,
                    () => new GpsMetadataRepository(_database).Apply(
                        id, request.Latitude, request.Longitude,
                        request.Mode, token,
                        current =>
                        {
                            path = current;
                            _scheduler.ReportProgress(key,
                                "GPS in Originaldateien schreiben",
                                completed - 1, request.ImageIds.Length, current);
                        }, packageKey: key));
                if (firstOriginalWatch is not null)
                {
                    firstOriginalWatch.Stop();
                    PCasaDiagnostics.WriteMessage("GPS.Edit.FirstOriginal.End",
                        $"Key={key}; ImageId={id}; Success={success}; " +
                        $"DurationMs={firstOriginalWatch.ElapsedMilliseconds}");
                }
                if (success)
                {
                    // TryWriteOriginal also treats superseded/no-op steps as
                    // successful. Publish ONLY the confirmed catalog state
                    // after the original-file reader verified the result.
                    using var verifiedDb = _database.OpenConnection();
                    using var verified = verifiedDb.CreateCommand();
                    verified.CommandText = """
                        SELECT EXISTS(SELECT 1 FROM image_exif
                         WHERE image_id=$id
                           AND (gps_latitude IS NOT NULL OR
                                gps_longitude IS NOT NULL));
                        """;
                    verified.Parameters.AddWithValue("$id", id);
                    var hasGps = Convert.ToInt32(verified.ExecuteScalar()) != 0;
                    if (request.Mode == GpsMetadataRepository.EditMode.Remove &&
                        !hasGps)
                        QueueVerifiedGpsRemoval(id);
                    else if (request.Mode != GpsMetadataRepository.EditMode.Remove &&
                             hasGps)
                        QueueVerifiedGpsPresence(id);
                }
                _scheduler.ReportProgress(key, "GPS in Originaldateien schreiben",
                    completed, request.ImageIds.Length);
                // Refresh in bounded batches, not per original file.
                if (!Dispatcher.HasShutdownStarted &&
                    (completed == 1 || completed % 8 == 0 ||
                     completed == request.ImageIds.Length))
                    _ = Dispatcher.BeginInvoke(new Action(() =>
                        _ = RefreshPendingTagDotsAsync()));
                return Task.CompletedTask;
            });
        }
        return package;
    }

    private async Task ObserveGpsEditAsync(Task completion, string key, long[]? ids)
    {
        string? failure=null;
        try { await completion; }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("GPS.Edit.Package", ex);
            failure=ex.Message;
        }
        finally
        {
            if (!Dispatcher.HasShutdownStarted)
            {
                EndVisibleManualOperation(key);
                if(_gpsPastedPreviewKey==key)ClearGpsEditorDraft();
                _ = RefreshPendingTagDotsAsync();
                // Publish only the affected GPS badges.
                if (_browseInitialized)
                    await RefreshCompletedImageMutationAsync(key,ids);
                if (_sidebarMode == "GPS") await RefreshGpsMapAsync();
                if(failure is not null&&!_shutdownStarted)
                {
                    GpsEditStatus.Text=failure;
                    GpsWriteError.Text=failure;
                    GpsWriteError.Visibility=Visibility.Visible;
                    StatusText.Text=UiLanguage.T("GPS-Auftrag fehlgeschlagen: ")+failure;
                }
            }
        }
    }

    private void GpsShowArea_Click(object sender, RoutedEventArgs e)
    {
        if (_gpsBrowser is null || !_gpsBrowserReady || _gpsGoogleWebsiteActive)
            return;
        _gpsBrowser.ExecuteScriptAsync("window.pcasaReadBounds?.()");
    }

    private async Task ApplyGpsBoundsAsync(double south, double west,
        double north, double east)
    {
        if (_sidebarMode != "GPS" || _browsePageCache is null ||
            south > north || west > east) return;
        var version = ++_gpsAreaRevision;
        _gpsAreaCancellation?.Cancel();
        using var request=new CancellationTokenSource();
        _gpsAreaCancellation=request;
        try
        {
            var ids = await _filterCatalogReader.ReadAsync(token =>
                {
                    var result = new HashSet<long>();
                    using var db = _database.OpenConnection();
                    using var cmd = db.CreateCommand();
                    cmd.CommandText = """
                        SELECT i.id FROM images i
                        JOIN image_exif x ON x.image_id=i.id
                        WHERE x.source_file_size=i.file_size
                          AND x.source_modified_utc_ticks=i.modified_utc_ticks
                          AND x.gps_latitude BETWEEN $s AND $n
                          AND x.gps_longitude BETWEEN $w AND $e;
                        """;
                    cmd.Parameters.AddWithValue("$s", south);
                    cmd.Parameters.AddWithValue("$n", north);
                    cmd.Parameters.AddWithValue("$w", west);
                    cmd.Parameters.AddWithValue("$e", east);
                    using var cancellation=token.Register(()=>cmd.Cancel());
                    using var rows = cmd.ExecuteReader();
                    while (rows.Read())
                    {
                        token.ThrowIfCancellationRequested();
                        result.Add(rows.GetInt64(0));
                    }
                    return result;
                }, () => version == _gpsAreaRevision,cancellationToken:request.Token);
            if (version != _gpsAreaRevision||_sidebarMode!="GPS") return;
            _gpsAreaFilterIds = ids;
            GpsClearAreaButton.IsEnabled = true;
            await ApplyTagFilterAsync(scrollToTop: true,cancellationToken:request.Token);
            if(version!=_gpsAreaRevision)return;
            await RefreshGpsMapAsync();
            // Area-mode changes must republish even when the point set is identical.
            await PublishGpsClustersAsync();
            GpsEditStatus.Text = UiLanguage.Format(
                "{0} Fotos im Kartenausschnitt.", ids.Count);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("GPS.AreaFilter", ex);
            GpsEditStatus.Text = ex.Message;
        }
        finally { if(ReferenceEquals(_gpsAreaCancellation,request))_gpsAreaCancellation=null; }
    }

    private bool ClearGpsAreaFilter()
    {
        ++_gpsAreaRevision;
        _gpsAreaCancellation?.Cancel();
        bool hadFilter=_gpsAreaFilterIds is not null;
        _gpsAreaFilterIds=null;
        GpsClearAreaButton.IsEnabled=false;
        return hadFilter;
    }

    private bool LeaveGpsSidebar()
    {
        if(_sidebarMode!="GPS")return false;
        ClearGpsEditorDraft();
        ++_gpsQueryRevision;
        return ClearGpsAreaFilter();
    }

    private async void GpsClearArea_Click(object sender, RoutedEventArgs e)
    {
        ClearGpsAreaFilter();
        await ApplyTagFilterAsync();
        await RefreshGpsMapAsync();
        await PublishGpsClustersAsync();
    }
}
