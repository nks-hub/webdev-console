using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace NKS.WebDevConsole.Daemon.Services;

/// <summary>
/// Keeps the catalog's view of this device's last_seen_at fresh so the
/// cloud admin UI shows "online" instead of "offline". The catalog
/// considers a device online when last_seen_at is less than 5 min
/// old. The heartbeat must never go to /api/v1/sync/config: that route
/// replaces the device's stored configuration with whatever it is sent. A heartbeat every 60 s keeps the device comfortably inside that
/// window with room for one missed beat + network jitter.
/// </summary>
public sealed class CatalogHeartbeatService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    private readonly IHttpClientFactory _http;
    private readonly SettingsStore _settings;
    private readonly ILogger<CatalogHeartbeatService> _logger;

    public CatalogHeartbeatService(
        IHttpClientFactory http,
        SettingsStore settings,
        ILogger<CatalogHeartbeatService> logger)
    {
        _http = http;
        _settings = settings;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Short initial delay so bootstrap (DB migrate, plugin init,
        // catalog sync) settles before we open an outbound HTTP call.
        // 3 s is fast enough that a user who just launched the app sees
        // their device appear "online" in the cloud admin UI within a
        // few seconds — not 15 s later.
        try { await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken); }
        catch (OperationCanceledException) { return; }

        // The device row is created by the config push right after sign-in.
        // Failure is not surfaced: the next-tick retry is our queue, and the
        // catalog being offline is not a user-visible concern.
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SendHeartbeatAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Debug log only — don't let a flaky catalog spam Error
                // and don't let TaskCanceledException during host shutdown
                // escape up to the BackgroundService exception handler
                // (which would StopHost and kill the daemon).
                _logger.LogDebug(ex, "Catalog heartbeat skipped");
            }

            try
            {
                await Task.Delay(Interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                // Expected on app shutdown. Swallow so BackgroundService
                // doesn't get an unhandled exception and trigger StopHost
                // cascade — we want the host to shut down cleanly.
                return;
            }
        }
    }

    internal async Task SendHeartbeatAsync(CancellationToken ct)
    {
        var token = _settings.GetString("sync", "accountToken");
        if (string.IsNullOrWhiteSpace(token)) return;  // not signed in

        var deviceId = _settings.GetString("sync", "deviceId");
        if (string.IsNullOrWhiteSpace(deviceId)) return;  // first-run guard

        var catalogUrl = (_settings.CatalogUrl ?? "https://wdc.nks-hub.cz").TrimEnd('/');
        using var client = _http.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(10);
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        var url = $"{catalogUrl}/api/v1/devices/{Uri.EscapeDataString(deviceId)}/heartbeat";
        using var resp = await client.PostAsync(url, content: null, ct);

        // 404/405: the device has not pushed a configuration yet, or the
        // catalog predates the heartbeat route. Neither is worth a log line a minute.
        if (resp.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed)
        {
            _logger.LogDebug("Catalog heartbeat not accepted ({Status})", (int)resp.StatusCode);
            return;
        }

        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized
         || resp.StatusCode == System.Net.HttpStatusCode.Forbidden)
        {
            _logger.LogDebug("Catalog heartbeat got {Status}: token expired, pausing", (int)resp.StatusCode);
            return;
        }

        // Non-2xx (other than auth) → surface at Information so a path
        // regression (e.g. someone changes the catalog route again) is
        // visible without the operator having to lower log level.
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogInformation(
                "Catalog heartbeat → {Status} {Url}",
                (int)resp.StatusCode,
                url);
            return;
        }

        _logger.LogDebug("Catalog heartbeat → {Status}", (int)resp.StatusCode);
    }
}
