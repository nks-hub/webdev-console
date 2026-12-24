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

namespace NKS.WebDevConsole.Daemon.Plugin;

/// <summary>
/// Plugin listing, marketplace, UI schema, install/uninstall/restore and icon routes.
/// Moved verbatim out of Program.cs; registered from there at the same
/// point in the pipeline so route order is unchanged.
/// </summary>
internal static class PluginEndpoints
{
    /// <summary>First-party plugins that ship with WDC; restorable after an uninstall.</summary>
    internal static readonly (string Id, string Name, string Description, string Category)[] BundledPlugins =
    {
        ("nks.wdc.apache",  "Apache HTTP Server",  "Bundled httpd with Scriban-generated vhosts, SSL via mkcert, per-site PHP FastCGI.", "Web Servers"),
        ("nks.wdc.caddy",   "Caddy",               "Modern HTTP/2 + automatic HTTPS alternative to Apache, drives sites via Caddyfile fragments.", "Web Servers"),
        ("nks.wdc.nginx",   "Nginx",               "High-performance HTTP server and reverse proxy — Scriban server-block templates, reload via SIGHUP, shares mkcert for TLS.", "Web Servers"),
        ("nks.wdc.php",     "PHP (Multi-version)", "Multi-version PHP manager with per-version php.ini + extensions + CLI alias shims.", "Runtimes"),
        ("nks.wdc.node",    "Node.js",             "Multi-version Node.js manager — detected binaries under ~/.wdc/binaries/node/ with shims for npm/npx and active-version switching.", "Runtimes"),
        ("nks.wdc.mysql",   "MySQL",               "Managed MySQL server with DPAPI-protected root password, my.ini templates, database tooling.", "Databases"),
        ("nks.wdc.mariadb", "MariaDB",             "Drop-in MySQL-compatible RDBMS — bundled mariadbd with DPAPI-protected root password, my.cnf templates. Alternative to MySQL for new installs.", "Databases"),
        ("nks.wdc.redis",   "Redis",               "Redis cache server with managed redis.conf, graceful shutdown via redis-cli SHUTDOWN.", "Caches"),
        ("nks.wdc.mailpit", "Mailpit",             "Local SMTP sink with web UI for development email testing.", "Mail"),
        ("nks.wdc.ssl",     "SSL (mkcert)",        "Per-site TLS certificates via mkcert, local root CA install.", "Security"),
        ("nks.wdc.cloudflare", "Cloudflare (DNS + Tunnels)", "Cloudflare DNS + Tunnel API integration — provisioned via account token, not bound to a binary service.", "Networking"),
        ("nks.wdc.hosts",   "Hosts Manager",       "Windows hosts file manager with 5-backup rotation and managed block delimiters.", "System"),
        ("nks.wdc.composer", "Composer",           "PHP dependency manager — per-site composer.json/lock management, framework auto-install, runs under active PHP version.", "Runtimes"),
        ("nks.wdc.postgresql", "PostgreSQL",       "PostgreSQL server with initdb, managed postgresql.conf and database tooling.", "Databases"),
        ("nks.wdc.deploy",  "NksDeploy",           "Zero-downtime deployment through the nksdeploy CLI with release history.", "Deploy"),
        ("nks.wdc.deploy.localrsync", "Local rsync deploy", "Deploy backend that publishes a site to a local or network folder with rsync.", "Deploy"),
    };

    internal sealed record MarketplaceEntry(
        string Id, string Name, string Version, string Description,
        string? DownloadUrl, string? Sha256, string Author, string License,
        string? Category, bool Installed, bool BuiltIn);

    /// <summary>
    /// Marketplace rows from the plugin catalog, plus bundled plugins the catalog
    /// does not list so an uninstalled one can still be restored. Names come from
    /// the loaded plugin first. A download without a SHA-256 gets no URL because
    /// <c>POST /api/plugins/install</c> refuses it.
    /// </summary>
    internal static List<MarketplaceEntry> CatalogMarketplace(
        IReadOnlyList<PluginCatalogEntry> catalog,
        IReadOnlyDictionary<string, (string Name, string Description)> installed)
    {
        var bundled = BundledPlugins.ToDictionary(b => b.Id, StringComparer.OrdinalIgnoreCase);
        var result = new List<MarketplaceEntry>();
        foreach (var entry in catalog)
        {
            if (string.IsNullOrWhiteSpace(entry.Id)) continue;
            var release = entry.Releases?.FirstOrDefault();
            var (tagId, version) = SplitCatalogTag(release?.Version);
            // The catalog derives its id from the archive name (nks.wdc.localrsync);
            // the release tag carries the plugin's real id (nks.wdc.deploy.localrsync).
            var id = tagId ?? entry.Id;
            // Plugins are platform-neutral .NET assemblies; the catalog lists one "any" archive.
            var download = release?.Downloads?.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d.Url));
            var hasSha = !string.IsNullOrWhiteSpace(download?.Sha256);
            var isInstalled = installed.TryGetValue(id, out var loaded);
            var isBundled = bundled.TryGetValue(id, out var b);
            result.Add(new MarketplaceEntry(
                Id: id,
                Name: isInstalled && !string.IsNullOrWhiteSpace(loaded.Name) ? loaded.Name : isBundled ? b.Name : id,
                Version: version,
                Description: isInstalled && !string.IsNullOrWhiteSpace(loaded.Description) ? loaded.Description : isBundled ? b.Description : "",
                DownloadUrl: hasSha ? download!.Url : null,
                Sha256: hasSha ? download!.Sha256 : null,
                Author: "NKS",
                License: "MIT",
                Category: isBundled ? b.Category : null,
                Installed: isInstalled,
                BuiltIn: isBundled));
        }
        foreach (var b in BundledPlugins)
        {
            if (result.Any(r => r.Id.Equals(b.Id, StringComparison.OrdinalIgnoreCase))) continue;
            var isInstalled = installed.TryGetValue(b.Id, out var loaded);
            result.Add(new MarketplaceEntry(
                b.Id, isInstalled && !string.IsNullOrWhiteSpace(loaded.Name) ? loaded.Name : b.Name, "",
                isInstalled && !string.IsNullOrWhiteSpace(loaded.Description) ? loaded.Description : b.Description,
                null, null, "NKS", "MIT", b.Category, isInstalled, BuiltIn: true));
        }
        return result;
    }

    /// <summary>Splits a catalog release tag "&lt;plugin id&gt;-v1.2.3"; a bare "1.2.3" has no id.</summary>
    internal static (string? Id, string Version) SplitCatalogTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return (null, "");
        var i = tag.LastIndexOf("-v", StringComparison.Ordinal);
        return i > 0 ? (tag[..i], tag[(i + 2)..]) : (null, tag);
    }

    /// <summary>The archive the marketplace offers for a plugin, or null when there is none with a hash.</summary>
    private static async Task<MarketplaceEntry?> FindCatalogDownloadAsync(PluginCatalogClient catalog, string id, CancellationToken ct)
    {
        if (DateTime.UtcNow - catalog.LastFetch > TimeSpan.FromHours(1)) await catalog.RefreshAsync(ct);
        return CatalogMarketplace(catalog.Cached, new Dictionary<string, (string, string)>())
            .FirstOrDefault(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase) && e.DownloadUrl is not null);
    }

    public static void MapPluginEndpoints(this WebApplication app, PluginLoader pluginLoader, string pluginDir, string? installedRoot = null)
    {
        var copiesRoot = Path.GetFullPath(installedRoot ?? PluginCopies.InstalledRoot);
        app.MapGet("/api/plugins", (IServiceProvider sp, PluginState pluginState) =>
        {
            var modules = sp.GetServices<IServiceModule>();
            // F87: pre-compute the set of enabled plugin IDs once so every row
            // can cheaply check its dependencies against the live state.
            var enabledIds = new HashSet<string>(
                pluginLoader.Plugins
                    .Where(pl => pluginState.IsEnabled(pl.Instance.Id))
                    .Select(pl => pl.Instance.Id),
                StringComparer.OrdinalIgnoreCase);

            // F91.6: extract plugin-contributed UI fragments (<PluginSlot> inputs).
            // Same cross-ALC reflection pattern as everything else in this file.
            static object[] ExtractContributions(object instance)
            {
                try
                {
                    var uiMethod = instance.GetType().GetMethod("GetUiDefinition");
                    var def = uiMethod?.Invoke(instance, null);
                    if (def is null) return Array.Empty<object>();
                    if (def.GetType().GetProperty("Contributions")?.GetValue(def)
                        is not System.Collections.IEnumerable contribEnum) return Array.Empty<object>();
                    var list = new List<object>();
                    foreach (var c in contribEnum)
                    {
                        if (c is null) continue;
                        var t = c.GetType();
                        // Props is a Dictionary<string,object> across the ALC boundary —
                        // flatten to a plain dict so System.Text.Json emits it as a JSON
                        // object instead of opaque type metadata.
                        var propsRaw = t.GetProperty("Props")?.GetValue(c);
                        var propsDict = new Dictionary<string, object?>();
                        if (propsRaw is System.Collections.IDictionary d)
                        {
                            foreach (System.Collections.DictionaryEntry e in d)
                                propsDict[e.Key?.ToString() ?? ""] = e.Value;
                        }
                        list.Add(new
                        {
                            slot = t.GetProperty("Slot")?.GetValue(c)?.ToString() ?? "",
                            componentType = t.GetProperty("ComponentType")?.GetValue(c)?.ToString() ?? "",
                            props = propsDict,
                            order = t.GetProperty("Order")?.GetValue(c) is int o ? o : 100,
                        });
                    }
                    return list.ToArray();
                }
                catch { return Array.Empty<object>(); }
            }

            // F91.2: extract the generic UI surfaces the plugin declares via
            // UiSchemaBuilder (nav:{route}, site-tab:{id}, dashboard-card:{id}, …)
            // using the same cross-ALC reflection idiom as /api/plugins/ui.
            // Returned for EVERY plugin (enabled or not) so the frontend can do
            // "is surface X owned by any plugin, and is that plugin currently on?"
            static string[] ExtractUiSurfaces(object instance)
            {
                try
                {
                    var uiMethod = instance.GetType().GetMethod("GetUiDefinition");
                    var def = uiMethod?.Invoke(instance, null);
                    if (def is null) return Array.Empty<string>();
                    var surfaces = new List<string>();
                    if (def.GetType().GetProperty("UiSurfaces")?.GetValue(def)
                        is System.Collections.IEnumerable sEnum)
                    {
                        foreach (var s in sEnum)
                        {
                            if (s is null) continue;
                            var key = s.ToString();
                            if (!string.IsNullOrWhiteSpace(key)) surfaces.Add(key);
                        }
                    }
                    // Fallback / compat: if UiSurfaces was left null but NavEntries
                    // exist, still project "nav:{Route}" so older plugins keep
                    // working without touching their code.
                    if (surfaces.Count == 0 &&
                        def.GetType().GetProperty("NavEntries")?.GetValue(def)
                            is System.Collections.IEnumerable navEnum)
                    {
                        foreach (var n in navEnum)
                        {
                            if (n is null) continue;
                            var route = n.GetType().GetProperty("Route")?.GetValue(n)?.ToString();
                            if (!string.IsNullOrWhiteSpace(route)) surfaces.Add($"nav:{route}");
                        }
                    }
                    return surfaces.ToArray();
                }
                catch { return Array.Empty<string>(); }
            }

            return Results.Ok(pluginLoader.Plugins.Select(p =>
            {
                // Resolve service module by exact ServiceId match on the last
                // Id token (nks.wdc.apache → apache). Substring match was broken:
                // "".Contains("") is always true, so a plugin with an empty
                // last-token would falsely map to the first module in the list;
                // and "mailpit".Contains("mail") would cross-map nks.wdc.mail
                // (hypothetical) to the Mailpit module.
                var svcId = p.Instance.Id.Split('.').LastOrDefault() ?? "";
                var serviceModule = string.IsNullOrEmpty(svcId)
                    ? null
                    : modules.FirstOrDefault(m => m.ServiceId.Equals(svcId, StringComparison.OrdinalIgnoreCase));
                var hasService = serviceModule is not null;
                var resolvedServiceId = serviceModule?.ServiceId;

                // F87: evaluate dependency graph against currently-enabled plugins.
                // Returns empty when no deps declared or all satisfied. Frontend
                // can render each diagnostic as a warning banner on the plugin
                // card so the user knows why a plugin may not start.
                var depDiagnostics = PluginLoaderInternals.ValidateDependencies(
                    p.Manifest?.Dependencies, enabledIds);

                // Resolve description from three ordered sources so every plugin
                // surfaces something meaningful in the Plugins settings page:
                //   1. Plugin-overridden IWdcPlugin.Description property (code-owned)
                //   2. plugin.json `description` field (metadata-owned, preferred
                //      because users can edit it without a rebuild)
                //   3. Fallback to the display name so the card never shows "null"
                var codeDescription = p.Instance.Description;
                var manifestDescription = p.Manifest?.Description;
                var description = !string.IsNullOrWhiteSpace(codeDescription)
                    ? codeDescription
                    : !string.IsNullOrWhiteSpace(manifestDescription)
                        ? manifestDescription
                        : $"{p.Instance.DisplayName} plugin";

                return new
                {
                    id = p.Instance.Id,
                    name = p.Instance.DisplayName,
                    // plugin.json is bumped with every release tag; some plugins
                    // left their code constant behind (Hosts says 1.0.0 in 1.0.2).
                    version = string.IsNullOrWhiteSpace(p.Manifest?.Version) ? p.Instance.Version : p.Manifest.Version,
                    type = hasService ? "service" : "tool",
                    serviceId = resolvedServiceId,
                    enabled = pluginState.IsEnabled(p.Instance.Id),
                    description,
                    author = p.Manifest?.Author ?? "NKS",
                    license = p.Manifest?.License ?? "MIT",
                    capabilities = p.Manifest?.Capabilities ?? Array.Empty<string>(),
                    supportedPlatforms = p.Manifest?.SupportedPlatforms ?? Array.Empty<string>(),
                    // False when the manifest lists platforms and this OS is not one of them
                    // (e.g. the rsync deploy backend on Windows): the UI says so.
                    platformSupported = PluginPlatform.IsSupported(p.Manifest?.SupportedPlatforms),
                    // F87: dependency graph exposed to UI. dependencies mirrors
                    // the manifest verbatim; missingDependencies is the live
                    // diagnostic against enabledIds (empty = OK).
                    dependencies = p.Manifest?.Dependencies,
                    missingDependencies = depDiagnostics,
                    // F91.2: ALL UI surfaces owned by this plugin (nav entries,
                    // site-edit tabs, dashboard cards, …). Always present even when
                    // the plugin is disabled so the frontend can decide "this
                    // surface is plugin-owned by X, is X currently on?" without any
                    // hardcoded per-surface table.
                    uiSurfaces = ExtractUiSurfaces(p.Instance),
                    // F91.6: dynamic UI contributions rendered by <PluginSlot>.
                    // Enabled plugins' contributions drive the actual render; for
                    // disabled plugins the list is still returned so the shell can
                    // decide "this slot has potential content, it's just off now".
                    contributions = ExtractContributions(p.Instance),
                    // Task 25b: optional UMD/ESM bundle URL for custom plugin pages.
                    // Null when the plugin ships no custom UI.
                    pageBundleUrl = p.Manifest?.PageBundleUrl,
                    // Task 25b: static port defaults from plugin.json (secondary data
                    // path — runtime DI IPortMetadata registrations are primary).
                    manifestPorts = p.Manifest?.Ports?.Select(mp => new
                    {
                        key = mp.Key,
                        label = mp.Label,
                        defaultPort = mp.Default,
                    }) ?? [],
                };
            }));
        });

        // Plugin marketplace — Phase 5 plan item.
        // Fetches a JSON manifest from a configurable URL (NKS_WDC_MARKETPLACE_URL env or default)
        // and returns the list of available plugins. Cross-references installed plugin ids so the
        // UI can mark entries as "installed" / "update available". Graceful fallback to an empty
        // list if the remote manifest is unreachable — the feature is best-effort, not critical path.
        // Built-in fallback catalogue — used when no external marketplace is reachable.
        // Every entry is a first-party plugin shipped with the NKS WDC source tree, so
        // the list is always meaningful even on a fresh install with no network. When
        // a real marketplace server comes online it takes precedence.
        static IEnumerable<object> BuiltInMarketplaceCatalogue(HashSet<string> installedIds)
        {
            foreach (var e in BundledPlugins)
            {
                yield return new
                {
                    id = e.Id,
                    name = e.Name,
                    version = "1.0.0",
                    description = e.Description,
                    downloadUrl = (string?)null,
                    author = "NKS",
                    license = "MIT",
                    category = e.Category,
                    installed = installedIds.Contains(e.Id),
                    builtIn = true,
                };
            }
        }

        // Default source is the plugin catalog the daemon already uses for
        // auto-sync (catalog-api /api/v1/plugins/catalog). NKS_WDC_MARKETPLACE_URL
        // still points the tab at a custom plugins.json-style feed.
        app.MapGet("/api/plugins/marketplace", async (IHttpClientFactory httpFactory, PluginCatalogClient pluginCatalog) =>
        {
            var marketplaceUrl = Environment.GetEnvironmentVariable("NKS_WDC_MARKETPLACE_URL");

            var installedIds = new HashSet<string>(
                pluginLoader.Plugins.Select(p => p.Instance.Id),
                StringComparer.OrdinalIgnoreCase);

            if (string.IsNullOrWhiteSpace(marketplaceUrl))
            {
                if (DateTime.UtcNow - pluginCatalog.LastFetch > TimeSpan.FromHours(1))
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await pluginCatalog.RefreshAsync(cts.Token);
                }
                if (pluginCatalog.Cached.Count > 0)
                {
                    var installed = pluginLoader.Plugins
                        .GroupBy(p => p.Instance.Id, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(
                            g => g.Key,
                            g => (Name: g.First().Instance.DisplayName,
                                  Description: string.IsNullOrEmpty(g.First().Instance.Description)
                                      ? g.First().Manifest?.Description ?? ""
                                      : g.First().Instance.Description),
                            StringComparer.OrdinalIgnoreCase);
                    var entries = CatalogMarketplace(pluginCatalog.Cached, installed);
                    return Results.Ok(new { source = "catalog", reachable = true, plugins = entries, count = entries.Count });
                }
                var offline = BuiltInMarketplaceCatalogue(installedIds).ToList();
                return Results.Ok(new
                {
                    source = "built-in",
                    reachable = true,
                    plugins = offline,
                    count = offline.Count,
                    error = "Plugin catalog unreachable, showing the plugins bundled with WDC"
                });
            }

            try
            {
                using var client = httpFactory.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(5);
                using var response = await client.GetAsync(marketplaceUrl);
                if (!response.IsSuccessStatusCode)
                {
                    var fallback = BuiltInMarketplaceCatalogue(installedIds).ToList();
                    return Results.Ok(new
                    {
                        source = "built-in",
                        reachable = true,
                        plugins = fallback,
                        count = fallback.Count,
                        error = $"Remote marketplace unreachable ({(int)response.StatusCode}) — showing built-in catalogue"
                    });
                }

                var json = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);
                var entries = new List<object>();
                if (doc.RootElement.TryGetProperty("plugins", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                        var name = item.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? id : id;
                        var version = item.TryGetProperty("version", out var vEl) ? vEl.GetString() ?? "" : "";
                        var description = item.TryGetProperty("description", out var dEl) ? dEl.GetString() ?? "" : "";
                        var downloadUrl = item.TryGetProperty("downloadUrl", out var duEl) ? duEl.GetString() ?? "" : "";
                        var author = item.TryGetProperty("author", out var aEl) ? aEl.GetString() ?? "" : "";
                        var license = item.TryGetProperty("license", out var lEl) ? lEl.GetString() ?? "" : "";
                        var sha256 = item.TryGetProperty("sha256", out var shEl) ? shEl.GetString() : null;
                        entries.Add(new
                        {
                            id,
                            name,
                            version,
                            description,
                            downloadUrl,
                            sha256,
                            author,
                            license,
                            installed = installedIds.Contains(id),
                        });
                    }
                }

                return Results.Ok(new
                {
                    source = marketplaceUrl,
                    reachable = true,
                    plugins = entries,
                    count = entries.Count
                });
            }
            catch (Exception ex)
            {
                // Network/DNS/timeout — fall back to the built-in catalogue so the
                // user always has something to install from the Marketplace tab on a
                // fresh install with no network. The error field is surfaced by
                // PluginManager.vue as a warning banner.
                var fallback = BuiltInMarketplaceCatalogue(installedIds).ToList();
                return Results.Ok(new
                {
                    source = "built-in",
                    reachable = true,
                    plugins = fallback,
                    count = fallback.Count,
                    error = $"Remote marketplace unreachable ({ex.Message}) — showing built-in catalogue"
                });
            }
        });

        // GET /api/plugins/ports — returns all IPortMetadata registrations from every loaded plugin.
        // Plugins that do not register any IPortMetadata simply contribute nothing to the list.
        // Returns an empty array [] when no plugin has opted in (safe for frontend to poll).
        app.MapGet("/api/plugins/ports", (IServiceProvider sp) =>
        {
            var ports = sp.GetServices<NKS.WebDevConsole.Core.Interfaces.IPortMetadata>();
            var dtos = ports.Select(p => new
            {
                key = p.Key,
                label = p.Label,
                pluginId = p.PluginId,
                defaultPort = p.DefaultPort,
                currentPort = p.CurrentPort,
                isActive = p.IsActive,
            });
            return Results.Ok(dtos);
        });

        app.MapGet("/api/plugins/{id}/ui", (string id, IServiceProvider sp) =>
        {
            var plugin = pluginLoader.Plugins.FirstOrDefault(p => p.Instance.Id == id);
            if (plugin == null) return Results.NotFound();

            try
            {
                // Check if the plugin implements IFrontendPanelProvider via reflection (cross-ALC).
                // Must project panels by reflection too because PanelDef lives in the Core assembly
                // loaded under the plugin's ALC, not the daemon's default ALC — direct cast fails.
                var uiMethod = plugin.Instance.GetType().GetMethod("GetUiDefinition");
                if (uiMethod != null)
                {
                    var def = uiMethod.Invoke(plugin.Instance, null);
                    if (def != null)
                    {
                        var pidProp = def.GetType().GetProperty("PluginId");
                        var catProp = def.GetType().GetProperty("Category");
                        var iconProp = def.GetType().GetProperty("Icon");
                        var panelsProp = def.GetType().GetProperty("Panels");

                        var panelsOut = new List<object>();
                        if (panelsProp?.GetValue(def) is System.Collections.IEnumerable panelsEnum)
                        {
                            foreach (var p in panelsEnum)
                            {
                                if (p is null) continue;
                                var t = p.GetType();
                                var typeStr = t.GetProperty("Type")?.GetValue(p)?.ToString() ?? "";
                                var propsRaw = t.GetProperty("Props")?.GetValue(p);
                                // PanelDef.Props is IDictionary<string,object> — flatten to a plain
                                // dictionary so System.Text.Json serialises it as a JSON object.
                                var propsDict = new Dictionary<string, object?>();
                                if (propsRaw is System.Collections.IDictionary dict)
                                {
                                    foreach (System.Collections.DictionaryEntry entry in dict)
                                    {
                                        propsDict[entry.Key?.ToString() ?? ""] = entry.Value;
                                    }
                                }
                                panelsOut.Add(new { type = typeStr, props = propsDict });
                            }
                        }

                        // F91: project NavEntries (nullable array of NavContribution) across
                        // the plugin ALC boundary using the same reflection idiom as panels.
                        var navProp = def.GetType().GetProperty("NavEntries");
                        var navOut = new List<object>();
                        if (navProp?.GetValue(def) is System.Collections.IEnumerable navEnum)
                        {
                            foreach (var n in navEnum)
                            {
                                if (n is null) continue;
                                var t = n.GetType();
                                navOut.Add(new
                                {
                                    id = t.GetProperty("Id")?.GetValue(n)?.ToString() ?? "",
                                    label = t.GetProperty("Label")?.GetValue(n)?.ToString() ?? "",
                                    icon = t.GetProperty("Icon")?.GetValue(n)?.ToString() ?? "",
                                    route = t.GetProperty("Route")?.GetValue(n)?.ToString() ?? "",
                                    order = t.GetProperty("Order")?.GetValue(n) is int o ? o : 100
                                });
                            }
                        }

                        // If the plugin gave us an empty panel list, fall through to the default
                        // (it's most likely a plugin scaffolding bug — don't punish the user with
                        // a blank page).
                        if (panelsOut.Count > 0)
                        {
                            return Results.Ok(new
                            {
                                pluginId = pidProp?.GetValue(def)?.ToString() ?? id,
                                category = catProp?.GetValue(def)?.ToString() ?? "Services",
                                icon = iconProp?.GetValue(def)?.ToString() ?? "el-icon-setting",
                                panels = panelsOut,
                                navEntries = navOut
                            });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                app.Logger.LogWarning(ex, "Cross-ALC reflection on GetUiDefinition failed for plugin {Id} — falling back to default UI", id);
            }

            // Fallback: generic UI schema for plugins that don't provide their own
            return Results.Ok(new
            {
                pluginId = id,
                category = "Services",
                icon = "el-icon-setting",
                panels = new[]
                {
                    new { type = "service-status-card", props = (object)new { serviceId = id } },
                    new { type = "log-viewer", props = (object)new { serviceId = id } }
                },
                navEntries = Array.Empty<object>()
            });
        });

        // F91 aggregator — single round-trip for the sidebar. Returns nav entries
        // from every currently-enabled plugin, flattened + sorted by (category,
        // order, label). Disabled plugins contribute nothing. Replaces the need
        // for the frontend to fetch /api/plugins/{id}/ui N times when building
        // the sidebar.
        app.MapGet("/api/plugins/ui", (IServiceProvider sp, PluginState pluginState) =>
        {
            var result = new List<object>();
            foreach (var plugin in pluginLoader.Plugins)
            {
                if (!pluginState.IsEnabled(plugin.Instance.Id)) continue;
                try
                {
                    var uiMethod = plugin.Instance.GetType().GetMethod("GetUiDefinition");
                    var def = uiMethod?.Invoke(plugin.Instance, null);
                    if (def is null) continue;

                    var pluginId = def.GetType().GetProperty("PluginId")?.GetValue(def)?.ToString()
                        ?? plugin.Instance.Id;
                    var category = def.GetType().GetProperty("Category")?.GetValue(def)?.ToString()
                        ?? "Services";
                    var fallbackIcon = def.GetType().GetProperty("Icon")?.GetValue(def)?.ToString()
                        ?? "el-icon-setting";

                    if (def.GetType().GetProperty("NavEntries")?.GetValue(def)
                        is System.Collections.IEnumerable navEnum)
                    {
                        foreach (var n in navEnum)
                        {
                            if (n is null) continue;
                            var t = n.GetType();
                            result.Add(new
                            {
                                pluginId,
                                category,
                                id = t.GetProperty("Id")?.GetValue(n)?.ToString() ?? "",
                                label = t.GetProperty("Label")?.GetValue(n)?.ToString() ?? "",
                                icon = (t.GetProperty("Icon")?.GetValue(n)?.ToString() is { Length: > 0 } ic)
                                    ? ic : fallbackIcon,
                                route = t.GetProperty("Route")?.GetValue(n)?.ToString() ?? "",
                                order = t.GetProperty("Order")?.GetValue(n) is int o ? o : 100
                            });
                        }
                    }
                }
                catch (Exception ex)
                {
                    app.Logger.LogWarning(ex, "F91 nav aggregation failed for plugin {Id}", plugin.Instance.Id);
                }
            }
            return Results.Ok(new { entries = result });
        });

        // Plugin install — Phase 7. Downloads a plugin .zip from a marketplace URL, validates,
        // extracts into the plugins directory. Daemon restart required to load the new DLL
        // because AssemblyLoadContext does not unload while assemblies are referenced.
        // Returns { installed: true, restartRequired: true, path: "..." }.
        // MCP intent-gated under kind=plugin_install. Installing a new plugin
        // loads its DLL via PluginLoadContext on next daemon boot — arbitrary
        // code execution if the downloadUrl is operator-untrusted. Header-
        // driven gate so the GUI marketplace install button stays untouched.
        app.MapPost("/api/plugins/install", async (
            HttpContext ctx,
            IHttpClientFactory httpFactory,
            PluginCatalogClient pluginCatalog,
            PluginState pluginState,
            NKS.WebDevConsole.Core.Interfaces.IDeployIntentValidator intentValidator,
            CancellationToken ct) =>
        {
            Dictionary<string, string>? body;
            try
            {
                body = await ctx.Request.ReadFromJsonAsync<Dictionary<string, string>>(ct);
            }
            catch (System.Text.Json.JsonException ex)
            {
                return Results.BadRequest(new { error = $"Invalid JSON body: {ex.Message}" });
            }
            var downloadUrl = body?.GetValueOrDefault("downloadUrl") ?? "";
            var pluginId = body?.GetValueOrDefault("id") ?? "";
            var expectedSha256 = (body?.GetValueOrDefault("sha256") ?? "").Trim();

            if (string.IsNullOrWhiteSpace(pluginId))
                return Results.BadRequest(new { error = "id required" });

            // The running daemon holds the DLL, so replacing it would stop half way.
            if (pluginLoader.Plugins.Any(p => p.Instance.Id.Equals(pluginId, StringComparison.OrdinalIgnoreCase)
                                              && PluginFolders.IsInstalledCopy(p.Assembly.Location, pluginId)))
                return Results.Conflict(new { error = "plugin-is-loaded", detail = $"Uninstall '{pluginId}' and restart the daemon before installing it again." });

            // The user approves an MCP install by plugin id only, so the archive has
            // to be the one the catalog lists under that id.
            if (NKS.WebDevConsole.Daemon.Mcp.McpCallerContext.IsMcpToken)
            {
                var listed = await FindCatalogDownloadAsync(pluginCatalog, pluginId, ct);
                if (listed is null)
                    return Results.NotFound(new { error = "not_in_catalog", detail = $"The plugin catalog has no download for '{pluginId}'." });
                if ((downloadUrl.Length > 0 && !string.Equals(downloadUrl, listed.DownloadUrl, StringComparison.Ordinal))
                    || (expectedSha256.Length > 0 && !string.Equals(expectedSha256, listed.Sha256, StringComparison.OrdinalIgnoreCase)))
                    return Results.Json(
                        new { error = "not_from_catalog", detail = $"downloadUrl and sha256 must match the catalog entry of '{pluginId}'; leave them out to use it." },
                        statusCode: 403);
                downloadUrl = listed.DownloadUrl!;
                expectedSha256 = listed.Sha256!;
            }
            if (string.IsNullOrWhiteSpace(downloadUrl))
                return Results.BadRequest(new { error = "downloadUrl required" });

            var piIntentToken = ctx.Request.Headers["X-Intent-Token"].FirstOrDefault();
            if (!string.IsNullOrEmpty(piIntentToken) || NKS.WebDevConsole.Daemon.Mcp.McpCallerContext.IsMcpToken)
            {
                var piAllowUnconfirmed = string.Equals(
                    ctx.Request.Headers["X-Allow-Unconfirmed"].FirstOrDefault(), "true",
                    StringComparison.OrdinalIgnoreCase);
                var piVerdict = await intentValidator.ValidateAndConsumeAsync(
                    piIntentToken ?? "", "plugin_install", domain: pluginId, host: "*plugin*", piAllowUnconfirmed, ct);
                if (!piVerdict.Ok)
                    return Results.Json(
                        new { error = "intent_rejected", reason = piVerdict.Reason, detail = piVerdict.Detail },
                        statusCode: piVerdict.Reason == "pending_confirmation" ? 425 : 403);
            }

            // Validate plugin id — only [a-z0-9.-]+ to prevent directory traversal in extract path
            if (!System.Text.RegularExpressions.Regex.IsMatch(pluginId, @"^[a-zA-Z0-9._\-]{1,128}$"))
                return Results.BadRequest(new { error = "Invalid plugin id" });

            // Validate download URL — must be HTTPS (or HTTP for localhost dev)
            if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri))
                return Results.BadRequest(new { error = "Invalid downloadUrl" });
            var schemeOk = uri.Scheme == "https" ||
                           (uri.Scheme == "http" && (uri.Host == "localhost" || uri.Host == "127.0.0.1"));
            if (!schemeOk)
                return Results.BadRequest(new { error = "downloadUrl must be HTTPS (or HTTP localhost)" });

            // A plugin DLL runs inside the daemon (elevated on Windows), so an archive
            // from an arbitrary URL must match a SHA-256 the caller got from a trusted
            // catalogue entry. Loopback URLs stay hash-optional for local plugin dev.
            var isLoopbackUrl = uri.IsLoopback;
            if (expectedSha256.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(expectedSha256, "^[0-9a-fA-F]{64}$"))
                return Results.BadRequest(new { error = "sha256 must be 64 hex characters" });
            if (expectedSha256.Length == 0 && !isLoopbackUrl)
                return Results.BadRequest(new { error = "sha256 is required for plugin downloads" });

            var targetDir = PluginFolders.InstalledDir(copiesRoot, pluginId);
            if (!NKS.WebDevConsole.Daemon.Config.PathContainment.IsUnder(copiesRoot, targetDir))
                return Results.BadRequest(new { error = "Resolved path escapes plugins root" });

            var cacheDir = Path.Combine(NKS.WebDevConsole.Core.Services.WdcPaths.CacheRoot, "plugin-installs");
            Directory.CreateDirectory(cacheDir);
            var tempZip = Path.Combine(cacheDir, $"{pluginId}-{Guid.NewGuid():N}.zip");

            try
            {
                using (var client = httpFactory.CreateClient())
                {
                    client.Timeout = TimeSpan.FromMinutes(2);
                    using var stream = await client.GetStreamAsync(uri);
                    using var fs = File.Create(tempZip);
                    await stream.CopyToAsync(fs);
                }

                if (expectedSha256.Length > 0)
                {
                    string actualSha256;
                    using (var verify = File.OpenRead(tempZip))
                        actualSha256 = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(verify, ct));
                    if (!actualSha256.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(tempZip); } catch { /* best effort */ }
                        return Results.BadRequest(new { error = $"SHA-256 mismatch for plugin {pluginId}: expected {expectedSha256}, got {actualSha256}" });
                    }
                }

                // Extract to staging dir first, then atomic rename onto target
                var stagingDir = targetDir + ".staging";
                if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true);
                Directory.CreateDirectory(stagingDir);

                using (var fs = File.OpenRead(tempZip))
                using (var zip = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Read))
                {
                    foreach (var entry in zip.Entries)
                    {
                        if (string.IsNullOrEmpty(entry.Name)) continue;
                        if (entry.FullName.Contains("..")) continue; // zip-slip defense
                        var dest = Path.GetFullPath(Path.Combine(stagingDir, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                        if (!PathContainment.IsUnder(stagingDir, dest))
                            continue;
                        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                        using var entryStream = entry.Open();
                        using var outFs = File.Create(dest);
                        await entryStream.CopyToAsync(outFs);
                    }
                }

                // The archive does not say which version it is; the catalog entry it came from does.
                var version = pluginCatalog.Cached
                    .FirstOrDefault(p => pluginId.Equals(p.Id, StringComparison.OrdinalIgnoreCase))?.Releases?
                    .FirstOrDefault(r => r.Downloads?.Any(d => d.Url == downloadUrl) == true)?.Version;
                if (PluginFolders.PrepareInstalled(stagingDir, pluginId, version) is { } problem)
                {
                    Directory.Delete(stagingDir, recursive: true);
                    return Results.BadRequest(new { error = problem });
                }

                if (Directory.Exists(targetDir)) Directory.Delete(targetDir, recursive: true);
                Directory.Move(stagingDir, targetDir);
                pluginState.ClearUninstalled(pluginId);

                return Results.Ok(new
                {
                    installed = true,
                    id = pluginId,
                    path = targetDir,
                    restartRequired = true,
                    message = "Plugin extracted. Restart the daemon to load it."
                });
            }
            catch (Exception ex)
            {
                return Results.Problem($"Install failed: {ex.Message}");
            }
            finally
            {
                try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
            }
        });

        // F91.4: uninstall a plugin. Must be disabled first (enabled plugins would
        // have their DLL locked by the running ALC). Also refuses when another
        // enabled plugin still depends on this one. Removes the plugin directory
        // on disk — DLL stays loaded in the current process (AssemblyLoadContext
        // doesn't unload while referenced), so the response flags restartRequired
        // and the UI surfaces that note so users know to restart.
        // MCP intent-gated under kind=plugin_uninstall. Uninstalling a plugin
        // removes a capability (deploy, SSL, MariaDB, …) from the daemon and
        // can break running services. Header-driven gate; GUI uninstall button
        // keeps working without a token.
        app.MapDelete("/api/plugins/{id}", async (
            string id,
            PluginState pluginState,
            NKS.WebDevConsole.Core.Interfaces.IDeployIntentValidator intentValidator,
            HttpContext ctx,
            CancellationToken ct) =>
        {
            // Path safety: same [a-z0-9.-]+ rule as install so the computed plugin
            // directory can't escape the plugins root.
            if (!System.Text.RegularExpressions.Regex.IsMatch(id, @"^[a-zA-Z0-9._\-]{1,128}$"))
                return Results.BadRequest(new { error = "Invalid plugin id" });

            var puIntentToken = ctx.Request.Headers["X-Intent-Token"].FirstOrDefault();
            if (!string.IsNullOrEmpty(puIntentToken) || NKS.WebDevConsole.Daemon.Mcp.McpCallerContext.IsMcpToken)
            {
                var puAllowUnconfirmed = string.Equals(
                    ctx.Request.Headers["X-Allow-Unconfirmed"].FirstOrDefault(), "true",
                    StringComparison.OrdinalIgnoreCase);
                var puVerdict = await intentValidator.ValidateAndConsumeAsync(
                    puIntentToken ?? "", "plugin_uninstall", domain: id, host: "*plugin*", puAllowUnconfirmed, ct);
                if (!puVerdict.Ok)
                    return Results.Json(
                        new { error = "intent_rejected", reason = puVerdict.Reason, detail = puVerdict.Detail },
                        statusCode: puVerdict.Reason == "pending_confirmation" ? 425 : 403);
            }

            var plugin = pluginLoader.Plugins.FirstOrDefault(p => p.Instance.Id == id);
            if (plugin == null) return Results.NotFound(new { error = $"Plugin '{id}' not loaded" });

            if (pluginState.IsEnabled(id))
            {
                return Results.BadRequest(new
                {
                    error = "plugin-is-enabled",
                    id,
                    message = "Disable the plugin before uninstalling.",
                });
            }

            // Refuse if any enabled plugin would lose a dependency. Uses the same
            // traversal as /disable so the UX is consistent.
            var dependents = new List<string>();
            foreach (var other in pluginLoader.Plugins)
            {
                if (other.Instance.Id == id) continue;
                if (!pluginState.IsEnabled(other.Instance.Id)) continue;
                var deps = other.Manifest?.Dependencies;
                if (deps is null) continue;
                var hardHit = deps.Hard?.Any(h => string.Equals(h, id, StringComparison.OrdinalIgnoreCase)) == true;
                if (hardHit) dependents.Add(other.Instance.Id);
            }
            if (dependents.Count > 0)
            {
                return Results.BadRequest(new { error = "has-dependents", id, dependents });
            }

            // Only a marketplace copy is deleted. Files that came with the app stay,
            // so the plugin can be restored; the list keeps it from loading.
            int deleted = 0, locked = 0;
            // Older versions of WDC installed into the app folder.
            foreach (var root in new[] { copiesRoot, Path.GetFullPath(pluginDir) })
            {
                var installedDir = PluginFolders.InstalledDir(root, id);
                if (!PathContainment.IsUnder(root, installedDir) || !Directory.Exists(installedDir)) continue;
                var held = locked;
                foreach (var file in Directory.EnumerateFiles(installedDir, "*", SearchOption.AllDirectories).ToList())
                {
                    // plugin.json goes last: without it the loader would not see the
                    // folder and never delete the DLLs this process still holds.
                    if (Path.GetFileName(file).Equals("plugin.json", StringComparison.OrdinalIgnoreCase)) continue;
                    try { File.Delete(file); deleted++; }
                    catch { locked++; }
                }
                if (locked == held)
                {
                    try { Directory.Delete(installedDir, recursive: true); } catch { /* deleted on the next start */ }
                }
            }

            pluginState.MarkUninstalled(id);

            return Results.Ok(new
            {
                uninstalled = true,
                id,
                deletedFiles = deleted,
                lockedFiles = locked,
                restartRequired = true,
                message = "Plugin uninstalled. It stays loaded until the daemon restarts.",
            });
        });

        // F91.12: restore a previously uninstalled plugin whose files are still on
        // disk. Without them the plugin stays on the uninstalled list and the
        // caller has to install it again.
        app.MapPost("/api/plugins/restore/{id}", (string id, PluginState pluginState, IHostApplicationLifetime lifetime) =>
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(id, @"^[a-zA-Z0-9._\-]{1,128}$"))
                return Results.BadRequest(new { error = "Invalid plugin id" });

            if (!PluginFolders.Exists(copiesRoot, id) && !PluginFolders.Exists(pluginDir, id))
            {
                return Results.Ok(new
                {
                    restored = false,
                    id,
                    restartRequired = false,
                    rebuildRequired = true,
                    message = "Plugin files are not on disk. Install the plugin from the catalog, or reinstall WDC.",
                });
            }

            pluginState.ClearUninstalled(id);
            DaemonExit.Schedule(lifetime, DaemonExit.Restart);
            return Results.Ok(new
            {
                restored = true,
                id,
                restartRequired = true,
                rebuildRequired = false,
                message = "Plugin restored. The daemon is restarting.",
            });
        });

        // Plugin brand icon: streams embedded SVG resource from plugin DLL
        app.MapGet("/api/plugins/{id}/icon", (string id) =>
        {
            // Accept either full plugin id (nks.wdc.apache) or short service id (apache)
            var plugin = pluginLoader.Plugins.FirstOrDefault(p =>
                p.Instance.Id.Equals(id, StringComparison.OrdinalIgnoreCase)
                || p.Instance.Id.EndsWith("." + id, StringComparison.OrdinalIgnoreCase)
                || p.Instance.Id.Split('.').Last().Equals(id, StringComparison.OrdinalIgnoreCase));

            if (plugin is null)
                return Results.NotFound();

            var asm = plugin.Instance.GetType().Assembly;
            // Resource name pattern: {AssemblyName}.Resources.icon.svg
            var resourceName = asm.GetManifestResourceNames()
                .FirstOrDefault(r => r.EndsWith(".Resources.icon.svg", StringComparison.OrdinalIgnoreCase)
                                  || r.EndsWith(".icon.svg", StringComparison.OrdinalIgnoreCase));
            if (resourceName is null)
                return Results.NotFound();

            using var stream = asm.GetManifestResourceStream(resourceName);
            if (stream is null)
                return Results.NotFound();

            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return Results.File(ms.ToArray(), "image/svg+xml");
        });
    }
}
