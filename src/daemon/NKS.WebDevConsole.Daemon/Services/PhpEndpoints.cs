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

namespace NKS.WebDevConsole.Daemon.Services;

/// <summary>
/// PHP version and extension routes.
/// Moved verbatim out of Program.cs; registered from there at the same
/// point in the pipeline so route order is unchanged.
/// </summary>
internal static class PhpEndpoints
{
    private static readonly SemaphoreSlim ExtensionToggle = new(1, 1);

    /// <summary>
    /// Sets <c>extension=</c>/<c>zend_extension=</c> for one extension in php.ini
    /// lines. Matches the bare name, a php_ prefix, a .dll/.so suffix and a
    /// full path, and keeps the directive kind, so Xdebug and OPcache stay
    /// zend extensions. Unknown extensions are appended.
    /// </summary>
    internal static List<string> PatchExtensionLines(IEnumerable<string> lines, string extName, bool enabled)
    {
        var result = lines.ToList();
        var pattern = new System.Text.RegularExpressions.Regex(
            @"^\s*;?\s*(zend_extension|extension)\s*=\s*""?(?:[^""]*[\\/])?(?:php_)?"
            + System.Text.RegularExpressions.Regex.Escape(extName) + @"(?:\.dll|\.so)?""?\s*$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var found = false;
        for (int i = 0; i < result.Count; i++)
        {
            var m = pattern.Match(result[i]);
            if (!m.Success) continue;
            var directive = result[i].Trim().TrimStart(';').Trim();
            result[i] = enabled ? directive : ";" + directive;
            found = true;
        }
        if (!found)
        {
            var kind = extName is "xdebug" or "opcache" ? "zend_extension" : "extension";
            result.Add("");
            result.Add($"{(enabled ? "" : ";")}{kind}={extName}");
        }
        return result;
    }

    /// <summary>
    /// The PHP version the user picked for new sites. <c>general.defaultPhp</c> is
    /// where the Settings page kept its own copy up to 0.5.9.
    /// </summary>
    internal static string? PreferredVersion(SettingsStore settings) =>
        settings.GetString("php", "activeVersion") is { Length: > 0 } active ? active : settings.GetString("general", "defaultPhp");

    private static void ApplyPreferredActiveVersion(object phpPlugin, SettingsStore settings, ILogger logger)
    {
        var preferred = PreferredVersion(settings);
        if (string.IsNullOrEmpty(preferred)) return;
        try { phpPlugin.GetType().GetMethod("SetActiveVersion")?.Invoke(phpPlugin, [preferred]); }
        catch (Exception ex) { logger.LogDebug(ex, "Saved active PHP {Version} is not installed", preferred); }
    }

    public static void MapPhpEndpoints(this WebApplication app, PluginLoader pluginLoader)
    {
        // PHP versions — delegate to PhpPlugin via reflection. The plugin keeps
        // the active version in memory only, so the user's choice from
        // PUT /api/php/default is stored in settings and re-applied here.
        app.MapGet("/api/php/versions", (SettingsStore settings) =>
        {
            var phpPlugin = pluginLoader.Plugins.FirstOrDefault(p => p.Instance.Id == "nks.wdc.php");
            if (phpPlugin == null) return Results.NotFound();
            var method = phpPlugin.Instance.GetType().GetMethod("GetInstalledVersions");
            if (method == null) return Results.Ok(Array.Empty<object>());
            ApplyPreferredActiveVersion(phpPlugin.Instance, settings, app.Logger);
            try
            {
                var versions = method.Invoke(phpPlugin.Instance, null);
                // Null return would serialize as `null`, which the frontend
                // .map()'s over — normalize to empty array.
                return Results.Ok(versions ?? (object)Array.Empty<object>());
            }
            catch (Exception ex)
            {
                app.Logger.LogWarning(ex, "GetInstalledVersions reflection failed on php plugin");
                return Results.Ok(Array.Empty<object>());
            }
        });

        // Active PHP version for new sites. Body: { "version": "8.4.12" | "8.4" }.
        app.MapPut("/api/php/default", async (HttpContext ctx, SettingsStore settings) =>
        {
            var phpPlugin = pluginLoader.Plugins.FirstOrDefault(p => p.Instance.Id == "nks.wdc.php");
            if (phpPlugin == null) return Results.NotFound(new { error = "PHP plugin not loaded" });
            Dictionary<string, string>? body;
            try { body = await ctx.Request.ReadFromJsonAsync<Dictionary<string, string>>(); }
            catch (JsonException) { return Results.BadRequest(new { error = "Invalid JSON body" }); }
            var version = body?.GetValueOrDefault("version") ?? "";
            var majorMinor = string.Join('.', version.Split('.').Take(2));
            if (!System.Text.RegularExpressions.Regex.IsMatch(majorMinor, @"^\d+\.\d+$"))
                return Results.BadRequest(new { error = "version must look like 8.4 or 8.4.12" });
            var setter = phpPlugin.Instance.GetType().GetMethod("SetActiveVersion");
            if (setter == null) return Results.Problem("PHP plugin cannot switch the active version");
            try { setter.Invoke(phpPlugin.Instance, [majorMinor]); }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is ArgumentException)
            {
                return Results.BadRequest(new { error = $"PHP {majorMinor} is not installed" });
            }
            settings.Set("php", "activeVersion", majorMinor);
            return Results.Ok(new { version = majorMinor });
        });

        // PHP extensions for a given version
        app.MapGet("/api/php/{version}/extensions", async (string version) =>
        {
            var phpPlugin = pluginLoader.Plugins.FirstOrDefault(p => p.Instance.Id == "nks.wdc.php");
            if (phpPlugin == null) return Results.NotFound();
            var method = phpPlugin.Instance.GetType().GetMethod("GetExtensionsForVersion");
            if (method == null) return Results.Ok(Array.Empty<object>());
            try
            {
                if (method.Invoke(phpPlugin.Instance, new object[] { version }) is Task task)
                {
                    await task;
                    var resultProp = task.GetType().GetProperty("Result");
                    var value = resultProp?.GetValue(task);
                    // Normalize null → [] so the frontend's `.map` never throws.
                    return Results.Ok(value ?? (object)Array.Empty<object>());
                }
            }
            catch (Exception ex)
            {
                app.Logger.LogWarning(ex, "GetExtensionsForVersion reflection failed on php plugin for {Version}", version);
            }
            return Results.Ok(Array.Empty<object>());
        });

        // Toggle a PHP extension on/off for a given version: stores the switch, edits
        // every php.ini of that version, then restarts running PHP workers and reloads the
        // running web server. On Windows Apache spawns php-cgi itself (mod_fcgid) and keeps
        // idle workers, so without the reload open sites would stay on the old set.
        //
        // Body: { "enabled": true|false }
        // Path: /api/php/{version}/extensions/{name}  (version is major.minor, e.g. "8.4")
        app.MapPost("/api/php/{version}/extensions/{name}", async (
            string version,
            string name,
            HttpContext ctx,
            PhpExtensionOverrides overrides,
            SiteManager siteManager,
            SitePhpIniWriter siteIni,
            SiteOrchestrator orchestrator,
            IServiceProvider sp,
            ILoggerFactory lf) =>
        {
            // Input validation — extension names are lowercase alnum + underscore.
            if (!System.Text.RegularExpressions.Regex.IsMatch(version, @"^\d+\.\d+$"))
                return Results.BadRequest(new { error = "version must be major.minor, e.g. 8.4" });
            if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"^[a-z0-9_]{1,64}$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                return Results.BadRequest(new { error = "invalid extension name" });

            Dictionary<string, JsonElement>? body;
            try { body = await ctx.Request.ReadFromJsonAsync<Dictionary<string, JsonElement>>(); }
            catch (JsonException) { return Results.BadRequest(new { error = "Invalid JSON body" }); }
            if (body is null || !body.TryGetValue("enabled", out var value)
                || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return Results.BadRequest(new { error = "enabled must be true or false" });
            var enabled = value.GetBoolean();

            var log = lf.CreateLogger("PhpExt");
            // Quick clicks through several switches would otherwise restart PHP and Apache over each other.
            await ExtensionToggle.WaitAsync(ctx.RequestAborted);
            try
            {
                var iniFiles = PhpExtensionIni.Files(version);
                if (iniFiles.Count == 0)
                    return Results.NotFound(new { error = $"No php.ini found for PHP {version}; is that version installed?" });
                try
                {
                    foreach (var ini in iniFiles) PhpExtensionIni.Set(ini, name, enabled);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log.LogWarning(ex, "Failed to switch {Extension} for PHP {Version}", name, version);
                    return Results.Problem($"php.ini of PHP {version} could not be written: {ex.Message}");
                }
                overrides.SetOverride(version, name, enabled);

                // A site with its own PHP settings runs on a copy of the global php.ini.
                foreach (var site in siteManager.Sites.Values.Where(s => s.PhpSettings is not null
                             && (s.PhpVersion == version || s.PhpVersion?.StartsWith(version + ".", StringComparison.Ordinal) == true)))
                {
                    try { siteIni.Write(site); }
                    catch (Exception ex) { log.LogWarning(ex, "Failed to refresh the php.ini of {Domain}", site.Domain); }
                }

                string? warning = null;
                try
                {
                    var phpModule = sp.GetServices<IServiceModule>()
                        .FirstOrDefault(m => m.ServiceId.Equals("php", StringComparison.OrdinalIgnoreCase));
                    if (phpModule is not null
                        && (await phpModule.GetStatusAsync(CancellationToken.None)).State == ServiceState.Running)
                    {
                        await phpModule.StopAsync(CancellationToken.None);
                        await phpModule.StartAsync(CancellationToken.None);
                    }
                }
                catch (Exception ex)
                {
                    log.LogWarning(ex, "Failed to restart PHP after an extension switch");
                    warning = $"PHP did not restart: {ex.Message}";
                }
                if (!await orchestrator.ReloadWebServerAsync())
                    warning = "The web server did not reload; restart it for the change to reach open sites.";

                return Results.Ok(new { version, name, enabled, patchedFiles = iniFiles, warning });
            }
            finally
            {
                ExtensionToggle.Release();
            }
        });
    }
}
