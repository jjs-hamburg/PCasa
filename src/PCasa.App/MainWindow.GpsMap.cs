using System.Diagnostics;
using System.Windows.Threading;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CefSharp;
using CefSharp.Wpf;
using PCasa.App.Controls;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private sealed record GpsPoint(long Id, string Name, double Lat, double Lon, bool Selected);
    private static readonly GpsMapProvider[] BuiltInGpsProviders =
    [
        new() { Id = "openfreemap-liberty", Name = "OpenFreeMap · Liberty",
            Format = "style", Url = "https://tiles.openfreemap.org/styles/liberty",
            Attribution = "OpenFreeMap © OpenMapTiles · OpenStreetMap contributors" },
        new() { Id = "openfreemap-positron", Name = "OpenFreeMap · Positron",
            Format = "style", Url = "https://tiles.openfreemap.org/styles/positron",
            Attribution = "OpenFreeMap © OpenMapTiles · OpenStreetMap contributors" },
        new() { Id = "openfreemap-bright", Name = "OpenFreeMap · Bright",
            Format = "style", Url = "https://tiles.openfreemap.org/styles/bright",
            Attribution = "OpenFreeMap © OpenMapTiles · OpenStreetMap contributors" },
        // Freely usable 2016 mosaic (CC BY 4.0). No bundled satellite tiles
        // or proprietary key; MapLibre fetches only visible XYZ tiles.
        new() { Id = "eox-satellite", Name = "Satellit · EOxCloudless 2016",
            Format = "xyz",
            Url = "https://tiles.maps.eox.at/wmts/1.0.0/s2cloudless_3857/default/g/{z}/{y}/{x}.jpg",
            Attribution = "EOxCloudless https://cloudless.eox.at by EOX IT Services GmbH (Contains modified Copernicus Sentinel data 2016 & 2017) · CC BY 4.0" },
        new() { Id = "eox-hybrid", Name = "Hybrid · EOxCloudless 2016",
            Format = "xyz",
            Url = "https://tiles.maps.eox.at/wmts/1.0.0/s2cloudless_3857/default/g/{z}/{y}/{x}.jpg",
            Attribution = "EOxCloudless https://cloudless.eox.at by EOX IT Services GmbH (Contains modified Copernicus Sentinel data 2016 & 2017) · CC BY 4.0 · Overlay © OpenStreetMap contributors, EOX" }
    ];

    private ChromiumWebBrowser? _gpsBrowser;
    private bool _gpsBrowserReady;
    private bool _gpsBrowserInitializationPending;
    private bool _gpsGoogleWebsiteActive;
    private string? _gpsGoogleLoadedUrl;
    private long? _gpsHighlightedImageId;
    private int _gpsSelectionCount;
    private HashSet<long> _gpsFilmstripSelectionSnapshot = [];
    private string? _gpsAppliedProviderId;
    private long _gpsQueryRevision;
    // Catalog queries can restart without changing the current map data.
    // Only actual selection/GPS-point changes invalidate cluster jobs.
    private long _gpsPointRevision;
    private long _gpsMapTransferRevision;
    private IReadOnlyList<GpsPoint> _gpsPoints = [];
    private IReadOnlyList<GpsPhotoCluster> _gpsPresentedClusters = [];
    private long _gpsClusterRequestRevision;
    // While the map is fitting a new selection, ignore moveend-triggered
    // reclusters. The first projection must use the FINAL camera zoom.
    private long _gpsPendingFitQueryRevision = -1;
    // A photo change is navigation, not a command to fit and reset the zoom.
    // Only the first populated GPS view is fitted automatically.
    private bool _gpsPhotoCameraEstablished;
    private double _gpsCurrentMapZoom = 2;
    // The map's own monotonically increasing camera-event sequence.
    // Old queued Chromium messages cannot overwrite a newer viewport.
    private long _gpsCameraRevision = -1;
    private (double Lat, double Lon)? _gpsCurrentCoordinates;

    private IEnumerable<GpsMapProvider> AllGpsProviders()
        => BuiltInGpsProviders.Concat(_appearance.GpsProviders ?? []);

    private GpsMapProvider CurrentGpsProvider()
        => AllGpsProviders().FirstOrDefault(p => p.Id == _appearance.ActiveGpsProviderId)
            ?? BuiltInGpsProviders[0];

    private void InitializeGpsProviderMenu()
    {
        _appearance.GpsProviders ??= [];
        _appearance.GpsProviders = _appearance.GpsProviders
            .Where(GpsMapProvider.IsValid).ToList();
        UpdateGpsProviderMenu();
        InitializeGpsFilmstrip();
        GpsMapHost.SizeChanged += (_, _) =>
        {
            if (!_gpsGoogleWebsiteActive && _gpsBrowserReady &&
                _gpsBrowser is { IsDisposed: false } browser)
                browser.ExecuteScriptAsync("window.pcasaResize?.()");
        };
        Closed += (_, _) =>
        {
            _gpsQueryRevision++;
            _gpsPointRevision++;
            _gpsClusterRequestRevision++;
            _gpsPendingFitQueryRevision = -1;
            _gpsFilmstripRevision++;
            CloseGpsFullscreenImage();
            if (_gpsBrowser is not null)
            {
                _gpsBrowser.JavascriptMessageReceived -= GpsJavascriptMessageReceived;
                _gpsBrowser.Dispose();
                _gpsBrowser = null;
            }
        };
    }

    private const string MapTilerHybridUrl =
        "https://api.maptiler.com/maps/hybrid/style.json?key={key}";
    private const string MapTilerSatelliteUrl =
        "https://api.maptiler.com/maps/satellite-v4/style.json?key={key}";

    private static bool IsPresetMapTilerProvider(GpsMapProvider? provider)
        => provider is not null &&
           (provider.Url.StartsWith(
                "https://api.maptiler.com/maps/hybrid/style.json",
                StringComparison.OrdinalIgnoreCase) ||
            provider.Url.StartsWith(
                "https://api.maptiler.com/maps/satellite-v4/style.json",
                StringComparison.OrdinalIgnoreCase));

    private void UpdateGpsProviderMenu()
    {
        // One compact launcher: source selection and user-owned provider
        // management share the same menu, never a full-width search bar.
        var menu = GpsProviderButton.ContextMenu ?? new ContextMenu();
        menu.Items.Clear();
        var active = CurrentGpsProvider();
        foreach (var provider in AllGpsProviders())
        {
            var item = new MenuItem
            {
                Header = provider.Name,
                Tag = provider.Id,
                IsCheckable = true,
                IsChecked = provider.Id == active.Id
            };
            item.Click += GpsProviderItem_Click;
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var add = new MenuItem { Header = UiLanguage.T("Eigener Kartenanbieter") + " …" };
        add.Click += (_, _) => OpenGpsProviderEditor(null);
        menu.Items.Add(add);
        // An existing MapTiler configuration already appears as a selectable
        // source above, and can be edited via "Kartenanbieter konfigurieren".
        // Never show another "create MapTiler" action that makes duplicates.
        if (!_appearance.GpsProviders.Any(IsPresetMapTilerProvider))
        {
            var mapTiler = new MenuItem
            {
                Header = "MapTiler einrichten (eigener API-Key) …"
            };
            mapTiler.Click += (_, _) => OpenGpsProviderEditor(new GpsMapProvider
            {
                Name = "MapTiler · Hybrid",
                Format = "style",
                Url = MapTilerHybridUrl,
                Attribution = "© MapTiler · © OpenStreetMap contributors"
            });
            menu.Items.Add(mapTiler);
        }
        if (_appearance.GpsProviders.Any(p => p.Id == active.Id))
        {
            var edit = new MenuItem { Header = UiLanguage.T("Kartenanbieter konfigurieren") + " …" };
            edit.Click += GpsProviderSettings_Click;
            menu.Items.Add(edit);
        }
        GpsProviderButton.ContextMenu = menu;
        GpsProviderButton.ToolTip = UiLanguage.T("Kartenanbieter auswählen") + ": " + active.Name;
    }

    private void GpsProviderButton_Click(object sender, RoutedEventArgs e)
    {
        UpdateGpsProviderMenu();
        if (GpsProviderButton.ContextMenu is { } menu)
        {
            menu.PlacementTarget = GpsProviderButton;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }

    private void GpsProviderItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string id }) return;
        if (!AllGpsProviders().Any(p => p.Id == id)) return;
        _appearance.ActiveGpsProviderId = id;
        UpdateGpsProviderMenu();
        SaveAppearance();
        if (_gpsGoogleWebsiteActive)
            ExitGoogleMapsWebsite();
        else
            ApplyGpsMapProvider();
    }

    private void ActivateGpsMap()
    {
        if (_sidebarMode != "GPS" || _gpsBrowser is not null ||
            _gpsBrowserInitializationPending || _shutdownStarted) return;
        // CEF must initialize on the WPF UI thread. Deferring until the first
        // input/layout work is dispatched prevents the entire main window from
        // being held hostage at startup when GPS was previously selected.
        _gpsBrowserInitializationPending = true;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            _gpsBrowserInitializationPending = false;
            if (_sidebarMode == "GPS" && !_shutdownStarted)
                InitializeGpsMapBrowser();
        }), DispatcherPriority.ApplicationIdle);
    }

    private void InitializeGpsMapBrowser()
    {
        if (_gpsBrowser is not null || _shutdownStarted) return;
        try
        {
            if (Cef.IsInitialized is not true)
            {
                var cache = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PCasa", "map-browser-cache");
                Directory.CreateDirectory(cache);
                if (Cef.Initialize(new CefSettings { CachePath = cache }) is not true)
                    throw new InvalidOperationException("CEF initialisation failed.");
            }

            var browser = new ChromiumWebBrowser();
            browser.JavascriptMessageReceived += GpsJavascriptMessageReceived;
            _gpsBrowser = browser;
            GpsMapHost.Children.Insert(0, browser);
            if (_gpsGoogleWebsiteActive)
                NavigateGoogleMapsToSelection();
            else
                LoadPcasaMapDocument(browser);
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("GPS.Map.Initialize", ex);
            GpsMapStatus.Text = UiLanguage.T("Karte ist nicht verfügbar");
            if (_gpsBrowser is not null)
            {
                _gpsBrowser.JavascriptMessageReceived -= GpsJavascriptMessageReceived;
                GpsMapHost.Children.Remove(_gpsBrowser);
                _gpsBrowser.Dispose();
                _gpsBrowser = null;
            }
        }
    }

    private static void LoadPcasaMapDocument(ChromiumWebBrowser browser)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(
            "PCasa.App.Resources.gps-map.html")
            ?? throw new InvalidOperationException("Embedded map is missing.");
        using var reader = new StreamReader(stream);
        var html = reader.ReadToEnd();
        var assembly = Assembly.GetExecutingAssembly();
        using var css = assembly.GetManifestResourceStream(
            "PCasa.App.Resources.maplibre-gl.css");
        using var js = assembly.GetManifestResourceStream(
            "PCasa.App.Resources.maplibre-gl.js");
        if (css is not null && js is not null)
        {
            // Bundled JS/CSS (BSD-3-Clause) work without a CDN. The
            // network is needed only for tiles and optional place search.
            using var cssReader = new StreamReader(css);
            using var jsReader = new StreamReader(js);
            const string cssLink = "<link href=\"https://cdn.jsdelivr.net/npm/maplibre-gl@5.9.0/dist/maplibre-gl.css\" rel=\"stylesheet\">";
            html = html.Replace(cssLink, "<style>" + cssReader.ReadToEnd() +
                "</style>", StringComparison.Ordinal);
            const string scriptSource = "<script src=\"https://cdn.jsdelivr.net/npm/maplibre-gl@5.9.0/dist/maplibre-gl.js\"";
            var first = html.IndexOf(scriptSource, StringComparison.Ordinal);
            var last = first < 0 ? -1 : html.IndexOf("</script>", first, StringComparison.Ordinal);
            if (first < 0 || last < 0)
                throw new InvalidDataException("MapLibre script placeholder is missing.");
            var embeddedScript = jsReader.ReadToEnd().Replace("</script",
                @"<\/script", StringComparison.OrdinalIgnoreCase);
            html = html[..first] + "<script>" + embeddedScript + "</script>" +
                html[(last + "</script>".Length)..];
        }
        if (!browser.LoadHtml(html, "https://pcasa-map.invalid/gps"))
            throw new InvalidOperationException("Local map HTML could not be loaded.");
    }

    // Chromium's callback runs off the WPF thread. No JsonDocument OR
    // JsonElement may cross Dispatcher.BeginInvoke: capture immutable values
    // while the document is alive, and dispatch only this typed snapshot.
    private sealed record GpsMapMessage(
        string Kind, long Id = 0, string? Error = null,
        double? Latitude = null, double? Longitude = null, double? Zoom = null,
        double? South = null, double? West = null, double? North = null,
        double? East = null, int? Received = null, int? SelectedCount = null,
        long Version = 0, long CameraRevision = -1,
        double? ProjectionZoom = null, int? MarkerCount = null);

    private static GpsMapMessage? ParseGpsJavascriptMessage(string message)
    {
        using var document = JsonDocument.Parse(message);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("type", out var type) ||
            type.ValueKind != JsonValueKind.String)
            return null;
        var kind = type.GetString();
        double? Number(string name)
        {
            if (!root.TryGetProperty(name, out var value) ||
                value.ValueKind != JsonValueKind.Number ||
                !value.TryGetDouble(out var number) || !double.IsFinite(number))
                return null;
            return number;
        }
        long CameraRevision()
        {
            return root.TryGetProperty("cameraRevision", out var value) &&
                value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt64(out var revision) && revision >= 0
                    ? revision : -1;
        }
        switch (kind)
        {
            case "ready":
                return new GpsMapMessage("ready");
            case "gps-sync":
            {
                bool ReadInteger(string key, out int value)
                {
                    value = 0;
                    return root.TryGetProperty(key, out var number) &&
                        number.ValueKind == JsonValueKind.Number &&
                        number.TryGetInt32(out value);
                }
                return root.TryGetProperty("version", out var v) &&
                    v.TryGetInt64(out var revision) &&
                    ReadInteger("received", out var total) &&
                    ReadInteger("selected", out var count)
                    ? new GpsMapMessage("gps-sync", Id: revision,
                        Received: total, SelectedCount: count,
                        Zoom: Number("zoom"), ProjectionZoom: Number("projectionZoom"),
                        MarkerCount: ReadInteger("markerCount", out var markers)
                            ? markers : null)
                    : null;
            }
            case "cluster-click":
            {
                return root.TryGetProperty("version", out var clickVersion) &&
                    clickVersion.ValueKind == JsonValueKind.Number &&
                    clickVersion.TryGetInt64(out var rev) &&
                    root.TryGetProperty("id", out var cluster) &&
                    cluster.ValueKind == JsonValueKind.Number &&
                    cluster.TryGetInt64(out var clusterId)
                    ? new GpsMapMessage("cluster-click", Id: clusterId,
                        Version: rev) : null;
            }
            case "gps-overlay-empty":
            {
                return root.TryGetProperty("version", out var v) &&
                    v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var revision) &&
                    root.TryGetProperty("selected", out var s) &&
                    s.ValueKind == JsonValueKind.Number && s.TryGetInt32(out var selected)
                    ? new GpsMapMessage("gps-overlay-empty", Id: revision,
                        SelectedCount: selected,
                        Error: root.TryGetProperty("source", out var source) &&
                            source.ValueKind == JsonValueKind.True
                            ? "source=present" : "source=missing")
                    : null;
            }
            case "error":
                return new GpsMapMessage("error",
                    Error: root.TryGetProperty("message", out var detail) &&
                        detail.ValueKind == JsonValueKind.String
                        ? detail.GetString() : null);
            case "select":
                return new GpsMapMessage("select", Id:
                    root.TryGetProperty("id", out var id) &&
                    id.ValueKind == JsonValueKind.Number &&
                    id.TryGetInt64(out var parsed) ? parsed : 0);
            case "point-group":
            {
                var south = Number("south");
                var north = Number("north");
                var west = Number("west");
                var east = Number("east");
                return root.TryGetProperty("id", out var anchor) &&
                    anchor.TryGetInt64(out var imageId) &&
                    south is >= -90 and <= 90 &&
                    north is >= -90 and <= 90 &&
                    west is >= -180 and <= 180 &&
                    east is >= -180 and <= 180 &&
                    south <= north && west <= east
                    ? new GpsMapMessage("point-group", Id: imageId,
                        South: south, North: north, West: west, East: east)
                    : null;
            }
            case "draft":
            {
                var lat = Number("lat");
                var lon = Number("lon");
                return lat is double && lon is double
                    ? new GpsMapMessage("draft", Latitude: lat, Longitude: lon)
                    : null;
            }
            case "bounds":
            {
                var south = Number("south");
                var west = Number("west");
                var north = Number("north");
                var east = Number("east");
                return south is double && west is double &&
                       north is double && east is double
                    ? new GpsMapMessage("bounds", South: south, West: west,
                        North: north, East: east) : null;
            }
            case "gps-fit-ready":
            {
                var zoom = Number("zoom");
                return root.TryGetProperty("version", out var version) &&
                    version.ValueKind == JsonValueKind.Number &&
                    version.TryGetInt64(out var rev) &&
                    zoom is >= 0 and <= 23
                    ? new GpsMapMessage("gps-fit-ready", Id: rev,
                        Zoom: zoom, CameraRevision: CameraRevision())
                    : null;
            }
            case "gps-projection-stale":
            {
                var zoom = Number("zoom");
                return root.TryGetProperty("version", out var version) &&
                    version.ValueKind == JsonValueKind.Number &&
                    version.TryGetInt64(out var transfer) &&
                    zoom is >= 0 and <= 23
                    ? new GpsMapMessage("gps-projection-stale", Id: transfer,
                        Zoom: zoom, CameraRevision: CameraRevision()) : null;
            }
            case "viewport":
            {
                var lat = Number("lat");
                var lon = Number("lon");
                var zoom = Number("zoom");
                var fitVersion = root.TryGetProperty("fitVersion", out var fit) &&
                    fit.ValueKind == JsonValueKind.Number &&
                    fit.TryGetInt64(out var fitId) ? fitId : -1;
                return lat is double && lon is double && zoom is double
                    ? new GpsMapMessage("viewport", Latitude: lat,
                        Longitude: lon, Zoom: zoom, Version: fitVersion,
                        CameraRevision: CameraRevision()) : null;
            }
            default:
                return null;
        }
    }

    private void GpsJavascriptMessageReceived(object? sender,
        JavascriptMessageReceivedEventArgs e)
    {
        // Only our embedded local map, never the external Google website.
        if (_gpsGoogleWebsiteActive ||
            e.Message is not string message || message.Length > 1024) return;
        GpsMapMessage? data;
        try { data = ParseGpsJavascriptMessage(message); }
        catch (JsonException) { return; }
        if (data is null || Dispatcher.HasShutdownStarted) return;

        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_gpsBrowser is null || _sidebarMode != "GPS" ||
                _gpsGoogleWebsiteActive || Dispatcher.HasShutdownStarted)
                return;
            if (data.Kind == "gps-sync" &&
                data.Id == _gpsMapTransferRevision)
            {
                var expectedSelected = _gpsPoints.Count(p => p.Selected);
                if (data.Received != _gpsPoints.Count ||
                    data.SelectedCount != expectedSelected)
                    PCasaDiagnostics.WriteMessage("GPS.Map.Transfer",
                        $"Map transfer {data.Id}: received {data.Received}/{_gpsPoints.Count}, " +
                        $"selected {data.SelectedCount}/{expectedSelected}");
                // Capture the real first-frame state for large selections.
                // This is bounded by the existing rotating diagnostics log.
                if (expectedSelected >= 1000)
                    PCasaDiagnostics.WriteMessage("GPS.Map.Presented",
                        $"Transfer={data.Id}; Photos={data.Received}; " +
                        $"Markers={data.MarkerCount}; ProjectedZoom={data.ProjectionZoom:R}; " +
                        $"ActualZoom={data.Zoom:R}; Camera={_gpsCameraRevision}");
            }
            else if (data.Kind == "gps-projection-stale" &&
                     data.Id == _gpsMapTransferRevision &&
                     data.Zoom is double actualZoom &&
                     data.CameraRevision >= _gpsCameraRevision)
            {
                // Never rely on a pending-fit flag to suppress recovery.
                // The map already knows its actual camera zoom. A rejected
                // transfer is NOT an acknowledged render; retry via the
                // one existing scheduled cluster projection.
                _gpsCameraRevision = data.CameraRevision;
                _gpsPendingFitQueryRevision = -1;
                _gpsCurrentMapZoom = actualZoom;
                PCasaDiagnostics.WriteMessage("GPS.Map.Reproject",
                    $"Transfer={data.Id}; ActualZoom={actualZoom:R}; " +
                    $"Camera={data.CameraRevision}; Photos={_gpsPoints.Count}");
                _ = PublishGpsClustersAsync();
            }
            else if (data.Kind == "gps-overlay-empty" &&
                     data.Id == _gpsMapTransferRevision &&
                     data.SelectedCount is > 0)
            {
                // A successfully transferred data array is not proof that
                // MapLibre actually rendered the selected overlay. This
                // provider-independent diagnostic is emitted only once per
                // transfer/style when its finished viewport contains no pins.
                PCasaDiagnostics.WriteMessage("GPS.Map.EmptyOverlay",
                    $"Version={data.Id}; Selected={data.SelectedCount}; " +
                    $"{data.Error}; Provider={_appearance.ActiveGpsProviderId}");
            }
            else if (data.Kind == "ready")
            {
                _gpsCameraRevision = -1;
                // A newly loaded map document has not yet fitted a photo.
                // Provider STYLE changes do not emit this handshake.
                _gpsPhotoCameraEstablished = false;
                _gpsBrowserReady = true;
                GpsMapStatus.Visibility = Visibility.Collapsed;
                ApplyGpsMapProvider();
                _gpsBrowser.ExecuteScriptAsync("window.pcasaSetControlsInset?.(" + (_gpsExpanded || _gpsFullscreen ? "true" : "false") + ")");
                _ = PublishGpsClustersAsync(fitSelection: _selectedImageIds.Count > 0);
                // Restore an old viewport ONLY if no current GPS selection
                // owns the camera. Otherwise the transfer's fitBounds must
                // win; a persisted single-photo viewport hid whole continents.
                if (_selectedImageIds.Count == 0 &&
                    _appearance.GpsMapCenterLat is double savedCenterLat &&
                    _appearance.GpsMapCenterLon is double savedCenterLon &&
                    _appearance.GpsMapZoom is double savedZoom)
                    _gpsBrowser.ExecuteScriptAsync("window.pcasaRestoreViewport?.(" +
                        savedCenterLat.ToString("R", CultureInfo.InvariantCulture) + "," +
                        savedCenterLon.ToString("R", CultureInfo.InvariantCulture) + "," +
                        savedZoom.ToString("R", CultureInfo.InvariantCulture) + ")");
                if (_gpsDraft is { } draft)
                    SetGpsDraft(draft.Lat, draft.Lon, recenter: false);
                GpsPickPosition_Changed(this, new RoutedEventArgs());
                if (_appearance.ShowGpxImport) PublishGpxOverlay(false);
            }
            else if (data.Kind == "gps-fit-ready" &&
                     data.Zoom is double finalZoom &&
                     data.Id == _gpsPendingFitQueryRevision &&
                     data.CameraRevision >= _gpsCameraRevision)
            {
                // The one camera-fit acknowledgment starts the ONE existing
                // scheduler projection using the actual displayed zoom.
                _gpsPendingFitQueryRevision = -1;
                _gpsCameraRevision = data.CameraRevision;
                _gpsPhotoCameraEstablished = true;
                _gpsCurrentMapZoom = finalZoom;
                _ = PublishGpsClustersAsync();
            }
            else if (data.Kind == "draft" &&
                     data.Latitude is double dLat &&
                     data.Longitude is double dLon)
            {
                SetGpsDraft(dLat, dLon, recenter: false);
            }
            else if (data.Kind == "bounds" &&
                     data.South is double south &&
                     data.West is double west &&
                     data.North is double north &&
                     data.East is double east)
            {
                _ = ApplyGpsBoundsAsync(south, west, north, east);
            }
            else if (data.Kind == "viewport" &&
                     data.Latitude is double lat &&
                     data.Longitude is double lon &&
                     data.Zoom is double zoom &&
                     lat is >= -90 and <= 90 &&
                     lon is >= -180 and <= 180 &&
                     zoom is >= 0 and <= 23 &&
                     data.CameraRevision >= _gpsCameraRevision)
            {
                _gpsCameraRevision = data.CameraRevision;
                // After a user pans/zooms among photo markers, later photo
                // clicks must not reset that chosen map scale.
                if (_gpsPoints.Count > 0)
                    _gpsPhotoCameraEstablished = true;
                // The map is the owner of camera movements; this only
                // persists them, without changing the displayed camera.
                _appearance.GpsMapCenterLat = lat;
                _appearance.GpsMapCenterLon = lon;
                _appearance.GpsMapZoom = zoom;
                SaveAppearance();
                var matchedFit = _gpsPendingFitQueryRevision >= 0 &&
                    data.Version == _gpsPendingFitQueryRevision;
                var zoomChanged = Math.Abs(zoom - _gpsCurrentMapZoom) > 0.02;
                _gpsCurrentMapZoom = zoom;
                if (matchedFit)
                {
                    // The fit's versioned moveend is a second way to
                    // finish camera fitting without leaving zero markers.
                    _gpsPendingFitQueryRevision = -1;
                    _ = PublishGpsClustersAsync();
                }
                else if (zoomChanged && _gpsPendingFitQueryRevision < 0)
                    _ = PublishGpsClustersAsync();
            }
            else if (data.Kind == "cluster-click")
            {
                ShowGpsClusterById(data.Id, data.Version);
            }
            else if (data.Kind == "select")
            {
                FocusGpsMapPhotoWithoutGalleryNavigation(data.Id);
            }
            else if (data.Kind == "error" && data.Error is not null)
            {
                PCasaDiagnostics.WriteMessage("GPS.Map", data.Error);
                GpsMapStatus.Visibility = Visibility.Visible;
                GpsMapStatus.Text =
                    UiLanguage.T("Kartenanbieter konnte nicht geladen werden");
            }
        }));
    }

    private void ApplyGpsMapProvider()
    {
        if (_gpsGoogleWebsiteActive || !_gpsBrowserReady || _gpsBrowser is null) return;
        var p = CurrentGpsProvider();
        try
        {
            var url = p.ResolveUrl();
            var payload = JsonSerializer.Serialize(new
            {
                id = p.Id, format = p.Format, url, attribution = p.Attribution
            });
            _gpsBrowser.ExecuteScriptAsync("window.pcasaApplyProvider(" + payload + ")");
            _gpsAppliedProviderId = p.Id;
            GpsMapStatus.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("GPS.Map.Provider", ex);
            GpsMapStatus.Visibility = Visibility.Visible;
            GpsMapStatus.Text = UiLanguage.T("Kartenanbieter konnte nicht geladen werden");
        }
    }

    private async Task PublishGpsClustersAsync(bool fitSelection = false)
    {
        if (_gpsGoogleWebsiteActive || !_gpsBrowserReady ||
            _gpsBrowser is not { IsDisposed: false } map) return;
        var pointRevision = _gpsPointRevision;
        // Map display, not the underlying gallery selection, follows the
        // active filmstrip source. Send ONLY that marker to the existing
        // clustering pipeline; simply highlighting one among many leaves
        // the unrelated clusters visible (the reported regression).
        var snapshot = _gpsAreaFilterIds is null && _gpsFilmstripFocusActive &&
            GpsFilmstripList.SelectedItem is GpsFilmstripEntry source
            ? _gpsPoints.Where(p => p.Id == source.Id).ToArray()
            : _gpsPoints.ToArray();
        if (_gpsAreaFilterIds is { } area)
            snapshot = snapshot.Where(p => area.Contains(p.Id)).ToArray();
        var fitPoints = snapshot.Where(p => p.Selected).ToArray();
        if (_gpsAreaFilterIds is null && fitSelection && fitPoints.Length > 0)
        {
            // Old code clustered at the PREVIOUS camera zoom, committed
            // hundreds of overlapping markers, then animated fitBounds.
            // At world scale this created the photographed black patches.
            // Fit first and wait for the exact reported zoom before the
            // existing scheduler computes/publishes its ONE cluster set.
            _gpsPendingFitQueryRevision = pointRevision;
            ++_gpsClusterRequestRevision;
            map.ExecuteScriptAsync("window.pcasaPrepareGpsExtent(" +
                pointRevision + "," +
                fitPoints.Min(p => p.Lat).ToString("R", CultureInfo.InvariantCulture) + "," +
                fitPoints.Min(p => p.Lon).ToString("R", CultureInfo.InvariantCulture) + "," +
                fitPoints.Max(p => p.Lat).ToString("R", CultureInfo.InvariantCulture) + "," +
                fitPoints.Max(p => p.Lon).ToString("R", CultureInfo.InvariantCulture) + ")");
            return;
        }
        var request = ++_gpsClusterRequestRevision;
        var zoom = _gpsCurrentMapZoom;
        try
        {
            // Pure geographical projection in the EXISTING scheduler.
            // No separate job system, map-provider API or original file IO.
            var clustered = await _galleryCatalogReader.ReadAsync(
                cancellation => GpsGeographicClusterer.Cluster(
                    snapshot.Select(p => new GpsPhotoPosition(
                        p.Id, p.Lat, p.Lon)).ToArray(), zoom, cancellation),
                () => request == _gpsClusterRequestRevision &&
                    pointRevision == _gpsPointRevision &&
                    _sidebarMode == "GPS");

            if (request != _gpsClusterRequestRevision ||
                pointRevision != _gpsPointRevision || _sidebarMode != "GPS" ||
                _gpsGoogleWebsiteActive ||
                _gpsBrowser is not { IsDisposed: false } browser)
                return;

            _gpsPresentedClusters = clustered;
            var revision = ++_gpsMapTransferRevision;
            var chunks = clustered.Chunk(150).ToArray();
            var selected = snapshot.Count(p => p.Selected);
            browser.ExecuteScriptAsync("window.pcasaBeginClusters(" +
                revision + "," + chunks.Length + "," + snapshot.Length +
                "," + selected + "," +
                zoom.ToString("R", CultureInfo.InvariantCulture) + ")");
            for (var i = 0; i < chunks.Length; i++)
            {
                var json = JsonSerializer.Serialize(chunks[i].Select(g => new
                {
                    id = g.Id, lat = g.Latitude, lon = g.Longitude,
                    count = g.Count, selected = selected > 0
                }));
                browser.ExecuteScriptAsync("window.pcasaAppendClusters(" +
                    revision + "," + i + "," + json + ")");
            }
            browser.ExecuteScriptAsync("window.pcasaCommitClusters(" + revision + ")");
            if (_gpsHighlightedImageId is long focusedId)
                HighlightGpsPointOnMap(focusedId);

        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { PCasaDiagnostics.Write("GPS.ClusterProjection", ex); }
    }

    // The single bridge from map click identity to the ONE existing
    // filmstrip. A stale map callback cannot display members of a newer
    // zoom/selection. No GPS or photo matching is performed by coordinates.
    private void ShowGpsClusterById(long clusterId, long transferRevision)
    {
        if (transferRevision != _gpsMapTransferRevision) return;
        var cluster = _gpsPresentedClusters.FirstOrDefault(g => g.Id == clusterId);
        if (cluster is null || cluster.ImageIds.Count == 0) return;
        ShowGpsPointGroup(cluster.ImageIds.ToHashSet(), cluster.ImageIds[0]);
        if (cluster.ImageIds.Count == 1 && !_gpsFullscreen)
            ShowGpsPhotoPopup(cluster.ImageIds[0]);
    }

    // GPS point focus is a MAP-only action. Previously the single-photo
    // branch synthesized a gallery thumbnail click AND forcibly restored
    // that photo's scroll anchor. A later/stale Chromium callback could then
    // repeatedly pull the user back to the GPS photo's old folder. This
    // method does not touch BrowseScrollViewer, the tree, gallery selection,
    // or any gallery anchor — regardless of GPS availability.
    private void FocusGpsMapPhotoWithoutGalleryNavigation(long imageId)
    {
        if (imageId <= 0 || !_gpsPoints.Any(point => point.Id == imageId))
            return;
        FocusGpsPhotoForDisplay(imageId);
        if (_gpsFullscreen)
        {
            _gpsHighlightedImageId = imageId;
            GpsPhotoPopup.Visibility = Visibility.Collapsed;
            ShowGpsFullscreenImage(imageId);
        }
        else if (_appearance.ShowGpsFilmstrip || _gpsSelectionCount > 1)
        {
            _gpsHighlightedImageId = imageId;
            if (_appearance.ShowGpsFilmstrip && !_gpsFilmstripFrozen)
            {
                GpsPhotoPopup.Visibility = Visibility.Collapsed;
                _gpsFilmstripUpdating = true;
                try
                {
                    GpsFilmstripList.SelectedItem =
                        _gpsFilmstripEntries.FirstOrDefault(x => x.Id == imageId);
                }
                finally { _gpsFilmstripUpdating = false; }
            }
            else ShowGpsPhotoPopup(imageId);
            HighlightGpsPointOnMap(imageId);
        }
        else
        {
            ShowGpsPhotoPopup(imageId);
            HighlightGpsPointOnMap(imageId);
        }
    }

    private void HighlightGpsPointOnMap(long imageId)
    {
        if (_gpsGoogleWebsiteActive || !_gpsBrowserReady ||
            _gpsBrowser is not { IsDisposed: false } browser) return;
        var cluster = _gpsPresentedClusters.FirstOrDefault(g =>
            g.ImageIds.Contains(imageId));
        if (cluster is null) return;
        browser.ExecuteScriptAsync("window.pcasaHighlightCluster?.(" +
            cluster.Id.ToString(CultureInfo.InvariantCulture) + ")");
    }

    // A filmstrip/map focus change is not a gallery selection change: do
    // not change selected IDs, browse anchor, or the map camera. It DOES
    // change whose GPS coordinates the sidebar shows, and an old draft
    // must not continue to look applicable to the newly focused photo.
    private void FocusGpsPhotoForDisplay(long imageId)
    {
        if (_gpsHighlightedImageId != imageId)
        {
            ClearGpsEditorDraft();
        }
        _gpsHighlightedImageId = imageId;
        // The map can focus a context photo outside the gallery selection.
        // Coordinates belong to the immutable image ID, never to its visual
        // ordinal or its Selected flag. Filmstrip focus changes no selection.
        var photo = _gpsPoints.FirstOrDefault(p => p.Id == imageId);
        if (photo is null)
        {
            // A filmstrip photo can have no GPS. Its focus must NEVER
            // inherit a previous picture's coordinates or Copy-GPS state.
            _gpsCurrentCoordinates = null;
            GpsCoordinatesText.Text = UiLanguage.T("Keine GPS-Koordinaten für die Auswahl");
            GpsCopyButton.IsEnabled = false;
            UpdateGpsGoogleButton();
            return;
        }
        _gpsCurrentCoordinates = (photo.Lat, photo.Lon);
        GpsCoordinatesText.Text = UiLanguage.Format(
            "{0:F6}°, {1:F6}°", photo.Lat, photo.Lon);
        GpsCopyButton.IsEnabled = _selectedImageIds.Count == 1;
        UpdateGpsGoogleButton();
    }

    private async Task RefreshGpsMapAsync()
    {
        if (_sidebarMode != "GPS") return;
        var revision = ++_gpsQueryRevision;
        // A background catalog refresh of the SAME selection must not
        // cancel its in-flight fit and leave a blank world map.
        var selectedIds = _selectedImageIds.ToArray();
        // A map-point filmstrip is a temporary view. Only a REAL change of
        // gallery selection replaces it. Background photo imports may
        // refresh the map repeatedly while the user explores one GPS point.
        var selectionChanged = !_gpsFilmstripSelectionSnapshot.SetEquals(selectedIds);
        if (selectionChanged)
        {
            ++_gpsPointRevision;
            _gpsPendingFitQueryRevision = -1;
            _gpsFilmstripSelectionSnapshot = selectedIds.ToHashSet();
            _gpsFilmstripPointIds = null;
            _gpsFilmstripFocusActive = false;
            _gpsHighlightedImageId = _gallerySelection.FocusedId;
        }
        var stripSourceId = _appearance.ShowGpsFilmstrip &&
            (_gpsFilmstripFrozen || _gpsFilmstripFocusActive) &&
            GpsFilmstripList.SelectedItem is GpsFilmstripEntry stripSource
            ? (long?)stripSource.Id : null;
        // Pinned sources remain available for GPS → Galerie across folders.
        // An unpinned source is available while it owns the map focus.
        // Neither adds the source to the actual gallery targets.
        var includeStripSource = stripSourceId.HasValue &&
            (selectedIds.Length > 0 || _gpsFilmstripFocusActive);
        var queryIds = includeStripSource && !selectedIds.Contains(stripSourceId!.Value)
            ? selectedIds.Append(stripSourceId!.Value).ToArray()
            : selectedIds;
        if (_gpsAreaFilterIds is { } areaIds)
            queryIds = queryIds.Concat(areaIds).Distinct().ToArray();
        // The previous selection's map and coordinates must not masquerade
        // as the newly selected 6,000 photos while catalog reads are queued.
        // Keep the scheduler as the only read owner; publish loading state
        // synchronously, and only publish matching revision results.
        // A same-selection refresh is only an EXIF/catalog revalidation.
        // Do not erase already verified coordinates or their Copy state
        // while background imports contend for the scheduler. A canceled
        // refresh must leave the last committed display usable.
        if (selectionChanged)
        {
            _gpsCurrentCoordinates = null;
            GpsCopyButton.IsEnabled = false;
            GpsCoordinatesText.Text = selectedIds.Length > 1
                ? UiLanguage.Format("GPS für {0:N0} ausgewählte Fotos wird gelesen …", selectedIds.Length)
                : UiLanguage.T("GPS-Positionen werden geladen");
        }
        ResetGpsEditorOnSelectionChange(selectedIds);
        RefreshGpsPasteState();
        // Zero gallery selection means ZERO photo markers, not a fallback
        // query of the first 5,000 GPS rows across the entire catalog.
        // Clear synchronously, even if a catalog query for the old selection
        // is still in flight or the scheduler is busy scanning the NAS.
        if (queryIds.Length == 0)
        {
            var hadMapContent = _gpsPoints.Count > 0 ||
                _gpsPresentedClusters.Count > 0 ||
                _gpsFilmstripPointIds is not null;
            _gpsClusterRequestRevision++;
            _gpsPoints = [];
            _gpsPresentedClusters = [];
            _gpsFilmstripPointIds = null;
            _gpsHighlightedImageId = null;
            _gpsSelectionCount = 0;
            _gpsCurrentCoordinates = null;
            GpsCopyButton.IsEnabled = false;
            GpsRemoveButton.IsEnabled = false;
            GpsReplaceButton.IsEnabled = false;
            UpdateGpsFilmstripControls();
            GpsCoordinatesText.Text = UiLanguage.T("Keine Fotos ausgewählt");
            GpsPhotoPopup.Visibility = Visibility.Collapsed;
            if (GpsFullscreenImageOverlay.Visibility == Visibility.Visible)
                CloseGpsFullscreenImage();
            if (hadMapContent && !_gpsGoogleWebsiteActive && _gpsBrowserReady &&
                _gpsBrowser is { IsDisposed: false } emptyMap)
            {
                var emptyRevision = ++_gpsMapTransferRevision;
                emptyMap.ExecuteScriptAsync("window.pcasaBeginClusters(" +
                    emptyRevision + ",0,0,0);window.pcasaCommitClusters(" +
                    emptyRevision + ")");
            }
            UpdateGpsGoogleButton();
            UpdateGpsFilmstrip();
            return;
        }
        if (selectionChanged && !_gpsGoogleWebsiteActive && _gpsBrowserReady &&
            _gpsBrowser is { IsDisposed: false } map)
        {
            // Only a DIFFERENT gallery selection invalidates the old map.
            // A background import can refresh identical selected IDs many
            // times; clearing on every refresh left one/photo selections
            // blank whenever the scheduler yielded or canceled the query.
            var loadingRevision = ++_gpsMapTransferRevision;
            _gpsClusterRequestRevision++;
            _gpsPresentedClusters = [];
            map.ExecuteScriptAsync("window.pcasaBeginClusters(" +
                loadingRevision + ",0,0,0);window.pcasaCommitClusters(" +
                loadingRevision + ")");
        }
        try
        {
            var mismatchedSources = new List<(long RootId, string Path)>();
            var points = await _galleryCatalogReader.ReadAsync(
                cancellation =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    return ReadGpsPoints(queryIds, cancellation,
                        mismatchedSources);
                },
                () => revision == _gpsQueryRevision && _sidebarMode == "GPS");
            if (revision != _gpsQueryRevision || _sidebarMode != "GPS") return;
            // Never display positions from metadata stored under a different
            // original image. Repair those specific files with the EXISTING
            // background scanner; never force another whole-folder scan.
            if (mismatchedSources.Count > 0)
            {
                PCasaDiagnostics.WriteMessage("GPS.SourceIdentity",
                    $"{mismatchedSources.Count} EXIF catalog rows have another " +
                    "SourceFile; isolated for targeted repair.");
                foreach (var (rootId, path) in mismatchedSources.Distinct())
                    QueueBackgroundChange(new BackgroundFolderChange(
                        rootId, path, BackgroundFolderChangeKind.ScanFile,
                        Recursive: false, ForceExifRefresh: true));
            }
            var galleryTargetIds = selectedIds.ToHashSet();
            // The source may be a separate, previously visited folder.
            // Selected still means a gallery target, except while explicitly
            // focusing the source for map display.
            points = points.Select(p => p with { Selected =
                (_gpsAreaFilterIds is { } area && area.Contains(p.Id)) ||
                galleryTargetIds.Contains(p.Id) ||
                (_gpsFilmstripFocusActive &&
                 stripSourceId == p.Id) }).ToList();
            var pointsChanged = !_gpsPoints.SequenceEqual(points);
            if (pointsChanged) ++_gpsPointRevision;
            _gpsPoints = points;
            var activeSourceFocus = _gpsFilmstripFocusActive
                ? stripSourceId : null;
            var sourceFocusChanged = _gpsLastMapSourceFocusId != activeSourceFocus;
            _gpsLastMapSourceFocusId = activeSourceFocus;
            // Only current selected photo IDs can own the GPS projection.
            // A canceled or obsolete read may never republish older markers.
            PCasaDiagnostics.WriteMessage("GPS.Map.Query",
                $"Revision={revision}; Selected={selectedIds.Length}; " +
                $"GeotaggedSelected={points.Count(p => p.Selected)}; " +
                $"DistinctSelectedPositions={points.Where(p => p.Selected)
                    .Select(p => (p.Lat, p.Lon)).Distinct().Count()}; " +
                $"ZeroZero={points.Count(p => p.Selected && p.Lat == 0 && p.Lon == 0)}");
            var selectedGps = points.Where(p => galleryTargetIds.Contains(p.Id)).ToArray();
            _gpsSelectionCount = selectedIds.Length;
            // Public Google URLs cannot encode arbitrary PCasa photo markers.
            // Never silently represent multiple selected images as one pin.
            var googleMultiSelection = _gpsGoogleWebsiteActive &&
                _gpsSelectionCount > 1;
            if (googleMultiSelection)
                ExitGoogleMapsWebsite();
            if (_gpsHighlightedImageId is long oldId &&
                !points.Any(p => p.Id == oldId))
                _gpsHighlightedImageId = null;
            // Multi-selection retains a focused coordinate for Google Maps
            // and Copy GPS, while MapLibre still renders all selected points.
            var focused = (activeSourceFocus is long activeId
                    ? points.FirstOrDefault(p => p.Id == activeId) : null)
                ?? selectedGps.FirstOrDefault(p => p.Id == _gpsHighlightedImageId)
                ?? selectedGps.FirstOrDefault(p => p.Id == _gallerySelection.FocusedId);
            _gpsCurrentCoordinates = focused is not null
                ? (focused.Lat, focused.Lon)
                : selectedGps.Length == 1
                    ? (selectedGps[0].Lat, selectedGps[0].Lon) : null;
            GpsCopyButton.IsEnabled = _gpsCurrentCoordinates is not null &&
                _selectedImageIds.Count == 1;
            GpsRemoveButton.IsEnabled = selectedIds.Length > 0;
            GpsReplaceButton.IsEnabled = selectedIds.Length > 0 &&
                _gpsDraft.HasValue;
            UpdateGpsFilmstripControls();
            UpdateGpsGoogleButton();
            GpsCoordinatesText.Text = activeSourceFocus is not null &&
                focused is not null
                ? UiLanguage.Format("{0:F6}°, {1:F6}°", focused.Lat, focused.Lon)
                : googleMultiSelection
                ? UiLanguage.T("Mehrfachauswahl in PCasa-Fotokarte")
                : selectedIds.Length > 1
                    ? UiLanguage.Format("GPS: {0:N0} / {1:N0} ausgewählt · {2:N0} Positionen",
                        selectedGps.Length, selectedIds.Length,
                        selectedGps.Select(p => (p.Lat, p.Lon)).Distinct().Count())
                : selectedIds.Length > 0 && selectedGps.Length == 0
                    ? UiLanguage.T("Keine GPS-Koordinaten für die Auswahl")
                : points.Count == 0
                    ? UiLanguage.T("Keine GPS-Koordinaten für die Auswahl")
                    : _gpsCurrentCoordinates is { } coordinate
                        ? UiLanguage.Format("{0:F6}°, {1:F6}°",
                            coordinate.Lat, coordinate.Lon)
                        : UiLanguage.Format("Bilder mit GPS: {0:N0}",
                            selectedGps.Length > 0 ? selectedGps.Length : points.Count);
            if (_gpsGoogleWebsiteActive)
                NavigateGoogleMapsToSelection();
            else if (selectionChanged || pointsChanged || sourceFocusChanged)
            {
                // First GPS view: fit the selection once so its points are
                // visible. After that, changing photos (gallery OR filmstrip)
                // only centers the next point; the user zoom is preserved.
                var firstPhotoFit = !_gpsPhotoCameraEstablished &&
                    points.Any(p => p.Selected);
                var photoChanged = selectionChanged || sourceFocusChanged;
                if (_gpsAreaFilterIds is null && !firstPhotoFit && photoChanged && focused is not null &&
                    _gpsBrowserReady &&
                    _gpsBrowser is { IsDisposed: false } currentMap)
                {
                    // Supersede any earlier fit before focusing this photo.
                    _gpsPendingFitQueryRevision = -1;
                    currentMap.ExecuteScriptAsync("window.pcasaFocusGpsPhoto?.(" +
                        _gpsPointRevision + "," +
                        focused.Lat.ToString("R", CultureInfo.InvariantCulture) + "," +
                        focused.Lon.ToString("R", CultureInfo.InvariantCulture) + ")");
                }
                _ = PublishGpsClustersAsync(fitSelection: firstPhotoFit);
            }
            // An unchanged selection keeps its existing pending projection.
            // Live catalog refreshes cannot starve the GPS renderer.
            if (_appearance.ShowGpsFilmstrip)
                GpsPhotoPopup.Visibility = Visibility.Collapsed;
            else
                SyncGpsPhotoPopupToGallerySelection();
            if (GpsFullscreenImageOverlay.Visibility == Visibility.Visible &&
                GpsFullscreenImageOverlay.Tag is long shownId &&
                !_selectedImageIds.Contains(shownId) &&
                !(_gpsFilmstripFrozen &&
                  _gpsFilmstripEntries.Any(item => item.Id == shownId)))
                CloseGpsFullscreenImage();
            UpdateGpsFilmstrip();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("GPS.Catalog", ex);
            if (revision == _gpsQueryRevision)
                GpsCoordinatesText.Text =
                    UiLanguage.T("Informationen konnten nicht gelesen werden.");
        }
    }

    private List<GpsPoint> ReadGpsPoints(long[] ids,
        CancellationToken cancellation,
        List<(long RootId, string Path)>? mismatchedSources = null)
    {
        var result = new List<GpsPoint>();
        if (ids.Length == 0) return result;
        var selected = ids.ToHashSet();
        var seen = new HashSet<long>();
        using var connection = _database.OpenConnection();

        void Read(string where, long[]? chunk, int maximum,
            int maximumNew)
        {
            if (maximum <= 0 || maximumNew <= 0) return;
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT i.id, i.file_name, x.gps_latitude, x.gps_longitude,
                       i.local_path, i.folder_id,
                       json_extract(x.exif_json,'$.SourceFile')
                FROM images i JOIN image_exif x ON x.image_id = i.id
                WHERE x.gps_latitude BETWEEN -90 AND 90
                  AND x.gps_longitude BETWEEN -180 AND 180
                """ + where + " ORDER BY i.id LIMIT $max";
            command.Parameters.AddWithValue("$max", maximum);
            if (chunk is not null)
                for (var i = 0; i < chunk.Length; i++)
                    command.Parameters.AddWithValue("$p" + i, chunk[i]);
            using var reader = command.ExecuteReader();
            var added = 0;
            while (added < maximumNew && reader.Read())
            {
                cancellation.ThrowIfCancellationRequested();
                var id = reader.GetInt64(0);
                if (!seen.Add(id)) continue;
                var originalPath = reader.GetString(4);
                var exifPath = reader.IsDBNull(6) ? null : reader.GetString(6);
                if (exifPath is not null &&
                    !ImageExifReader.IsSameSourcePath(exifPath, originalPath))
                {
                    // Same image ID, WRONG EXIF source. The gallery/image is
                    // correct; showing the foreign coordinates would be a lie.
                    if (selected.Contains(id))
                        mismatchedSources?.Add((reader.GetInt64(5), originalPath));
                    continue;
                }
                result.Add(new GpsPoint(id, reader.GetString(1),
                    reader.GetDouble(2), reader.GetDouble(3), selected.Contains(id)));
                added++;
            }
        }

        // ALL selected geo-tagged photos must be sent to the map, regardless
        // of total selection size (including folders with >5,000 originals).
        // This is the catalog's stored GPS projection; a tag/GPS write can
        // temporarily change source size without changing existing coordinates.
        foreach (var chunk in ids.Distinct().Chunk(350))
        {
            cancellation.ThrowIfCancellationRequested();
            Read(" AND i.id IN (" + string.Join(",", chunk.Select(
                (_, i) => "$p" + i)) + ")", chunk, chunk.Length, chunk.Length);
        }
        // Only explicitly selected image IDs can enter the GPS projection.
        // Folder changes without a selection never query unrelated GPS rows.
        return result;
    }

    private void SyncGpsPhotoPopupToGallerySelection()
    {
        if (GpsPhotoPopup.Visibility != Visibility.Visible) return;
        var focused = _gallerySelection.FocusedId;
        var selected = _gpsPoints.FirstOrDefault(p => p.Id == focused && p.Selected)
            ?? _gpsPoints.FirstOrDefault(p => p.Selected);
        if (selected is null)
        {
            GpsPhotoPopup.Visibility = Visibility.Collapsed;
            return;
        }
        if (GpsPhotoPopup.Tag is not long previous || previous != selected.Id)
            ShowGpsPhotoPopup(selected.Id);
    }

    private void ShowGpsPhotoPopup(long id)
    {
        var point = _gpsPoints.FirstOrDefault(x => x.Id == id);
        if (point is null) return;
        GpsPhotoPopup.Tag = id;
        GpsPhotoName.Text = point.Name;
        GpsPhotoPreview.Source = null;
        GpsPhotoPreview.Visibility = Visibility.Collapsed;
        // Use already decoded local thumbnail pages. Never open a potentially
        // disconnected NAS original solely to show a map popup.
        if (_browsePageCache is not null)
        {
            for (var i = 0; i < _browseIndex.Count; i++)
                if (_browseIndex[i].ImageId == id)
                {
                    if (_browsePageCache.TryGet(i, out var bitmap) && bitmap is not null)
                    {
                        GpsPhotoPreview.Source = bitmap;
                        GpsPhotoPreview.Visibility = Visibility.Visible;
                    }
                    break;
                }
        }
        GpsPhotoPopup.Visibility = Visibility.Visible;
    }

    private void GpsPhotoClose_Click(object sender, RoutedEventArgs e)
        => GpsPhotoPopup.Visibility = Visibility.Collapsed;

    private void GpsPhotoOpen_Click(object sender, RoutedEventArgs e)
    {
        if (GpsPhotoPopup.Tag is not long id) return;
        // The same GPS gallery display is used for filmstrip and marker
        // previews. Do not enter the normal viewer here, which would replace
        // the user's multi-selection and obscure the map context.
        GpsPhotoPopup.Visibility = Visibility.Collapsed;
        _gpsHighlightedImageId = id;
        HighlightGpsPointOnMap(id);
        ShowGpsFullscreenImage(id);
    }

    private void GpsProviderSettings_Click(object sender, RoutedEventArgs e)
    {
        var provider = _appearance.GpsProviders
            .FirstOrDefault(x => x.Id == _appearance.ActiveGpsProviderId);
        OpenGpsProviderEditor(provider);
    }

    private void OpenGpsProviderEditor(GpsMapProvider? provider)
    {
        var mapTiler = IsPresetMapTilerProvider(provider);
        GpsProviderNameBox.Text = provider?.Name ?? "";
        GpsProviderUrlBox.Text = provider?.Url ?? "";
        GpsProviderAttributionBox.Text = provider?.Attribution ?? "";
        GpsProviderXyzRadio.IsChecked = provider?.Format == "xyz";
        GpsProviderStyleRadio.IsChecked = provider?.Format != "xyz";
        GpsProviderFormatPanel.Visibility = mapTiler
            ? Visibility.Collapsed : Visibility.Visible;
        GpsMapTilerStylePanel.Visibility = mapTiler
            ? Visibility.Visible : Visibility.Collapsed;
        GpsMapTilerSatelliteRadio.IsChecked = mapTiler &&
            provider!.Url.Contains("/maps/satellite-v4/", StringComparison.OrdinalIgnoreCase);
        GpsMapTilerHybridRadio.IsChecked = !mapTiler ||
            GpsMapTilerSatelliteRadio.IsChecked != true;
        GpsProviderUrlLabel.Visibility = mapTiler
            ? Visibility.Collapsed : Visibility.Visible;
        GpsProviderUrlBox.Visibility = mapTiler
            ? Visibility.Collapsed : Visibility.Visible;
        GpsProviderGetKeyButton.Visibility = mapTiler
            ? Visibility.Visible : Visibility.Collapsed;
        GpsProviderKeyBox.Clear(); // Never reveal the existing DPAPI secret.
        GpsProviderError.Text = "";
        GpsProviderEditor.Tag = provider?.Id;
        GpsProviderEditor.Visibility = Visibility.Visible;
    }

    private void GpsProviderGetKey_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(
                "https://cloud.maptiler.com/account/keys/")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("GPS.MapTilerKey", ex);
            GpsProviderError.Text = "MapTiler konnte nicht im Browser geöffnet werden.";
        }
    }

    private void GpsProviderSave_Click(object sender, RoutedEventArgs e)
    {
        var previousId = GpsProviderEditor.Tag as string;
        var old = _appearance.GpsProviders.FirstOrDefault(p => p.Id == previousId);
        var mapTiler = GpsMapTilerStylePanel.Visibility == Visibility.Visible;
        var satellite = GpsMapTilerSatelliteRadio.IsChecked == true;
        var provider = new GpsMapProvider
        {
            Id = old?.Id ?? Guid.NewGuid().ToString("N"),
            Name = mapTiler
                ? satellite ? "MapTiler · Satellit" : "MapTiler · Hybrid"
                : GpsProviderNameBox.Text.Trim(),
            Format = mapTiler || GpsProviderStyleRadio.IsChecked == true
                ? "style" : "xyz",
            Url = mapTiler
                ? satellite ? MapTilerSatelliteUrl : MapTilerHybridUrl
                : GpsProviderUrlBox.Text.Trim(),
            Attribution = GpsProviderAttributionBox.Text.Trim(),
            ProtectedKey = GpsProviderKeyBox.Password.Length > 0
                ? GpsMapProvider.EncryptKey(GpsProviderKeyBox.Password)
                : old?.ProtectedKey ?? ""
        };
        if (!GpsMapProvider.IsValid(provider))
        {
            GpsProviderError.Text = "Ungültiger HTTPS-Kartenanbieter / XYZ-Platzhalter.";
            return;
        }
        if (old is not null) _appearance.GpsProviders.Remove(old);
        _appearance.GpsProviders.Add(provider);
        _appearance.ActiveGpsProviderId = provider.Id;
        GpsProviderKeyBox.Clear();
        GpsProviderEditor.Visibility = Visibility.Collapsed;
        UpdateGpsProviderMenu();
        SaveAppearance();
        ApplyGpsMapProvider();
    }

    private void GpsProviderDelete_Click(object sender, RoutedEventArgs e)
    {
        var provider = _appearance.GpsProviders.FirstOrDefault(
            x => x.Id == GpsProviderEditor.Tag as string);
        if (provider is not null) _appearance.GpsProviders.Remove(provider);
        _appearance.ActiveGpsProviderId = BuiltInGpsProviders[0].Id;
        GpsProviderKeyBox.Clear();
        GpsProviderEditor.Visibility = Visibility.Collapsed;
        UpdateGpsProviderMenu();
        SaveAppearance();
        ApplyGpsMapProvider();
    }

    private void GpsProviderCancel_Click(object sender, RoutedEventArgs e)
    {
        GpsProviderKeyBox.Clear();
        GpsProviderEditor.Visibility = Visibility.Collapsed;
    }

    private static string FormatGpsCoordinates(double lat, double lon) =>
        string.Create(CultureInfo.InvariantCulture, $"{lat:F6}, {lon:F6}");

    private int _gpsCopyFeedbackRevision;
    private async void GpsCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedImageIds.Count!=1||_gpsCurrentCoordinates is not { } p) return;
        try
        {
            Clipboard.SetText(FormatGpsCoordinates(p.Lat,p.Lon));
            RefreshGpsPasteState();
            int revision=++_gpsCopyFeedbackRevision;
            GpsCopyGlyph.Visibility=Visibility.Collapsed;
            GpsCopyConfirmation.Visibility=Visibility.Visible;
            await Task.Delay(900);
            if(revision==_gpsCopyFeedbackRevision&&!_shutdownStarted)
            {GpsCopyGlyph.Visibility=Visibility.Visible;GpsCopyConfirmation.Visibility=Visibility.Collapsed;}
        }
        catch(System.Runtime.InteropServices.ExternalException ex)
        {PCasaDiagnostics.Write("GPS.ClipboardCopy",ex);}
    }

    private static string BuildGoogleMapsWebsiteUrl(double latitude, double longitude)
    {
        if (!double.IsFinite(latitude) || !double.IsFinite(longitude) ||
            latitude is < -90 or > 90 || longitude is < -180 or > 180)
            throw new ArgumentOutOfRangeException(nameof(latitude));
        var value = string.Create(CultureInfo.InvariantCulture,
            $"{latitude:F6},{longitude:F6}");
        // On an embedded, narrow Chromium view, Google's pure map action
        // can display a stack of Home/Work, weather and place suggestions
        // over the map. The tested coordinate search is the less intrusive
        // fallback and keeps the selected location identifiable with a pin.
        // Google does not expose a supported URL switch to hide its full UI.
        return "https://www.google.com/maps/search/?api=1&query=" +
            Uri.EscapeDataString(value);
    }

    private void GpsGoogle_Click(object sender, RoutedEventArgs e)
    {
        // One Google Maps URL identifies one photo, never a multi-selection.
        if (_gpsSelectionCount != 1 || _gpsCurrentCoordinates is not { } gps)
            return;
        try
        {
            // ShellExecute opens the Windows default EXTERNAL browser.
            // Never replace the PCasa map or disturb the gallery selection.
            Process.Start(new ProcessStartInfo(
                BuildGoogleMapsWebsiteUrl(gps.Lat, gps.Lon))
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("GPS.GoogleMapsExternal", ex);
            StatusText.Text = UiLanguage.T("Google Maps konnte nicht geöffnet werden");
        }
    }

    private void NavigateGoogleMapsToSelection()
    {
        if (!_gpsGoogleWebsiteActive ||
            _gpsBrowser is not { IsDisposed: false } browser) return;
        var url = _gpsCurrentCoordinates is { } point
            ? BuildGoogleMapsWebsiteUrl(point.Lat, point.Lon)
            : "about:blank";
        if (string.Equals(url, _gpsGoogleLoadedUrl, StringComparison.Ordinal))
            return;
        _gpsGoogleLoadedUrl = url;
        GpsMapStatus.Visibility = _gpsCurrentCoordinates is null
            ? Visibility.Visible : Visibility.Collapsed;
        GpsMapStatus.Text = UiLanguage.T("Keine GPS-Koordinaten für die Auswahl");
        try { browser.Load(url); }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("GPS.GoogleMapsWebsite", ex);
            GpsMapStatus.Text = UiLanguage.T("Google Maps konnte nicht geladen werden");
            GpsMapStatus.Visibility = Visibility.Visible;
        }
    }

    private void ExitGoogleMapsWebsite()
    {
        if (!_gpsGoogleWebsiteActive) return;
        _gpsGoogleWebsiteActive = false;
        _gpsGoogleLoadedUrl = null;
        _gpsBrowserReady = false;
        UpdateGpsGoogleButton();
        GpsMapStatus.Visibility = Visibility.Visible;
        GpsMapStatus.Text = UiLanguage.T("Karte wird geladen");
        if (_gpsBrowser is { IsDisposed: false } browser)
        {
            try { LoadPcasaMapDocument(browser); }
            catch (Exception ex)
            {
                PCasaDiagnostics.Write("GPS.GoogleMapsReturn", ex);
                GpsMapStatus.Text = UiLanguage.T("Karte ist nicht verfügbar");
            }
        }
    }

    private void UpdateGpsGoogleButton()
    {
        // Keep the existing icon + localized caption from XAML intact.
        // External Google Maps receives one position, never a collection.
        GpsGoogleButton.IsEnabled = _gpsSelectionCount == 1 &&
            _gpsCurrentCoordinates is not null;
        GpsGoogleButton.ToolTip = UiLanguage.T(
            "Google Maps im Standardbrowser öffnen");
    }
}
