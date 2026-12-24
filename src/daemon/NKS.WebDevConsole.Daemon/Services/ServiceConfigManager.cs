using NKS.WebDevConsole.Core.Services;
using NKS.WebDevConsole.Daemon.Config;

namespace NKS.WebDevConsole.Daemon.Services;

/// <param name="UsedByService">False when the service never reads the file, so editing it changes nothing.</param>
public sealed record ServiceConfigFile(string Name, string Path, string Content, bool UsedByService = true);

public sealed class ServiceConfigManager
{
    private readonly AtomicWriter _writer;
    private readonly string _wdcRoot;

    public ServiceConfigManager(AtomicWriter writer, string? wdcRoot = null)
    {
        _writer = writer;
        _wdcRoot = Path.GetFullPath(wdcRoot ?? NKS.WebDevConsole.Core.Services.WdcPaths.Root);
    }

    public async Task<IReadOnlyList<ServiceConfigFile>> GetFilesAsync(string serviceId)
    {
        var files = new List<ServiceConfigFile>();
        foreach (var (name, path) in ManagedFiles(serviceId))
            files.Add(new ServiceConfigFile(name, path, await File.ReadAllTextAsync(path), ReadsConfigFiles(serviceId)));
        return files;
    }

    /// <summary>
    /// The Redis plugin starts the server with command line arguments only and never passes it
    /// redis.conf, so Redis runs with its built-in defaults for everything else.
    /// </summary>
    public static bool ReadsConfigFiles(string serviceId) =>
        !serviceId.Equals("redis", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Existing config files the editor offers for a service. The same list
    /// decides what may be saved, so every offered file can also be written.
    /// </summary>
    private IEnumerable<(string Name, string Path)> ManagedFiles(string serviceId) =>
        CandidateFiles(CanonicalizeServiceId(serviceId).ToLowerInvariant())
            .Where(f => File.Exists(f.Path))
            .Select(f => (f.Name, Path.GetFullPath(f.Path)));

    private IEnumerable<(string Name, string Path)> CandidateFiles(string serviceId)
    {
        switch (serviceId)
        {
            case "apache":
            {
                if (VersionDirs("apache").FirstOrDefault() is not { } apacheRoot) yield break;
                yield return ("httpd.conf", Path.Combine(apacheRoot, "conf", "httpd.conf"));
                var vhostsDir = Path.Combine(apacheRoot, "conf", "sites-enabled");
                if (!Directory.Exists(vhostsDir)) yield break;
                foreach (var path in Directory.GetFiles(vhostsDir, "*.conf").OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                    yield return (Path.GetFileName(path), path);
                yield break;
            }

            case "php":
            {
                foreach (var versionDir in VersionDirs("php"))
                {
                    // PhpIniManager writes the file next to the executable:
                    // <version>/bin/php.ini on FHS source builds,
                    // <version>/php.ini on Windows flat extracts.
                    var binIni = Path.Combine(versionDir, "bin", "php.ini");
                    yield return ($"php.ini ({Path.GetFileName(versionDir)})",
                        File.Exists(binIni) ? binIni : Path.Combine(versionDir, "php.ini"));
                }

                // Profile variants: rewritten when the user saves profile changes
                // and the authoritative copy for FPM workers.
                var profileRoot = Path.Combine(_wdcRoot, "data", "php");
                if (!Directory.Exists(profileRoot)) yield break;
                foreach (var mmDir in Directory.GetDirectories(profileRoot))
                    foreach (var name in new[] { "php.ini", "php-cli.ini" })
                        yield return ($"{name} ({Path.GetFileName(mmDir)} profile)", Path.Combine(mmDir, name));
                yield break;
            }

            // MySQL and MariaDB run side by side on different ports, so each has
            // its own data/<engine> directory and may have files next to the binary.
            case "mysql":
            case "mariadb":
            {
                foreach (var dir in VersionDirs(serviceId).Prepend(Path.Combine(_wdcRoot, "data", serviceId)))
                    foreach (var name in new[] { "my.ini", "my.cnf" })
                        yield return (name, Path.Combine(dir, name));
                yield break;
            }

            case "redis":
            {
                if (VersionDirs("redis").FirstOrDefault() is not { } redisRoot) yield break;
                foreach (var name in new[] { "redis.conf", "sentinel.conf" })
                    yield return (name, Path.Combine(redisRoot, name));
                yield break;
            }

            // The managed Caddyfile first, then ones next to the binaries.
            case "caddy":
            {
                foreach (var dir in VersionDirs("caddy").Prepend(Path.Combine(_wdcRoot, "caddy")))
                    yield return ("Caddyfile", Path.Combine(dir, "Caddyfile"));
                yield break;
            }
        }
        // Mailpit, Node.js and Cloudflared are configured by CLI arguments,
        // per-site TOML or environment variables; there is no file to edit.
    }

    public bool TryNormalizeManagedPath(string serviceId, string configPath, out string normalizedPath, out string error)
    {
        serviceId = CanonicalizeServiceId(serviceId);
        normalizedPath = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(configPath))
        {
            error = "configPath is required";
            return false;
        }

        string candidate;
        try
        {
            candidate = Path.GetFullPath(configPath);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        foreach (var (_, allowedPath) in ManagedFiles(serviceId))
        {
            if (string.Equals(candidate, allowedPath, StringComparison.OrdinalIgnoreCase))
            {
                normalizedPath = candidate;
                return true;
            }
        }

        error = $"Config path '{configPath}' is not a managed {serviceId} config file.";
        return false;
    }

    public async Task SaveAsync(string serviceId, string configPath, string content, CancellationToken ct = default)
    {
        serviceId = CanonicalizeServiceId(serviceId);
        if (!TryNormalizeManagedPath(serviceId, configPath, out var normalizedPath, out var error))
            throw new InvalidOperationException(error);

        ct.ThrowIfCancellationRequested();
        await _writer.WriteAsync(normalizedPath, content, historyDir: HistoryDirFor(serviceId, normalizedPath));
    }

    /// <summary>
    /// MySQL and MariaDB show every folder in their data directory as a database, so the history of
    /// a config file kept there goes elsewhere. Null means the default place next to the file.
    /// </summary>
    private string? HistoryDirFor(string serviceId, string path)
    {
        var dataDir = Path.Combine(_wdcRoot, "data", serviceId.ToLowerInvariant());
        return serviceId.ToLowerInvariant() is "mysql" or "mariadb" && PathContainment.IsUnder(dataDir, path)
            ? Path.Combine(_wdcRoot, "data", "config-history", serviceId.ToLowerInvariant())
            : null;
    }

    /// <summary>
    /// Moves config history that older versions left in a database data directory. A real database
    /// named "history" keeps its files; only copies of my.ini and my.cnf are taken.
    /// </summary>
    public void MoveHistoryOutOfDatabases()
    {
        foreach (var engine in new[] { "mysql", "mariadb" })
        {
            var old = Path.Combine(_wdcRoot, "data", engine, "history");
            if (!Directory.Exists(old)) continue;
            var target = Path.Combine(_wdcRoot, "data", "config-history", engine);
            foreach (var file in Directory.GetFiles(old, "my.ini.*").Concat(Directory.GetFiles(old, "my.cnf.*")))
            {
                Directory.CreateDirectory(target);
                File.Move(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
            }
            if (!Directory.EnumerateFileSystemEntries(old).Any()) Directory.Delete(old);
        }
    }

    public async Task<string> WriteDraftAsync(string serviceId, string configPath, string content, CancellationToken ct = default)
    {
        serviceId = CanonicalizeServiceId(serviceId);
        if (!TryNormalizeManagedPath(serviceId, configPath, out var normalizedPath, out var error))
            throw new InvalidOperationException(error);

        var tempPath = normalizedPath + $".validate-{Guid.NewGuid():N}.tmp";
        ct.ThrowIfCancellationRequested();
        await File.WriteAllTextAsync(tempPath, content, ct);
        return tempPath;
    }

    /// <summary>Installed versions of a binary, newest first.</summary>
    private IEnumerable<string> VersionDirs(string app)
    {
        var root = Path.Combine(_wdcRoot, "binaries", app);
        return Directory.Exists(root)
            ? Directory.GetDirectories(root)
                .Where(d => !Path.GetFileName(d).StartsWith('.'))
                .OrderByDescending(d => Path.GetFileName(d), SemverVersionComparer.Instance)
            : [];
    }

    private static string CanonicalizeServiceId(string serviceId) =>
        serviceId.ToLowerInvariant() switch
        {
            "httpd" => "apache",
            // NOTE: mariadb was previously aliased to mysql here because the
            // two shared the same my.ini. Removed when the MySQL plugin
            // started defaulting to port 3307 — each now keeps a separate
            // data/<engine>/my.ini, so aliasing made /api/services/mariadb/
            // config return MySQL's config in the UI.
            _ => serviceId,
        };
}
