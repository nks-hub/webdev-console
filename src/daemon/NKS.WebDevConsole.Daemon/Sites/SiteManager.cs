using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Tomlyn;
using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Core.Models;
using NKS.WebDevConsole.Core.Services;
using NKS.WebDevConsole.Daemon.Cloudflare;
using NKS.WebDevConsole.Daemon.Config;
using NKS.WebDevConsole.Daemon.Data;
using Microsoft.Extensions.Logging;

namespace NKS.WebDevConsole.Daemon.Sites;

public sealed class SiteManager : ISiteRegistry
{
    private readonly ILogger<SiteManager> _logger;
    private readonly TemplateEngine _templateEngine;
    private readonly AtomicWriter _writer;
    private readonly string _sitesDir;
    private readonly string _generatedDir;
    private readonly ConfigHistoryRepository? _history;
    // Read from every request thread while Create/Update/Delete mutate it, so
    // a plain Dictionary could corrupt or throw mid-enumeration. LoadAll swaps
    // in a fully built map instead of clearing the live one, so readers never
    // observe a transient empty registry.
    // Letter case does not matter in a host name, nor in the file names on Windows and macOS.
    private volatile ConcurrentDictionary<string, SiteConfig> _sites = new(StringComparer.OrdinalIgnoreCase);
    // Serialises mutations so the bind-conflict check and the write it guards
    // are atomic with respect to other creates/updates.
    private readonly SemaphoreSlim _mutationLock = new(1, 1);

    public SiteManager(ILogger<SiteManager> logger, TemplateEngine te, AtomicWriter aw, string sitesDir, string generatedDir,
        ConfigHistoryRepository? history = null)
    {
        _logger = logger;
        _templateEngine = te;
        _writer = aw;
        _sitesDir = sitesDir;
        _generatedDir = generatedDir;
        _history = history;
        Directory.CreateDirectory(_sitesDir);
        Directory.CreateDirectory(_generatedDir);
    }

    public IReadOnlyDictionary<string, SiteConfig> Sites => _sites;

    public SiteConfig? GetSite(string domain) =>
        _sites.TryGetValue(domain, out var s) ? s : null;

    public void LoadAll()
    {
        var loaded = new ConcurrentDictionary<string, SiteConfig>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(_sitesDir))
        {
            _sites = loaded;
            return;
        }

        // Simple line-based check: find top-level TOML keys (lines matching
        // `^key\s*=` at indent 0, excluding comment lines and table headers)
        // and warn when any don't correspond to a SiteConfig property. This
        // catches the class of bugs where someone hand-edits a TOML with a
        // typo like "phpVerion" — Tomlyn 2.3.0's deserialiser silently
        // drops unknown keys so without this check the user sees no hint
        // that their override wasn't applied. Warnings-only so one bad key
        // never bricks the loader.
        var knownKeys = typeof(SiteConfig)
            .GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Select(p => p.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var topKeyPattern = new System.Text.RegularExpressions.Regex(
            @"^(?<key>[A-Za-z_][A-Za-z0-9_\-]*)\s*=",
            System.Text.RegularExpressions.RegexOptions.Compiled);

        foreach (var file in Directory.GetFiles(_sitesDir, "*.toml"))
        {
            try
            {
                var toml = File.ReadAllText(file);
                var model = TomlSerializer.Deserialize<SiteConfig>(toml)
                    ?? throw new InvalidOperationException($"Failed to deserialize {file}");
                if (string.IsNullOrEmpty(model.Domain))
                    model.Domain = Path.GetFileNameWithoutExtension(file);

                // Top-level key sanity check — once we hit a `[table]` header,
                // subsequent keys belong to a subtable and aren't validated
                // against the root SiteConfig schema.
                var inSubtable = false;
                foreach (var rawLine in toml.Split('\n'))
                {
                    var line = rawLine.TrimEnd('\r');
                    if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith('#')) continue;
                    if (line.TrimStart().StartsWith('['))
                    {
                        inSubtable = true;
                        continue;
                    }
                    if (inSubtable) continue;
                    var m = topKeyPattern.Match(line);
                    if (!m.Success) continue;
                    var key = m.Groups["key"].Value;
                    if (!knownKeys.Contains(key))
                    {
                        _logger.LogWarning(
                            "Site TOML {File} contains unknown key '{Key}' — possibly a typo, value ignored",
                            Path.GetFileName(file), key);
                    }
                }

                NormalizeSiteBindAddresses(model);
                if (!loaded.TryAdd(model.Domain, model))
                    _logger.LogWarning("{File} describes site {Domain} a second time and is ignored", Path.GetFileName(file), model.Domain);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to load site config {File}", file);
            }
        }
        _sites = loaded;
        _logger.LogInformation("Loaded {Count} sites", loaded.Count);
    }

    /// <summary>First port from <paramref name="preferred"/> up that no other Node.js site is set to.</summary>
    internal int FreeNodePort(int preferred)
    {
        var used = _sites.Values.Select(s => s.NodeUpstreamPort).ToHashSet();
        var port = preferred;
        while (used.Contains(port) && port < 65535) port++;
        return port;
    }

    public SiteConfig? Get(string domain) => _sites.GetValueOrDefault(domain);

    public static void ValidateDomain(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain))
            throw new ArgumentException("Domain name is required");
        if (domain.Length > 253)
            throw new ArgumentException("Domain name too long (max 253 chars)");
        // Reject dangerous characters per SPEC section 18
        var forbidden = new[] { ' ', '\t', '\n', '\r', '\0', ';', '|', '&', '$', '`', '>', '<', '"', '\'', '%' };
        foreach (var c in forbidden)
            if (domain.Contains(c))
                throw new ArgumentException($"Domain contains forbidden character: '{c}'");
        if (domain.Contains("../") || domain.Contains("..\\") || domain.Contains(".."))
            throw new ArgumentException("Domain contains consecutive dots / path traversal sequence");
        // Must look like a hostname (primary site domain must not be wildcard — wildcards are aliases only)
        if (!System.Text.RegularExpressions.Regex.IsMatch(domain, @"^[a-zA-Z0-9]([a-zA-Z0-9\-\.]*[a-zA-Z0-9])?$"))
            throw new ArgumentException("Domain must be a valid hostname (letters, digits, hyphens, dots)");
        // RFC 1035: each DNS label between dots is max 63 chars AND must not
        // start or end with a hyphen. Without the hyphen check the whole-string
        // regex accepts "foo.-bar.com" (invalid per RFC; some DNS resolvers
        // and hosts file parsers silently drop such entries, leading to
        // diagnostically-confusing "site created but doesn't resolve" bugs).
        foreach (var label in domain.Split('.'))
        {
            if (label.Length == 0)
                throw new ArgumentException("Domain contains empty label (leading, trailing, or consecutive dots)");
            if (label.Length > 63)
                throw new ArgumentException($"Domain label '{label}' exceeds 63 characters (RFC 1035)");
            if (label[0] == '-' || label[^1] == '-')
                throw new ArgumentException($"Domain label '{label}' must not start or end with a hyphen (RFC 1035)");
        }
    }

    /// <summary>
    /// Validates a ServerAlias entry. Unlike the primary domain, aliases may be wildcard
    /// patterns like <c>*.myapp.loc</c> which Apache ServerAlias and mkcert both support
    /// natively. The hosts file layer is responsible for skipping wildcard entries.
    /// </summary>
    public static void ValidateAlias(string alias)
    {
        if (string.IsNullOrWhiteSpace(alias))
            throw new ArgumentException("Alias cannot be empty");
        if (alias.Length > 253)
            throw new ArgumentException("Alias too long (max 253 chars)");
        var forbidden = new[] { ' ', '\t', '\n', '\r', '\0', ';', '|', '&', '$', '`', '>', '<', '"', '\'' };
        foreach (var c in forbidden)
            if (alias.Contains(c))
                throw new ArgumentException($"Alias contains forbidden character: '{c}'");
        if (alias.Contains("..") || alias.StartsWith('.') || alias.EndsWith('.'))
            throw new ArgumentException("Alias has empty DNS label (leading/trailing/consecutive dot)");
        // Allow leading `*.` or `?` for wildcards; rest must be hostname-safe
        var normalized = alias.StartsWith("*.") ? alias[2..] : alias;
        if (!System.Text.RegularExpressions.Regex.IsMatch(normalized, @"^[a-zA-Z0-9\*\?]([a-zA-Z0-9\-\.\*\?]*[a-zA-Z0-9\*\?])?$"))
            throw new ArgumentException($"Alias '{alias}' is not a valid hostname pattern");
    }

    /// <summary>The PHP version is printed into the vhost header, where a line break would start a new Apache directive.</summary>
    public static void ValidatePhpVersion(string? phpVersion)
    {
        if (string.IsNullOrEmpty(phpVersion)) return;
        if (phpVersion.Length > 32 || !phpVersion.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
            throw new ArgumentException("PhpVersion must be a version such as 8.4, or none");
    }

    /// <summary>
    /// Validates a DocumentRoot path. Rejects characters that would break out of the
    /// quoted DocumentRoot directive in the generated Apache vhost (quotes, newlines,
    /// null bytes, shell metacharacters) — without this a crafted POST body could
    /// inject additional Apache directives into the rendered vhost.
    /// </summary>
    public static void ValidateDocumentRoot(string documentRoot)
    {
        if (string.IsNullOrWhiteSpace(documentRoot))
            throw new ArgumentException("DocumentRoot is required");
        if (documentRoot.Length > 4096)
            throw new ArgumentException("DocumentRoot too long (max 4096 chars)");
        // Characters that could break out of the quoted Apache directive:
        var forbidden = new[] { '"', '\n', '\r', '\0', '\t', '|', '&', '`', '<', '>' };
        foreach (var c in forbidden)
            if (documentRoot.Contains(c))
                throw new ArgumentException($"DocumentRoot contains forbidden character: '{c}'");
    }

    /// <summary>
    /// Creates a missing document root so a new site opens without a manual mkdir. Only an absolute
    /// path is touched (a relative one would resolve against the daemon's working directory) and only
    /// the folder itself, never files. Returns true when this call created the folder.
    /// </summary>
    public static bool EnsureDocumentRoot(string documentRoot)
    {
        if (!Path.IsPathFullyQualified(documentRoot) || Directory.Exists(documentRoot)) return false;
        Directory.CreateDirectory(documentRoot);
        return true;
    }

    public static void ValidateBindAddress(string? bindAddress)
    {
        if (string.IsNullOrWhiteSpace(bindAddress) || bindAddress.Trim() == "*")
            return;
        if (bindAddress.Length > 64)
            throw new ArgumentException("BindAddress too long (max 64 chars)");
        var value = bindAddress.Trim();
        if (value.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'' or ';' or '|' or '&' or '`' or '<' or '>' or '\0'))
            throw new ArgumentException("BindAddress contains forbidden characters");
        var unwrapped = value.StartsWith('[') && value.EndsWith(']') ? value[1..^1] : value;
        if (!System.Net.IPAddress.TryParse(unwrapped, out _))
            throw new ArgumentException("BindAddress must be an IP address or '*'");
    }

    public static void ValidateBindAddresses(IEnumerable<string>? bindAddresses)
    {
        var scopes = NormalizeConfiguredBindScopes(bindAddresses, fallback: null);
        foreach (var scope in scopes)
            ValidateBindAddress(scope);
        if (scopes.Length > 1 && scopes.Any(s => s == "*"))
            throw new ArgumentException("Wildcard bind address '*' must be selected by itself.");
    }

    public void ValidateBindConflicts(SiteConfig site, string? existingDomain = null)
    {
        var candidateHosts = HostnamesFor(site).ToArray();
        var candidateBindScopes = EffectiveBindScopesFor(site).ToArray();
        var candidateHttpPort = site.HttpPort > 0 ? site.HttpPort : 80;
        var candidateHttpsPort = site.HttpsPort > 0 ? site.HttpsPort : 443;
        foreach (var other in Sites.Values)
        {
            if (!other.Enabled)
                continue;
            if (!string.IsNullOrWhiteSpace(existingDomain)
                && string.Equals(other.Domain, existingDomain, StringComparison.OrdinalIgnoreCase))
                continue;
            var otherBindScopes = EffectiveBindScopesFor(other).ToArray();
            if (!candidateBindScopes.Any(left => otherBindScopes.Any(right => BindScopesOverlap(left, right))))
                continue;

            var httpOverlaps = candidateHttpPort == (other.HttpPort > 0 ? other.HttpPort : 80);
            var httpsOverlaps = site.SslEnabled && other.SslEnabled
                && candidateHttpsPort == (other.HttpsPort > 0 ? other.HttpsPort : 443);
            if (!httpOverlaps && !httpsOverlaps)
                continue;

            var duplicateHost = candidateHosts.FirstOrDefault(h => HostnamesFor(other).Contains(h, StringComparer.OrdinalIgnoreCase));
            if (duplicateHost is not null)
            {
                throw new ArgumentException(
                    $"Host '{duplicateHost}' already belongs to site '{other.Domain}' on an overlapping bind address and port.");
            }
        }
    }

    public async Task<SiteConfig> CreateAsync(SiteConfig site)
    {
        await _mutationLock.WaitAsync();
        try { return await CreateCoreAsync(site); }
        finally { _mutationLock.Release(); }
    }

    private async Task<SiteConfig> CreateCoreAsync(SiteConfig site)
    {
        ValidateDomain(site.Domain);
        ValidateDocumentRoot(site.DocumentRoot);
        ValidatePhpVersion(site.PhpVersion);
        NormalizeSiteBindAddresses(site);
        ValidateBindAddresses(site.BindAddresses);
        if (site.Aliases is { Length: > 0 })
            foreach (var alias in site.Aliases)
                ValidateAlias(alias);
        if (_sites.ContainsKey(site.Domain))
            throw new ArgumentException($"Site {site.Domain} already exists");
        if (site.Enabled) ValidateBindConflicts(site);
        SitePhpIniWriter.Validate(site.PhpSettings);

        var toml = TomlSerializer.Serialize(site);

        // Same defense-in-depth + atomic-write treatment as UpdateAsync.
        // Without this, Create wrote with raw File.WriteAllTextAsync which
        // can leave a half-written .toml on crash AND skipped the
        // path-containment guard, so a future change loosening
        // ValidateDomain would silently re-open the traversal vector.
        var sitesRoot = Path.GetFullPath(_sitesDir);
        var path = Path.GetFullPath(Path.Combine(_sitesDir, $"{site.Domain}.toml"));
        if (!NKS.WebDevConsole.Daemon.Config.PathContainment.IsUnder(sitesRoot, path))
            throw new UnauthorizedAccessException("Resolved site path escapes sites root");

        await _writer.WriteAsync(path, toml);
        _sites[site.Domain] = site;

        // Generate Apache vhost configuration from Scriban template
        await GenerateVhostAsync(site);

        _logger.LogInformation("Created site {Domain}", site.Domain);
        _history?.Record("site", site.Domain, "INSERT");
        return site;
    }

    /// <summary>
    /// Turns a site on or off. Works on a copy, so the registry keeps the old
    /// state when the change is refused (an alias another site took meanwhile).
    /// </summary>
    public Task<SiteConfig> SetEnabledAsync(SiteConfig site, bool enabled)
    {
        var changed = System.Text.Json.JsonSerializer.Deserialize<SiteConfig>(System.Text.Json.JsonSerializer.Serialize(site))!;
        changed.Enabled = enabled;
        return UpdateAsync(changed);
    }

    public async Task<SiteConfig> UpdateAsync(SiteConfig site)
    {
        await _mutationLock.WaitAsync();
        try { return await UpdateCoreAsync(site); }
        finally { _mutationLock.Release(); }
    }

    private async Task<SiteConfig> UpdateCoreAsync(SiteConfig site)
    {
        // SECURITY: validate before building any path from domain (prevents traversal
        // via crafted PUT body). Same treatment as Delete/Create.
        ValidateDomain(site.Domain);
        // The caller may spell the domain in another letter case; the files carry the original one.
        if (_sites.TryGetValue(site.Domain, out var registered)) site.Domain = registered.Domain;
        ValidateDocumentRoot(site.DocumentRoot);
        ValidatePhpVersion(site.PhpVersion);
        NormalizeSiteBindAddresses(site);
        ValidateBindAddresses(site.BindAddresses);
        if (site.Aliases is { Length: > 0 })
            foreach (var alias in site.Aliases)
                ValidateAlias(alias);
        // A conflict matters only for a site that is served; refusing it would also keep the user from turning the site off.
        if (site.Enabled) ValidateBindConflicts(site, site.Domain);
        SitePhpIniWriter.Validate(site.PhpSettings);

        var toml = TomlSerializer.Serialize(site);
        var sitesRoot = Path.GetFullPath(_sitesDir);
        var path = Path.GetFullPath(Path.Combine(_sitesDir, $"{site.Domain}.toml"));
        if (!NKS.WebDevConsole.Daemon.Config.PathContainment.IsUnder(sitesRoot, path))
            throw new UnauthorizedAccessException("Resolved site path escapes sites root");

        // Callers may edit the object the registry already holds and hand it back, so
        // the file on disk (still the old state until the write below) is the only
        // reliable "before" for the activity feed.
        var previousToml = File.Exists(path) ? await File.ReadAllTextAsync(path) : null;

        await _writer.WriteAsync(path, toml);
        _sites[site.Domain] = site;
        if (previousToml is not null) RetirePublicHost(TryParse(previousToml), site);

        // Regenerate the Apache vhost under ~/.wdc/generated/ so the GUI config-history
        // view and rollback endpoint see the updated version; AtomicWriter archives the
        // previous vhost to generated/history/ automatically. Without this call, an edit
        // via PUT /api/sites silently left the stale vhost on disk (the real Apache vhost
        // in conf/sites-enabled/ IS regenerated separately by SiteOrchestrator via the
        // ApacheModule plugin, but the SiteManager-owned copy used for history was not).
        await GenerateVhostAsync(site);

        RecordUpdate(site, previousToml, toml);
        return site;
    }

    // Fields whose old and new value go into the activity row. Everything else that
    // changed (environment variables, per-site php and apache settings, the tunnel)
    // is recorded by name only: those values can hold secrets.
    private static readonly string[] ValueTrackedFields =
        ["phpVersion", "documentRoot", "sslEnabled", "enabled", "aliases", "httpPort", "httpsPort", "framework"];

    internal readonly record struct SiteChange(IReadOnlyList<string> Fields, string OldValues, string NewValues);

    /// <summary>
    /// Names of the SiteConfig properties (camelCase) that differ between the TOML
    /// the site had and its new state, with old and new values of the safe ones.
    /// Null when the old TOML cannot be read.
    /// </summary>
    internal static SiteChange? DescribeChange(string previousToml, SiteConfig current)
    {
        if (TryParse(previousToml) is not { } previous) return null;
        NormalizeSiteBindAddresses(previous);

        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var before = System.Text.Json.JsonSerializer.SerializeToElement(previous, options);
        var after = System.Text.Json.JsonSerializer.SerializeToElement(current, options);
        var fields = new List<string>();
        var oldValues = new System.Text.Json.Nodes.JsonObject();
        var newValues = new System.Text.Json.Nodes.JsonObject();
        foreach (var property in after.EnumerateObject())
        {
            var had = before.TryGetProperty(property.Name, out var old);
            if (had && System.Text.Json.JsonElement.DeepEquals(old, property.Value)) continue;
            fields.Add(property.Name);
            if (!ValueTrackedFields.Contains(property.Name)) continue;
            oldValues[property.Name] = had ? System.Text.Json.Nodes.JsonNode.Parse(old.GetRawText()) : null;
            newValues[property.Name] = System.Text.Json.Nodes.JsonNode.Parse(property.Value.GetRawText());
        }
        return new SiteChange(fields, oldValues.ToJsonString(), newValues.ToJsonString());
    }

    private static SiteConfig? TryParse(string toml)
    {
        try { return TomlSerializer.Deserialize<SiteConfig>(toml); }
        catch (Exception) { return null; }
    }

    // Public host names no site has any more (site deleted, subdomain changed). The next tunnel
    // sync removes their DNS records and takes them off the list.
    private readonly ConcurrentDictionary<string, CloudflareTunnelSync.Host> _retiredHosts = new(StringComparer.OrdinalIgnoreCase);

    internal ICollection<CloudflareTunnelSync.Host> RetiredPublicHosts => _retiredHosts.Values;

    internal void ForgetRetiredHost(string name) => _retiredHosts.TryRemove(name, out _);

    private void RetirePublicHost(SiteConfig? previous, SiteConfig? current)
    {
        if (CloudflareTunnelSync.HostOf(previous) is { } old
            && !string.Equals(old.Name, CloudflareTunnelSync.HostOf(current)?.Name, StringComparison.OrdinalIgnoreCase))
            _retiredHosts[old.Name] = old;
    }

    private void RecordUpdate(SiteConfig site, string? previousToml, string currentToml)
    {
        if (_history is null) return;
        if (previousToml is null) { _history.Record("site", site.Domain, "INSERT"); return; }
        if (previousToml == currentToml) return;
        if (DescribeChange(previousToml, site) is not { } change) { _history.Record("site", site.Domain, "UPDATE"); return; }
        if (change.Fields.Count == 0) return;
        _history.Record("site", site.Domain, "UPDATE", change.Fields, change.OldValues, change.NewValues);
    }

    public bool Delete(string domain)
    {
        _mutationLock.Wait();
        try { return DeleteCore(domain); }
        finally { _mutationLock.Release(); }
    }

    private bool DeleteCore(string domain)
    {
        // SECURITY: validate domain before touching any path. Without this, a caller
        // could pass "../../something" and delete files outside the sites directory.
        ValidateDomain(domain);
        if (!_sites.TryGetValue(domain, out var site)) return false;
        domain = site.Domain;

        // Additional defense: resolve full paths and verify they live inside the
        // expected directories. Defends against TOCTOU / creative inputs even if
        // ValidateDomain ever loosens its pattern.
        var sitesRoot = Path.GetFullPath(_sitesDir);
        var generatedRoot = Path.GetFullPath(_generatedDir);
        var path = Path.GetFullPath(Path.Combine(_sitesDir, $"{domain}.toml"));
        var genPath = Path.GetFullPath(Path.Combine(_generatedDir, $"{domain}.conf"));

        if (!NKS.WebDevConsole.Daemon.Config.PathContainment.IsUnder(sitesRoot, path))
            throw new UnauthorizedAccessException("Resolved site path escapes sites root");
        if (!NKS.WebDevConsole.Daemon.Config.PathContainment.IsUnder(generatedRoot, genPath))
            throw new UnauthorizedAccessException("Resolved generated path escapes generated root");

        if (File.Exists(path)) File.Delete(path);
        if (File.Exists(genPath)) File.Delete(genPath);
        _sites.TryRemove(domain, out _);
        RetirePublicHost(site, null);
        _history?.Record("site", domain, "DELETE");
        return true;
    }

    // ── Config history ────────────────────────────────────────────────
    // AtomicWriter archives every previous <domain>.toml under
    // sites/history/<domain>.toml.<timestamp>. The TOML is the source of
    // truth (vhosts are re-rendered from it on every apply), so history and
    // rollback work on these files rather than on generated vhost copies.

    private static readonly Regex HistoryTimestampPattern =
        new(@"^\d{8}_\d{6}(_\d{3})?$", RegexOptions.Compiled);

    public sealed record SiteHistoryEntry(string Timestamp, long Size, DateTime CreatedAt);

    public IReadOnlyList<SiteHistoryEntry> ListHistory(string domain)
    {
        ValidateDomain(domain);
        var historyDir = Path.Combine(_sitesDir, "history");
        if (!Directory.Exists(historyDir)) return Array.Empty<SiteHistoryEntry>();
        var prefix = $"{domain}.toml.";
        return Directory.GetFiles(historyDir, prefix + "*")
            .Select(f => (file: f, ts: Path.GetFileName(f)[prefix.Length..]))
            .Where(x => HistoryTimestampPattern.IsMatch(x.ts))
            .Select(x => new SiteHistoryEntry(x.ts, new FileInfo(x.file).Length, ParseHistoryTimestamp(x.ts)))
            .OrderByDescending(e => e.Timestamp, StringComparer.Ordinal)
            .ToList();
    }

    private static DateTime ParseHistoryTimestamp(string ts)
    {
        var format = ts.Length > 15 ? "yyyyMMdd_HHmmss_fff" : "yyyyMMdd_HHmmss";
        return DateTime.TryParseExact(ts, format, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out var dt)
            ? dt
            : DateTime.MinValue;
    }

    /// <summary>
    /// Restores <paramref name="domain"/>'s TOML from a history entry through the
    /// normal update path (validation, bind-conflict check, vhost regeneration).
    /// The current config is archived first, so a rollback is itself undoable.
    /// Returns null when the entry does not exist.
    /// </summary>
    public async Task<SiteConfig?> RestoreFromHistoryAsync(string domain, string timestamp)
    {
        ValidateDomain(domain);
        if (!HistoryTimestampPattern.IsMatch(timestamp))
            throw new ArgumentException("Invalid history timestamp", nameof(timestamp));
        var historyDir = Path.GetFullPath(Path.Combine(_sitesDir, "history"));
        var file = Path.GetFullPath(Path.Combine(historyDir, $"{domain}.toml.{timestamp}"));
        if (!PathContainment.IsUnder(historyDir, file))
            throw new UnauthorizedAccessException("Resolved history path escapes history root");
        if (!File.Exists(file)) return null;

        var model = TomlSerializer.Deserialize<SiteConfig>(await File.ReadAllTextAsync(file))
            ?? throw new InvalidOperationException($"History entry {timestamp} could not be parsed");
        model.Domain = domain;
        return await UpdateAsync(model);
    }

    /// <summary>
    /// Renders the Apache vhost Scriban template for the given site and writes it to the generated directory.
    /// </summary>
    public async Task GenerateVhostAsync(SiteConfig site)
    {
        // Locate the vhost template — look in plugin templates directory first, then fallback to embedded
        var templatePath = FindVhostTemplate();
        if (templatePath == null)
        {
            _logger.LogWarning("Apache vhost template not found, skipping vhost generation for {Domain}", site.Domain);
            return;
        }

        // Canonical SSL paths written by the SSL plugin (mkcert):
        // ~/.wdc/ssl/sites/{domain}/cert.pem + key.pem. Older versions of this
        // file generated ~/.wdc/ssl/{domain}.crt paths that never existed,
        // which silently broke the history-preview vhost for SSL-enabled
        // sites. The real Apache vhost is still produced by ApacheModule
        // under sites-enabled/ with the correct paths, but this display copy
        // needs to match so rollback works.
        var sslDir = Path.Combine(WdcPaths.SslRoot, "sites", site.Domain);
        var certPath = Path.Combine(sslDir, "cert.pem");
        var keyPath = Path.Combine(sslDir, "key.pem");
        // Same rule as ApacheModule: SSL block only appears when cert + key
        // actually exist on disk. Otherwise the template renders an HTTP-only
        // vhost and waits for the cert to be generated on the next apply.
        var sslReady = site.SslEnabled && File.Exists(certPath) && File.Exists(keyPath);

        // Mirror ApacheModule.ResolvePhpCgiPath: accept exact match or
        // major.minor prefix (e.g. "8.4" → "8.4.20"). Leaving this empty
        // (as older code did) makes the rendered FcgidWrapper directive
        // invalid — Apache rejects it on reload with a syntax error.
        string phpCgiPath = "";
        if (OperatingSystem.IsWindows()
            && !string.IsNullOrEmpty(site.PhpVersion) && site.PhpVersion != "none")
        {
            var phpRoot = Path.Combine(WdcPaths.BinariesRoot, "php");
            if (Directory.Exists(phpRoot))
            {
                var requested = site.PhpVersion.TrimEnd('.');
                var candidate = Directory.GetDirectories(phpRoot)
                    .Where(d =>
                    {
                        var name = Path.GetFileName(d);
                        return name == requested || name.StartsWith(requested + ".");
                    })
                    .OrderByDescending(d => Path.GetFileName(d), NKS.WebDevConsole.Core.Services.SemverVersionComparer.Instance)
                    .Select(d => Path.Combine(d, "php-cgi.exe"))
                    .FirstOrDefault(File.Exists);
                if (candidate is not null) phpCgiPath = candidate;
            }
        }

        string rootParent = "";
        try
        {
            if (!string.IsNullOrWhiteSpace(site.DocumentRoot))
            {
                var p = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(site.DocumentRoot));
                if (!string.IsNullOrEmpty(p)) rootParent = p;
            }
        }
        catch { /* best-effort; empty rootParent skips the parent-lock stanza */ }

        // Per-site php.ini override path (same lookup as ApacheModule) so
        // the history copy also mentions FcgidInitialEnv when rendering.
        string sitePhpIni = "";
        try
        {
            var p = Path.Combine(WdcPaths.Root, "sites-php", site.Domain, "php.ini");
            if (File.Exists(p)) sitePhpIni = p;
        }
        catch { /* ignore */ }

        // Directory of extra ini files (the site's own PHP error log), same lookup as ApacheModule.
        string sitePhpScanDir = "";
        try
        {
            var dir = Path.Combine(SitePhpErrorLog.IniDir(site.Domain), "conf.d");
            if (File.Exists(Path.Combine(dir, SitePhpErrorLog.ScanFileName))) sitePhpScanDir = dir;
        }
        catch { /* ignore */ }

        var apacheSettings = site.ApacheSettings;
        var aliases = NormalizeAliases(site);
        var hostGuardExpr = BuildLocalhostHostGuardExpr(site.Domain, aliases);

        var model = new
        {
            site = new
            {
                domain = site.Domain,
                aliases = aliases,
                host_guard_expr = hostGuardExpr,
                bind_address = EffectiveApacheBindAddresses(site)[0],
                bind_addresses = EffectiveApacheBindAddresses(site),
                root = site.DocumentRoot,
                root_parent = rootParent,
                php_ini_path = sitePhpIni,
                php_scan_dir = sitePhpScanDir,
                apache_timeout = apacheSettings?.Timeout,
                fcgid_io_timeout = apacheSettings?.FcgidIOTimeout,
                fcgid_busy_timeout = apacheSettings?.FcgidBusyTimeout,
                fcgid_idle_timeout = apacheSettings?.FcgidIdleTimeout,
                fcgid_process_life_time = apacheSettings?.FcgidProcessLifeTime,
                fcgid_max_request_len = apacheSettings?.FcgidMaxRequestLen,
                // Mirror ApacheModule's logic: Node proxy takes precedence
                node_proxy_port = site.NodeUpstreamPort,
                php_enabled = site.NodeUpstreamPort == 0
                    && !string.IsNullOrEmpty(site.PhpVersion) && site.PhpVersion != "none",
                php_version = site.PhpVersion,
                php_fcgi_port = 9000,
                ssl = sslReady,
                cert_path = certPath,
                key_path = keyPath,
                redirects = Array.Empty<object>()
            },
            port = site.HttpPort,
            https_port = site.HttpsPort > 0 ? site.HttpsPort : 443,
            is_windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows),
            php_cgi_path = phpCgiPath,
        };

        try
        {
            var rendered = _templateEngine.RenderFile(templatePath, model);
            var outputPath = Path.Combine(_generatedDir, $"{site.Domain}.conf");
            await _writer.WriteAsync(outputPath, rendered);
            _logger.LogInformation("Generated vhost config for {Domain} at {Path}", site.Domain, outputPath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to generate vhost config for {Domain}", site.Domain);
        }
    }

    private string? FindVhostTemplate()
    {
        // Check common locations for the vhost template
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Templates", "vhost.conf.scriban"),
            Path.Combine(AppContext.BaseDirectory, "plugins", "Templates", "vhost.conf.scriban"),
            // Dev: walk up to the monorepo root and try the sibling
            // plugins-repo checkout. Plugins moved to
            // nks-hub/webdev-console-plugins; developers typically
            // clone it next to nks-ws and dotnet-build the Apache
            // plugin locally, which drops templates alongside the DLL.
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..",
                "..", "webdev-console-plugins", "NKS.WebDevConsole.Plugin.Apache", "Templates", "vhost.conf.scriban"))
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    public static string[] NormalizeAliases(SiteConfig site) =>
        NormalizeAliases(
            site.Domain,
            site.Aliases,
            NormalizeConfiguredBindScopes(site.BindAddresses, site.BindAddress));

    public static string[] NormalizeAliases(string domain, IEnumerable<string>? aliases) =>
        NormalizeAliases(domain, aliases, configuredBindScopes: []);

    private static string[] NormalizeAliases(string domain, IEnumerable<string>? aliases, string[] configuredBindScopes)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var alias in aliases ?? Array.Empty<string>())
        {
            var value = alias.Trim();
            if (!string.IsNullOrWhiteSpace(value) && seen.Add(value))
                result.Add(value);
        }
        if (string.Equals(domain, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            AddAlias("127.0.0.1");
            AddAlias("::1");
            foreach (var scope in configuredBindScopes)
            {
                if (scope != "*")
                {
                    AddAlias(scope);
                    if (scope.StartsWith('[') && scope.EndsWith(']'))
                        AddAlias(scope[1..^1]);
                }
            }
        }
        return result.ToArray();

        void AddAlias(string value)
        {
            if (!string.IsNullOrWhiteSpace(value) && seen.Add(value))
                result.Add(value);
        }
    }

    public static string FormatApacheBindAddress(string? bindAddress)
    {
        if (string.IsNullOrWhiteSpace(bindAddress) || bindAddress.Trim() == "*")
            return "*";
        var value = bindAddress.Trim();
        if (value.StartsWith('[') && value.EndsWith(']'))
            return value;
        return value.Contains(':') ? $"[{value}]" : value;
    }

    private static IEnumerable<string> HostnamesFor(SiteConfig site)
    {
        yield return site.Domain;
        foreach (var alias in NormalizeAliases(site))
            yield return alias;
    }

    public static string[] EffectiveApacheBindAddresses(SiteConfig site)
    {
        return EffectiveBindScopesFor(site)
            .Select(scope => scope == "*" ? "*" : FormatApacheBindAddress(scope))
            .ToArray();
    }

    /// <summary>
    /// Returns human-readable warnings about a site's configured bind addresses
    /// based on the host's current network state. NOT a hard error path —
    /// callers should propagate as advisory warnings (response body, log) so
    /// the operator can decide to fix the config or accept the situation
    /// (e.g., they may be temporarily on a different LAN / VPN off).
    ///
    /// Currently checks: explicit (non-wildcard, non-loopback) IP must be
    /// assigned to an Up NIC, otherwise Apache will fail to bind at start.
    /// </summary>
    public static IReadOnlyList<string> CollectBindAddressWarnings(SiteConfig site)
    {
        if (site is null) throw new ArgumentNullException(nameof(site));
        var configured = NormalizeConfiguredBindScopes(site.BindAddresses, site.BindAddress);
        // Only check explicit addresses — wildcard always binds, loopback
        // is always present on Windows/Mac/Linux.
        var explicitTargets = configured
            .Where(s => s != "*"
                && !string.Equals(s, "127.0.0.1", StringComparison.Ordinal)
                && !string.Equals(s, "::1", StringComparison.Ordinal))
            .ToArray();
        if (explicitTargets.Length == 0)
            return Array.Empty<string>();

        var localIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up)
                    continue;
                System.Net.NetworkInformation.IPInterfaceProperties props;
                try { props = ni.GetIPProperties(); } catch { continue; }
                foreach (var unicast in props.UnicastAddresses)
                    localIps.Add(unicast.Address.ToString());
            }
        }
        catch
        {
            // Couldn't enumerate — skip the check rather than spam warnings
            // on a host where NIC enumeration is restricted (rare; sandboxed
            // CI runners sometimes deny this). Apache will still report its
            // own bind error if any.
            return Array.Empty<string>();
        }

        var warnings = new List<string>();
        foreach (var target in explicitTargets)
        {
            if (!localIps.Contains(target))
            {
                warnings.Add(
                    $"Bind address {target} is not assigned to any active network interface. " +
                    "Apache will fail to bind when this site is enabled — verify the IP is correct or use \"*\".");
            }
        }
        return warnings;
    }

    private static string BuildLocalhostHostGuardExpr(string domain, IEnumerable<string> aliases)
    {
        if (!string.Equals(domain, "localhost", StringComparison.OrdinalIgnoreCase))
            return string.Empty;

        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "localhost",
            "127.0.0.1",
            "::1",
            "[::1]",
        };
        foreach (var alias in aliases)
        {
            if (string.IsNullOrWhiteSpace(alias))
                continue;
            var value = alias.Trim();
            hosts.Add(value);
            if (value.StartsWith('[') && value.EndsWith(']'))
                hosts.Add(value[1..^1]);
            else if (value.Contains(':'))
                hosts.Add($"[{value}]");
        }

        var pattern = string.Join("|", hosts.Select(Regex.Escape));
        return $"%{{HTTP_HOST}} =~ m#^({pattern})(:[0-9]+)?$#";
    }

    private static IEnumerable<string> EffectiveBindScopesFor(SiteConfig site)
    {
        var configured = NormalizeConfiguredBindScopes(site.BindAddresses, site.BindAddress);
        foreach (var scope in configured)
            yield return scope;

        if (configured.Contains("*", StringComparer.OrdinalIgnoreCase))
            yield break;

        if (string.Equals(site.Domain, "localhost", StringComparison.OrdinalIgnoreCase)
            && !configured.Contains("127.0.0.1", StringComparer.OrdinalIgnoreCase))
        {
            yield return "127.0.0.1";
        }
        if (string.Equals(site.Domain, "localhost", StringComparison.OrdinalIgnoreCase)
            && !configured.Contains("::1", StringComparer.OrdinalIgnoreCase))
        {
            yield return "::1";
        }
    }

    private static bool BindScopesOverlap(string? left, string? right)
    {
        var a = NormalizeBindScope(left);
        var b = NormalizeBindScope(right);
        return a == "*" || b == "*" || string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static void NormalizeSiteBindAddresses(SiteConfig site)
    {
        site.BindAddresses = NormalizeConfiguredBindScopes(site.BindAddresses, site.BindAddress);
        site.BindAddress = site.BindAddresses[0];
        if (string.Equals(site.Domain, "localhost", StringComparison.OrdinalIgnoreCase))
            site.LocalhostLoopbackEnabled = true;
    }

    private static string[] NormalizeConfiguredBindScopes(IEnumerable<string>? bindAddresses, string? fallback)
    {
        var input = (bindAddresses ?? Array.Empty<string>())
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(NormalizeBindScope)
            .ToArray();
        if (input.Length == 0)
            input = [NormalizeBindScope(fallback)];

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in input)
        {
            if (seen.Add(value))
                result.Add(value);
        }
        return result.Count == 0 ? ["*"] : result.ToArray();
    }

    private static string NormalizeBindScope(string? bindAddress)
    {
        if (string.IsNullOrWhiteSpace(bindAddress) || bindAddress.Trim() == "*")
            return "*";
        var value = bindAddress.Trim();
        if (value.StartsWith('[') && value.EndsWith(']'))
            value = value[1..^1];
        return System.Net.IPAddress.TryParse(value, out var ip) ? ip.ToString() : value;
    }

    /// <summary>
    /// Detects the PHP framework powering a site by inspecting its document root
    /// and parent directory (Laravel/Symfony/Nette typically have docroot=public/ or www/).
    /// Returns a lowercase identifier or null. Recognized frameworks:
    /// laravel, symfony, nette, wordpress, drupal, joomla, codeigniter, yii, slim, statamic.
    /// </summary>
    public string? DetectFramework(string documentRoot)
    {
        if (string.IsNullOrEmpty(documentRoot) || !Directory.Exists(documentRoot))
            return null;

        // Search the docroot AND its parent (frameworks like Laravel/Symfony/Nette
        // expose only public/www as docroot but the project root holds composer.json/artisan)
        var searchDirs = new List<string> { documentRoot };
        var parent = Path.GetDirectoryName(documentRoot.TrimEnd('/', '\\'));
        if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
            searchDirs.Add(parent);

        foreach (var dir in searchDirs)
        {
            // File markers — fastest, no parsing
            if (File.Exists(Path.Combine(dir, "artisan"))) return "laravel";
            if (File.Exists(Path.Combine(dir, "wp-config.php"))) return "wordpress";
            if (File.Exists(Path.Combine(dir, "wp-load.php"))) return "wordpress";
            if (File.Exists(Path.Combine(dir, "configuration.php")) &&
                Directory.Exists(Path.Combine(dir, "administrator"))) return "joomla";
            if (Directory.Exists(Path.Combine(dir, "core", "lib", "Drupal"))) return "drupal";
            if (File.Exists(Path.Combine(dir, "bin", "console")) &&
                Directory.Exists(Path.Combine(dir, "config", "packages"))) return "symfony";
            if (File.Exists(Path.Combine(dir, "system", "core", "CodeIgniter.php"))) return "codeigniter";
            if (File.Exists(Path.Combine(dir, "yii"))) return "yii";

            // composer.json content marker — slower but most accurate
            var composerJson = Path.Combine(dir, "composer.json");
            if (File.Exists(composerJson))
            {
                try
                {
                    var content = File.ReadAllText(composerJson);
                    if (content.Contains("\"laravel/framework\"")) return "laravel";
                    if (content.Contains("\"symfony/framework-bundle\"")) return "symfony";
                    if (content.Contains("\"symfony/symfony\"")) return "symfony";
                    if (content.Contains("\"nette/application\"")) return "nette";
                    if (content.Contains("\"nette/nette\"")) return "nette";
                    if (content.Contains("\"drupal/core\"")) return "drupal";
                    if (content.Contains("\"yiisoft/yii2\"")) return "yii";
                    if (content.Contains("\"slim/slim\"")) return "slim";
                    if (content.Contains("\"statamic/cms\"")) return "statamic";
                    if (content.Contains("\"codeigniter4/framework\"")) return "codeigniter";
                    if (content.Contains("\"cakephp/cakephp\"")) return "cakephp";
                }
                catch { /* unreadable composer.json */ }
            }

            // package.json dependency marker — Node.js frameworks.
            // Match "pkg": to reduce false positives from values or descriptions
            // that happen to contain the package name as a substring.
            var packageJson = Path.Combine(dir, "package.json");
            if (File.Exists(packageJson))
            {
                try
                {
                    var content = File.ReadAllText(packageJson);
                    if (content.Contains("\"next\":")) return "nextjs";
                    if (content.Contains("\"nuxt\":")) return "nuxt";
                    if (content.Contains("\"@remix-run/")) return "remix";
                    if (content.Contains("\"astro\":")) return "astro";
                    if (content.Contains("\"gatsby\":")) return "gatsby";
                    if (content.Contains("\"svelte\":") || content.Contains("\"@sveltejs/kit\":")) return "sveltekit";
                    if (content.Contains("\"fastify\":")) return "fastify";
                    if (content.Contains("\"express\":")) return "express";
                    if (content.Contains("\"koa\":")) return "koa";
                    if (content.Contains("\"hono\":")) return "hono";
                }
                catch { /* unreadable package.json */ }
            }
        }

        return null;
    }

    private static readonly Regex PhpVersionFilePattern =
        new(@"^\s*(?:php-?|v)?(\d{1,2}(?:\.\d{1,2})?)(?=[\s.#-]|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Reads a <c>.php-version</c> file from the document root (or its
    /// parent directory). Returns the version string (e.g. "8.4") if
    /// found, or null if the file doesn't exist. Used by SiteOrchestrator
    /// during ApplyAsync to auto-set the PHP version without requiring
    /// manual configuration in SiteEdit — matching Herd/Valet's
    /// zero-config model.
    ///
    /// The file format is a single line containing a major.minor version
    /// (e.g. "8.4" or "8.2.30"). We normalize to major.minor.
    /// </summary>
    public static string? DetectPhpVersion(string documentRoot)
    {
        if (string.IsNullOrEmpty(documentRoot) || !Directory.Exists(documentRoot))
            return null;

        var searchDirs = new[] { documentRoot, Path.GetDirectoryName(documentRoot.TrimEnd('/', '\\')) ?? "" }
            .Where(d => !string.IsNullOrEmpty(d) && Directory.Exists(d));

        foreach (var dir in searchDirs)
        {
            var phpVersionFile = Path.Combine(dir, ".php-version");
            if (!File.Exists(phpVersionFile)) continue;

            try
            {
                // "8.4.20" → "8.4"; "php-8.3", a comment behind the version or another tool's
                // syntax must not end up in the site as a version that does not exist.
                var match = PhpVersionFilePattern.Match(File.ReadAllText(phpVersionFile));
                if (match.Success) return match.Groups[1].Value;
            }
            catch { /* unreadable file */ }
        }

        return null;
    }
}
