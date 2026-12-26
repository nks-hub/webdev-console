using NKS.WebDevConsole.Core.Services;
using NKS.WebDevConsole.Daemon.Config;

namespace NKS.WebDevConsole.Daemon.Mcp;

/// <summary>
/// Verdict on a site folder an AI client asks for. <paramref name="Refusal"/> is
/// set when the folder may never be published by an AI client;
/// <paramref name="RealPath"/> is the folder after links and short names are resolved.
/// </summary>
public sealed record SiteFolderVerdict(string? Refusal, bool NeedsApproval, string RealPath);

/// <summary>
/// Which folders the MCP token may use as a site's document root. A site publishes
/// its folder over HTTP, so a root on the temp folder would hand out the daemon's
/// port file with the GUI token, and one on the WDC data folder the database and
/// TLS keys. Folders next to existing sites are free, any other needs an approved
/// <see cref="IntentKind"/> intent, and sensitive ones are refused.
/// </summary>
public sealed class McpSiteFolderGuard
{
    public const string IntentKind = "site_root";
    public const string IntentHost = "*site*";

    private static readonly StringComparison PathComparison = OperatingSystem.IsLinux()
        ? StringComparison.Ordinal
        : StringComparison.OrdinalIgnoreCase;

    private readonly IReadOnlyList<string> _closed;
    private readonly string? _home;

    /// <param name="closedFolders">Folders that may not be published, nor anything inside or above them.</param>
    /// <param name="home">The user's home folder: not itself, nor its dot folders.</param>
    internal McpSiteFolderGuard(IEnumerable<string> closedFolders, string? home)
    {
        _closed = closedFolders.Where(Path.IsPathFullyQualified).Select(TryRealPath).OfType<string>().Distinct().ToList();
        _home = string.IsNullOrEmpty(home) ? null : TryRealPath(home);
    }

    /// <summary>The guard for this machine and user.</summary>
    public static McpSiteFolderGuard ForThisMachine()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var closed = new List<string> { Path.GetTempPath(), WdcPaths.Root };
        if (OperatingSystem.IsWindows())
        {
            closed.AddRange(new[]
            {
                Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles,
                Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData,
                Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData,
            }.Select(Environment.GetFolderPath));
            if (home.Length > 0) closed.Add(Path.Combine(home, "AppData"));
        }
        else
        {
            closed.AddRange(["/etc", "/proc", "/sys", "/dev", "/root", "/boot", "/run", "/var/lib", "/var/log"]);
            if (OperatingSystem.IsMacOS())
            {
                closed.AddRange(["/System", "/Library"]);
                if (home.Length > 0) closed.Add(Path.Combine(home, "Library"));
            }
        }
        return new McpSiteFolderGuard(closed, home);
    }

    /// <param name="folder">The document root as the client sent it.</param>
    /// <param name="siteRoots">Document roots of the existing sites.</param>
    public SiteFolderVerdict Check(string folder, IEnumerable<string> siteRoots)
    {
        if (!Path.IsPathFullyQualified(folder) || folder.StartsWith(@"\\", StringComparison.Ordinal) || folder.StartsWith("//", StringComparison.Ordinal))
            return Refuse("the site folder must be an absolute path on a local drive", folder);
        // The web server expands variables in its config, so the path checked here
        // would not be the one it serves.
        if (folder.IndexOfAny(['$', '{', '}', '%']) >= 0)
            return Refuse("the site folder may not contain $, {, } or %", folder);
        if (TryRealPath(folder) is not { } real || real.StartsWith(@"\\", StringComparison.Ordinal))
            return Refuse("the site folder cannot be resolved", folder);
        if (Refusal(real) is { } reason)
            return Refuse(reason, real);

        var free = siteRoots
            .Where(r => !string.IsNullOrWhiteSpace(r) && Path.IsPathFullyQualified(r))
            .Select(r => TryRealPath(r) is { } root ? Path.GetDirectoryName(root) : null)
            .OfType<string>()
            .Any(parent => Refusal(parent) is null && PathContainment.IsUnder(parent, real));
        return new SiteFolderVerdict(null, NeedsApproval: !free, real);
    }

    private static SiteFolderVerdict Refuse(string reason, string path) => new(reason, false, path);

    private string? Refusal(string real)
    {
        if (Path.GetPathRoot(real) is { } drive && Same(drive, real)) return "a whole drive cannot be published";
        foreach (var closed in _closed)
            if (Same(closed, real) || PathContainment.IsUnder(closed, real) || PathContainment.IsUnder(real, closed))
                return "the folder is, contains or lies in a system, temporary or application data folder";
        if (_home is null) return null;
        if (Same(_home, real) || PathContainment.IsUnder(real, _home)) return "the folder is or contains the user's home folder";
        if (PathContainment.IsUnder(_home, real) && Path.GetRelativePath(_home, real).StartsWith('.'))
            return "hidden folders of the user's home hold keys and tokens";
        return null;
    }

    private static bool Same(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), PathComparison);

    /// <summary>Full path with links resolved, or null when it cannot be read.</summary>
    internal static string? TryRealPath(string path)
    {
        try { return RealPath(path, depth: 0); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>Full path with every link on the way resolved; parts that do not exist yet stay as they are.</summary>
    private static string RealPath(string path, int depth)
    {
        if (depth > 32) throw new IOException($"Too many links in {path}");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = Path.GetPathRoot(full)!;
        var current = root;
        var parts = full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            var dir = new DirectoryInfo(current);
            if (dir.LinkTarget is not null && dir.ResolveLinkTarget(returnFinalTarget: false) is { } target)
                return RealPath(Path.Combine([target.FullName, .. parts[(i + 1)..]]), depth + 1);
        }
        return current;
    }
}
