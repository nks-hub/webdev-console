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

namespace NKS.WebDevConsole.Daemon.Sites;

/// <summary>
/// First-run onboarding state and completion.
/// Moved verbatim out of Program.cs; registered from there at the same
/// point in the pipeline so route order is unchanged.
/// </summary>
internal static class OnboardingEndpoints
{
    /// <summary>Exists once the welcome wizard was finished; without it the app opens the wizard.</summary>
    internal static string CompletedFlag => Path.Combine(NKS.WebDevConsole.Core.Services.WdcPaths.DataRoot, "onboarding-complete.flag");

    private static bool MkcertCaInstalled() => SslEndpoints.IsCaTrusted(SslEndpoints.MkcertCaRoot());

    /// <summary>
    /// major.minor of the PHP version a new site starts on: the saved choice when it is installed,
    /// else the newest installed one, else empty. An empty version means "no PHP" to the vhost
    /// generator, so a site that should run PHP must never be created with it.
    /// </summary>
    internal static string PickDefaultPhp(IEnumerable<string> installedVersions, string? preferred)
    {
        static string MajorMinor(string v) => string.Join('.', v.Split('.').Take(2));
        var minors = installedVersions.Select(MajorMinor).Where(v => Version.TryParse(v, out _)).Distinct().ToList();
        var wanted = MajorMinor(preferred ?? "");
        if (minors.Contains(wanted)) return wanted;
        return minors.OrderByDescending(Version.Parse).FirstOrDefault() ?? "";
    }

    public static void MapOnboardingEndpoints(this WebApplication app)
    {
        // Onboarding state — Phase 7 plan item.
        // First-run detection: a simple ~/.wdc/data/onboarding-complete.flag file marks the
        // wizard as finished. Before that file exists the frontend shows the onboarding
        // wizard. The wizard also returns which prerequisites are already satisfied so it
        // can skip ahead past any steps the user has already completed manually.
        app.MapGet("/api/onboarding/state", (BinaryManager bm) =>
        {
            var flagFile = CompletedFlag;

            var installed = bm.ListInstalled();
            var hasApache = installed.Any(b => b.App.Equals("apache", StringComparison.OrdinalIgnoreCase));
            var hasPhp = installed.Any(b => b.App.Equals("php", StringComparison.OrdinalIgnoreCase));
            var hasMysql = installed.Any(b => b.App.Equals("mysql", StringComparison.OrdinalIgnoreCase));
            var hasMkcert = installed.Any(b => b.App.Equals("mkcert", StringComparison.OrdinalIgnoreCase));

            var mkcertCaInstalled = MkcertCaInstalled();

            // ListInstalled is newest-first per app, so FirstOrDefault is the latest version.
            string? VersionOf(string app) =>
                installed.FirstOrDefault(b => b.App.Equals(app, StringComparison.OrdinalIgnoreCase))?.Version;

            return Results.Ok(new
            {
                completed = File.Exists(flagFile),
                prerequisites = new
                {
                    apacheInstalled = hasApache,
                    phpInstalled = hasPhp,
                    mysqlInstalled = hasMysql,
                    mkcertBinaryInstalled = hasMkcert,
                    mkcertCaInstalled,
                },
                versions = new
                {
                    apache = VersionOf("apache"),
                    php = VersionOf("php"),
                    mysql = VersionOf("mysql"),
                    mkcert = VersionOf("mkcert"),
                }
            });
        });

        app.MapPost("/api/onboarding/complete", async (SiteManager siteManager, SiteOrchestrator siteOrch, BinaryManager bm, SettingsStore settings, bool? seedSite = null) =>
        {
            var flagFile = CompletedFlag;
            Directory.CreateDirectory(Path.GetDirectoryName(flagFile)!);
            File.WriteAllText(flagFile, DateTime.UtcNow.ToString("O"));

            // Closing the wizard for good is not a request for a site.
            if (seedSite == false)
                return Results.Ok(new { completed = true, site = new { state = "skipped", error = (string?)null } });

            // What happened to the localhost site: "exists", "created" or "failed",
            // so the wizard does not announce a site that is not there.
            var siteState = "exists";
            string? siteError = null;
            // Seed a `localhost` site with an About page so the user gets a
            // working http://localhost/ out of the box — dashboard link that
            // doesn't 404. Skipped if they already have one (don't clobber).
            try
            {
                var docRoot = Path.Combine(NKS.WebDevConsole.Core.Services.WdcPaths.DataRoot, "default-site");
                Directory.CreateDirectory(docRoot);
                var indexPath = Path.Combine(docRoot, "index.php");
                if (!File.Exists(indexPath))
                {
                    await File.WriteAllTextAsync(indexPath,
                        "<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\">" +
                        "<title>NKS WebDev Console — about</title>" +
                        "<style>body{font-family:-apple-system,Segoe UI,Inter,sans-serif;max-width:780px;margin:4rem auto;padding:0 1.5rem;color:#1f2937;line-height:1.55}" +
                        "h1{font-weight:600;letter-spacing:-0.02em}code,pre{background:#f3f4f6;padding:2px 6px;border-radius:4px;font-size:.9em}" +
                        "pre{padding:12px 16px;overflow-x:auto}.pill{display:inline-block;padding:2px 10px;border-radius:999px;background:#dbeafe;color:#1e40af;font-size:.8em;margin-right:6px}</style>" +
                        "</head><body><h1>NKS WebDev Console</h1>" +
                        "<p><span class=\"pill\">localhost</span><span class=\"pill\">Apache + PHP-FPM</span>It works!</p>" +
                        "<p>This is the default site seeded by NKS WDC at first-run. You're hitting it through Apache, which proxied the request to PHP-FPM and executed <code>index.php</code>.</p>" +
                        "<h3>Runtime</h3><pre><?php\n" +
                        "  echo 'PHP:         ' . PHP_VERSION . ' (' . PHP_OS . \", \" . php_sapi_name() . \"\\n\";\n" +
                        "  echo 'Server:      ' . ($_SERVER['SERVER_SOFTWARE'] ?? 'n/a') . \"\\n\";\n" +
                        "  echo 'Host:        ' . ($_SERVER['HTTP_HOST'] ?? 'n/a') . \"\\n\";\n" +
                        "  echo 'INI:         ' . (php_ini_loaded_file() ?: '(none)') . \"\\n\";\n" +
                        "?></pre>" +
                        "<h3>Next steps</h3><ul>" +
                        "<li>Create your own site under <strong>Sites → New</strong>.</li>" +
                        "<li>Add <code>127.0.0.1 myapp.loc</code> to <code>/etc/hosts</code> (WDC prompts for admin the first time).</li>" +
                        "<li>Manage PHP versions, Apache config, MariaDB, Redis from the sidebar.</li></ul>" +
                        "<p style=\"margin-top:3rem;color:#6b7280;font-size:.85em;\">Generated by NKS WDC — remove this file or change <code>DocumentRoot</code> to point elsewhere.</p>" +
                        "</body></html>");
                }
                if (!siteManager.Sites.Keys.Any(d => string.Equals(d, "localhost", StringComparison.OrdinalIgnoreCase)))
                {
                    // CreateAsync persists the vhost TOML + registers the site in the
                    // SiteManager dictionary. ApplyAsync alone would generate the Apache
                    // vhost file but leave SiteManager unaware of the site, so on next
                    // daemon restart the site would vanish. This is the same order the
                    // /api/sites POST handler uses.
                    // The page is PHP, and the vhost generator only wires PHP for a
                    // non-empty version, so the seed gets the saved or newest installed one.
                    // HTTPS only when the mkcert CA is trusted: without it the certificate
                    // step fails and the very first site would open with an apply error.
                    var installed = bm.ListInstalled();
                    var created = await siteManager.CreateAsync(new NKS.WebDevConsole.Core.Models.SiteConfig
                    {
                        Domain = "localhost",
                        DocumentRoot = docRoot,
                        PhpVersion = PickDefaultPhp(
                            installed.Where(b => b.App.Equals("php", StringComparison.OrdinalIgnoreCase)).Select(b => b.MajorMinor),
                            NKS.WebDevConsole.Daemon.Services.PhpEndpoints.PreferredVersion(settings)),
                        SslEnabled = MkcertCaInstalled()
                            && installed.Any(b => b.App.Equals("mkcert", StringComparison.OrdinalIgnoreCase)),
                        Enabled = true,
                        Aliases = new[] { "127.0.0.1" },
                    });
                    siteState = "created";
                    var applied = await siteOrch.ApplyAsync(created, CancellationToken.None);
                    if (!applied.Success)
                        siteError = string.Join("; ", applied.Steps
                            .Where(s => s.Status == SiteApplyStep.Failed).Select(s => $"{s.Name}: {s.Detail}"));
                }
            }
            catch (Exception ex)
            {
                app.Logger.LogWarning(ex, "Failed to seed default localhost site");
                if (siteState != "created") siteState = "failed";
                siteError = ex.Message;
            }
            return Results.Ok(new { completed = true, site = new { state = siteState, error = siteError } });
        });
    }
}
