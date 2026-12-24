using NKS.WebDevConsole.Core.Models;
using NKS.WebDevConsole.Core.Services;

namespace NKS.WebDevConsole.Daemon.Sites;

/// <summary>
/// Maps a site's PHP version to an installed one. Sites store major.minor ("8.3"),
/// the folders under binaries/php carry the full version ("8.3.36"). Same rule as the
/// Apache plugin: exact match or prefix, the highest patch wins.
/// </summary>
internal static class InstalledPhp
{
    /// <summary>Path of the first of <paramref name="executables"/> in the best matching install, or null.</summary>
    internal static string? Find(string? version, string[] executables, string? phpRoot = null)
    {
        if (!IsPhp(version)) return null;
        phpRoot ??= Path.Combine(WdcPaths.BinariesRoot, "php");
        if (!Directory.Exists(phpRoot)) return null;
        return Directory.GetDirectories(phpRoot)
            .Where(d => Matches(version!, Path.GetFileName(d)))
            .OrderByDescending(d => Path.GetFileName(d), SemverVersionComparer.Instance)
            .SelectMany(d => executables.Select(e => Path.Combine(d, e)))
            .FirstOrDefault(File.Exists);
    }

    /// <summary>Whether a site set to <paramref name="siteVersion"/> can run on the installed <paramref name="folder"/>.</summary>
    internal static bool Matches(string? siteVersion, string folder)
    {
        if (!IsPhp(siteVersion)) return false;
        var requested = siteVersion!.TrimEnd('.');
        return folder == requested || folder.StartsWith(requested + ".", StringComparison.Ordinal);
    }

    /// <summary>
    /// The PHP version a vhost for <paramref name="site"/> needs and this PC does not have, or null.
    /// Windows only: there the vhost names php-cgi.exe, and an empty or dead path makes the
    /// whole Apache configuration invalid. Elsewhere the vhost only names a port.
    /// </summary>
    internal static string? MissingFor(SiteConfig site) =>
        OperatingSystem.IsWindows() && site.NodeUpstreamPort == 0 && IsPhp(site.PhpVersion)
            && Find(site.PhpVersion, ["php-cgi.exe"]) is null
            ? site.PhpVersion
            : null;

    private static bool IsPhp(string? version) => !string.IsNullOrWhiteSpace(version) && version != "none";
}
