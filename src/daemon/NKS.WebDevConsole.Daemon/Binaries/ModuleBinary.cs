using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Core.Models;
using NKS.WebDevConsole.Core.Services;
using NKS.WebDevConsole.Daemon.Config;
using NKS.WebDevConsole.Daemon.Services;
using NKS.WebDevConsole.Daemon.Sites;

namespace NKS.WebDevConsole.Daemon.Binaries;

/// <summary>
/// Keeps a service module on the newest installed version. Modules look for their binary once and
/// remember its paths, so after that version is removed they point at a folder that is gone, and
/// some never notice a newer one.
/// </summary>
internal static class ModuleBinary
{
    /// <summary>
    /// Call after a version of <paramref name="app"/> was installed or removed. A failure is only
    /// logged: the files are in place, and starting the service tries again and reports it.
    /// </summary>
    public static async Task RefreshAppAsync(string app, IServiceProvider services)
    {
        var serviceId = app.Equals("cloudflared", StringComparison.OrdinalIgnoreCase) ? "cloudflare" : app;
        if (services.GetServices<IServiceModule>()
                .FirstOrDefault(m => m.ServiceId.Equals(serviceId, StringComparison.OrdinalIgnoreCase)) is not { } module)
            return;
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Binaries");
        try
        {
            if (module.ServiceId.Equals("php", StringComparison.OrdinalIgnoreCase))
            {
                // PHP runs every installed version and keeps a list of them.
                await ServicePortChange.DetectAsync(module);
                PhpExtensionIni.Reapply(services.GetRequiredService<PhpExtensionOverrides>(), logger);
            }
            else
            {
                await RefreshAsync(module, services);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{App} did not switch to another installed version", app);
        }
    }

    /// <summary>
    /// Points a stopped module at the newest installed version. Apache keeps vhosts in the version
    /// folder, so they are written again when it moves. Returns whether the module moved.
    /// </summary>
    public static async Task<bool> RefreshAsync(IServiceModule module, IServiceProvider services)
    {
        if (services.GetService<BinaryManager>() is not { } binaries) return false;
        var app = module.ServiceId.Equals("cloudflare", StringComparison.OrdinalIgnoreCase) ? "cloudflared" : module.ServiceId.ToLowerInvariant();
        var newest = binaries.ListInstalled(app).FirstOrDefault(b => b.Executable is not null);
        if (!await RefreshAsync(module, Path.Combine(binaries.Root, app), newest?.Version)) return false;

        if (app == "apache" && newest is not null
            && services.GetService<SiteManager>() is { } sites && services.GetService<SiteOrchestrator>() is { } orchestrator)
            await orchestrator.RefreshVhostsAsync(sites.Sites.Values.Where(s => s.Enabled).ToList());
        return true;
    }

    internal static async Task<bool> RefreshAsync(IServiceModule module, string appRoot, string? newestVersion)
    {
        if (ServicePortChange.ConfigOf(module) is not { } config) return false;
        var outdated = config.GetType().GetProperties()
            .Where(p => p is { CanRead: true, CanWrite: true } && p.PropertyType == typeof(string)
                        && VersionOf(p.GetValue(config) as string, appRoot) is { } version
                        && !version.Equals(newestVersion, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (outdated.Count == 0) return false;
        // A running server is stopped through these paths.
        if ((await module.GetStatusAsync(CancellationToken.None)).State is ServiceState.Running or ServiceState.Starting or ServiceState.Stopping)
            return false;

        var defaults = Activator.CreateInstance(config.GetType());
        foreach (var property in outdated) property.SetValue(config, property.GetValue(defaults));
        await ServicePortChange.RegenerateAsync(module);
        return true;
    }

    /// <summary>The version folder a path lies in, null for a path outside <paramref name="appRoot"/>.</summary>
    private static string? VersionOf(string? path, string appRoot) =>
        !string.IsNullOrEmpty(path) && Path.IsPathFullyQualified(path) && PathContainment.IsUnder(appRoot, Path.TrimEndingDirectorySeparator(path))
            ? Path.GetRelativePath(appRoot, path).Split(Path.DirectorySeparatorChar)[0]
            : null;
}
