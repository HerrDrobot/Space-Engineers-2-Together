using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SE2Together.Distribution;

public enum UpdateCheckStatus
{
    NotConfigured = 0,
    UpToDate = 1,
    UpdateAvailable = 2,
    NetworkError = 3,
    InvalidManifest = 4,
    ChannelMismatch = 5
}

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    string Message,
    string InstalledVersion,
    UpdateChannel ActiveChannel,
    ReleaseManifest? AvailableManifest);

public sealed record UpdateDownloadResult(
    bool Success,
    string Message,
    string? StagedZipPath,
    ReleaseManifest? Manifest);

/// <summary>
/// Out-of-tick update checker and downloader with strict SemVer, channel, inactivity timeout, and hash checks.
/// </summary>
public static class TogetherUpdater
{
    private static readonly HttpClient SharedHttpClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = true
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    public static TimeSpan DefaultRequestTimeout { get; } = TimeSpan.FromSeconds(15);
    public static TimeSpan DefaultInactivityTimeout { get; } = TimeSpan.FromSeconds(15);

    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(
        string? manifestUrl,
        string installedVersion,
        UpdateChannel activeChannel,
        CancellationToken cancellationToken = default,
        HttpClient? httpClientOverride = null,
        TimeSpan? timeoutOverride = null)
    {
        if (string.IsNullOrWhiteSpace(manifestUrl))
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.NotConfigured,
                "Updatequelle noch nicht eingerichtet.",
                installedVersion,
                activeChannel,
                null);
        }

        if (!SemVerVersion.TryParse(installedVersion, out SemVerVersion currentSemVer))
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.InvalidManifest,
                $"Installierte Version '{installedVersion}' ist ungültig.",
                installedVersion,
                activeChannel,
                null);
        }

        TimeSpan timeout = timeoutOverride ?? DefaultRequestTimeout;
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        string json;
        try
        {
            if (Uri.TryCreate(manifestUrl, UriKind.Absolute, out Uri? uri) && uri.IsFile)
            {
                json = await File.ReadAllTextAsync(uri.LocalPath, timeoutCts.Token).ConfigureAwait(false);
            }
            else if (File.Exists(manifestUrl))
            {
                json = await File.ReadAllTextAsync(manifestUrl, timeoutCts.Token).ConfigureAwait(false);
            }
            else
            {
                HttpClient client = httpClientOverride ?? SharedHttpClient;
                using HttpRequestMessage req = new(HttpMethod.Get, manifestUrl);
                req.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue
                {
                    NoCache = true,
                    NoStore = true
                };
                req.Headers.Pragma.ParseAdd("no-cache");
                using HttpResponseMessage resp = await client.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                json = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.NetworkError,
                "Updateprüfung abgebrochen oder Zeitüberschreitung.",
                installedVersion,
                activeChannel,
                null);
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.NetworkError,
                $"Updateprüfung fehlgeschlagen: {ex.Message}",
                installedVersion,
                activeChannel,
                null);
        }

        ReleaseManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ReleaseManifest>(json, ReleaseManifest.JsonOptions);
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.InvalidManifest,
                $"Ungültiges Updatemanifest: {ex.Message}",
                installedVersion,
                activeChannel,
                null);
        }

        string validationError = "Manifest war leer.";
        if (manifest is null || !manifest.IsValid(out validationError))
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.InvalidManifest,
                $"Updatemanifest abgelehnt: {validationError}",
                installedVersion,
                activeChannel,
                null);
        }

        UpdateChannel manifestChannel = SemVerVersion.ParseChannel(manifest.Channel);
        if (manifestChannel != activeChannel)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.ChannelMismatch,
                $"Kanalwechsel abgelehnt (aktiv: {activeChannel}, Manifest: {manifestChannel}).",
                installedVersion,
                activeChannel,
                null);
        }

        SemVerVersion candidateSemVer = SemVerVersion.Parse(manifest.Version);
        if (candidateSemVer <= currentSemVer)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.UpToDate,
                $"Installierte Version {installedVersion} ist aktuell.",
                installedVersion,
                activeChannel,
                manifest);
        }

        return new UpdateCheckResult(
            UpdateCheckStatus.UpdateAvailable,
            $"Update verfügbar: {manifest.Version} (Kanal: {manifest.Channel}).",
            installedVersion,
            activeChannel,
            manifest);
    }

    public static async Task<UpdateDownloadResult> DownloadAndVerifyPackageAsync(
        ReleaseManifest manifest,
        CancellationToken cancellationToken = default,
        HttpClient? httpClientOverride = null,
        TimeSpan? inactivityTimeoutOverride = null,
        string? installedGameBuild = null)
    {
        if (!manifest.IsValid(out string err, installedGameBuild))
        {
            return new UpdateDownloadResult(false, err, null, null);
        }

        if (string.IsNullOrWhiteSpace(manifest.DownloadUrl))
        {
            return new UpdateDownloadResult(false, "Downloadadresse im Manifest fehlt.", null, null);
        }

        TimeSpan inactivityTimeout = inactivityTimeoutOverride ?? DefaultInactivityTimeout;
        string tempZip = Path.Combine(Path.GetTempPath(), $"SE2Together_Update_{Guid.NewGuid():N}.zip");
        try
        {
            if (Uri.TryCreate(manifest.DownloadUrl, UriKind.Absolute, out Uri? uri) && uri.IsFile)
            {
                File.Copy(uri.LocalPath, tempZip, overwrite: true);
            }
            else if (File.Exists(manifest.DownloadUrl))
            {
                File.Copy(manifest.DownloadUrl, tempZip, overwrite: true);
            }
            else
            {
                HttpClient client = httpClientOverride ?? SharedHttpClient;
                using CancellationTokenSource headerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                headerCts.CancelAfter(inactivityTimeout);

                using HttpResponseMessage resp = await client.GetAsync(
                    manifest.DownloadUrl,
                    HttpCompletionOption.ResponseHeadersRead,
                    headerCts.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                await using Stream src = await resp.Content.ReadAsStreamAsync(headerCts.Token).ConfigureAwait(false);
                await using FileStream dst = File.Create(tempZip);

                byte[] buffer = new byte[64 * 1024];
                while (true)
                {
                    using CancellationTokenSource readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    readCts.CancelAfter(inactivityTimeout);
                    int read = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), readCts.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }
                    await dst.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }
            }

            PackageValidationResult check = PackageValidator.ValidateZipFile(tempZip, manifest, installedGameBuild);
            if (!check.IsValid)
            {
                TryDeleteFile(tempZip);
                return new UpdateDownloadResult(false, $"Heruntergeladenes Paket ungültig: {check.Error}", null, null);
            }

            return new UpdateDownloadResult(true, $"Paket {manifest.Version} heruntergeladen und geprüft.", tempZip, manifest);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(tempZip);
            return new UpdateDownloadResult(false, "Download abgebrochen oder Zeitüberschreitung (keine Daten empfangen).", null, null);
        }
        catch (Exception ex)
        {
            TryDeleteFile(tempZip);
            return new UpdateDownloadResult(false, $"Download fehlgeschlagen: {ex.Message}", null, null);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Ignore cleanup failure.
        }
    }
}
