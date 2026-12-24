using NKS.WebDevConsole.Daemon.Config;
using NKS.WebDevConsole.Daemon.Services;

namespace NKS.WebDevConsole.Daemon.Tests;

public sealed class ServiceConfigManagerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ServiceConfigManager _manager;

    public ServiceConfigManagerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nks-service-config-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _manager = new ServiceConfigManager(new AtomicWriter(), _tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, true);
    }

    [Fact]
    public async Task SaveAsync_WritesManagedApacheConfig_AndArchivesHistory()
    {
        var path = Path.Combine(_tempDir, "binaries", "apache", "2.4.63", "conf", "httpd.conf");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "ServerName old.loc");

        await _manager.SaveAsync("apache", path, "ServerName new.loc");

        Assert.Equal("ServerName new.loc", await File.ReadAllTextAsync(path));
        var historyDir = Path.Combine(Path.GetDirectoryName(path)!, "history");
        Assert.Single(Directory.GetFiles(historyDir, "httpd.conf.*"));
    }

    [Fact]
    public async Task SaveAsync_RejectsPathOutsideManagedRoots()
    {
        var roguePath = Path.Combine(_tempDir, "..", "..", "rogue.conf");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _manager.SaveAsync("apache", roguePath, "ServerName nope"));

        Assert.Contains("not a managed apache config file", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetFilesAsync_ReturnsManagedPhpIniFiles()
    {
        var php82 = Path.Combine(_tempDir, "binaries", "php", "8.2.18", "php.ini");
        var php83 = Path.Combine(_tempDir, "binaries", "php", "8.3.6", "php.ini");
        Directory.CreateDirectory(Path.GetDirectoryName(php82)!);
        Directory.CreateDirectory(Path.GetDirectoryName(php83)!);
        await File.WriteAllTextAsync(php82, "memory_limit=256M");
        await File.WriteAllTextAsync(php83, "memory_limit=512M");

        var files = await _manager.GetFilesAsync("php");

        Assert.Equal(2, files.Count);
        Assert.Contains(files, f => f.Name.Contains("8.3.6", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(files, f => f.Name.Contains("8.2.18", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SaveAsync_AcceptsHttpdAlias_ForApache()
    {
        var path = Path.Combine(_tempDir, "binaries", "apache", "2.4.63", "conf", "httpd.conf");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "ServerName old.loc");

        await _manager.SaveAsync("httpd", path, "ServerName alias.loc");

        Assert.Equal("ServerName alias.loc", await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData("php", "binaries/php/8.3.6/bin/php.ini")]
    [InlineData("php", "data/php/8.3/php.ini")]
    [InlineData("php", "data/php/8.3/php-cli.ini")]
    [InlineData("mariadb", "data/mariadb/my.ini")]
    [InlineData("caddy", "caddy/Caddyfile")]
    public async Task EveryOfferedFile_CanBeSaved(string service, string relativePath)
    {
        Directory.CreateDirectory(Path.Combine(_tempDir, "binaries", service));
        var path = Path.GetFullPath(Path.Combine(_tempDir, relativePath));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "old");

        var file = Assert.Single(await _manager.GetFilesAsync(service));
        await _manager.SaveAsync(service, file.Path, "new");

        Assert.Equal(path, file.Path);
        Assert.Equal("new", await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData("mysql")]
    [InlineData("mariadb")]
    public async Task SaveAsync_KeepsHistoryOutOfTheDatabaseFolder(string engine)
    {
        var data = Path.Combine(_tempDir, "data", engine);
        Directory.CreateDirectory(data);
        var path = Path.Combine(data, "my.ini");
        await File.WriteAllTextAsync(path, "[mysqld]");

        await _manager.SaveAsync(engine, path, "[mysqld]\nport=3307");

        Assert.Empty(Directory.GetDirectories(data));
        Assert.Single(Directory.GetFiles(Path.Combine(_tempDir, "data", "config-history", engine), "my.ini.*"));
    }

    [Fact]
    public void MoveHistoryOutOfDatabases_TakesConfigCopies_AndLeavesARealDatabaseAlone()
    {
        var ours = Path.Combine(_tempDir, "data", "mysql", "history");
        var real = Path.Combine(_tempDir, "data", "mariadb", "history");
        Directory.CreateDirectory(ours);
        Directory.CreateDirectory(real);
        File.WriteAllText(Path.Combine(ours, "my.ini.20260101_000000_000"), "a");
        File.WriteAllText(Path.Combine(real, "my.cnf.20260101_000000_000"), "b");
        File.WriteAllText(Path.Combine(real, "orders.ibd"), "rows");

        _manager.MoveHistoryOutOfDatabases();

        Assert.False(Directory.Exists(ours));
        Assert.Equal(["orders.ibd"], Directory.GetFiles(real).Select(Path.GetFileName));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(_tempDir, "data", "config-history"), "my.*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task GetFilesAsync_OffersTheHighestVersion_AndMarksAFileRedisNeverReads()
    {
        foreach (var version in new[] { "7.9.0", "7.10.0" })
        {
            var dir = Path.Combine(_tempDir, "binaries", "redis", version);
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(Path.Combine(dir, "redis.conf"), "");
        }

        var file = Assert.Single(await _manager.GetFilesAsync("redis"));

        Assert.Contains("7.10.0", file.Path);
        Assert.False(file.UsedByService);
    }
}
