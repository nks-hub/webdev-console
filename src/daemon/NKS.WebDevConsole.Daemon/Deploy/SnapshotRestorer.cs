using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using CliWrap;
using CliWrap.Buffered;
using Microsoft.Extensions.Logging;
using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Core.Services;
using NKS.WebDevConsole.Daemon.Data;

namespace NKS.WebDevConsole.Daemon.Deploy;

/// <summary>
/// Phase 6.4 — concrete <see cref="ISnapshotRestorer"/>. Symmetric to
/// <see cref="PreDeploySnapshotter"/>:
///
///   * SQLite: gunzip the archive back over the live DB file (after
///     a safety copy to <c>{path}.pre-restore.{ts}.bak</c>).
///   * MySQL/MariaDB: pipe gunzip → mysql client.
///   * PostgreSQL: pipe gunzip → psql client.
///   * SCAFFOLD archive: refuse (header carries "SCAFFOLD" marker).
///
/// Live-data overwrite, no rollback — operators must take responsibility.
/// We do however always create a safety copy of any SQLite file we're
/// about to overwrite, so a fat-finger restore against the wrong site
/// can be undone manually.
/// </summary>
public sealed class SnapshotRestorer : ISnapshotRestorer
{
    private readonly ISiteRegistry _sites;
    private readonly IDeployRunsRepository _runs;
    private readonly ILogger<SnapshotRestorer> _logger;

    public SnapshotRestorer(
        ISiteRegistry sites,
        IDeployRunsRepository runs,
        ILogger<SnapshotRestorer> logger)
    {
        _sites = sites;
        _runs = runs;
        _logger = logger;
    }

    public async Task<SnapshotRestoreResult> RestoreAsync(
        string domain,
        string deployId,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        var run = await _runs.GetByIdAsync(deployId, ct)
            ?? throw new KeyNotFoundException($"Unknown deploy id: {deployId}");
        if (string.IsNullOrEmpty(run.PreDeployBackupPath))
        {
            throw new InvalidOperationException(
                $"Deploy {deployId} has no pre-deploy snapshot recorded — nothing to restore.");
        }
        var archive = SnapshotFiles.Resolve(run.PreDeployBackupPath);
        if (!File.Exists(archive))
        {
            throw new FileNotFoundException(
                $"Snapshot archive not found at {archive} (deleted by hand or by the snapshot retention).",
                archive);
        }
        if (!string.Equals(run.Domain, domain, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Snapshot belongs to domain {run.Domain}, not {domain} — refusing cross-site restore.");
        }

        var database = FindTarget(domain, run.Host, archive);

        // Peek the gz header to decide which restore mode to use.
        var mode = await DetectArchiveModeAsync(archive, ct);
        switch (mode)
        {
            case "scaffold":
                throw new InvalidOperationException(
                    "Archive is a SCAFFOLD stub (no real dump was produced) — restore refused.");
            case "sqlite":
            {
                var sqlitePath = database?.SqlitePath
                    ?? throw new InvalidOperationException(
                        $"The snapshot is a SQLite database, but {domain} has no SQLite file to restore it over.");
                var bytes = await RestoreSqliteAsync(archive, sqlitePath, ct);
                sw.Stop();
                _logger.LogInformation(
                    "Restored SQLite snapshot for {Domain} from {Archive} → {Live} ({Bytes} bytes, {Ms} ms)",
                    domain, archive, sqlitePath, bytes, sw.ElapsedMilliseconds);
                return new SnapshotRestoreResult("sqlite", bytes, sw.Elapsed);
            }
            case "sql":
            {
                var envConn = database?.Server
                    ?? throw new InvalidOperationException(
                        $"No database credentials found in the .env of {domain}, so there is nowhere to restore the dump.");
                if (envConn.Type is "mysql" or "mariadb")
                {
                    var mysql = TryFindMysqlClient()
                        ?? throw new InvalidOperationException(
                            "mysql client binary not found in WdcPaths.BinariesRoot or PATH.");
                    var (bytes, kept) = await RestoreMysqlAsync(mysql, envConn, archive, ct);
                    sw.Stop();
                    _logger.LogInformation(
                        "Restored mysql snapshot for {Domain} into {Db}@{Host}:{Port} ({Bytes} bytes, {Ms} ms)",
                        domain, envConn.Database, envConn.Host, envConn.Port, bytes, sw.ElapsedMilliseconds);
                    return new SnapshotRestoreResult("mysql", bytes, sw.Elapsed) { KeptTables = kept };
                }
                if (envConn.Type is "pgsql")
                {
                    var psql = TryFindPsql()
                        ?? throw new InvalidOperationException(
                            "psql client binary not found in WdcPaths.BinariesRoot or PATH.");
                    var bytes = await RestorePgAsync(psql, envConn, archive, ct);
                    sw.Stop();
                    _logger.LogInformation(
                        "Restored pgsql snapshot for {Domain} into {Db}@{Host}:{Port} ({Bytes} bytes, {Ms} ms)",
                        domain, envConn.Database, envConn.Host, envConn.Port, bytes, sw.ElapsedMilliseconds);
                    return new SnapshotRestoreResult("pgsql", bytes, sw.Elapsed);
                }
                throw new InvalidOperationException(
                    $".env DB type '{envConn.Type}' is not yet supported for restore.");
            }
            default:
                throw new InvalidOperationException(
                    $"Unrecognised archive type '{mode}' — cannot restore.");
        }
    }

    /// <summary>
    /// The database the snapshot was taken from. A snapshot made before a first deploy comes from the
    /// site's own database, although the deployed copy with another one is what is looked up now.
    /// </summary>
    private SnapshotDatabase? FindTarget(string domain, string? host, string archive)
    {
        var candidates = SnapshotDatabase.LocateAll(_sites, domain, host).ToList();
        var sourceFile = SnapshotFiles.SourceFile(archive);
        // Snapshots of older versions do not say where they come from.
        if (!File.Exists(sourceFile)) return candidates.FirstOrDefault();

        var source = File.ReadAllText(sourceFile).Trim();
        return candidates.FirstOrDefault(c => string.Equals(c.Identity, source, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(
                $"The snapshot was taken from {source}, which {domain} no longer uses. Nothing was restored.");
    }

    /// <summary>
    /// Sniff archive content to decide route. SQLite files start with the
    /// 16-byte string "SQLite format 3\0"; SCAFFOLD stubs start with the
    /// "-- NKS WDC pre-deploy snapshot SCAFFOLD" comment; everything else
    /// is treated as a SQL text dump.
    /// </summary>
    private static async Task<string> DetectArchiveModeAsync(string archivePath, CancellationToken ct)
    {
        await using var fs = File.OpenRead(archivePath);
        await using var gz = new GZipStream(fs, CompressionMode.Decompress);
        var buffer = new byte[64];
        var read = await gz.ReadAsync(buffer.AsMemory(), ct);
        if (read == 0) return "empty";
        var asText = Encoding.UTF8.GetString(buffer, 0, read);
        if (asText.StartsWith("SQLite format 3", StringComparison.Ordinal)) return "sqlite";
        if (asText.Contains("SCAFFOLD", StringComparison.Ordinal)) return "scaffold";
        return "sql";
    }

    private static async Task<long> RestoreSqliteAsync(string archive, string livePath, CancellationToken ct)
    {
        // Safety copy first — overwrite is irreversible. Timestamp-suffix
        // so consecutive restores don't clobber each other's safeties.
        var safety = livePath + $".pre-restore.{DateTime.UtcNow:yyyyMMdd-HHmmss}.bak";
        File.Copy(livePath, safety, overwrite: false);
        if (File.Exists(livePath + "-wal")) File.Copy(livePath + "-wal", safety + "-wal", overwrite: false);

        // Inline using-blocks (NOT method-scoped await using) so dst is
        // flushed + closed BEFORE we measure FileInfo.Length. Otherwise
        // the buffered writes are still pending and the size comes back
        // as 0 / partial, and the caller sees a sharing violation on
        // Windows when it tries to read the live file.
        await using (var src = File.OpenRead(archive))
        await using (var gz = new GZipStream(src, CompressionMode.Decompress))
        await using (var dst = File.Create(livePath))
        {
            await gz.CopyToAsync(dst, ct);
        }
        // A write-ahead log of the replaced database must not be replayed into the restored one.
        File.Delete(livePath + "-wal");
        File.Delete(livePath + "-shm");
        return new FileInfo(livePath).Length;
    }

    private static async Task<(long Bytes, IReadOnlyList<string> KeptTables)> RestoreMysqlAsync(
        string mysqlClient,
        EnvFileDatabaseResolver.DatabaseConnection conn,
        string archive,
        CancellationToken ct)
    {
        string? defaultsFile = null;
        try
        {
            var defaultsContent = MySqlOptionFile.Client(conn.User, conn.Password, conn.Host, conn.Port);
            defaultsFile = Path.Combine(Path.GetTempPath(),
                $"wdc-mysqlrestore-{Guid.NewGuid():N}.cnf");
            await NKS.WebDevConsole.Daemon.Config.SecretFile.WriteAllTextAsync(defaultsFile, defaultsContent, ct);

            // Stream gunzip → mysql client stdin.
            await using var src = File.OpenRead(archive);
            await using var gz = new GZipStream(src, CompressionMode.Decompress);
            // The database name comes from the site's .env (a cloned repo). As a
            // positional argument, a value starting with '-' would be parsed as
            // another option, so refuse it rather than pass it on.
            if (string.IsNullOrWhiteSpace(conn.Database) || conn.Database.StartsWith('-')
                || conn.Database.Any(char.IsControl))
                throw new InvalidOperationException($"Refusing database name '{conn.Database}' from .env");
            var result = await Cli.Wrap(mysqlClient)
                .WithArguments(new[]
                {
                    $"--defaults-file={defaultsFile}",
                    conn.Database,
                })
                .WithStandardInputPipe(PipeSource.Create((mysql, token) =>
                    MysqlDumpCompat.CopyWithoutServerStateAsync(gz, mysql, token)))
                .WithValidation(CommandResultValidation.None)
                .ExecuteBufferedAsync(ct);
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"mysql restore exit {result.ExitCode}: {result.StandardError.Trim()}");
            }

            var tables = await Cli.Wrap(mysqlClient)
                .WithArguments([$"--defaults-file={defaultsFile}", "--default-character-set=utf8mb4", "-N", "-B", "-r",
                    "-e", "SHOW FULL TABLES WHERE Table_type = 'BASE TABLE'", conn.Database])
                .WithValidation(CommandResultValidation.None)
                .ExecuteBufferedAsync(Encoding.UTF8, ct);
            var kept = tables.ExitCode != 0 ? [] : tables.StandardOutput
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split('\t')[0])
                .Except(await DumpedTablesAsync(archive, ct), StringComparer.OrdinalIgnoreCase)
                .ToList();
            return (new FileInfo(archive).Length, kept);
        }
        finally
        {
            if (defaultsFile is not null)
            {
                try { File.Delete(defaultsFile); } catch { /* best effort */ }
            }
        }
    }

    /// <summary>Tables a mysqldump archive creates, from its CREATE TABLE lines.</summary>
    internal static async Task<IReadOnlyList<string>> DumpedTablesAsync(string archive, CancellationToken ct)
    {
        const string prefix = "CREATE TABLE `";
        await using var gz = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress);
        using var reader = new StreamReader(gz, Encoding.UTF8);
        var tables = new List<string>();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.StartsWith(prefix, StringComparison.Ordinal) && line.EndsWith("` (", StringComparison.Ordinal))
                tables.Add(line[prefix.Length..^3].Replace("``", "`"));
        }
        return tables;
    }

    private async Task<long> RestorePgAsync(
        string psql,
        EnvFileDatabaseResolver.DatabaseConnection conn,
        string archive,
        CancellationToken ct)
    {
        await using var src = File.OpenRead(archive);
        await using var gz = new GZipStream(src, CompressionMode.Decompress);
        var cmd = Cli.Wrap(psql)
            .WithArguments(new[]
            {
                $"--host={conn.Host}",
                $"--port={conn.Port}",
                $"--username={conn.User}",
                $"--dbname={conn.Database}",
                "--no-password",
                "--single-transaction",
                "--set", "ON_ERROR_STOP=1",
            })
            .WithStandardInputPipe(PipeSource.FromStream(gz))
            .WithValidation(CommandResultValidation.None);
        if (!string.IsNullOrEmpty(conn.Password))
        {
            cmd = cmd.WithEnvironmentVariables(env => env.Set("PGPASSWORD", conn.Password));
        }
        var result = await cmd.ExecuteBufferedAsync(ct);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"psql restore exit {result.ExitCode}: {result.StandardError.Trim()}");
        }
        return new FileInfo(archive).Length;
    }

    // Same probe pattern as PreDeploySnapshotter — duplication is fine here
    // (both files in the same folder, easy to keep in sync).
    private static string? TryFindMysqlClient()
    {
        var ext = OperatingSystem.IsWindows() ? ".exe" : "";
        foreach (var rootName in new[] { "mysql", "mariadb" })
        {
            var managedRoot = Path.Combine(WdcPaths.BinariesRoot, rootName);
            if (!Directory.Exists(managedRoot)) continue;
            foreach (var versionDir in Directory.EnumerateDirectories(managedRoot))
            {
                var candidate = Path.Combine(versionDir, "bin", "mysql" + ext);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return ProbePath("mysql" + ext);
    }

    private static string? TryFindPsql()
    {
        var ext = OperatingSystem.IsWindows() ? ".exe" : "";
        foreach (var rootName in new[] { "postgres", "postgresql" })
        {
            var managedRoot = Path.Combine(WdcPaths.BinariesRoot, rootName);
            if (!Directory.Exists(managedRoot)) continue;
            foreach (var versionDir in Directory.EnumerateDirectories(managedRoot))
            {
                var candidate = Path.Combine(versionDir, "bin", "psql" + ext);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return ProbePath("psql" + ext);
    }

    private static string? ProbePath(string fileName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        var pathSep = OperatingSystem.IsWindows() ? ';' : ':';
        foreach (var dir in pathEnv.Split(pathSep, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim(), fileName);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
