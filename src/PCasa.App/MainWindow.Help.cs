using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Authentication;
using System.Text.Json;
using System.Windows;
using PCasa.App.Services;

namespace PCasa.App;

/// <summary>
/// Release checks are strictly opt-in. GitHub Releases are the only source;
/// no build artifacts, repository commits or guessed versions count as an update.
/// This is the discovery step, not the install/update process.
/// </summary>
public partial class MainWindow
{
    private static readonly HttpClient ReleaseClient = CreateReleaseClient();
    private bool _checkingForUpdates;
    private bool _updateDownloadActive;

    private UpdateDownloadWindow? _upgradeProgressWindow;
    private string? _pendingUpgradeInstaller;

    // Suspend new background admissions only. Never persist an update's
    // transient suspension as a user pause. Normal shutdown owns draining.
    private void SuspendUpdateAdmissions()
    {
        _updateDownloadActive=true;
        _backgroundDebounceTimer?.Stop();
        _backgroundMonitorRefreshTimer?.Stop();
        _cacheMaintenanceTimer?.Stop();
    }

    private void ResumeUpdateAdmissions()
    {
        _updateDownloadActive=false;
        if(_shutdownStarted||Dispatcher.HasShutdownStarted)return;
        _backgroundMonitorRefreshTimer?.Start();
        _cacheMaintenanceTimer?.Start();
        if(_backgroundPending.Count>0&&_backgroundScanSettings?.Enabled==true)
            _backgroundDebounceTimer?.Start();
        QueuePendingInitialScans();
    }

    private static HttpClient CreateReleaseClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PCasa-Windows/0.1");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private static string CurrentProductVersion =>
        typeof(MainWindow).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion ?? "unknown";

    private void HelpAbout_Click(object sender, RoutedEventArgs e)
    {
        // The unique product version, not an optional build SHA, is our
        // published identity on the About screen.
        new PcasaAboutWindow(this, CurrentProductVersion).ShowDialog();
    }

    private async void HelpCheckForUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (_checkingForUpdates) return;
        _checkingForUpdates = true;
        CheckForUpdatesMenuItem.IsEnabled = false;
        try
        {
            var installed = PcasaReleaseVersion.TryParse(CurrentProductVersion);
            if (installed is null)
            {
                PcasaDialog.Show(this,
                    UiLanguage.T("Die installierte Programmversion konnte nicht erkannt werden."),
                    UiLanguage.T("Nach Updates suchen"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // A new release may be visible by tag before a cached list is
            // refreshed. Revalidate on every explicit update check.
            using var releaseRequest = new HttpRequestMessage(HttpMethod.Get,
                "https://api.github.com/repos/jjs-hamburg/PCasa/releases?per_page=40&pcasa_check="+
                Guid.NewGuid().ToString("N"));
            releaseRequest.Headers.CacheControl=new System.Net.Http.Headers.CacheControlHeaderValue
                {NoCache=true,NoStore=true,MaxAge=TimeSpan.Zero};
            using var response = await ReleaseClient.SendAsync(releaseRequest);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync();
            using var json = await JsonDocument.ParseAsync(stream);
            if (json.RootElement.ValueKind != JsonValueKind.Array)
                throw new JsonException("GitHub Releases response is not an array.");

            PcasaReleaseVersion? latest = null;
            string? installerUrl = null;
            string? installerDigest = null;
            long installerBytes = 0;
            foreach (var item in json.RootElement.EnumerateArray())
            {
                if (item.TryGetProperty("draft", out var draft) &&
                    draft.ValueKind == JsonValueKind.True) continue;
                if (!item.TryGetProperty("tag_name", out var tag)) continue;
                var version = PcasaReleaseVersion.TryParse(tag.GetString());
                if (version is null || version.Value.CompareTo(installed.Value) < 0)
                    continue;
                if (latest is not null && version.Value.CompareTo(latest.Value) <= 0)
                    continue;
                // A release is installable only if it contains the exact
                // versioned Windows installer and GitHub's SHA-256 digest.
                // Never use workflow artifacts, a redirect supplied by a
                // release description, or an unverified executable.
                if (!item.TryGetProperty("assets", out var assets) ||
                    assets.ValueKind != JsonValueKind.Array)
                    continue;
                string? candidateUrl = null;
                string? candidateHash = null;
                long candidateBytes = 0;
                foreach (var asset in assets.EnumerateArray())
                {
                    var expectedName = "PCasa-Setup-" + version.Value + ".exe";
                    if (!asset.TryGetProperty("name", out var name) ||
                        name.GetString() != expectedName ||
                        !asset.TryGetProperty("browser_download_url", out var download) ||
                        !Uri.TryCreate(download.GetString(), UriKind.Absolute, out var uri) ||
                        uri.Scheme != Uri.UriSchemeHttps ||
                        !string.Equals(uri.Host, "github.com",
                            StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(uri.AbsolutePath,
                            "/jjs-hamburg/PCasa/releases/download/" +
                            Uri.EscapeDataString(tag.GetString() ?? "") + "/" + expectedName,
                            StringComparison.OrdinalIgnoreCase) ||
                        !asset.TryGetProperty("digest", out var digest) ||
                        digest.GetString() is not { } sha ||
                        !sha.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ||
                        sha.Length != 71 ||
                        !sha[7..].All(Uri.IsHexDigit) ||
                        !asset.TryGetProperty("size", out var size) ||
                        !size.TryGetInt64(out var bytes) ||
                        bytes < 100_000 || bytes > 1_073_741_824)
                        continue;
                    candidateUrl = uri.AbsoluteUri;
                    candidateHash = sha[7..];
                    candidateBytes = bytes;
                    break;
                }
                if (candidateUrl is null) continue;
                latest = version;
                installerUrl = candidateUrl;
                installerDigest = candidateHash;
                installerBytes = candidateBytes;
            }

            if (latest is null || installerUrl is null || installerDigest is null)
            {
                PcasaDialog.Show(this,
                    UiLanguage.T("Es ist keine neuere PCasa-Version als GitHub Release verfügbar."),
                    UiLanguage.T("Nach Updates suchen"),
                    MessageBoxButton.OKCancel, MessageBoxImage.Information);
                return;
            }
            var newer = latest.Value.CompareTo(installed.Value) > 0;
            var result = PcasaDialog.Show(this,
                UiLanguage.T(newer ? "Eine neuere PCasa-Version ist auf GitHub verfügbar." :
                    "Es ist keine neuere PCasa-Version als GitHub Release verfügbar.") +
                Environment.NewLine + $"{UiLanguage.T("Installiert")}: {CurrentProductVersion}" +
                Environment.NewLine + $"{UiLanguage.T("Verfügbar")}: {latest.Value}",
                UiLanguage.T("Nach Updates suchen"),
                newer ? MessageBoxButton.YesNoCancel : MessageBoxButton.OKCancel,
                MessageBoxImage.Information, MessageBoxResult.Cancel,
                new Dictionary<MessageBoxResult, string>
                {
                    [MessageBoxResult.Yes] = UiLanguage.T("Upgrade"),
                    [MessageBoxResult.No] = UiLanguage.T("Setup speichern unter"),
                    [MessageBoxResult.OK] = UiLanguage.T("Setup speichern unter")
                });
            if (result is MessageBoxResult.No or MessageBoxResult.OK)
            {
                var picker = new Microsoft.Win32.SaveFileDialog
                {
                    FileName = "PCasa-Setup-" + latest.Value + ".exe",
                    Filter = "Setup (*.exe)|*.exe",
                    DefaultExt = ".exe",
                    AddExtension = true
                };
                if (picker.ShowDialog(this) != true) return;
                var saved = await DownloadVerifiedInstallerAsync(
                    latest.Value.ToString(), installerUrl, installerDigest, installerBytes);
                if (saved is not null)
                {
                    try { File.Copy(saved, picker.FileName, overwrite: true); }
                    finally { File.Delete(saved); }
                }
                return;
            }
            if (newer && result == MessageBoxResult.Yes)
            {
                // Only truly unsaved edits may prevent a controlled close.
                if (_viewerOpen && !ConfirmCropExit()) return;
                var window=new UpdateDownloadWindow(this,latest.Value.ToString());
                _upgradeProgressWindow=window;
                window.SetPhase("Upgrade wird vorbereitet …");
                window.Show();
                SuspendUpdateAdmissions();
                try
                {
                    _pendingUpgradeInstaller=await DownloadVerifiedInstallerAsync(
                        latest.Value.ToString(),installerUrl,installerDigest,installerBytes,window);
                    if(_pendingUpgradeInstaller is null)return;
                    // Closing still owns the unsaved-edit review. A rejected
                    // close must never leave a launcher waiting for a later exit.
                    if(_cropSavePending)return;
                    window.SetPhase("Laufende Schreibvorgänge werden abgeschlossen …",lockCancel:true);
                    Close();
                }
                finally
                {
                    if(!_shutdownStarted)
                    {
                        var abandoned=_pendingUpgradeInstaller;
                        _pendingUpgradeInstaller=null;
                        _upgradeProgressWindow=null;
                        window.Finish();
                        if(abandoned is not null)
                        {
                            try{File.Delete(abandoned);}
                            catch(IOException ex){PCasaDiagnostics.Write("Update.Cleanup",ex);}
                        }
                        ResumeUpdateAdmissions();
                    }
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
            or JsonException or IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or CryptographicException)
        {
            PCasaDiagnostics.Write("Help.CheckForUpdates", ex);
            PcasaDialog.Show(this,
                UiLanguage.T("Die Updateprüfung ist momentan nicht möglich.") +
                Environment.NewLine + ex.Message +
                (ex.InnerException is null ? "" :
                    Environment.NewLine + ex.InnerException.Message),
                UiLanguage.T("Nach Updates suchen"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _checkingForUpdates = false;
            CheckForUpdatesMenuItem.IsEnabled = true;
        }
    }

    private async Task<string?> DownloadVerifiedInstallerAsync(
        string version,string url,string expectedDigest,long expectedBytes,
        UpdateDownloadWindow? existingWindow=null)
    {
        var downloadWindow=existingWindow??new UpdateDownloadWindow(this,version);
        if(existingWindow is null)downloadWindow.Show();
        try
        {
            return await Task.Run(()=>DownloadInstallerWorkerAsync(
                version,url,expectedDigest,expectedBytes,downloadWindow));
        }
        finally
        {
            if(existingWindow is null)downloadWindow.Finish();
        }
    }

    private async Task<string?> DownloadInstallerWorkerAsync(
        string version,string url,string expectedDigest,long expectedBytes,UpdateDownloadWindow downloadWindow)
    {
        var watch=Stopwatch.StartNew();
        await downloadWindow.SetPhaseAsync("Installer wird heruntergeladen …");
        var folder = Path.Combine(Path.GetTempPath(), "PCasa-Updates");
        var filename = "PCasa-Setup-" + version + "-" + Guid.NewGuid().ToString("N") + ".exe";
        var destination = Path.Combine(folder, filename);
        var partial = destination + ".part";
        var automaticRetryCount = 0;
        try
        {
            Directory.CreateDirectory(folder);
            while (!downloadWindow.Cancellation.IsCancellationRequested)
            {
                try
                {
                // Keep previously received bytes across a recoverable interruption.
                // A server may decline Range; then restart safely from byte zero.
                long offset = File.Exists(partial) ? new FileInfo(partial).Length : 0;
                if (offset > expectedBytes)
                {
                    File.Delete(partial);
                    offset = 0;
                }
                if (offset < expectedBytes)
                {
                    // GitHub assets redirect to CDN hosts. Some satellite,
                    // VPN or TLS-inspecting paths drop encrypted HTTP/2 or
                    // TLS 1.3 records mid-stream (Schannel: decryption
                    // operation failed). Use Windows-supported TLS 1.2 and
                    // HTTP/1.1 for this large binary only. Keep normal
                    // certificate verification and SHA-256 validation.
                    using var handler = new HttpClientHandler
                    {
                        SslProtocols = SslProtocols.Tls12,
                        AutomaticDecompression = DecompressionMethods.None
                    };
                    using var installerClient = new HttpClient(handler)
                    {
                        Timeout = TimeSpan.FromMinutes(30),
                        DefaultRequestVersion = HttpVersion.Version11,
                        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
                    };
                    installerClient.DefaultRequestHeaders.UserAgent.ParseAdd("PCasa-Windows/0.1");
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    if (offset > 0)
                        request.Headers.Range =
                            new System.Net.Http.Headers.RangeHeaderValue(offset, null);
                    using var response = await installerClient.SendAsync(request,
                        HttpCompletionOption.ResponseHeadersRead,
                        downloadWindow.Cancellation);
                    response.EnsureSuccessStatusCode();

                    bool resumed = offset > 0 &&
                        response.StatusCode == HttpStatusCode.PartialContent &&
                        response.Content.Headers.ContentRange?.From == offset &&
                        response.Content.Headers.ContentRange?.Length == expectedBytes;
                    if (response.StatusCode == HttpStatusCode.PartialContent && !resumed)
                        throw new InvalidDataException("Invalid installer Range response.");
                    if (!resumed)
                    {
                        // The response is the complete resource, not a partial.
                        // Discard old bytes only after the new response is accepted.
                        offset = 0;
                    }

                    var remaining = expectedBytes - offset;
                    if (response.Content.Headers.ContentLength is { } length &&
                        length != remaining)
                        throw new InvalidDataException(
                            "Installer download size differs from GitHub release metadata.");

                    await using (var input = await response.Content.ReadAsStreamAsync(
                        downloadWindow.Cancellation))
                    await using (var output = new FileStream(partial,
                        resumed ? FileMode.Append : FileMode.Create,
                        FileAccess.Write, FileShare.None, 131072, useAsync: true))
                    {
                        var buffer = new byte[131072];
                        long transferred = offset;
                        downloadWindow.Update(transferred, expectedBytes);
                        int read;
                        while ((read = await input.ReadAsync(buffer,
                            downloadWindow.Cancellation)) > 0)
                        {
                            await output.WriteAsync(buffer.AsMemory(0, read),
                                downloadWindow.Cancellation);
                            transferred += read;
                            downloadWindow.Update(transferred, expectedBytes);
                            if (transferred > expectedBytes)
                                throw new InvalidDataException(
                                    "Installer exceeds declared size.");
                        }
                        await output.FlushAsync(downloadWindow.Cancellation);
                        if (transferred != expectedBytes)
                            throw new InvalidDataException(
                                "Incomplete PCasa installer download.");
                    }
                }
            downloadWindow.Cancellation.ThrowIfCancellationRequested();
            PCasaDiagnostics.WriteMessage("Update.Download",$"Download complete in {watch.ElapsedMilliseconds} ms.");
            var verification=Stopwatch.StartNew();
            await downloadWindow.SetPhaseAsync("Installer wird überprüft …");
            await using (var verify = new FileStream(partial,FileMode.Open,FileAccess.Read,FileShare.Read,
                131072,FileOptions.Asynchronous|FileOptions.SequentialScan))
            {
                var actual = Convert.ToHexString(await SHA256.HashDataAsync(
                    verify, downloadWindow.Cancellation));
                if (!string.Equals(actual, expectedDigest,
                    StringComparison.OrdinalIgnoreCase))
                    throw new CryptographicException("Installer SHA-256 verification failed.");
            }
            File.Move(partial, destination);
            PCasaDiagnostics.WriteMessage("Update.Verify",$"SHA-256 verified in {verification.ElapsedMilliseconds} ms.");
                return destination;
                }
                catch (Exception ex) when (
                    !downloadWindow.Cancellation.IsCancellationRequested &&
                    ex is HttpRequestException or IOException or
                        CryptographicException or InvalidDataException or TaskCanceledException)
                {
                    PCasaDiagnostics.Write("Update.Download.Interrupted", ex);
                    // The .part file contains only authenticated plaintext
                    // bytes delivered by TLS; the next Range request resumes.
                    // A digest mismatch invalidates that entire prefix.
                    if (ex is CryptographicException && File.Exists(partial))
                        File.Delete(partial);
                    if ((ex is HttpRequestException or IOException or TaskCanceledException) &&
                        automaticRetryCount < 4)
                    {
                        var retryDelay = TimeSpan.FromSeconds(
                            Math.Min(8, 1 << automaticRetryCount));
                        automaticRetryCount++;
                        await downloadWindow.SetPhaseAsync("Installer wird heruntergeladen …");
                        await Task.Delay(retryDelay, downloadWindow.Cancellation);
                        continue;
                    }
                    // Four resumable automatic attempts precede the existing
                    // explicit Retry/Cancel dialog; neither path ever runs an
                    // unverified installer or retains a stale .exe file.
                    automaticRetryCount = 0;
                    if (!await downloadWindow.AskRetryAsync(ex))
                        return null;
                }
            }
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            try { if (File.Exists(partial)) File.Delete(partial); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
    // Start only once the real shutdown has been accepted and its critical
    // work has settled. The helper survives this process and waits for the
    // exact PID, including WPF/CEF cleanup, before launching the same installer.
    private void StartUpgradeHandoff()
    {
        if(_pendingUpgradeInstaller is not { } downloaded)return;
        _pendingUpgradeInstaller=null;
        _upgradeProgressWindow?.SetPhase("PCasa wird beendet …",lockCancel:true);
        static string Quote(string value)=>"'"+value.Replace("'","''",StringComparison.Ordinal)+"'";
        var language=UiLanguage.Current.Code=="en"?"en":"de";
        var command=$$"""
            $ErrorActionPreference='Stop'
            $watch=[System.Diagnostics.Stopwatch]::StartNew()
            $parent=Get-Process -Id {{Environment.ProcessId}} -ErrorAction SilentlyContinue
            $form=$null
            try {
                if ($parent -and -not $parent.HasExited) {
                    Add-Type -AssemblyName System.Windows.Forms
                    Add-Type -AssemblyName System.Drawing
                    $form=New-Object System.Windows.Forms.Form
                    $form.Text='PCasa – Upgrade'
                    $form.ClientSize=New-Object System.Drawing.Size(440,92)
                    $form.StartPosition='CenterScreen'
                    $form.FormBorderStyle='FixedDialog'
                    $form.ControlBox=$false
                    $label=New-Object System.Windows.Forms.Label
                    $label.Text={{Quote(UiLanguage.T("PCasa wird beendet …"))}}
                    $label.SetBounds(14,14,410,24)
                    $bar=New-Object System.Windows.Forms.ProgressBar
                    $bar.Style='Marquee'
                    $bar.SetBounds(14,46,410,16)
                    $form.Controls.Add($label)
                    $form.Controls.Add($bar)
                    $timer=New-Object System.Windows.Forms.Timer
                    $timer.Interval=150
                    $timer.Add_Tick({
                        if ($parent.HasExited) {
                            $timer.Stop()
                            $form.Close()
                        }
                    })
                    $timer.Start()
                    [void]$form.ShowDialog()
                    $timer.Dispose()
                }
            } catch {
                # A failure of the optional handoff presentation must not
                # skip the process wait or the already verified installation.
            }
            if ($parent -and -not $parent.HasExited) { $parent.WaitForExit() }
            if ($form) { $form.Dispose() }
            try {
                Add-Content -LiteralPath {{Quote(PCasaDiagnostics.LogPath)}} -Value ("[Update.Handoff] Parent exit wait: "+$watch.ElapsedMilliseconds+" ms") -Encoding UTF8
            } catch {}
            Start-Process -FilePath {{Quote(downloaded)}} -ArgumentList '/SILENT /SUPPRESSMSGBOXES /NORESTART /PCASAUPGRADE /LANG={{language}}'
            """;
        var start=new ProcessStartInfo("powershell.exe"){UseShellExecute=false,CreateNoWindow=true};
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-STA");
        start.ArgumentList.Add("-WindowStyle");start.ArgumentList.Add("Hidden");
        start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(command)));
        using var helper=Process.Start(start)??throw new IOException("PCasa update launcher could not be started.");
        PCasaDiagnostics.WriteMessage("Update.Handoff","Verified installer launcher started.");
    }

}

/// <summary>
/// User-visible PCasa release syntax: Major.Minor.Alpha|Beta|RC.Build.
/// Stable releases may be named Major.Minor. Numeric Windows resource versions
/// are separate and must never influence the release ordering.
/// </summary>
public readonly record struct PcasaReleaseVersion(
    int Major, int Minor, int Phase, int Build) : IComparable<PcasaReleaseVersion>
{
    public static PcasaReleaseVersion? TryParse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var source = value.Trim().TrimStart('v', 'V');
        var parts = source.Split('.');
        if (parts.Length == 2 &&
            int.TryParse(parts[0], out var majorStable) && majorStable >= 0 &&
            int.TryParse(parts[1], out var minorStable) && minorStable >= 0)
            return new PcasaReleaseVersion(majorStable, minorStable, 3, 0);
        if (parts.Length != 4 ||
            !int.TryParse(parts[0], out var major) || major < 0 ||
            !int.TryParse(parts[1], out var minor) || minor < 0 ||
            !int.TryParse(parts[3], out var build) || build < 1)
            return null;
        var phase = parts[2].ToLowerInvariant() switch
        {
            "alpha" => 0,
            "beta" => 1,
            "rc" => 2,
            _ => -1
        };
        return phase < 0 ? null :
            new PcasaReleaseVersion(major, minor, phase, build);
    }

    public int CompareTo(PcasaReleaseVersion other)
    {
        var major = Major.CompareTo(other.Major);
        if (major != 0) return major;
        var minor = Minor.CompareTo(other.Minor);
        if (minor != 0) return minor;
        var phase = Phase.CompareTo(other.Phase);
        return phase != 0 ? phase : Build.CompareTo(other.Build);
    }

    public override string ToString() =>
        Phase == 3 ? $"{Major}.{Minor}" :
        $"{Major}.{Minor}.{(Phase == 0 ? "Alpha" : Phase == 1 ? "Beta" : "RC")}.{Build}";
}
