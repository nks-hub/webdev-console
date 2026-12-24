using System.Reflection;
using System.Text.Json;
using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Core.Models;
using NKS.WebDevConsole.Daemon.Services;

namespace NKS.WebDevConsole.Daemon.Cloudflare;

/// <summary>
/// Pushes the sites' public hostnames to the Cloudflare tunnel: one proxied CNAME and one
/// ingress rule per published site. Shared by the site apply and the "Sync all" endpoint.
/// The API client lives in the plugin's load context, so it is called by reflection.
/// </summary>
internal static class CloudflareTunnelSync
{
    internal sealed record Host(string Domain, string ZoneId, string Name);
    internal sealed record Failure(string Domain, string Name, string Error);
    internal sealed record Outcome(IReadOnlyList<Host> Published, IReadOnlyList<Host> Deleted, IReadOnlyList<Failure> Failures);

    /// <summary>
    /// Splits sites into the ones to publish and the hostnames to take down. A disabled site has
    /// no vhost, so it is not published even with its tunnel on: the tunnel would hand visitors
    /// whatever Apache serves instead. A hostname another published site uses is never taken down.
    /// </summary>
    internal static (List<SiteConfig> Published, List<Host> Unpublished) Plan(IEnumerable<SiteConfig> sites, IEnumerable<Host>? retired = null)
    {
        var withHost = sites.Where(s => HostOf(s) is not null).ToList();
        var published = withHost.Where(s => s.Enabled && s.Cloudflare!.Enabled).ToList();
        var inUse = published.Select(HostName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unpublished = withHost.Except(published)
            .Select(s => HostOf(s)!)
            .Concat(retired ?? [])
            .Where(h => !inUse.Contains(h.Name))
            .DistinctBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return (published, unpublished);
    }

    /// <summary>The site's public host name, or null while its zone or subdomain is not filled in.</summary>
    internal static Host? HostOf(SiteConfig? site) =>
        site?.Cloudflare is { } cf && !string.IsNullOrWhiteSpace(cf.ZoneId)
            && !string.IsNullOrWhiteSpace(cf.Subdomain) && !string.IsNullOrWhiteSpace(cf.ZoneName)
            ? new Host(site.Domain, cf.ZoneId, HostName(site))
            : null;

    /// <summary>
    /// Pushes all sites, including the host names that sites gave up since the last sync, and
    /// fills in zone names that were never looked up.
    /// </summary>
    internal static async Task<Outcome> RunAsync(object api, string tunnelId, Sites.SiteManager sites, (int Http, int Https) ports, CancellationToken ct)
    {
        foreach (var cf in sites.Sites.Values.Select(s => s.Cloudflare).OfType<SiteCloudflareConfig>())
        {
            if (!cf.Enabled || string.IsNullOrWhiteSpace(cf.ZoneId) || !string.IsNullOrWhiteSpace(cf.ZoneName)) continue;
            try { cf.ZoneName = await ZoneNameAsync(api, cf.ZoneId, ct) ?? ""; }
            catch (Exception) when (!ct.IsCancellationRequested) { /* reported below as an incomplete address */ }
        }

        var retired = sites.RetiredPublicHosts.ToList();
        var outcome = await RunAsync(api, tunnelId, sites.Sites.Values, ports, ct, retired);
        foreach (var host in retired.Where(h => !outcome.Failures.Any(f => f.Name == h.Name)))
            sites.ForgetRetiredHost(host.Name);
        return outcome;
    }

    /// <summary>Name of a zone ("example.com") by its id.</summary>
    internal static async Task<string?> ZoneNameAsync(object api, string zoneId, CancellationToken ct)
    {
        var zone = await InvokeAsync(api, "GetZoneAsync", [zoneId, ct]);
        if (zone.ValueKind != JsonValueKind.Object) return null;
        return zone.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
            ? Text(result, "name")
            : Text(zone, "name");
    }

    /// <param name="ports">Ports the web server listens on; every site is served there, whatever its own record says.</param>
    internal static async Task<Outcome> RunAsync(
        object api, string tunnelId, IEnumerable<SiteConfig> sites, (int Http, int Https) ports, CancellationToken ct, IEnumerable<Host>? retired = null)
    {
        var all = sites.ToList();
        var (published, unpublished) = Plan(all, retired);
        var done = new List<Host>();
        var deleted = new List<Host>();
        var failures = all.Where(s => s is { Enabled: true, Cloudflare.Enabled: true } && HostOf(s) is null)
            .Select(s => new Failure(s.Domain, s.Domain, "the tunnel is on, but the site has no public address (subdomain and zone)"))
            .ToList();

        foreach (var site in published)
        {
            var host = HostOf(site)!;
            try
            {
                await InvokeAsync(api, "UpsertCnameToTunnelAsync", [host.ZoneId, host.Name, tunnelId, ct]);
                done.Add(host);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { failures.Add(new(host.Domain, host.Name, Reason(ex))); }
        }

        // Only a record that still points at this tunnel is ours to delete; the user may have
        // moved the name to another host since.
        var target = $"{tunnelId}.cfargotunnel.com";
        foreach (var zone in unpublished.GroupBy(h => h.ZoneId))
        {
            try
            {
                var records = await InvokeAsync(api, "ListDnsRecordsAsync", [zone.Key, ct]);
                foreach (var host in zone)
                {
                    var ids = RecordsPointingAt(records, host.Name, target);
                    if (ids.Count == 0 && HasMorePages(records))
                        failures.Add(new(host.Domain, host.Name, "the zone has too many DNS records to look through; delete this one in Cloudflare if it is there"));
                    foreach (var id in ids)
                    {
                        await InvokeAsync(api, "DeleteDnsRecordAsync", [zone.Key, id, ct]);
                        deleted.Add(host);
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                failures.AddRange(zone.Select(h => new Failure(h.Domain, h.Name, Reason(ex))));
            }
        }

        // The whole ingress array is replaced, so a site that is no longer published loses its rule.
        var ruleType = api.GetType().Assembly.GetType("NKS.WebDevConsole.Plugin.Cloudflare.TunnelIngressRule")
            ?? throw new InvalidOperationException("TunnelIngressRule not found in the Cloudflare plugin");
        var rules = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(ruleType))!;
        var ctor = ruleType.GetConstructors().First();
        foreach (var site in published) rules.Add(ctor.Invoke(RuleArguments(site, ports)));
        await InvokeAsync(api, "UpdateTunnelIngressAsync", [tunnelId, rules, ct]);

        return new Outcome(done, deleted, failures);
    }

    /// <summary>
    /// Constructor arguments of an ingress rule: hostname, service, Host header, TLS server name, no TLS verify.
    /// A site with SSL redirects HTTP to https://{local domain}, which a visitor cannot reach, so the
    /// tunnel goes straight to the HTTPS vhost; its mkcert certificate is not publicly trusted.
    /// </summary>
    internal static object?[] RuleArguments(SiteConfig site, (int Http, int Https) ports)
    {
        if (CustomService(site, ports) is { } custom)
        {
            var https = string.Equals(site.Cloudflare!.Protocol, "https", StringComparison.OrdinalIgnoreCase);
            return [HostName(site), $"{(https ? "https" : "http")}://{custom}", site.Domain, https ? site.Domain : null, https];
        }
        return site.SslEnabled
            ? [HostName(site), $"https://localhost:{ports.Https}", site.Domain, site.Domain, true]
            : [HostName(site), $"http://localhost:{ports.Http}", site.Domain, null, false];
    }

    /// <summary>
    /// The address the user typed instead of the site's own vhost. The field used to be filled with
    /// the web server's address by default, so a local web server port does not count as an override.
    /// </summary>
    private static string? CustomService(SiteConfig site, (int Http, int Https) ports)
    {
        var service = site.Cloudflare?.LocalService?.Trim();
        if (string.IsNullOrEmpty(service) || !Uri.TryCreate($"http://{service}", UriKind.Absolute, out var uri)) return null;
        int[] webServer = [80, 443, ports.Http, ports.Https, site.HttpPort, site.HttpsPort];
        return uri.IsLoopback && webServer.Contains(uri.Port) ? null : service;
    }

    /// <summary>HTTP and HTTPS port of the installed web server module, 80 and 443 when there is none.</summary>
    internal static (int Http, int Https) WebServerPorts(IEnumerable<IServiceModule> modules)
    {
        var ports = modules.FirstOrDefault(m => m.ServiceId.ToLowerInvariant() is "apache" or "httpd" or "nginx" or "caddy") is { } module
            ? ServiceInfoProjection.ReadPorts(module)
            : [];
        return (ports.GetValueOrDefault("http", 80), ports.GetValueOrDefault("https", 443));
    }

    internal static List<string> RecordsPointingAt(JsonElement response, string name, string target)
    {
        var ids = new List<string>();
        if (response.ValueKind != JsonValueKind.Object
            || !response.TryGetProperty("result", out var records) || records.ValueKind != JsonValueKind.Array) return ids;
        foreach (var record in records.EnumerateArray())
        {
            if (Text(record, "type") == "CNAME"
                && string.Equals(Text(record, "name"), name, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Text(record, "content")?.TrimEnd('.'), target, StringComparison.OrdinalIgnoreCase)
                && Text(record, "id") is { Length: > 0 } id)
                ids.Add(id);
        }
        return ids;
    }

    private static bool HasMorePages(JsonElement response) =>
        response.ValueKind == JsonValueKind.Object
        && response.TryGetProperty("result_info", out var info) && info.ValueKind == JsonValueKind.Object
        && info.TryGetProperty("total_pages", out var pages) && pages.TryGetInt32(out var count) && count > 1;

    private static string? Text(JsonElement record, string property) =>
        record.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string HostName(SiteConfig site) => $"{site.Cloudflare!.Subdomain}.{site.Cloudflare.ZoneName}";

    private static string Reason(Exception ex) => (ex as TargetInvocationException)?.InnerException?.Message ?? ex.Message;

    private static async Task<JsonElement> InvokeAsync(object api, string method, object[] args)
    {
        var info = api.GetType().GetMethod(method)
            ?? throw new MissingMethodException(api.GetType().Name, method);
        var task = (Task)info.Invoke(api, args)!;
        await task;
        return task is Task<JsonElement> json ? json.Result : default;
    }
}
