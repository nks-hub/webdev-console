using System.IO.Compression;
using System.Text;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Core.Models;
using NKS.WebDevConsole.Core.Services;
using NKS.WebDevConsole.Daemon.Deploy;

namespace NKS.WebDevConsole.Daemon.Tests;

/// <summary>
/// Unit tests for <see cref="PreDeploySnapshotter"/>. Uses Moq to supply a
/// fake <see cref="ISiteRegistry"/>. The snapshotter writes output to
/// <c>{WdcPaths.BackupsRoot}/pre-deploy/{deployId}.sql.gz</c>; because
/// <see cref="WdcPaths"/> caches its root after first access, we cannot
/// redirect it per-test — instead tests track the output path returned by
/// <see cref="PreDeploySnapshotResult"/> and delete only that file in
/// cleanup. Temp site directories live in <see cref="Path.GetTempPath"/>.
/// </summary>
public sealed class PreDeploySnapshotterTests : IDisposable
{
    private readonly List<string> _tempDirs = new();
    private readonly List<string> _tempFiles = new();

    public void Dispose()
    {
        foreach (var f in _tempFiles)
            try { File.Delete(f); } catch { }
        foreach (var d in _tempDirs)
            try { if (Directory.Exists(d)) Directory.Delete(d, true); } catch { }
    }

    private string MakeTempDir(string label = "site")
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nks-snap-{label}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private static PreDeploySnapshotter MakeSnapshotter(ISiteRegistry registry) =>
        new PreDeploySnapshotter(registry, NullLogger<PreDeploySnapshotter>.Instance);

    private static string DeployId() => Guid.NewGuid().ToString("N");

    private static Mock<ISiteRegistry> RegistryWith(string domain, SiteConfig? config)
    {
        var mock = new Mock<ISiteRegistry>();
        mock.Setup(r => r.GetSite(domain)).Returns(config);
        mock.Setup(r => r.Sites).Returns(
            config is null
                ? new Dictionary<string, SiteConfig>()
                : new Dictionary<string, SiteConfig> { [domain] = config });
        return mock;
    }

    private static void CreateSqlite(string path, string mode = "DELETE")
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        conn.Execute($"PRAGMA journal_mode={mode}; CREATE TABLE t (v TEXT); INSERT INTO t VALUES ('first');");
    }

    // --- Site not found ---

    [Fact]
    public async Task SiteNotFound_Throws_InvalidOperationException()
    {
        var registry = RegistryWith("unknown.loc", null);
        var snapshotter = MakeSnapshotter(registry.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            snapshotter.CreateAsync("unknown.loc", DeployId(), CancellationToken.None));
    }

    // --- SQLite detected ---

    [Fact]
    public async Task SqliteInDataSubdir_IsGzipped_ReturnsCorrectPathAndPositiveSize()
    {
        // Layout: siteRoot/www/ is DocumentRoot, siteRoot/data/app.sqlite exists
        var siteRoot = MakeTempDir("sqlitesite");
        var docRoot = Path.Combine(siteRoot, "www");
        Directory.CreateDirectory(docRoot);
        var dataDir = Path.Combine(siteRoot, "data");
        Directory.CreateDirectory(dataDir);
        var sqlitePath = Path.Combine(dataDir, "app.sqlite");

        CreateSqlite(sqlitePath);

        var domain = "sqlitesite.loc";
        var deployId = DeployId();
        var config = new SiteConfig { Domain = domain, DocumentRoot = docRoot };
        var registry = RegistryWith(domain, config);
        var snapshotter = MakeSnapshotter(registry.Object);

        var result = await snapshotter.CreateAsync(domain, deployId, CancellationToken.None);
        _tempFiles.Add(result.Path);

        // Path should be under WdcPaths.BackupsRoot/pre-deploy/
        var expectedDir = Path.Combine(WdcPaths.BackupsRoot, "pre-deploy");
        Assert.StartsWith(expectedDir, result.Path, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith($"{deployId}.sql.gz", result.Path, StringComparison.OrdinalIgnoreCase);

        // File must exist and be non-empty
        Assert.True(File.Exists(result.Path));
        Assert.True(result.SizeBytes > 0);
        Assert.Equal(new FileInfo(result.Path).Length, result.SizeBytes);

        // Must be valid gzip (readable without exception)
        await using var fs = File.OpenRead(result.Path);
        await using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var reader = new StreamReader(gz, Encoding.UTF8);
        var content = await reader.ReadToEndAsync();
        Assert.NotEmpty(content);
    }

    [Fact]
    public async Task SqliteAtDocumentRoot_IsDetectedAndGzipped()
    {
        // Layout: DocumentRoot itself contains the sqlite file (no subdirectory)
        var siteRoot = MakeTempDir("flatsite");
        var docRoot = Path.Combine(siteRoot, "www");
        Directory.CreateDirectory(docRoot);
        var sqlitePath = Path.Combine(docRoot, "db.db");
        CreateSqlite(sqlitePath);

        var domain = "flat.loc";
        var deployId = DeployId();
        var config = new SiteConfig { Domain = domain, DocumentRoot = docRoot };
        var registry = RegistryWith(domain, config);
        var snapshotter = MakeSnapshotter(registry.Object);

        var result = await snapshotter.CreateAsync(domain, deployId, CancellationToken.None);
        _tempFiles.Add(result.Path);

        Assert.True(File.Exists(result.Path));
        Assert.True(result.SizeBytes > 0);
    }

    [Fact]
    public async Task RowsStillInTheWriteAheadLog_AreInTheSnapshot()
    {
        var siteRoot = MakeTempDir("wal");
        var docRoot = Path.Combine(siteRoot, "www");
        Directory.CreateDirectory(docRoot);
        var live = Path.Combine(siteRoot, "app.sqlite");
        CreateSqlite(live, mode: "WAL");
        using var open = new SqliteConnection($"Data Source={live};Pooling=False");
        open.Open();
        open.Execute("PRAGMA wal_autocheckpoint=0; INSERT INTO t VALUES ('in the log');");
        Assert.True(new FileInfo(live + "-wal").Length > 0);

        var registry = RegistryWith("wal.loc", new SiteConfig { Domain = "wal.loc", DocumentRoot = docRoot });
        var result = await MakeSnapshotter(registry.Object).CreateAsync("wal.loc", DeployId(), CancellationToken.None);
        _tempFiles.Add(result.Path);

        var unpacked = Path.Combine(siteRoot, "unpacked.sqlite");
        await using (var gz = new GZipStream(File.OpenRead(result.Path), CompressionMode.Decompress))
        await using (var fs = File.Create(unpacked))
            await gz.CopyToAsync(fs);
        using var copy = new SqliteConnection($"Data Source={unpacked};Pooling=False");
        Assert.Equal(["first", "in the log"], copy.Query<string>("SELECT v FROM t ORDER BY rowid"));
        Assert.False(File.Exists(result.Path + ".tmp"));
    }

    // --- Nothing to dump → an error and no file ---

    [Fact]
    public async Task NoDatabase_Throws_AndWritesNothing()
    {
        var siteRoot = MakeTempDir("nodb");
        var docRoot = Path.Combine(siteRoot, "www");
        Directory.CreateDirectory(docRoot);
        var deployId = DeployId();
        var registry = RegistryWith("nodb.loc", new SiteConfig { Domain = "nodb.loc", DocumentRoot = docRoot });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            MakeSnapshotter(registry.Object).CreateAsync("nodb.loc", deployId, CancellationToken.None));

        Assert.Contains("nodb.loc", ex.Message);
        Assert.False(File.Exists(Path.Combine(WdcPaths.BackupsRoot, "pre-deploy", $"{deployId}.sql.gz")));
    }

    [Fact]
    public async Task DamagedSqliteFile_Throws_AndLeavesNoFile()
    {
        var siteRoot = MakeTempDir("damaged");
        var docRoot = Path.Combine(siteRoot, "www");
        Directory.CreateDirectory(docRoot);
        File.WriteAllText(Path.Combine(siteRoot, "app.sqlite"), "this is no database, only text that is long enough to have a header");
        var deployId = DeployId();
        var registry = RegistryWith("damaged.loc", new SiteConfig { Domain = "damaged.loc", DocumentRoot = docRoot });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            MakeSnapshotter(registry.Object).CreateAsync("damaged.loc", deployId, CancellationToken.None));

        Assert.Empty(Directory.GetFiles(Path.Combine(WdcPaths.BackupsRoot, "pre-deploy"), $"{deployId}*"));
    }

    [Fact]
    public void ServerCredentialsWinOverAStraySqliteFile()
    {
        var root = MakeTempDir("both");
        CreateSqlite(Path.Combine(root, "cache.db"));
        File.WriteAllText(Path.Combine(root, ".env"), "DB_CONNECTION=mysql\nDB_DATABASE=shop\n");

        var found = SnapshotDatabase.LocateIn(root, null);

        Assert.Equal("shop", found!.Server!.Database);
        Assert.Null(found.SqlitePath);
    }

    [Fact]
    public async Task SqliteResult_DurationIsPositive()
    {
        var siteRoot = MakeTempDir("duration");
        var docRoot = Path.Combine(siteRoot, "www");
        Directory.CreateDirectory(docRoot);
        var dataDir = Path.Combine(siteRoot, "data");
        Directory.CreateDirectory(dataDir);
        CreateSqlite(Path.Combine(dataDir, "db.sqlite"));

        var domain = "duration.loc";
        var deployId = DeployId();
        var config = new SiteConfig { Domain = domain, DocumentRoot = docRoot };
        var registry = RegistryWith(domain, config);
        var snapshotter = MakeSnapshotter(registry.Object);

        var result = await snapshotter.CreateAsync(domain, deployId, CancellationToken.None);
        _tempFiles.Add(result.Path);

        Assert.True(result.Duration >= TimeSpan.Zero);
    }
}
