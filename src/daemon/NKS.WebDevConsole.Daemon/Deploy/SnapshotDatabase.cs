using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Core.Services;

namespace NKS.WebDevConsole.Daemon.Deploy;

/// <summary>
/// Finds the database a deploy snapshot belongs to. The snapshotter and the restorer both
/// use it, so a snapshot goes back into the database it was taken from.
/// </summary>
internal sealed record SnapshotDatabase(EnvFileDatabaseResolver.DatabaseConnection? Server, string? SqlitePath)
{
    private static readonly string[] SqliteFolders = ["", "app", "var", "data", "db", "database"];
    private static readonly string[] SqlitePatterns = ["*.sqlite", "*.sqlite3", "*.db"];

    /// <summary>Which database this is, without credentials; stored next to a snapshot.</summary>
    public string Identity => SqlitePath is { } file
        ? $"sqlite:{Path.GetFullPath(file)}"
        : $"{(Server!.Type is "pgsql" ? "pgsql" : "mysql")}://{Server.Host}:{Server.Port}/{Server.Database}";

    public static SnapshotDatabase? Locate(ISiteRegistry sites, string domain, string? host) =>
        LocateAll(sites, domain, host).FirstOrDefault();

    /// <summary>
    /// The deployed copy on the host comes first, because its .env is the one the
    /// migrations of a deploy run against; the site's own folder is the fallback.
    /// </summary>
    /// <exception cref="InvalidOperationException">Neither the site nor the host has a folder to look in.</exception>
    public static IEnumerable<SnapshotDatabase> LocateAll(ISiteRegistry sites, string domain, string? host)
    {
        var target = DeploySiteSettings.Load(domain).FindHost(host)?.LocalTargetPath;
        if (!string.IsNullOrWhiteSpace(target))
        {
            var current = new ReleaseTree(target).Current;
            if (Directory.Exists(current) && LocateIn(current, null) is { } deployed) yield return deployed;
        }

        var site = sites.GetSite(domain);
        if (site is null || string.IsNullOrWhiteSpace(site.DocumentRoot))
            throw new InvalidOperationException(
                $"Site '{domain}' not found — cannot tell which database belongs to it.");
        if (LocateIn(Directory.GetParent(site.DocumentRoot)?.FullName ?? site.DocumentRoot, site.DocumentRoot) is { } own)
            yield return own;
    }

    internal static SnapshotDatabase? LocateIn(string projectRoot, string? documentRoot)
    {
        var env = EnvFileDatabaseResolver.TryResolveProject(projectRoot, documentRoot);
        if (env is { Type: "mysql" or "mariadb" or "pgsql" }) return new SnapshotDatabase(env, null);
        return FindSqlite(projectRoot, documentRoot, env) is { } file ? new SnapshotDatabase(null, file) : null;
    }

    private static string? FindSqlite(
        string projectRoot, string? documentRoot, EnvFileDatabaseResolver.DatabaseConnection? env)
    {
        if (env is { Type: "sqlite", Database.Length: > 0 })
        {
            var configured = Path.GetFullPath(env.Database, projectRoot);
            if (File.Exists(configured)) return configured;
        }
        var folders = SqliteFolders.Select(f => Path.Combine(projectRoot, f));
        if (documentRoot is not null) folders = folders.Append(documentRoot);
        foreach (var dir in folders)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var pattern in SqlitePatterns)
            {
                try
                {
                    if (Directory.EnumerateFiles(dir, pattern).FirstOrDefault() is { } hit) return hit;
                }
                catch (UnauthorizedAccessException) { /* unreadable folder: try the next one */ }
            }
        }
        return null;
    }
}

/// <summary>Paths of the snapshot files recorded on deploy runs.</summary>
internal static class SnapshotFiles
{
    private const string LegacyPrefix = "~/.wdc/backups/";

    /// <summary>
    /// Older rows store <c>~/.wdc/backups/…</c> even when the data root was moved with
    /// WDC_DATA_DIR; the files were always written under <see cref="WdcPaths.BackupsRoot"/>.
    /// </summary>
    public static string Resolve(string recorded) =>
        recorded.StartsWith(LegacyPrefix, StringComparison.Ordinal)
            ? Path.Combine(WdcPaths.BackupsRoot,
                recorded[LegacyPrefix.Length..].Replace('/', Path.DirectorySeparatorChar))
            : recorded;

    public static bool Exists(DeployRunRow row) =>
        !string.IsNullOrEmpty(row.PreDeployBackupPath) && File.Exists(Resolve(row.PreDeployBackupPath));

    /// <summary>The file next to a snapshot that names the database it was taken from.</summary>
    public static string SourceFile(string snapshot) => snapshot + ".source";

    public static void Delete(string snapshot)
    {
        File.Delete(snapshot);
        File.Delete(SourceFile(snapshot));
    }

    /// <summary>Deletes snapshot files of a site older than the retention. Returns how many went.</summary>
    public static int Purge(IEnumerable<DeployRunRow> rows, int retentionDays, DateTimeOffset now)
    {
        var purged = 0;
        foreach (var row in rows)
        {
            if (row.StartedAt >= now.AddDays(-retentionDays) || !Exists(row)) continue;
            var file = Resolve(row.PreDeployBackupPath!);
            if (!Config.PathContainment.IsUnder(WdcPaths.BackupsRoot, file)) continue;
            try
            {
                Delete(file);
                purged++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* in use: next run */ }
        }
        return purged;
    }
}
