using System.Text.Json;
using System.Net;
using System.Net.NetworkInformation;
using Dapper;
using NKS.WebDevConsole.Daemon.Plugin;
using NKS.WebDevConsole.Daemon.Services;
using NKS.WebDevConsole.Daemon.Sites;
using NKS.WebDevConsole.Daemon.Binaries;
using NKS.WebDevConsole.Daemon.Backup;
using NKS.WebDevConsole.Daemon.Config;
using NKS.WebDevConsole.Daemon.Data;
using NKS.WebDevConsole.Daemon.Mcp;
using NKS.WebDevConsole.Daemon.Cloudflare;
using NKS.WebDevConsole.Daemon.Ssl;
using NKS.WebDevConsole.Daemon.Hosts;
using NKS.WebDevConsole.Daemon.Deploy;
using CliWrap.Buffered;
using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Core.Models;
using NKS.WebDevConsole.Core.Services;

namespace NKS.WebDevConsole.Daemon.Config;

/// <summary>
/// Settings read/update routes.
/// Moved verbatim out of Program.cs; registered from there at the same
/// point in the pipeline so route order is unchanged.
/// </summary>
internal static class SettingsEndpoints
{
    public static void MapSettingsEndpoints(this WebApplication app)
    {
        // Settings CRUD
        app.MapGet("/api/settings", async (Database db) =>
        {
            using var conn = db.CreateConnection();
            var rows = await conn.QueryAsync<dynamic>("SELECT category, key, value FROM settings");
            var stored = rows.Select(r => new KeyValuePair<string, string>((string)r.category + "." + (string)r.key, (string)r.value));
            return Results.Ok(SettingsKeys.ForRead(stored));
        });

        // Settings → Ports asks before saving a port another process listens on.
        app.MapGet("/api/ports/check", (int port) =>
        {
            if (port is < 1 or > 65535) return Results.BadRequest(new { error = "port must be 1-65535" });
            var conflict = PortConflictDetector.CheckPort(port);
            return Results.Ok(new { port, inUse = conflict is not null, ownerPid = conflict?.OwnerPid, ownerName = conflict?.OwnerProcessName });
        });

        app.MapPut("/api/settings", async (
            HttpContext ctx, Database db,
            NKS.WebDevConsole.Core.Interfaces.IDeployEventBroadcaster eventsBus) =>
        {
            // Frontend sends mixed-type JSON — booleans for toggles, numbers for
            // timeouts, strings for URLs. Hard-typing to Dictionary<string,string>
            // rejected any non-string value with a 500 (JsonException: "could not
            // be converted to string"). Read as JsonElement and stringify here so
            // the storage layer stays TEXT-only (simple schema) but the API is
            // permissive.
            Dictionary<string, JsonElement>? raw;
            try
            {
                raw = await ctx.Request.ReadFromJsonAsync<Dictionary<string, JsonElement>>();
            }
            catch (JsonException ex)
            {
                return Results.BadRequest(new { error = $"Invalid JSON body: {ex.Message}" });
            }
            if (raw == null) return Results.BadRequest();

            var malformed = raw.Keys.Where(k => !SettingsKeys.TrySplit(k, out _, out _)).ToList();
            if (malformed.Count > 0)
                return Results.BadRequest(new { error = $"Setting names must look like category.key: {string.Join(", ", malformed)}" });

            var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in raw)
            {
                settings[k] = v.ValueKind switch
                {
                    JsonValueKind.String => v.GetString() ?? "",
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.Null => "",
                    JsonValueKind.Number => v.GetRawText(),
                    // Objects/arrays → store as JSON string. The read side can parse
                    // it back. This keeps richer types usable without a schema change.
                    _ => v.GetRawText(),
                };
            }

            using var conn = db.CreateConnection();
            conn.Open();
            // Wrap the batch in a transaction so a sync-pull that touches many
            // keys is atomic: either all rows land or none do. Without this, a
            // partial failure (disk full, connection reset) could leave the
            // settings table with a half-applied snapshot where some keys are
            // from the new device and others are stale.
            using var tx = conn.BeginTransaction();
            HashSet<string> changed;
            try
            {
                var stored = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in await conn.QueryAsync<dynamic>("SELECT category, key, value FROM settings", transaction: tx))
                    stored[$"{row.category}.{row.key}"] = (string)row.value;
                changed = SettingsKeys.Changed(stored, settings);

                // An address stored by an older version may come back unchanged with the rest of the form.
                if (changed.Contains("daemon.catalogUrl")
                    && SettingsStore.CatalogUrlProblem(settings["daemon.catalogUrl"]) is { } problem)
                {
                    tx.Rollback();
                    return Results.BadRequest(new { error = problem, code = "catalog_url_not_allowed" });
                }
                if (ServicePortSettings.Problem(changed, key => settings.GetValueOrDefault(key) ?? stored.GetValueOrDefault(key)) is { } portProblem)
                {
                    tx.Rollback();
                    return Results.BadRequest(new { error = portProblem, code = "port_not_allowed" });
                }

                foreach (var (compositeKey, value) in settings)
                {
                    SettingsKeys.TrySplit(compositeKey, out var category, out var key);
                    await conn.ExecuteAsync(
                        "INSERT INTO settings (category, key, value) VALUES (@Category, @Key, @Value) ON CONFLICT(category, key) DO UPDATE SET value = @Value, updated_at = strftime('%Y-%m-%dT%H:%M:%fZ', 'now')",
                        new { Category = category, Key = key, Value = value },
                        transaction: tx);
                }
                tx.Commit();
            }
            catch
            {
                tx.Rollback();
                throw;
            }

            // Phase 7.5+++ — broadcast mcp:settings-changed when any mcp.* key
            // was touched in this batch so live MCP pages (Kinds, Hub, Settings
            // open in another tab) re-fetch and reflect the change without
            // operator hitting Refresh. Lists the affected keys for telemetry.
            var mcpKeys = settings.Keys.Where(k => k.StartsWith("mcp.", StringComparison.OrdinalIgnoreCase)).ToList();
            if (mcpKeys.Count > 0)
            {
                try { await eventsBus.BroadcastAsync("mcp:settings-changed", new { keys = mcpKeys }); }
                catch { /* best-effort SSE — never block the save path */ }
            }

            // Deploy.* settings changes broadcast
            // their own SSE event so DeploySettingsPanel + Settings.vue popovers
            // refresh readiness without polling. Today only useLegacyHostHandlers
            // matters for popovers; future deploy.* keys (timeouts, default
            // hooks, etc.) get the same live-refresh for free.
            var deployKeys = settings.Keys.Where(k => k.StartsWith("deploy.", StringComparison.OrdinalIgnoreCase)).ToList();
            if (deployKeys.Count > 0)
            {
                try { await eventsBus.BroadcastAsync("deploy:settings-changed", new { keys = deployKeys }); }
                catch { /* best-effort SSE — never block the save path */ }
            }

            // Move the affected services to the new ports; the setting alone reaches no running process.
            // Only values that really changed count, so saving the whole form does not restart anything.
            var portKeys = changed.Where(k => k.StartsWith("ports.", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (portKeys.Length > 0)
            {
                var sp = ctx.RequestServices;
                var logger = sp.GetRequiredService<ILogger<Program>>();
                var tracker = sp.GetRequiredService<ServiceRunTracker>();
                foreach (var module in sp.GetServices<IServiceModule>())
                {
                    if (!ServicePortSettings.For(module.ServiceId).Any(m => portKeys.Contains(m.Key, StringComparer.OrdinalIgnoreCase)))
                        continue;
                    // Each vhost names the port it listens on, so they are written again before the web server starts.
                    var vhosts = module.ServiceId.ToLowerInvariant() is "apache" or "caddy" or "nginx"
                        && portKeys.Any(ServicePortSettings.ChangesVhosts);
                    try
                    {
                        var outcome = await ServicePortChange.ApplyAsync(module,
                            key => portKeys.Contains(key, StringComparer.OrdinalIgnoreCase) ? settings[key] : null,
                            tracker,
                            vhosts ? () => RegenerateVhostsAsync(module, sp.GetService<ISiteRegistry>(), logger) : null);
                        if (outcome.Error is { } error)
                            logger.LogWarning("{Service} did not take over the new port: {Error}", module.ServiceId, error);
                    }
                    catch (Exception ex)
                    {
                        // The settings are stored; the service takes them over on its next start.
                        logger.LogWarning(ex, "Port change of {Service} failed", module.ServiceId);
                    }
                }
            }

            return Results.Ok(settings);
        });
    }

    /// <summary>Writes the vhost of every enabled site again; one site that fails does not stop the others.</summary>
    internal static async Task<int> RegenerateVhostsAsync(IServiceModule webServer, ISiteRegistry? registry, ILogger logger)
    {
        if (registry is null || webServer.GetType().GetMethod("GenerateVhostAsync") is not { } generate) return 0;
        var written = 0;
        foreach (var site in registry.Sites.Values)
        {
            if (!site.Enabled || InstalledPhp.MissingFor(site) is not null) continue;
            try
            {
                if (generate.Invoke(webServer, [site, CancellationToken.None]) is Task task) await task;
                written++;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "The vhost of {Domain} was not written for the new port", site.Domain);
            }
        }
        logger.LogInformation("{Count} vhost(s) of {Service} written for the new port", written, webServer.ServiceId);
        return written;
    }
}
