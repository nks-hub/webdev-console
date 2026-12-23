using System.Diagnostics;
using System.IO.Compression;
using CliWrap;
using CliWrap.Buffered;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Core.Services;

namespace NKS.WebDevConsole.Daemon.Deploy;

/// <summary>
/// Database snapshots of a site: taken before a deploy or on demand.
///
/// Output is a gzipped file <c>{WdcPaths.BackupsRoot}/pre-deploy/{deployId}.sql.gz</c>
/// (on-demand ones go to <c>manual/</c>). The caller records path and size on the
/// deploy_runs row via <see cref="IDeployRunsRepository.UpdatePreDeployBackupAsync"/>.
///
///   - SQLite: online backup of the file, gzipped.
///   - MySQL / MariaDB: mysqldump with the credentials from the site's .env.
///   - PostgreSQL: pg_dump, same source of credentials.
///
/// When no database is found or its dump tool is missing, the snapshot fails and nothing
/// is written: a snapshot that exists is always one that can be restored.
/// </summary>
public sealed class PreDeploySnapshotter : IPreDeploySnapshotter
{
    internal const string PreDeployFolder = "pre-deploy";
    internal const string ManualFolder = "manual";

    private readonly ISiteRegistry _sites;
    private readonly ILogger<PreDeploySnapshotter> _logger;

    public PreDeploySnapshotter(ISiteRegistry sites, ILogger<PreDeploySnapshotter> logger)
    {
        _sites = sites;
        _logger = logger;
    }

    public Task<PreDeploySnapshotResult> CreateAsync(string domain, string deployId, CancellationToken ct) =>
        CreateAsync(domain, deployId, host: null, PreDeployFolder, ct);

    /// <summary>
    /// Dumps the database used by <paramref name="host"/>'s deployed copy, or the site's own
    /// when the host has none, into <paramref name="folder"/> under the backups root.
    /// </summary>
    /// <exception cref="InvalidOperationException">There is no database to dump, or the dump failed.</exception>
    internal async Task<PreDeploySnapshotResult> CreateAsync(
        string domain, string deployId, string? host, string folder, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var database = SnapshotDatabase.Locate(_sites, domain, host)
            ?? throw new InvalidOperationException(
                $"No database found for {domain}: there are no DB_* values in its .env and no SQLite file in the project folder.");

        var dir = Path.Combine(WdcPaths.BackupsRoot, folder);
        Directory.CreateDirectory(dir);
        var outPath = Path.Combine(dir, $"{deployId}.sql.gz");
        try
        {
            if (database.SqlitePath is { } sqlite)
            {
                _logger.LogInformation("Snapshot {DeployId}: SQLite {Src}", deployId, sqlite);
                await BackupSqliteAsync(sqlite, outPath, ct);
            }
            else
            {
                await DumpServerAsync(database.Server!, deployId, outPath, ct);
            }
        }
        catch
        {
            try { File.Delete(outPath); } catch (IOException) { /* the unfinished file is not recorded anywhere */ }
            throw;
        }
        return new PreDeploySnapshotResult(outPath, new FileInfo(outPath).Length, sw.Elapsed);
    }

    private async Task DumpServerAsync(
        EnvFileDatabaseResolver.DatabaseConnection conn, string deployId, string outPath, CancellationToken ct)
    {
        var postgres = conn.Type is "pgsql";
        var toolName = postgres ? "pg_dump" : "mysqldump";
        var tool = (postgres ? TryFindPgDump() : TryFindMysqldump())
            ?? throw new InvalidOperationException(
                $"{toolName} not found among the installed binaries or in PATH, so database '{conn.Database}' cannot be dumped.");

        // Reports "DB unreachable" with the address instead of the tool's own connect timeout.
        await ProbeTcpAsync(conn.Host, conn.Port, postgres ? "pgsql" : "mysql", ct);
        _logger.LogInformation("Snapshot {DeployId}: {Tool} {Db}@{Host}:{Port} (envFile={EnvFile})",
            deployId, toolName, conn.Database, conn.Host, conn.Port, conn.DiscoveredAt);
        if (postgres) await DumpPgAsync(tool, conn, outPath, ct);
        else await DumpMysqlAsync(tool, conn, outPath, ct);
    }

    /// <summary>
    /// Locate the mysqldump binary. Prefers a wdc-managed install at
    /// <c>{BinariesRoot}/mysql/{any-version}/bin/mysqldump</c>, falls back
    /// to PATH so a system mysql/mariadb client also works on dev machines.
    /// </summary>
    private static string? TryFindMysqldump()
    {
        var ext = OperatingSystem.IsWindows() ? ".exe" : "";
        // Managed install — pick the first version directory that has
        // mysqldump (we don't care which version for snapshotting).
        var managedRoot = Path.Combine(WdcPaths.BinariesRoot, "mysql");
        if (Directory.Exists(managedRoot))
        {
            foreach (var versionDir in Directory.EnumerateDirectories(managedRoot))
            {
                var candidate = Path.Combine(versionDir, "bin", "mysqldump" + ext);
                if (File.Exists(candidate)) return candidate;
            }
        }
        // Same probe for mariadb-managed installs (mariadb-dump alias).
        var mariaRoot = Path.Combine(WdcPaths.BinariesRoot, "mariadb");
        if (Directory.Exists(mariaRoot))
        {
            foreach (var versionDir in Directory.EnumerateDirectories(mariaRoot))
            {
                foreach (var name in new[] { "mysqldump", "mariadb-dump" })
                {
                    var candidate = Path.Combine(versionDir, "bin", name + ext);
                    if (File.Exists(candidate)) return candidate;
                }
            }
        }
        // Fall back to PATH — CliWrap handles the resolution if we just
        // pass the bare name. Verify presence by checking PATH dirs.
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        var pathSep = OperatingSystem.IsWindows() ? ';' : ':';
        foreach (var dir in pathEnv.Split(pathSep, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim(), "mysqldump" + ext);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>
    /// Run mysqldump against the resolved connection, gzipping the stream
    /// as it arrives. Password (if any) is passed via a temp
    /// <c>--defaults-extra-file</c> so it never appears in the process
    /// argv (avoids leaking via <c>ps</c> and the daemon's own subprocess
    /// logs). The temp file is deleted in finally regardless of outcome.
    /// </summary>
    private async Task DumpMysqlAsync(
        string mysqldump,
        EnvFileDatabaseResolver.DatabaseConnection conn,
        string outPath,
        CancellationToken ct)
    {
        string? defaultsFile = null;
        try
        {
            // mysqldump uses [client] section credentials when --defaults-extra-file
            // is supplied. Username goes here too so the final argv is just
            // the dump options + the database name.
            var defaultsContent =
                "[client]\n" +
                $"user={conn.User}\n" +
                (string.IsNullOrEmpty(conn.Password) ? "" : $"password={conn.Password}\n") +
                $"host={conn.Host}\n" +
                $"port={conn.Port}\n";
            defaultsFile = Path.Combine(Path.GetTempPath(),
                $"wdc-mysqldump-{Guid.NewGuid():N}.cnf");
            await NKS.WebDevConsole.Daemon.Config.SecretFile.WriteAllTextAsync(defaultsFile, defaultsContent, ct);

            // Stream stdout straight into a GZipStream — avoids buffering
            // the entire dump in memory for big DBs.
            await using var outFs = File.Create(outPath);
            await using var gz = new GZipStream(outFs, CompressionLevel.SmallestSize);
            // CliWrap PipeTarget.ToStream wires stdout → our gzip sink.
            // --single-transaction gives a consistent snapshot on InnoDB
            // without taking table-level locks; --quick streams row-by-row
            // so big tables don't pin RAM.
            // The database name comes from the site's .env (a cloned repo). As a
            // positional argument, a value starting with '-' would be parsed as
            // another option, so refuse it rather than pass it on.
            if (string.IsNullOrWhiteSpace(conn.Database) || conn.Database.StartsWith('-')
                || conn.Database.Any(char.IsControl))
                throw new InvalidOperationException($"Refusing database name '{conn.Database}' from .env");
            var result = await Cli.Wrap(mysqldump)
                .WithArguments(new[]
                {
                    $"--defaults-extra-file={defaultsFile}",
                    "--single-transaction",
                    "--quick",
                    "--hex-blob",
                    "--routines",
                    "--triggers",
                    "--events",
                    "--skip-lock-tables",
                    conn.Database,
                })
                .WithStandardOutputPipe(PipeTarget.ToStream(gz))
                .WithValidation(CommandResultValidation.None)
                .ExecuteBufferedAsync(ct);
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"mysqldump exit {result.ExitCode}: {result.StandardError.Trim()}");
            }
        }
        finally
        {
            if (defaultsFile is not null)
            {
                try { File.Delete(defaultsFile); } catch { /* best effort */ }
            }
        }
    }

    /// <summary>
    /// SQLite's own backup copies a consistent state including what is still in the -wal file,
    /// which a plain file copy would miss.
    /// </summary>
    private static async Task BackupSqliteAsync(string src, string dst, CancellationToken ct)
    {
        var copy = dst + ".tmp";
        try
        {
            await using (var source = new SqliteConnection(new SqliteConnectionStringBuilder
                         { DataSource = src, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            await using (var target = new SqliteConnection(new SqliteConnectionStringBuilder
                         { DataSource = copy, Pooling = false }.ToString()))
            {
                await source.OpenAsync(ct);
                await target.OpenAsync(ct);
                source.BackupDatabase(target);
            }
            await using var input = File.OpenRead(copy);
            await using var outFs = File.Create(dst);
            await using var gz = new GZipStream(outFs, CompressionLevel.SmallestSize);
            await input.CopyToAsync(gz, ct);
        }
        catch (SqliteException ex)
        {
            throw new InvalidOperationException($"SQLite database {src} cannot be backed up: {ex.Message}", ex);
        }
        finally
        {
            File.Delete(copy);
        }
    }

    /// <summary>
    /// Fast TCP probe with a 3-second budget. Throws a clear
    /// <see cref="InvalidOperationException"/> when the DB host/port
    /// can't be reached, so the failure surface in deploy_runs's
    /// error_message is "DB unreachable at host:port" rather than the
    /// dump tool's generic exit code.
    ///
    /// 3 s is intentionally short — a healthy local DB connects in ~1ms;
    /// a healthy LAN DB in ~10ms. Anything past that is a misconfig and
    /// failing fast beats hanging the deploy waiting for a TCP timeout.
    /// </summary>
    internal static async Task ProbeTcpAsync(string host, int port, string dbType, CancellationToken ct)
    {
        using var probe = new System.Net.Sockets.TcpClient();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await probe.ConnectAsync(host, port, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                $"{dbType} DB unreachable at {host}:{port} (TCP probe timed out after 3s) — " +
                $"check the .env DB_HOST/DB_PORT values and that the DB server is running.");
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            throw new InvalidOperationException(
                $"{dbType} DB unreachable at {host}:{port}: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Locate pg_dump. Same probe order as mysqldump — managed install at
    /// <c>{BinariesRoot}/postgres/{any-version}/bin/pg_dump</c>, then PATH.
    /// </summary>
    private static string? TryFindPgDump()
    {
        var ext = OperatingSystem.IsWindows() ? ".exe" : "";
        // Managed install — pick the first version directory that has pg_dump.
        foreach (var rootName in new[] { "postgres", "postgresql" })
        {
            var managedRoot = Path.Combine(WdcPaths.BinariesRoot, rootName);
            if (!Directory.Exists(managedRoot)) continue;
            foreach (var versionDir in Directory.EnumerateDirectories(managedRoot))
            {
                var candidate = Path.Combine(versionDir, "bin", "pg_dump" + ext);
                if (File.Exists(candidate)) return candidate;
            }
        }
        // PATH fallback.
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        var pathSep = OperatingSystem.IsWindows() ? ';' : ':';
        foreach (var dir in pathEnv.Split(pathSep, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim(), "pg_dump" + ext);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>
    /// Run pg_dump against the resolved connection, gzipping stdout.
    /// Password is passed through PGPASSWORD env var rather than -W (which
    /// is interactive) or argv (which leaks via ps). pg_dump's
    /// <c>--no-owner --no-privileges</c> keep the dump portable across
    /// hosts that have different role names.
    /// </summary>
    private async Task DumpPgAsync(
        string pgDump,
        EnvFileDatabaseResolver.DatabaseConnection conn,
        string outPath,
        CancellationToken ct)
    {
        await using var outFs = File.Create(outPath);
        await using var gz = new GZipStream(outFs, CompressionLevel.SmallestSize);
        var cmd = Cli.Wrap(pgDump)
            .WithArguments(new[]
            {
                $"--host={conn.Host}",
                $"--port={conn.Port}",
                $"--username={conn.User}",
                "--no-password",       // never prompt; rely on PGPASSWORD
                "--no-owner",
                "--no-privileges",
                "--clean",             // emit DROP before CREATE for restore
                "--if-exists",         // idempotent restore against existing schema
                conn.Database,
            })
            .WithStandardOutputPipe(PipeTarget.ToStream(gz))
            .WithValidation(CommandResultValidation.None);
        if (!string.IsNullOrEmpty(conn.Password))
        {
            cmd = cmd.WithEnvironmentVariables(env => env.Set("PGPASSWORD", conn.Password));
        }
        var result = await cmd.ExecuteBufferedAsync(ct);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"pg_dump exit {result.ExitCode}: {result.StandardError.Trim()}");
        }
    }
}
