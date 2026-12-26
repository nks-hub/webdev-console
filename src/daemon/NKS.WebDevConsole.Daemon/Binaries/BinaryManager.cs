using Microsoft.Extensions.Logging;

using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Core.Models;
using NKS.WebDevConsole.Core.Services;

namespace NKS.WebDevConsole.Daemon.Binaries;

/// <summary>
/// Information about a binary that is installed locally on disk.
/// </summary>
public sealed record InstalledBinary(
    string App,
    string Version,
    string MajorMinor,
    string InstallPath,    // ~/.wdc/binaries/{app}/{version}/
    string? Executable     // resolved executable path or null if not yet found
);

/// <summary>
/// Manages local binary installations under ~/.wdc/binaries/{app}/{version}/.
/// Coordinates downloads via BinaryDownloader and provides discovery for plugins.
/// </summary>
public sealed class BinaryManager
{
    private readonly BinaryDownloader _downloader;
    private readonly CatalogClient _catalog;
    private readonly ILogger<BinaryManager> _logger;
    private readonly IBinaryInstalledEventBus? _eventBus;
    private readonly string _root;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _installLocks = new(StringComparer.OrdinalIgnoreCase);

    // Back-compat constructor keeps older call sites (e.g. tests that
    // new-up a BinaryManager directly) working without plumbing the bus
    // through. Production DI always binds the three-arg overload.
    public BinaryManager(BinaryDownloader downloader, CatalogClient catalog, ILogger<BinaryManager> logger)
        : this(downloader, catalog, logger, eventBus: null) { }

    public BinaryManager(
        BinaryDownloader downloader,
        CatalogClient catalog,
        ILogger<BinaryManager> logger,
        IBinaryInstalledEventBus? eventBus)
    {
        _downloader = downloader;
        _catalog = catalog;
        _logger = logger;
        _eventBus = eventBus;
        _root = WdcPaths.BinariesRoot;
        Directory.CreateDirectory(_root);
    }

    public string Root => _root;

    /// <summary>
    /// Validates app/version strings so that they cannot traverse out of the binaries
    /// root. Without this, a crafted POST /api/binaries/install body with
    /// <c>app="../.."</c> could cause extraction into unexpected locations.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex _safeIdent =
        new(@"^[a-zA-Z0-9][a-zA-Z0-9_.\-]{0,63}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    public static void ValidateAppVersion(string app, string version)
    {
        if (string.IsNullOrWhiteSpace(app) || !_safeIdent.IsMatch(app))
            throw new ArgumentException($"Invalid app identifier: '{app}'");
        if (string.IsNullOrWhiteSpace(version) || !_safeIdent.IsMatch(version))
            throw new ArgumentException($"Invalid version identifier: '{version}'");
    }

    /// <summary>Path to the install directory for a given app/version (may not exist yet).</summary>
    public string GetInstallPath(string app, string version)
    {
        ValidateAppVersion(app, version);
        var combined = Path.GetFullPath(Path.Combine(_root, app.ToLowerInvariant(), version));
        var rootFull = Path.GetFullPath(_root);
        if (!NKS.WebDevConsole.Daemon.Config.PathContainment.IsUnder(rootFull, combined))
            throw new UnauthorizedAccessException("Resolved install path escapes binaries root");
        return combined;
    }

    /// <summary>Returns true if the binary for app/version is already extracted on disk.</summary>
    public bool IsInstalled(string app, string version)
    {
        var dir = GetInstallPath(app, version);
        if (!Directory.Exists(dir)) return false;
        // A folder left behind by a failed removal must not block a reinstall.
        return HasKnownExecutable(app)
            ? ResolveExecutable(app, dir) is not null
            : Directory.EnumerateFileSystemEntries(dir).Any();
    }

    /// <summary>OS and architecture whose catalog builds this machine installs.</summary>
    public static (string Os, string Arch) InstallPlatform()
    {
        var os = OperatingSystem.IsWindows() ? "windows"
               : OperatingSystem.IsLinux() ? "linux"
               : OperatingSystem.IsMacOS() ? "macos"
               : "windows";
        var arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
            System.Runtime.InteropServices.Architecture.X64 => "x64",
            System.Runtime.InteropServices.Architecture.X86 => "x86",
            _ => "x64",
        };
        return (os, arch);
    }

    /// <summary>
    /// The builds of <paramref name="releases"/> that run on the given platform. Windows on ARM
    /// emulates x64, and hardly any app has an ARM build for Windows, so x64 fills the gaps there.
    /// </summary>
    public static IEnumerable<BinaryRelease> ForPlatform(IEnumerable<BinaryRelease> releases, string os, string arch)
    {
        var ours = releases.Where(r => r.Os == os).ToList();
        var native = ours.Where(r => r.Arch == arch).ToList();
        if (os != "windows" || arch != "arm64") return native;
        var covered = native.Select(r => (r.App.ToLowerInvariant(), r.Version)).ToHashSet();
        return ours.Where(r => r.Arch == arch || (r.Arch == "x64" && !covered.Contains((r.App.ToLowerInvariant(), r.Version))));
    }

    /// <summary>
    /// List everything we have under ~/.wdc/binaries/.
    /// Scans the directory layout — does not require the catalog.
    /// Skips internal-state directories (anything starting with '.', and
    /// "downloads" / ".cache" caches).
    /// </summary>
    public IReadOnlyList<InstalledBinary> ListInstalled()
    {
        var result = new List<InstalledBinary>();
        if (!Directory.Exists(_root)) return result;

        foreach (var appDir in Directory.GetDirectories(_root))
        {
            var app = Path.GetFileName(appDir);
            if (app.StartsWith('.') || app.Equals("downloads", StringComparison.OrdinalIgnoreCase))
                continue;

            // Sort per-app version directories newest-first so FirstOrDefault()
            // callers (Program.cs auto-detection paths for MySQL/PHP/Redis/etc.)
            // get the latest installed version instead of whatever filesystem
            // order alphabetises to. Without this, a user with both
            // mysql/5.7.44 and mysql/8.4.0 installed would have the config
            // defaulted to the ancient 5.7 every time.
            var versionDirs = Directory.GetDirectories(appDir)
                .Where(d =>
                {
                    var v = Path.GetFileName(d);
                    return !v.StartsWith('.') && !v.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
                })
                .OrderByDescending(d => Path.GetFileName(d), SemverVersionComparer.Instance);

            foreach (var versionDir in versionDirs)
            {
                var version = Path.GetFileName(versionDir);
                var majorMinor = string.Join('.', version.Split('.').Take(2));
                result.Add(new InstalledBinary(app, version, majorMinor, versionDir, ResolveExecutable(app, versionDir)));
            }
        }
        return result;
    }

    /// <summary>
    /// List installed versions for a specific app. Returns versions in
    /// newest-first order so <c>FirstOrDefault()</c> picks the latest
    /// semver-ordered install (see <see cref="ListInstalled()"/>).
    /// </summary>
    public IReadOnlyList<InstalledBinary> ListInstalled(string app)
        => ListInstalled().Where(b => b.App.Equals(app, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>
    /// Ensure the requested binary is downloaded and extracted. Returns the install path.
    /// Idempotent: if already installed, just returns the path. A second request for the same
    /// version waits for the first, they would extract into the same folder.
    /// </summary>
    public async Task<InstalledBinary> EnsureInstalledAsync(
        string app,
        string version,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        var installPath = GetInstallPath(app, version);
        var gate = _installLocks.GetOrAdd(installPath, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            return await InstallAsync(app, version, installPath, progress, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<InstalledBinary> InstallAsync(
        string app, string version, string installPath, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        var cacheDir = Path.Combine(_root, ".cache");
        if (IsInstalled(app, version))
        {
            _logger.LogInformation("{App} {Version} already installed at {Path}", app, version, installPath);
            // Older versions of WDC could leave an install without its extra files.
            await CompleteInstallAsync(app, installPath, cacheDir, ct);
            return ToInstalled(app, version, installPath);
        }

        var (os, arch) = InstallPlatform();
        var release = ForPlatform(_catalog.ForApp(app), os, arch).FirstOrDefault(r => r.Version == version)
            ?? throw new BinaryInstallException("no_build_for_platform",
                $"No catalog entry for {app} {version} ({os}/{arch}). Available: {string.Join(", ", _catalog.ForApp(app).Select(r => r.Version + " " + r.Os + "/" + r.Arch))}");

        Directory.CreateDirectory(cacheDir);

        var archive = await _downloader.DownloadAsync(release, cacheDir, progress, ct);

        // Extract to a temp dir then move into place — avoids partial extracts
        var tempExtract = installPath + ".tmp";
        if (Directory.Exists(tempExtract)) Directory.Delete(tempExtract, recursive: true);
        await _downloader.ExtractAsync(archive, tempExtract, ct, release.ArchiveType);

        // Some archives wrap their content in a single top-level directory (e.g. mysql-8.4.8-winx64/...,
        // Apache24/...). Flatten if there's exactly one *significant* top-level directory — ignoring
        // readme/info files that ship alongside (e.g. Apache Lounge zips contain "-- Win64 VS18 --" and "ReadMe.txt").
        var allEntries = Directory.GetFileSystemEntries(tempExtract);
        var dirEntries = allEntries.Where(Directory.Exists).ToList();

        // Before the folder counts as installed: a failure here leaves nothing behind, so installing again works.
        try
        {
            await CompleteInstallAsync(app, dirEntries.Count == 1 ? dirEntries[0] : tempExtract, cacheDir, ct);
        }
        catch
        {
            Directory.Delete(tempExtract, recursive: true);
            throw;
        }

        if (dirEntries.Count == 1)
        {
            var inner = dirEntries[0];
            if (Directory.Exists(installPath)) Directory.Delete(installPath, recursive: true);
            Directory.Move(inner, installPath);
            // Move any leftover top-level files (readmes, info markers) into the install dir for reference
            foreach (var leftover in allEntries.Where(File.Exists))
            {
                try { File.Move(leftover, Path.Combine(installPath, Path.GetFileName(leftover)), overwrite: true); }
                catch { /* ignore */ }
            }
            Directory.Delete(tempExtract, recursive: true);
        }
        else
        {
            if (Directory.Exists(installPath)) Directory.Delete(installPath, recursive: true);
            Directory.Move(tempExtract, installPath);
        }

        _logger.LogInformation("Installed {App} {Version} at {Path}", app, version, installPath);

        // Notify subscribed plugin modules (Apache/MySQL/MariaDB/PHP/Redis)
        // so they can re-run their detection pass now that the binary exists
        // on disk. Replaces the lazy-init snippet each plugin used to have
        // inside StartAsync (task #9). Fire-and-forget — the bus dispatches
        // handlers on a background thread so /api/binaries/install still
        // returns promptly.
        _eventBus?.Publish(new BinaryInstalledEvent(
            App: app.ToLowerInvariant(),
            Version: version,
            InstallPath: installPath));

        return ToInstalled(app, version, installPath);
    }

    /// <summary>
    /// Adds what the extracted archive of an app lacks. Apache on Windows needs mod_fcgid, a
    /// separate Apache Lounge download: httpd.conf always loads it, so Apache does not start without it.
    /// </summary>
    private async Task CompleteInstallAsync(string app, string dir, string cacheDir, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            if (app.Equals("apache", StringComparison.OrdinalIgnoreCase)) await EnsureModFcgidAsync(dir, cacheDir, ct);
            return;
        }

        // Installed under the Windows name before; the plugin does not look for that one.
        var misnamed = Path.Combine(dir, "cloudflared.exe");
        if (app.Equals("cloudflared", StringComparison.OrdinalIgnoreCase) && File.Exists(misnamed))
            File.Move(misnamed, Path.Combine(dir, "cloudflared"), overwrite: true);
    }

    private async Task EnsureModFcgidAsync(string apacheDir, string cacheDir, CancellationToken ct)
    {
        var module = Path.Combine(apacheDir, "modules", "mod_fcgid.so");
        if (File.Exists(module)) return;

        // The catalog API only tracks primary releases.
        var release = new BinaryRelease(
            App: "mod_fcgid",
            Version: "2.3.10",
            MajorMinor: "2.3",
            Url: "https://www.apachelounge.com/download/VS18/modules/mod_fcgid-2.3.10-win64-VS18.zip",
            Os: "windows",
            Arch: "x64",
            ArchiveType: "zip",
            Source: "apachelounge",
            UserAgent: "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36"
        );

        var extracted = Path.Combine(cacheDir, $"mod_fcgid-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(cacheDir);
            _logger.LogInformation("Fetching mod_fcgid for Apache at {Path}", apacheDir);
            var archive = await _downloader.DownloadAsync(release, cacheDir, progress: null, ct: ct);
            await _downloader.ExtractAsync(archive, extracted, ct);
            var so = Directory.GetFiles(extracted, "mod_fcgid.so", SearchOption.AllDirectories).FirstOrDefault()
                ?? throw new FileNotFoundException("mod_fcgid.so is not in the archive");
            Directory.CreateDirectory(Path.GetDirectoryName(module)!);
            File.Copy(so, module, overwrite: true);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            throw new BinaryInstallException("module_download_failed",
                $"Apache needs the mod_fcgid module to start and it could not be downloaded: {ex.Message}");
        }
        finally
        {
            try { if (Directory.Exists(extracted)) Directory.Delete(extracted, recursive: true); }
            catch (IOException ex) { _logger.LogDebug(ex, "Leftover files in {Path}", extracted); }
        }
    }

    /// <summary>
    /// Remove an installed binary from disk. The folder is moved aside before
    /// anything is deleted, so a version that is in use stays complete.
    /// </summary>
    /// <exception cref="BinaryInUseException">A process runs from the folder or holds a file in it.</exception>
    public void Uninstall(string app, string version)
    {
        var dir = GetInstallPath(app, version);
        if (!Directory.Exists(dir)) return;

        if (FindProcessIn(dir) is { } running)
            throw new BinaryInUseException(app, version, running);

        // The leading dot keeps the folder out of ListInstalled.
        var removed = Path.Combine(Path.GetDirectoryName(dir)!, $".removed-{version}-{Guid.NewGuid():N}");
        try
        {
            Directory.Move(dir, removed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new BinaryInUseException(app, version, processName: null, ex);
        }

        try
        {
            Directory.Delete(removed, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Leftover files of {App} {Version} stay in {Path}", app, version, removed);
        }
        _logger.LogInformation("Uninstalled {App} {Version}", app, version);
    }

    /// <summary>Name of a running process whose executable lies in the folder, or null.</summary>
    private static string? FindProcessIn(string dir)
    {
        var names = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .Where(f => !OperatingSystem.IsWindows() || f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            .Select(f => OperatingSystem.IsWindows() ? Path.GetFileNameWithoutExtension(f) : Path.GetFileName(f))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // The system reports a process by its real path, on macOS /private/var for /var.
        var realDir = NKS.WebDevConsole.Daemon.Mcp.McpSiteFolderGuard.TryRealPath(dir) ?? dir;
        string? found = null;
        foreach (var process in System.Diagnostics.Process.GetProcesses())
        {
            using (process)
            {
                if (found is not null) continue;
                try
                {
                    if (names.Contains(process.ProcessName)
                        && process.MainModule?.FileName is { } exe
                        && (NKS.WebDevConsole.Daemon.Config.PathContainment.IsUnder(dir, exe)
                            || NKS.WebDevConsole.Daemon.Config.PathContainment.IsUnder(realDir, exe)))
                        found = process.ProcessName;
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    // Exited meanwhile, or not ours to inspect.
                }
            }
        }
        return found;
    }

    private static bool HasKnownExecutable(string app) => app.ToLowerInvariant() is
        "apache" or "php" or "mysql" or "mariadb" or "nginx" or "redis" or "postgresql" or "mongodb"
        or "memcached" or "mailpit" or "caddy" or "cloudflared" or "mkcert";

    private InstalledBinary ToInstalled(string app, string version, string installPath)
    {
        var majorMinor = string.Join('.', version.Split('.').Take(2));
        return new InstalledBinary(app, version, majorMinor, installPath, ResolveExecutable(app, installPath));
    }

    /// <summary>Best-effort resolution of the primary executable for each known app.</summary>
    private static string? ResolveExecutable(string app, string installDir)
    {
        // Binary layout is Windows-rooted (.exe names, bin/ subdir for some).
        // On macOS/Linux the same tools ship the same bin/ layout but without
        // the .exe suffix. Strip it at runtime so ListInstalled().Executable
        // is non-null on Unix — /api/databases, the services UI, and the
        // uninstall flow all consume it and treated null as "not installed".
        // Some apps use different executable names per platform. MariaDB 12+
        // renamed `mysqld` → `mariadbd`; mkcert ships a name-stamped binary
        // (`mkcert-v1.4.4-darwin-arm64`). We keep the Windows name in the
        // primary position and list alternatives in `alt`; the probe below
        // tries them in order and accepts the first File.Exists hit.
        var (subdir, exeWin, alt) = app.ToLowerInvariant() switch
        {
            "apache" => ("bin", "httpd.exe", new[] { "httpd" }),
            "php" => ("", "php.exe", new[] { "php" }),
            "mysql" => ("bin", "mysqld.exe", new[] { "mysqld" }),
            // MariaDB 12+ renames mysqld → mariadbd but keeps mysqld as a
            // backward-compat symlink on some distros, not on nks-hub's build.
            "mariadb" => ("bin", "mysqld.exe", new[] { "mariadbd", "mysqld" }),
            "nginx" => ("", "nginx.exe", new[] { "nginx" }),
            "redis" => ("", "redis-server.exe", new[] { "redis-server" }),
            "postgresql" => ("bin", "postgres.exe", new[] { "postgres" }),
            "mongodb" => ("bin", "mongod.exe", new[] { "mongod" }),
            "memcached" => ("", "memcached.exe", new[] { "memcached" }),
            "mailpit" => ("", "mailpit.exe", new[] { "mailpit" }),
            "caddy" => ("", "caddy.exe", new[] { "caddy" }),
            "cloudflared" => ("", "cloudflared.exe", new[] { "cloudflared" }),
            // mkcert ships as a bare file named mkcert-v<ver>-<os>-<arch>;
            // we don't know the exact suffix so we glob at probe time.
            "mkcert" => ("", "mkcert.exe", new[] { "mkcert" }),
            _ => ("", "", Array.Empty<string>())
        };

        if (string.IsNullOrEmpty(exeWin)) return null;
        // Try Windows .exe, stripped Unix name, then each platform-specific
        // alternative. On a given platform only one will exist, so the
        // File.Exists probes are cheap. For mkcert: if the canonical name
        // is absent, fall through to the mkcert-v*-darwin-arm64 glob below.
        var exeUnix = System.IO.Path.GetFileNameWithoutExtension(exeWin);
        var candidates = new List<string> { exeWin, exeUnix };
        candidates.AddRange(alt);

        // mkcert special case — glob the suffixed-binary pattern.
        if (string.Equals(app, "mkcert", StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(installDir))
        {
            foreach (var f in Directory.EnumerateFiles(installDir, "mkcert-v*"))
            {
                if (File.Exists(f)) return f;
            }
        }

        foreach (var exe in candidates)
        {
            var path = Path.Combine(installDir, subdir, exe);
            if (File.Exists(path)) return path;

            // Some apps use a top-level subdirectory we couldn't flatten
            // (e.g. nginx-1.29.8/nginx.exe) — best-effort search 1 level deep.
            if (Directory.Exists(installDir))
            {
                foreach (var sub in Directory.GetDirectories(installDir))
                {
                    var nested = Path.Combine(sub, subdir, exe);
                    if (File.Exists(nested)) return nested;
                    var nestedTop = Path.Combine(sub, exe);
                    if (File.Exists(nestedTop)) return nestedTop;
                }
            }
        }

        return null;
    }
}

/// <summary>The binary cannot be removed because something is using its files.</summary>
public sealed class BinaryInUseException(string app, string version, string? processName, Exception? inner = null)
    : Exception(
        processName is null
            ? $"{app} {version} is in use. Stop its service and close programs that use the folder, then remove it again."
            : $"{app} {version} is in use by {processName}. Stop its service, then remove it again.",
        inner);
