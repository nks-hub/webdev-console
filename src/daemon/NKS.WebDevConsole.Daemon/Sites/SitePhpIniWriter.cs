using Microsoft.Extensions.Logging;
using NKS.WebDevConsole.Core.Models;
using NKS.WebDevConsole.Core.Services;

namespace NKS.WebDevConsole.Daemon.Sites;

/// <summary>
/// Generates a per-site php.ini override at
/// <c>~/.wdc/sites-php/{domain}/php.ini</c>. The file is built by copying
/// the global php.ini for the site's PHP version (written by the PHP
/// plugin via <c>PhpIniManager</c>) and appending a block of overrides
/// based on <see cref="SitePhpSettings"/>.
///
/// Rationale: mod_fcgid doesn't accept <c>php_value</c> / <c>php_admin_value</c>
/// in vhosts — those are mod_php only. To override PHP ini settings per
/// site we instead point php-cgi.exe at a different php.ini via the
/// <c>PHPRC</c> environment variable (injected through
/// <c>FcgidInitialEnv PHPRC</c> in the vhost). PHP reads every directive
/// from the top of the file to the bottom and later declarations win,
/// so appending is sufficient without a full re-render.
/// </summary>
public sealed class SitePhpIniWriter
{
    private readonly ILogger<SitePhpIniWriter> _logger;
    private readonly string _sitesPhpRoot;
    private readonly string _binariesRoot;
    private readonly string _phpLogDir;

    public SitePhpIniWriter(ILogger<SitePhpIniWriter> logger)
        : this(logger, Path.Combine(WdcPaths.Root, "sites-php"), WdcPaths.BinariesRoot, SitePhpErrorLog.LogDir)
    {
    }

    internal SitePhpIniWriter(ILogger<SitePhpIniWriter> logger, string sitesPhpRoot, string binariesRoot, string phpLogDir)
    {
        _logger = logger;
        _sitesPhpRoot = sitesPhpRoot;
        _binariesRoot = binariesRoot;
        _phpLogDir = phpLogDir;
    }

    private string LogPath(string domain) => Path.Combine(_phpLogDir, $"{domain}-errors.log");

    /// <summary>
    /// Write the per-site override file and return its absolute path, or
    /// <c>null</c> if no overrides are configured OR the global php.ini
    /// for the requested version cannot be found (we skip silently and
    /// let the vhost fall back to the default ini).
    /// </summary>
    public string? Write(SiteConfig site)
    {
        if (site.PhpSettings is null)
        {
            // The vhost uses this file whenever it exists.
            var unused = Path.Combine(_sitesPhpRoot, site.Domain, "php.ini");
            // File.Delete throws when the folder is missing, and a new site has none yet.
            if (File.Exists(unused)) File.Delete(unused);
            return null;
        }
        if (string.IsNullOrEmpty(site.PhpVersion) || site.PhpVersion == "none") return null;

        var globalIni = ResolveGlobalPhpIni(site.PhpVersion, _binariesRoot);
        if (globalIni is null || !File.Exists(globalIni))
        {
            _logger.LogWarning("Global php.ini not found for {Version}; skipping per-site override for {Domain}",
                site.PhpVersion, site.Domain);
            return null;
        }

        var siteDir = Path.Combine(_sitesPhpRoot, site.Domain);
        Directory.CreateDirectory(siteDir);
        var sitePhpIni = Path.Combine(siteDir, "php.ini");

        var global = File.ReadAllText(globalIni);
        var overrides = BuildOverrideBlock(site.PhpSettings);
        // This ini replaces the global one for the site, so it also has to carry the site's own error log.
        Directory.CreateDirectory(_phpLogDir);
        var combined = global + "\n\n; === Per-site overrides (NKS WDC) — do not edit manually ===\n" + overrides
            + SitePhpErrorLog.IniBlock(LogPath(site.Domain));

        NKS.WebDevConsole.Daemon.Config.AtomicWriter.WriteAllTextAtomic(sitePhpIni, combined);

        _logger.LogInformation("Wrote per-site php.ini for {Domain} to {Path}", site.Domain, sitePhpIni);
        return sitePhpIni;
    }

    /// <summary>
    /// Writes <c>{domain}/conf.d/10-wdc-site-log.ini</c>, a small ini that gives the site its own PHP error
    /// log without copying the global php.ini. It takes effect when the site's vhost points PHP at the
    /// directory with <c>FcgidInitialEnv PHP_INI_SCAN_DIR</c>; PHP then reads it after the global ini.
    /// Returns its path, or null (and removes a stale file) for a site that does not run PHP.
    /// </summary>
    public string? WriteSiteLog(SiteConfig site)
    {
        var scanDir = Path.Combine(_sitesPhpRoot, site.Domain, "conf.d");
        var runsPhp = site.NodeUpstreamPort == 0 && !string.IsNullOrEmpty(site.PhpVersion) && site.PhpVersion != "none";
        if (!runsPhp)
        {
            if (Directory.Exists(scanDir)) Directory.Delete(scanDir, recursive: true);
            return null;
        }

        Directory.CreateDirectory(_phpLogDir);
        Directory.CreateDirectory(scanDir);
        var file = Path.Combine(scanDir, SitePhpErrorLog.ScanFileName);
        NKS.WebDevConsole.Daemon.Config.AtomicWriter.WriteAllTextAtomic(
            file, "; NKS WDC: the PHP error log of this site — do not edit manually\n" + SitePhpErrorLog.IniBlock(LogPath(site.Domain)));
        return file;
    }

    /// <summary>
    /// Removes the per-site override file when the site is deleted or its
    /// PhpSettings is cleared. Safe to call when nothing exists.
    /// </summary>
    public void Remove(string domain)
    {
        try
        {
            var siteDir = Path.Combine(_sitesPhpRoot, domain);
            if (Directory.Exists(siteDir))
                Directory.Delete(siteDir, recursive: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to remove per-site php.ini dir for {Domain}", domain);
        }
    }

    private static string? ResolveGlobalPhpIni(string requestedVersion, string binariesRoot)
    {
        var phpRoot = Path.Combine(binariesRoot, "php");
        if (!Directory.Exists(phpRoot)) return null;

        var requested = requestedVersion.TrimEnd('.');
        var candidate = Directory.GetDirectories(phpRoot)
            .Where(d =>
            {
                var name = Path.GetFileName(d);
                return name == requested || name.StartsWith(requested + ".");
            })
            .OrderByDescending(d => Path.GetFileName(d), NKS.WebDevConsole.Core.Services.SemverVersionComparer.Instance)
            // bin/ on macOS and Linux builds, next to php.exe on Windows.
            .SelectMany(d => new[] { Path.Combine(d, "bin", "php.ini"), Path.Combine(d, "php.ini") })
            .FirstOrDefault(File.Exists);
        return candidate;
    }

    private static readonly System.Text.RegularExpressions.Regex SizeValue =
        new(@"^(-1|\d{1,7}[KMGkmg]?)$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex TimezoneValue =
        new(@"^[A-Za-z][A-Za-z0-9_+\-]{0,31}(/[A-Za-z0-9_+\-]{1,32}){0,2}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex ExtensionName =
        new(@"^[A-Za-z0-9_\-]{1,64}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Rejects values that would break out of their php.ini line. Every string
    /// here is written verbatim after "key = ", so a newline in memory_limit or
    /// an extension name would let a PUT /api/sites body append directives such
    /// as auto_prepend_file to the site's php.ini.
    /// </summary>
    public static void Validate(SitePhpSettings? s)
    {
        if (s is null) return;
        static void Size(string? v, string name)
        {
            if (!string.IsNullOrEmpty(v) && !SizeValue.IsMatch(v))
                throw new ArgumentException($"{name} must be a PHP size such as 256M, 1G or -1");
        }
        Size(s.MemoryLimit, "memory_limit");
        Size(s.PostMaxSize, "post_max_size");
        Size(s.UploadMaxFilesize, "upload_max_filesize");
        if (s.MaxExecutionTime is < -1) throw new ArgumentException("max_execution_time must be -1 or more");
        if (s.MaxInputTime is < -1) throw new ArgumentException("max_input_time must be -1 or more");
        if (!string.IsNullOrEmpty(s.Timezone) && !TimezoneValue.IsMatch(s.Timezone))
            throw new ArgumentException("date.timezone must be an IANA zone such as Europe/Prague");
        foreach (var ext in (s.ExtraExtensions ?? []).Concat(s.DisabledExtensions ?? []))
        {
            if (!string.IsNullOrWhiteSpace(ext) && !ExtensionName.IsMatch(ext.Trim()))
                throw new ArgumentException($"Invalid PHP extension name: {ext}");
        }
    }

    private static string BuildOverrideBlock(SitePhpSettings s)
    {
        // Defense in depth for TOML files edited on disk, which skip the API check.
        Validate(s);
        var sb = new System.Text.StringBuilder();

        if (!string.IsNullOrEmpty(s.MemoryLimit))
            sb.Append("memory_limit = ").AppendLine(s.MemoryLimit);

        if (s.MaxExecutionTime.HasValue)
            sb.Append("max_execution_time = ").AppendLine(s.MaxExecutionTime.Value.ToString());

        if (s.MaxInputTime.HasValue)
            sb.Append("max_input_time = ").AppendLine(s.MaxInputTime.Value.ToString());

        if (!string.IsNullOrEmpty(s.PostMaxSize))
            sb.Append("post_max_size = ").AppendLine(s.PostMaxSize);

        if (!string.IsNullOrEmpty(s.UploadMaxFilesize))
            sb.Append("upload_max_filesize = ").AppendLine(s.UploadMaxFilesize);

        if (s.DisplayErrors.HasValue)
            sb.Append("display_errors = ").AppendLine(s.DisplayErrors.Value ? "On" : "Off");

        if (!string.IsNullOrEmpty(s.Timezone))
            sb.Append("date.timezone = ").AppendLine(s.Timezone);

        if (s.OpcacheEnabled.HasValue)
        {
            sb.Append("opcache.enable = ").AppendLine(s.OpcacheEnabled.Value ? "1" : "0");
        }

        if (s.DisabledExtensions is { Count: > 0 })
        {
            // PHP doesn't have a direct "disable extension" directive — the
            // best we can do in an override is attempt to unload via `disable_functions`
            // or rely on the admin to edit the base ini. Emit a comment so users
            // understand why this didn't take effect if they hit it.
            foreach (var ext in s.DisabledExtensions)
            {
                sb.Append("; disable requested (not supported via override): ").AppendLine(ext);
            }
        }

        if (s.ExtraExtensions is { Count: > 0 })
        {
            foreach (var ext in s.ExtraExtensions)
            {
                if (string.IsNullOrWhiteSpace(ext)) continue;
                sb.Append("extension = ").AppendLine(ext);
            }
        }

        if (s.XdebugEnabled == true)
        {
            // Xdebug is a Zend extension, not a regular one. User must have
            // php_xdebug.dll present under ext/. We emit a guarded zend_extension
            // line so PHP falls back gracefully if the DLL is missing.
            sb.AppendLine("zend_extension = xdebug");
            sb.AppendLine("xdebug.mode = develop,debug");
            sb.AppendLine("xdebug.start_with_request = yes");
            sb.AppendLine("xdebug.client_host = 127.0.0.1");
            sb.AppendLine("xdebug.client_port = 9003");
        }
        else if (s.XdebugEnabled == false)
        {
            // Explicitly disabling xdebug: we can't unload it at ini level,
            // but we can set mode to off so it has zero runtime overhead.
            sb.AppendLine("xdebug.mode = off");
        }

        return sb.ToString();
    }
}
