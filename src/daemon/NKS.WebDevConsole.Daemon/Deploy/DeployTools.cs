using NKS.WebDevConsole.Core.Services;

namespace NKS.WebDevConsole.Daemon.Deploy;

/// <summary>Finds the programs the build steps of a deploy run.</summary>
internal static class DeployTools
{
    /// <summary>
    /// The managed PHP of the given version ("8.4" matches the newest 8.4.x), else the newest
    /// managed one, else whatever <c>php</c> means in PATH.
    /// </summary>
    public static string FindPhp(string? version)
    {
        var root = Path.Combine(WdcPaths.BinariesRoot, "php");
        if (!Directory.Exists(root)) return "php";
        var exe = OperatingSystem.IsWindows() ? "php.exe" : "php";
        var installed = Directory.EnumerateDirectories(root)
            .Where(d => File.Exists(Path.Combine(d, exe)))
            .OrderByDescending(d => Version.TryParse(Path.GetFileName(d), out var v) ? v : new Version(0, 0))
            .ToList();
        var wanted = string.IsNullOrWhiteSpace(version)
            ? null
            : installed.FirstOrDefault(d => Path.GetFileName(d) == version)
              ?? installed.FirstOrDefault(d => Path.GetFileName(d).StartsWith(version + ".", StringComparison.Ordinal));
        return (wanted ?? installed.FirstOrDefault()) is { } dir ? Path.Combine(dir, exe) : "php";
    }

    public static string? FindComposerPhar()
    {
        var root = Path.Combine(WdcPaths.BinariesRoot, "composer");
        return Directory.Exists(root)
            ? Directory.EnumerateDirectories(root).Select(d => Path.Combine(d, "composer.phar")).FirstOrDefault(File.Exists)
            : null;
    }

    public static string? FindInPath(string fileName) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(d => Path.Combine(d, fileName))
        .FirstOrDefault(File.Exists);

    /// <summary>
    /// Arguments for PHP that run the project's migrations, or null when it uses none of the
    /// supported tools.
    /// </summary>
    public static string[]? MigrationCommand(string projectDir)
    {
        bool Has(params string[] path) => Path.Exists(Path.Combine([projectDir, .. path]));

        if (Has("artisan")) return ["artisan", "migrate", "--force", "--no-interaction"];
        if (Has("bin", "console"))
        {
            if (Has("vendor", "doctrine", "doctrine-migrations-bundle"))
                return ["bin/console", "doctrine:migrations:migrate", "--no-interaction", "--allow-no-migration"];
            if (Has("vendor", "nettrine", "migrations"))
                return ["bin/console", "migrations:migrate", "--no-interaction", "--allow-no-migration"];
            if (Has("vendor", "nextras", "migrations"))
                return ["bin/console", "migrations:continue"];
        }
        if (Has("vendor", "bin", "phinx") && (Has("phinx.php") || Has("phinx.yml") || Has("phinx.yaml") || Has("phinx.json")))
            return ["vendor/bin/phinx", "migrate"];
        return null;
    }
}
