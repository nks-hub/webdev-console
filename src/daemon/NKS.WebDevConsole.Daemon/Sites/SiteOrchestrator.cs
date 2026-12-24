using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Core.Models;
using NKS.WebDevConsole.Daemon.Hosts;
using NKS.WebDevConsole.Daemon.Plugin;
using NKS.WebDevConsole.Daemon.Services;

namespace NKS.WebDevConsole.Daemon.Sites;

/// <summary>
/// Coordinates per-site setup across loaded plugins: generates the Apache vhost,
/// ensures PHP is running for the requested version, and reloads Apache.
/// Calls into plugin types via reflection because plugins are loaded into
/// isolated <see cref="System.Runtime.Loader.AssemblyLoadContext"/> instances.
/// </summary>
public sealed class SiteOrchestrator
{
    internal const string HostsBlockBegin = ManagedHostsBlock.Begin;
    internal const string HostsBlockEnd = ManagedHostsBlock.End;

    private readonly ILogger<SiteOrchestrator> _logger;
    private readonly IServiceProvider _sp;

    // One gate per domain so two applies of the same site (PUT save, the
    // explicit /apply endpoint, rollback, reapply-all) cannot interleave their
    // vhost/reload/hosts steps. Different domains still apply in parallel.
    // Domains are case-insensitive, matching SiteManager's lookup.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _applyLocks =
        new(StringComparer.OrdinalIgnoreCase);

    // Latest apply outcome per site, kept for the lifetime of the daemon.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SiteApplyResult> _lastApply =
        new(StringComparer.OrdinalIgnoreCase);

    public SiteOrchestrator(ILogger<SiteOrchestrator> logger, IServiceProvider sp)
    {
        _logger = logger;
        _sp = sp;
    }

    /// <summary>The most recent apply result of every site that has been applied since the daemon started.</summary>
    public IReadOnlyCollection<SiteApplyResult> LastApplyResults => _lastApply.Values.ToList();

    private static readonly string[] HttpdIds = ["apache", "nginx"];

    /// <summary>
    /// Reloads every running web server once; used after applying a batch of
    /// sites with <c>reloadWebServer: false</c>. Returns false when a reload failed.
    /// </summary>
    public async Task<bool> ReloadWebServerAsync()
    {
        var ok = true;
        foreach (var module in _sp.GetServices<IServiceModule>()
                     .Where(m => HttpdIds.Contains(m.ServiceId, StringComparer.OrdinalIgnoreCase)))
        {
            try
            {
                if ((await module.GetStatusAsync(CancellationToken.None)).State == ServiceState.Running)
                    await module.ReloadAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to reload {Module} after applying a batch of sites", module.ServiceId);
                ok = false;
            }
        }
        return ok;
    }

    /// <summary>
    /// Rewrites only the vhosts of the given sites and reloads the web server once. For changes
    /// outside the site config (a removed PHP version, a revoked certificate) that leave vhosts
    /// naming files which no longer exist; one such vhost makes the whole Apache config invalid.
    /// </summary>
    public async Task RefreshVhostsAsync(IReadOnlyCollection<SiteConfig> sites)
    {
        var apache = _sp.GetServices<IServiceModule>()
            .FirstOrDefault(m => m.ServiceId.Equals("apache", StringComparison.OrdinalIgnoreCase));
        if (apache is null || sites.Count == 0) return;
        foreach (var site in sites)
        {
            var gate = _applyLocks.GetOrAdd(site.Domain, static _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync();
            try
            {
                var result = new SiteApplyResult(site.Domain);
                await WriteVhostAsync(apache, site, result, CancellationToken.None);
                // Only the vhost was written, so the other steps keep their last outcome. A vhost
                // that failed before and works now has to be announced too.
                _lastApply.TryGetValue(site.Domain, out var last);
                if (result.Success && last?.Steps.Any(s => s is { Name: "vhost", Status: SiteApplyStep.Failed }) != true) continue;
                var merged = last?.Without("vhost") ?? new SiteApplyResult(site.Domain);
                merged.Add(result.Steps);
                await PublishApplyResultAsync(merged);
            }
            finally
            {
                gate.Release();
            }
        }
        await ReloadWebServerAsync();
    }

    /// <summary>
    /// Generates the site's Apache vhost, or removes it when the site's PHP version is not
    /// installed: that vhost would stop Apache from loading any site.
    /// </summary>
    private async Task WriteVhostAsync(IServiceModule apache, SiteConfig site, SiteApplyResult result, CancellationToken ct)
    {
        try
        {
            if (InstalledPhp.MissingFor(site) is { } version)
            {
                await InvokeAsync(apache, "RemoveVhostAsync", new object[] { site.Domain, ct });
                _logger.LogWarning("PHP {Version} is not installed, no vhost written for {Domain}", version, site.Domain);
                result.Fail("vhost", $"PHP {version} is not installed. Install it or choose another version for this site.");
                return;
            }
            await InvokeAsync(apache, "GenerateVhostAsync", new object[] { site, ct });
            result.Ok("vhost");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to generate vhost for {Domain}", site.Domain);
            result.Fail("vhost", ex.Message);
        }
    }

    /// <summary>
    /// Applies a site config: generate Apache vhost, ensure PHP is running, reload Apache.
    /// When <see cref="SiteConfig.Enabled"/> is false, removes all active vhosts for the
    /// site instead of generating new ones, then reloads the web server. SSL cert and
    /// php.ini writing still run (no harm, they are not routed to).
    /// With <paramref name="reloadWebServer"/> false the Apache reload is left to
    /// the caller (<see cref="ReloadWebServerAsync"/>), so applying many sites
    /// restarts Apache once instead of once per site. <paramref name="updateHosts"/>
    /// does the same for the hosts file (<see cref="UpdateHostsAfterBatchAsync"/>),
    /// whose write may ask for elevation.
    /// </summary>
    public async Task<SiteApplyResult> ApplyAsync(SiteConfig site, CancellationToken ct = default, bool reloadWebServer = true, bool updateHosts = true)
    {
        var gate = _applyLocks.GetOrAdd(site.Domain, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // The site may have been changed or deleted since the caller read it: a batch works
            // through a list, and two saves may arrive here in the opposite order.
            if (_sp.GetService<SiteManager>() is { } registry)
            {
                if (registry.Get(site.Domain) is not { } current)
                {
                    var gone = new SiteApplyResult(site.Domain);
                    gone.Skip("vhost", "the site no longer exists");
                    return gone;
                }
                site = current;
            }
            return await ApplyCoreAsync(site, ct, reloadWebServer, updateHosts);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<SiteApplyResult> ApplyCoreAsync(SiteConfig site, CancellationToken ct, bool reloadWebServer, bool updateHosts)
    {
        _logger.LogInformation("Orchestrating site {Domain}...", site.Domain);
        var result = new SiteApplyResult(site.Domain);

        if (!site.Enabled)
        {
            var failures = await RemoveVhostsForDisabledSiteAsync(site.Domain, reloadWebServer, ct);
            foreach (var (step, detail) in failures)
                result.Fail(step, detail);
            if (!failures.Any(f => f.Step == "vhost"))
                result.Ok("vhost", "site disabled — vhosts removed");
            await StopNodeAsync("StopSiteAsync", site.Domain, ct);
            await SyncCloudflareStepAsync(site.Domain, result, ct);
            _logger.LogInformation("Site {Domain} is disabled — vhost removal finished ({Failed} failed step(s))",
                site.Domain, failures.Count);
            await PublishApplyResultAsync(result);
            return result;
        }

        // 0. Auto-detect PHP version from .php-version file in docroot
        // (Herd/Valet zero-config model). Only overrides when the user
        // hasn't explicitly set a version AND a .php-version file exists.
        if (string.IsNullOrEmpty(site.PhpVersion) && site.NodeUpstreamPort == 0)
        {
            var detected = SiteManager.DetectPhpVersion(site.DocumentRoot);
            if (detected is not null)
            {
                _logger.LogInformation("Auto-detected PHP {Version} from .php-version for {Domain}",
                    detected, site.Domain);
                site.PhpVersion = detected;
                // Persist so the site config reflects the auto-detected version
                try { await _sp.GetRequiredService<SiteManager>().UpdateAsync(site); }
                catch (Exception ex)
                {
                    _logger.LogWarning("Cannot save the detected PHP version of {Domain}: {Error}", site.Domain, ex.Message);
                }
            }
        }

        var modules = _sp.GetServices<IServiceModule>().ToList();

        // 1. SSL — make sure a certificate exists FIRST so the Apache vhost generator
        // can embed the cert/key paths in the rendered HTTPS VirtualHost block.
        // Previously this step ran AFTER vhost generation, which meant the
        // first apply always produced an HTTP-only vhost (cert didn't exist
        // yet) and a second reapply was required to pick up the SSL block.
        if (site.SslEnabled)
        {
            try
            {
                var pluginLoader = _sp.GetService<PluginLoader>();
                var sslPlugin = pluginLoader?.Plugins.FirstOrDefault(p => p.Instance.Id == "nks.wdc.ssl");
                if (sslPlugin is not null && _sp.GetService<NKS.WebDevConsole.Daemon.Binaries.BinaryManager>() is { } binaries)
                    await NKS.WebDevConsole.Daemon.Ssl.SslEndpoints.EnsurePluginSeesMkcertAsync(
                        sslPlugin.Instance, binaries.ListInstalled("mkcert").Count > 0);
                var aliasesForCert = site.Aliases ?? Array.Empty<string>();
                var certDir = Path.Combine(NKS.WebDevConsole.Core.Services.WdcPaths.SslRoot, "sites", site.Domain);
                if (sslPlugin != null && ExistingCertCovers(certDir, site.Domain, aliasesForCert, DateTime.UtcNow,
                        Path.Combine(NKS.WebDevConsole.Daemon.Ssl.SslEndpoints.MkcertCaRoot(), "rootCA.pem")))
                {
                    // Re-issuing on every apply made each daemon start run mkcert for all
                    // sites (slow start, a new certificate every time). Keep a valid one.
                    result.Ok("ssl");
                }
                else if (sslPlugin != null)
                {
                    var genMethod = sslPlugin.Instance.GetType().GetMethod("GenerateCert");
                    if (genMethod != null)
                    {
                        var aliases = site.Aliases ?? Array.Empty<string>();
                        var task = (Task)genMethod.Invoke(sslPlugin.Instance, new object[] { site.Domain, aliases })!;
                        await task;
                        var resultProp = task.GetType().GetProperty("Result");
                        var certResult = resultProp?.GetValue(task);
                        if (certResult != null)
                        {
                            _logger.LogInformation("SSL certificate generated for {Domain}", site.Domain);
                            result.Ok("ssl");
                        }
                        else
                        {
                            _logger.LogWarning("SSL certificate generation returned null for {Domain} — mkcert may not be installed", site.Domain);
                            result.Fail("ssl", "certificate generation returned nothing — is mkcert installed?");
                        }
                    }
                }
                else
                {
                    _logger.LogWarning("SSL plugin not loaded — skipping cert generation for {Domain}", site.Domain);
                    result.Fail("ssl", "SSL plugin not loaded");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to generate SSL certificate for {Domain}", site.Domain);
                result.Fail("ssl", ex.Message);
            }
        }

        // 1c. Per-site PHP overrides — write ~/.wdc/sites-php/{domain}/php.ini
        // before the vhost is generated so the template can reference its
        // path via FcgidInitialEnv PHPRC. If PhpSettings is null the writer
        // returns null and no vhost directive is emitted. Every PHP site also
        // gets conf.d/10-wdc-site-log.ini, its own PHP error log for PHP_INI_SCAN_DIR.
        try
        {
            var phpIniWriter = _sp.GetService<SitePhpIniWriter>();
            var wroteIni = phpIniWriter?.Write(site) is not null;
            phpIniWriter?.WriteSiteLog(site);
            if (wroteIni) result.Ok("phpIni");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to write per-site php.ini for {Domain}", site.Domain);
            result.Fail("phpIni", ex.Message);
        }

        // 2. Apache — generate vhost file via reflection (cross-ALC boundary).
        // Runs AFTER SSL so the template can pick up the freshly-written
        // cert/key paths and render the HTTPS VirtualHost block correctly.
        var apacheModule = modules.FirstOrDefault(m =>
            m.ServiceId.Equals("apache", StringComparison.OrdinalIgnoreCase));
        if (apacheModule is not null)
        {
            await WriteVhostAsync(apacheModule, site, result, ct);
        }
        else
        {
            _logger.LogWarning("Apache module not registered — skipping vhost generation");
            result.Fail("vhost", "Apache module not registered");
        }

        // 3. PHP — ensure module is running (it manages all installed versions internally)
        var phpModule = modules.FirstOrDefault(m =>
            m.ServiceId.Equals("php", StringComparison.OrdinalIgnoreCase)
            || m.ServiceId.Equals("php-cgi", StringComparison.OrdinalIgnoreCase));
        if (phpModule is not null
            && !string.IsNullOrEmpty(site.PhpVersion)
            && site.PhpVersion != "none")
        {
            try
            {
                var status = await phpModule.GetStatusAsync(ct);
                if (status.State != ServiceState.Running)
                {
                    _logger.LogInformation("Starting PHP module for site {Domain}", site.Domain);
                    await phpModule.StartAsync(ct);
                }
                result.Ok("php");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to ensure PHP module running for {Domain}", site.Domain);
                result.Fail("php", ex.Message);
            }
        }

        // 3. Reload Apache if it is running so the new vhost takes effect
        if (apacheModule is not null && !reloadWebServer)
        {
            result.Skip("reload", "Apache is reloaded once after all sites are applied");
        }
        else if (apacheModule is not null)
        {
            try
            {
                var apacheStatus = await apacheModule.GetStatusAsync(ct);
                if (apacheStatus.State == ServiceState.Running)
                {
                    // A reload is a stop + start; cancelling between them leaves Apache down.
                    await apacheModule.ReloadAsync(CancellationToken.None);
                    result.Ok("reload");
                }
                else
                {
                    result.Skip("reload", "Apache is not running");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to reload Apache after applying {Domain}", site.Domain);
                result.Fail("reload", ex.Message);
            }
        }

        // 3b. Node.js — start/restart the site's Node process if NodeUpstreamPort is set
        if (site.NodeUpstreamPort > 0)
        {
            try
            {
                var nodeModule = modules.FirstOrDefault(m =>
                    m.ServiceId.Equals("node", StringComparison.OrdinalIgnoreCase));
                if (nodeModule is not null)
                {
                    // Cross-ALC: invoke StartSiteAsync(domain, documentRoot, port, startCommand, ct)
                    await InvokeAsync(nodeModule, "StartSiteAsync",
                        new object[] { site.Domain, site.DocumentRoot, site.NodeUpstreamPort, site.NodeStartCommand ?? "", ct });
                    // The plugin records a failed or timed-out start in the process state and
                    // returns normally, so the state has to be read back.
                    var state = NodeSiteState(nodeModule, site.Domain);
                    if (state is null or nameof(ServiceState.Running))
                    {
                        _logger.LogInformation("Node.js process started for {Domain} on port {Port}", site.Domain, site.NodeUpstreamPort);
                        result.Ok("node");
                    }
                    else
                    {
                        _logger.LogWarning("Node.js process for {Domain} is {State} after start", site.Domain, state);
                        result.Fail("node", $"The app did not start listening on port {site.NodeUpstreamPort} (state: {state}). See the Node.js log.");
                    }
                }
                else
                {
                    result.Fail("node", "Node.js module not registered");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to start Node.js process for {Domain}", site.Domain);
                result.Fail("node", ex.Message);
            }
        }
        else
        {
            // If site was previously a Node site but switched to Static/PHP, stop the orphaned process
            await StopNodeAsync("StopSiteAsync", site.Domain, ct);
        }

        // 4. Hosts file — add domain + aliases to system hosts (requires elevation on Windows/macOS/Linux)
        try
        {
            if (!updateHosts)
            {
                result.Skip("hosts", "the hosts file is updated once after all sites are applied");
            }
            else
            {
                var domains = new List<string> { site.Domain };
                if (site.Aliases is { Length: > 0 })
                    domains.AddRange(site.Aliases);

                _logger.LogInformation("[hosts] site apply requesting {Count} entries for {Domain}: {List}",
                    domains.Count, site.Domain, string.Join(", ", domains));
                AddHostsStep(result, await UpdateHostsFileAsync(domains, ct));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[hosts] site apply failed for {Domain} (may need admin elevation): {Error}",
                site.Domain, ex.Message);
            result.Fail("hosts", ex.Message);
        }

        // 5. Cloudflare Tunnel — auto-sync DNS + ingress for every site that has
        // cloudflare.enabled, so saving a site in the UI immediately pushes the
        // public hostname live without a manual "Sync all sites" click. Best-effort:
        // logs and continues if the plugin isn't loaded or the tunnel isn't set up.
        await SyncCloudflareStepAsync(site.Domain, result, ct);

        _logger.LogInformation("Site {Domain} applied ({Failed} failed step(s))",
            site.Domain, result.Steps.Count(st => st.Status == SiteApplyStep.Failed));
        await PublishApplyResultAsync(result);
        return result;
    }

    private async Task SyncCloudflareStepAsync(string domain, SiteApplyResult result, CancellationToken ct)
    {
        try
        {
            if (await SyncCloudflareIfConfiguredAsync(ct) is not { } outcome) return;
            var failures = outcome.Failures.Where(f => string.Equals(f.Domain, domain, StringComparison.OrdinalIgnoreCase)).ToList();
            if (failures.Count > 0)
                result.Fail("cloudflare", string.Join("; ", failures.Select(f => f.Name == f.Domain ? f.Error : $"{f.Name}: {f.Error}")));
            else if (outcome.Published.FirstOrDefault(h => string.Equals(h.Domain, domain, StringComparison.OrdinalIgnoreCase)) is { } host)
                result.Ok("cloudflare", host.Name);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Cloudflare sync failed for {Domain}: {Error}", domain, ex.Message);
            result.Fail("cloudflare", ex.Message);
        }
    }

    /// <summary>Stops (or forgets) a site's Node.js process; an app that keeps running would hold its port.</summary>
    private async Task StopNodeAsync(string method, string domain, CancellationToken ct)
    {
        var node = _sp.GetServices<IServiceModule>().FirstOrDefault(m => m.ServiceId.Equals("node", StringComparison.OrdinalIgnoreCase));
        if (node is null) return;
        try { await InvokeAsync(node, method, new object[] { domain, ct }); }
        catch (Exception ex) { _logger.LogDebug(ex, "{Method} of {Domain} failed", method, domain); }
    }

    /// <summary>State of a site's Node.js process, or null when the plugin does not report one.</summary>
    private static string? NodeSiteState(IServiceModule nodeModule, string domain)
    {
        var status = nodeModule.GetType().GetMethod("GetSiteStatus")?.Invoke(nodeModule, new object[] { domain });
        return status?.GetType().GetProperty("State")?.GetValue(status)?.ToString();
    }

    /// <summary>
    /// Broadcasts the per-step outcome as <c>site:applied</c> so the UI can show
    /// which part of an apply failed (every step used to log and carry on, and
    /// the API reported success regardless).
    /// </summary>
    private async Task PublishApplyResultAsync(SiteApplyResult result)
    {
        // Remembered before the broadcast: a window that is not connected yet
        // (startup re-apply, page reload) reads it back via the apply-status list.
        _lastApply[result.Domain] = result;
        try
        {
            var sse = _sp.GetService<NKS.WebDevConsole.Daemon.Services.SseService>();
            if (sse is not null)
                await sse.BroadcastAsync("site:applied", result.ToPayload());
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "site:applied broadcast failed");
        }
    }

    /// <summary>
    /// Invokes the Cloudflare plugin's sync flow via reflection when the
    /// plugin is loaded AND a tunnel is configured. Reads every site with
    /// cloudflare.enabled and rebuilds the tunnel ingress in one call so
    /// rules for OTHER sites are preserved. Called from ApplyAsync so
    /// saving any site (even one without cloudflare set) refreshes the
    /// full ingress — handles the edge case where the user disables a
    /// site's tunnel and the rule must be removed from the tunnel config.
    /// </summary>
    private async Task<NKS.WebDevConsole.Daemon.Cloudflare.CloudflareTunnelSync.Outcome?> SyncCloudflareIfConfiguredAsync(CancellationToken ct)
    {
        var pluginLoader = _sp.GetService<PluginLoader>();
        var cfPlugin = pluginLoader?.Plugins.FirstOrDefault(p => p.Instance.Id == "nks.wdc.cloudflare");
        if (cfPlugin == null)
        {
            _logger.LogDebug("Cloudflare plugin not loaded — skipping auto-sync");
            return null;
        }

        // Resolve CloudflareApi + CloudflareConfig from the plugin's DI container.
        // Both live in the plugin's AssemblyLoadContext, so we must look them up
        // by type through the plugin assembly rather than with a direct reference.
        var apiType = cfPlugin.Assembly.GetType("NKS.WebDevConsole.Plugin.Cloudflare.CloudflareApi");
        var cfgType = cfPlugin.Assembly.GetType("NKS.WebDevConsole.Plugin.Cloudflare.CloudflareConfig");
        if (apiType == null || cfgType == null)
        {
            _logger.LogDebug("Cloudflare plugin types not found");
            return null;
        }

        var api = _sp.GetService(apiType);
        var cfg = _sp.GetService(cfgType);
        if (api == null || cfg == null)
        {
            _logger.LogDebug("Cloudflare services not registered in DI");
            return null;
        }

        var tunnelId = cfgType.GetProperty("TunnelId")?.GetValue(cfg) as string;
        var accountId = cfgType.GetProperty("AccountId")?.GetValue(cfg) as string;
        if (string.IsNullOrWhiteSpace(tunnelId) || string.IsNullOrWhiteSpace(accountId))
        {
            _logger.LogDebug("Cloudflare tunnel not set up — skipping sync");
            return null;
        }

        var outcome = await NKS.WebDevConsole.Daemon.Cloudflare.CloudflareTunnelSync.RunAsync(
            api, tunnelId, _sp.GetRequiredService<SiteManager>(),
            NKS.WebDevConsole.Daemon.Cloudflare.CloudflareTunnelSync.WebServerPorts(_sp.GetServices<IServiceModule>()), ct);
        foreach (var host in outcome.Deleted)
            _logger.LogInformation("Deleted CNAME {Fqdn} of unpublished site {Domain}", host.Name, host.Domain);
        foreach (var failure in outcome.Failures)
            _logger.LogWarning("Cloudflare DNS update of {Fqdn} failed for {Domain}: {Error}", failure.Name, failure.Domain, failure.Error);
        _logger.LogInformation("Cloudflare sync complete: {Count} site(s) published", outcome.Published.Count);
        return outcome;
    }

    /// <summary>
    /// Removes generated vhosts for a disabled site across all registered httpd modules
    /// (Apache, Nginx) and reloads each running web server so the config takes effect.
    /// Does NOT delete the TOML file — the site remains in the sites list.
    /// Returns the failed steps (<c>vhost</c> or <c>reload</c>, with a detail
    /// naming the module) so the caller can report them instead of claiming
    /// the vhosts were removed.
    /// </summary>
    private async Task<List<(string Step, string Detail)>> RemoveVhostsForDisabledSiteAsync(
        string domain, bool reloadWebServer, CancellationToken ct)
    {
        var failures = new List<(string Step, string Detail)>();
        var modules = _sp.GetServices<IServiceModule>().ToList();

        foreach (var id in HttpdIds)
        {
            var mod = modules.FirstOrDefault(m =>
                m.ServiceId.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (mod is null) continue;

            try
            {
                await InvokeAsync(mod, "RemoveVhostAsync", new object[] { domain, ct });
            }
            catch (MissingMethodException)
            {
                _logger.LogDebug("{Module} has no RemoveVhostAsync — skipping vhost removal", id);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to remove vhost for disabled site {Domain} ({Module})", domain, id);
                failures.Add(("vhost", $"{id}: {ex.Message}"));
            }

            if (!reloadWebServer) continue;
            try
            {
                var status = await mod.GetStatusAsync(ct);
                if (status.State == ServiceState.Running)
                    await mod.ReloadAsync(CancellationToken.None);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to reload {Module} after disabling {Domain}", id, domain);
                failures.Add(("reload", $"{id}: {ex.Message}"));
            }
        }

        return failures;
    }

    /// <summary>
    /// Takes a site deleted from the registry out of service: vhosts, Node.js process, per-site PHP
    /// files, public address and hosts rows. Returns the outcome so the caller can report what stayed behind.
    /// For a batch the reload and the hosts file are left to the caller, as in <see cref="ApplyAsync"/>.
    /// </summary>
    public async Task<SiteApplyResult> RemoveAsync(string domain, CancellationToken ct = default, bool reloadWebServer = true, bool updateHosts = true)
    {
        var gate = _applyLocks.GetOrAdd(domain, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var result = new SiteApplyResult(domain);
            // Created again under the same name while this waited for its turn.
            if (_sp.GetService<SiteManager>()?.Get(domain) is not null) return result;

            _logger.LogInformation("Orchestrating removal of site {Domain}...", domain);
            _lastApply.TryRemove(domain, out _);
            foreach (var (step, detail) in await RemoveVhostsForDisabledSiteAsync(domain, reloadWebServer, ct))
                result.Fail(step, detail);
            await StopNodeAsync("RemoveSiteAsync", domain, ct);
            _sp.GetService<SitePhpIniWriter>()?.Remove(domain);
            await SyncCloudflareStepAsync(domain, result, ct);
            try
            {
                if (updateHosts) AddHostsStep(result, await UpdateHostsFileAsync([], ct));
                else result.Skip("hosts", "the hosts file is updated once after all sites are removed");
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Hosts file cleanup failed for {Domain}: {Error}", domain, ex.Message);
                result.Fail("hosts", ex.Message);
            }
            _logger.LogInformation("Site {Domain} removed ({Failed} failed step(s))", domain, result.Steps.Count(s => s.Status == SiteApplyStep.Failed));
            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// True when <paramref name="certDir"/> holds a cert.pem + key.pem pair whose
    /// certificate is valid for at least 30 more days and names the domain and
    /// every alias (DNS names incl. wildcards, IP aliases as IP SANs). When
    /// <paramref name="caPem"/> exists it must also be signed by that CA: a certificate
    /// restored from another PC, or issued before mkcert's CA was re-created, is not trusted here.
    /// </summary>
    internal static bool ExistingCertCovers(string certDir, string domain, IEnumerable<string> aliases, DateTime nowUtc, string? caPem = null)
    {
        var certPath = Path.Combine(certDir, "cert.pem");
        if (!File.Exists(certPath) || !File.Exists(Path.Combine(certDir, "key.pem"))) return false;
        try
        {
            using var cert = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPemFile(
                certPath, Path.Combine(certDir, "key.pem"));
            return CertCovers(cert, domain, aliases, nowUtc)
                && (caPem is null || !File.Exists(caPem) || SignedBy(cert, caPem));
        }
        catch
        {
            return false; // unreadable or key mismatch: let the plugin issue a new one
        }
    }

    private static bool SignedBy(System.Security.Cryptography.X509Certificates.X509Certificate2 cert, string caPem)
    {
        using var ca = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificateFromFile(caPem);
        using var chain = new System.Security.Cryptography.X509Certificates.X509Chain();
        chain.ChainPolicy.TrustMode = System.Security.Cryptography.X509Certificates.X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        return chain.Build(cert);
    }

    internal static bool CertCovers(System.Security.Cryptography.X509Certificates.X509Certificate2 cert,
        string domain, IEnumerable<string> aliases, DateTime nowUtc)
    {
        if (cert.NotAfter.ToUniversalTime() < nowUtc.AddDays(30) || cert.NotBefore.ToUniversalTime() > nowUtc) return false;
        var san = cert.Extensions.OfType<System.Security.Cryptography.X509Certificates.X509SubjectAlternativeNameExtension>().FirstOrDefault();
        if (san is null) return false;
        var dns = new HashSet<string>(san.EnumerateDnsNames(), StringComparer.OrdinalIgnoreCase);
        var ips = san.EnumerateIPAddresses().ToHashSet();
        foreach (var name in aliases.Prepend(domain))
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            var covered = System.Net.IPAddress.TryParse(name, out var ip) ? ips.Contains(ip) : dns.Contains(name);
            if (!covered) return false;
        }
        return true;
    }

    /// <summary>Rewrites the managed hosts block from the current sites plus <paramref name="domainsToAdd"/>.</summary>
    public Task UpdateHostsBlockAsync(IEnumerable<string> domainsToAdd, CancellationToken ct) =>
        UpdateHostsFileAsync(domainsToAdd, ct);

    /// <summary>Empties the managed hosts block even when sites are still registered (uninstall).</summary>
    public Task ClearHostsBlockAsync(CancellationToken ct) =>
        UpdateHostsFileAsync(Array.Empty<string>(), ct, includeSites: false);

    /// <summary>
    /// Writes the hosts file once for sites applied with <c>updateHosts: false</c>, puts the
    /// outcome into their results, announces those and returns the list with them.
    /// </summary>
    public async Task<List<SiteApplyResult>> UpdateHostsAfterBatchAsync(IReadOnlyCollection<SiteApplyResult> applied)
    {
        static bool Pending(SiteApplyResult r) => r.Steps.Any(s => s is { Name: "hosts", Status: SiteApplyStep.Skipped });
        var pending = applied.Where(Pending).ToList();
        if (pending.Count == 0) return [.. applied];
        HostsUpdateOutcome outcome;
        try
        {
            outcome = await UpdateHostsFileAsync([], CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[hosts] update after applying {Count} sites failed: {Error}", pending.Count, ex.Message);
            outcome = HostsUpdateOutcome.Failed;
        }
        var results = new List<SiteApplyResult>();
        foreach (var result in applied)
        {
            if (!Pending(result)) { results.Add(result); continue; }
            var final = result.Without("hosts");
            AddHostsStep(final, outcome);
            results.Add(final);
            // Applied again or deleted meanwhile: that outcome is newer than this one.
            if (_lastApply.TryGetValue(result.Domain, out var last) && ReferenceEquals(last, result))
                await PublishApplyResultAsync(final);
        }
        return results;
    }

    private static void AddHostsStep(SiteApplyResult result, HostsUpdateOutcome outcome)
    {
        switch (outcome)
        {
            case HostsUpdateOutcome.Unchanged: result.Ok("hosts", "already up to date"); break;
            case HostsUpdateOutcome.Written: result.Ok("hosts"); break;
            case HostsUpdateOutcome.Skipped: result.Skip("hosts", "NKS_WDC_SKIP_HOSTS_UAC is set"); break;
            default: result.Fail("hosts", "hosts file not updated — elevation declined or failed"); break;
        }
    }

    private enum HostsUpdateOutcome { Unchanged, Written, Skipped, Failed }

    /// <summary>
    /// Collects all domains from all sites and writes them into the managed block of the hosts file.
    /// Asks for elevation only when the content would actually change.
    /// </summary>
    private async Task<HostsUpdateOutcome> UpdateHostsFileAsync(IEnumerable<string> domainsToAdd, CancellationToken ct, bool includeSites = true)
    {
        // Shared with the hosts editor endpoints — see HostsFileWriter.
        await HostsFileWriter.Gate.WaitAsync(ct);
        try
        {
            return await UpdateHostsFileCoreAsync(domainsToAdd, includeSites, ct);
        }
        finally
        {
            HostsFileWriter.Gate.Release();
        }
    }

    private async Task<HostsUpdateOutcome> UpdateHostsFileCoreAsync(IEnumerable<string> domainsToAdd, bool includeSites, CancellationToken ct)
    {
        var hostsPath = HostsFileWriter.SystemPath;

        // Collect ALL managed domains (existing + new) so we can write the complete block.
        // Wildcard aliases (*.myapp.loc) are valid in Apache ServerAlias and mkcert certs but
        // CANNOT be written to the hosts file — hosts doesn't support glob matching. Skip them
        // here and warn once so the user knows they need a real DNS resolver for wildcards
        // (Acrylic DNS Proxy on Windows, dnsmasq on macOS/Linux).
        var siteManager = _sp.GetService<SiteManager>();
        var allDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skippedWildcards = new List<string>();

        void AddOrSkipWildcard(string? d)
        {
            if (string.IsNullOrWhiteSpace(d)) return;
            // An IP alias (e.g. 10.0.2.2 for the Android emulator) is a valid
            // ServerAlias but no host name: "127.0.0.1 10.0.2.2" in hosts is junk.
            if (System.Net.IPAddress.TryParse(d, out _)) return;
            if (d.Contains('*') || d.Contains('?'))
            {
                skippedWildcards.Add(d);
                return;
            }
            allDomains.Add(d);
        }

        if (includeSites && siteManager is not null)
        {
            foreach (var site in siteManager.Sites.Values)
            {
                AddOrSkipWildcard(site.Domain);
                if (site.Aliases is not null)
                    foreach (var alias in site.Aliases)
                        AddOrSkipWildcard(alias);
            }
        }
        foreach (var d in domainsToAdd)
            AddOrSkipWildcard(d);

        if (skippedWildcards.Count > 0)
        {
            _logger.LogWarning(
                "Skipping {Count} wildcard alias(es) from hosts file ({Wildcards}). " +
                "Apache ServerAlias and mkcert handle them natively, but hosts file requires explicit entries. " +
                "For wildcard DNS install Acrylic DNS Proxy (Windows) or dnsmasq (macOS/Linux).",
                skippedWildcards.Count, string.Join(", ", skippedWildcards));
        }

        // Every user may read the hosts file, so an unchanged one needs no elevation prompt.
        var (existing, encoding) = await HostsFileWriter.ReadAsync(hostsPath, ct);
        if (AllDomainsAlreadyMapped(existing, allDomains))
        {
            _logger.LogInformation("[hosts] already contains all {Count} managed domains — skipping elevation", allDomains.Count);
            return HostsUpdateOutcome.Unchanged;
        }

        var outcome = await HostsFileWriter.SaveAsync(hostsPath, RewriteManagedHostsContent(existing, allDomains), encoding, _logger, ct);
        if (outcome == HostsWriteOutcome.Written)
            _logger.LogInformation("[hosts] wrote {Count} entries: {List}", allDomains.Count, string.Join(", ", allDomains));
        return outcome switch
        {
            HostsWriteOutcome.Written => HostsUpdateOutcome.Written,
            HostsWriteOutcome.Skipped => HostsUpdateOutcome.Skipped,
            _ => HostsUpdateOutcome.Failed,
        };
    }

    /// <summary>
    /// Checks whether the hosts file already matches the required domains: every one maps to 127.0.0.1
    /// or has a row in the WDC block, and the block holds nothing else, so a domain left behind by a
    /// deleted site forces a rewrite.
    /// Works line-by-line, ignoring comments and whitespace. Used to skip UAC elevation when no write is needed.
    /// </summary>
    private static bool AllDomainsAlreadyMapped(string hostsContent, HashSet<string> requiredDomains)
    {
        if (requiredDomains.Count == 0)
        {
            // Clear-the-block request: return true (skip write) only when
            // the managed block is *already* gone. If the block is still
            // present with stale entries, we MUST proceed to the elevated
            // write to strip them. Previously `Count == 0` always early-
            // exited, so factory reset never actually removed the managed
            // block from /etc/hosts — user saw `# BEGIN NKS WebDev…`
            // plus their old site domains still mapped to 127.0.0.1 after
            // what was supposed to be a full reset.
            return !hostsContent.Contains(HostsBlockBegin);
        }

        var mapped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var managed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in HostsEndpoints.ParseHostsEntries(hostsContent))
        {
            var toThisPc = entry.Enabled && entry.Ip is "127.0.0.1" or "::1";
            // In the WDC block a row the user turned off or sent elsewhere is their choice.
            if (toThisPc || entry.Source == "wdc") mapped.Add(entry.Hostname);
            if (toThisPc && entry.Source == "wdc") managed.Add(entry.Hostname);
        }

        return requiredDomains.All(mapped.Contains) && managed.All(requiredDomains.Contains);
    }

    internal static string RewriteManagedHostsContent(string content, IReadOnlyCollection<string> allDomains)
    {
        var parts = ManagedHostsBlock.Split(content, allDomains);
        return ManagedHostsBlock.Compose(parts, ManagedHostsBlock.RowsFor(parts.Rows, allDomains));
    }

    /// <summary>
    /// Invokes a named async method on a cross-assembly plugin instance via reflection.
    /// Unwraps <see cref="System.Reflection.TargetInvocationException"/> so callers see
    /// the real plugin error (with the plugin's stack trace) instead of a generic outer
    /// wrapper. Without this, every plugin failure logs "Exception has been thrown by
    /// the target of an invocation" with no root cause, making debugging opaque.
    /// </summary>
    private static async Task InvokeAsync(object target, string methodName, object[] args)
    {
        var method = target.GetType().GetMethod(methodName)
            ?? throw new MissingMethodException(target.GetType().FullName, methodName);

        object? result;
        try
        {
            result = method.Invoke(target, args);
        }
        catch (System.Reflection.TargetInvocationException tie) when (tie.InnerException is not null)
        {
            // Rethrow the inner exception preserving its stack trace.
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
            throw; // unreachable
        }

        if (result is Task task) await task;
    }
}
