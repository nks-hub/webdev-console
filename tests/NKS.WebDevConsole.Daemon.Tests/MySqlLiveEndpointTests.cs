using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Core.Services;
using NKS.WebDevConsole.Daemon.Binaries;
using NKS.WebDevConsole.Daemon.Data;
using NKS.WebDevConsole.Daemon.Config;
using NKS.WebDevConsole.Daemon.Plugin;
using NKS.WebDevConsole.Daemon.Services;

namespace NKS.WebDevConsole.Daemon.Tests;

/// <summary>
/// Runs only when WDC_TEST_MYSQL is "1" and WDC_DATA_DIR points at a scratch
/// data root with a server under binaries/mysql: the tests start their own
/// mysqld there and must never touch the real installation.
/// </summary>
public sealed class MySqlLiveFactAttribute : FactAttribute
{
    public MySqlLiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("WDC_TEST_MYSQL") != "1"
            || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WDC_DATA_DIR")))
            Skip = "Set WDC_TEST_MYSQL=1 and WDC_DATA_DIR to a scratch data root to run against a real server.";
    }
}

public sealed class MySqlLiveEndpointTests : IAsyncLifetime
{
    private const string GuiToken = "gui-token";
    private const string McpToken = "mcp-token";

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "wdc-mysql-live-" + Guid.NewGuid().ToString("N")[..8]);
    private Process? _server;
    private WebApplication? _app;
    private HttpClient _client = null!;
    private string _bin = "";
    private int _port;

    public async Task InitializeAsync()
    {
        if (new MySqlLiveFactAttribute().Skip is not null) return;

        Directory.CreateDirectory(_temp);
        var bm = new BinaryManager(null!, null!, NullLogger<BinaryManager>.Instance);
        _bin = Path.GetDirectoryName(bm.ListInstalled("mysql")[0].Executable)!;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            _port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        var data = Path.Combine(_temp, "data");
        var mariaInstaller = Path.Combine(_bin, "mysql_install_db.exe");
        if (File.Exists(mariaInstaller)) await Run(mariaInstaller, $"--datadir={data}");
        else await Run(Path.Combine(_bin, "mysqld"), "--no-defaults", "--initialize-insecure", $"--datadir={data}");

        var start = new ProcessStartInfo(Path.Combine(_bin, "mysqld")) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "--no-defaults", $"--datadir={data}", $"--port={_port}", "--bind-address=127.0.0.1", "--loose-mysqlx=OFF" })
            start.ArgumentList.Add(a);
        _server = Process.Start(start)!;
        for (var i = 0; ; i++)
        {
            try { using var tcp = new TcpClient(); await tcp.ConnectAsync(IPAddress.Loopback, _port); break; }
            catch (SocketException) when (i < 120) { await Task.Delay(500); }
        }

        var database = new Database(Path.Combine(_temp, "state.db"));
        Assert.True(new MigrationRunner(NullLogger<MigrationRunner>.Instance).Run(database.ConnectionString));
        var settings = new SettingsStore(database);
        settings.Set("ports", "mysql", _port.ToString());
        settings.Set("mcp", "enabled", "true");
        settings.Set("mcp", "capabilities.database_admin", "true");

        var validator = new Mock<IDeployIntentValidator>();
        validator.Setup(x => x.ValidateAndConsumeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(IntentValidationResult.Allow());

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(database);
        builder.Services.AddSingleton(bm);
        builder.Services.AddSingleton(new PluginLoader(NullLogger<PluginLoader>.Instance));
        builder.Services.AddSingleton<MysqlPortResolver>();
        builder.Services.AddSingleton(validator.Object);
        builder.Services.AddSingleton(new ConfigHistoryRepository(database, NullLogger<ConfigHistoryRepository>.Instance));
        _app = builder.Build();
        _app.UseDaemonAuth(GuiToken, McpToken);
        _app.MapDatabaseEndpoints(new PluginLoader(NullLogger<PluginLoader>.Instance), database,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
    }

    public async Task DisposeAsync()
    {
        if (_app is null) return;
        _client.Dispose();
        await _app.DisposeAsync();
        _server!.Kill(entireProcessTree: true);
        await _server.WaitForExitAsync();
        MySqlRootPassword.Clear();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        MySqlConnector.MySqlConnection.ClearAllPools();
        try { Directory.Delete(_temp, recursive: true); } catch { /* best effort */ }
    }

    private static async Task<string> Run(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        var output = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        Assert.True(p.ExitCode == 0, $"{Path.GetFileName(exe)}: {await err}");
        return output;
    }

    private sealed class StopConfig
    {
        public string? MysqladminPath { get; init; }
        public int Port { get; init; }
    }

    /// <summary>Stops like the MySQL plugin: only waits for the server, then gives up.</summary>
    private sealed class WaitingModule(StopConfig config, Process server) : IServiceModule
    {
        private readonly StopConfig _config = config;
        public StopConfig Config => _config;
        public string ServiceId => "mysql";
        public string DisplayName => "MySQL";
        public Core.Models.ServiceType Type => Core.Models.ServiceType.Database;
        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => server.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
        public Task ReloadAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<Core.Models.ServiceStatus> GetStatusAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Core.Models.ValidationResult> ValidateConfigAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> GetLogsAsync(int lines, CancellationToken ct) => throw new NotSupportedException();
    }

    [MySqlLiveFact]
    public async Task A_server_with_a_root_password_is_asked_to_shut_down_and_ends_by_itself()
    {
        await Sql("ALTER USER 'root'@'localhost' IDENTIFIED BY 'stop-me'");
        MySqlRootPassword.SetPlaintext("stop-me");
        var exe = OperatingSystem.IsWindows() ? "mysqladmin.exe" : "mysqladmin";
        var module = new WaitingModule(new StopConfig { MysqladminPath = Path.Combine(_bin, exe), Port = _port }, _server!);

        await module.StopCleanlyAsync(CancellationToken.None);

        Assert.True(_server!.HasExited);
        Assert.Equal(0, _server.ExitCode);
    }

    private Task<string> Sql(string sql, string password = "") => password.Length == 0
        ? Run(Path.Combine(_bin, "mysql"), "--no-defaults", "-h", "127.0.0.1", "-P", _port.ToString(), "-u", "root", "-N", "-B", "-r", "-e", sql)
        : Run(Path.Combine(_bin, "mysql"), "--no-defaults", "-h", "127.0.0.1", "-P", _port.ToString(), "-u", "root", $"-p{password}", "-N", "-B", "-r", "-e", sql);

    private async Task<(HttpStatusCode Status, JsonElement Body)> Post(string path, object body, string token = GuiToken, string? intent = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = body as HttpContent ?? JsonContent.Create(body) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (intent is not null) req.Headers.Add("X-Intent-Token", intent);
        using var res = await _client.SendAsync(req);
        return (res.StatusCode, JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.Clone());
    }

    [MySqlLiveFact]
    public async Task Export_and_import_keep_binary_values_routines_and_events()
    {
        await Sql("""
            CREATE DATABASE src; CREATE DATABASE dst;
            CREATE TABLE src.t (id BINARY(4), name VARCHAR(50)) CHARACTER SET utf8mb4;
            INSERT INTO src.t VALUES (X'8950FF00', 'Žluťoučký');
            CREATE PROCEDURE src.p() SELECT 1;
            CREATE EVENT src.e ON SCHEDULE EVERY 1 YEAR DO SELECT 1;
            """);
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/databases/src/export");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", GuiToken);
        using var res = await _client.SendAsync(req);
        var dump = await res.Content.ReadAsByteArrayAsync();
        Assert.True(res.IsSuccessStatusCode, Encoding.UTF8.GetString(dump));

        var (status, body) = await Post("/api/databases/dst/import", new ByteArrayContent(dump));
        Assert.True(status == HttpStatusCode.OK, body.ToString());

        Assert.Equal("8950FF00", (await Sql("SELECT HEX(id) FROM dst.t")).Trim());
        Assert.Equal(await Sql("SELECT HEX(name) FROM src.t"), await Sql("SELECT HEX(name) FROM dst.t"));
        Assert.Equal("p", (await Sql("SELECT ROUTINE_NAME FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA='dst'")).Trim());
        Assert.Equal("e", (await Sql("SELECT EVENT_NAME FROM information_schema.EVENTS WHERE EVENT_SCHEMA='dst'")).Trim());
    }

    [MySqlLiveFact]
    public async Task A_database_with_a_hyphen_can_be_browsed_exported_imported_from_gzip_and_dropped()
    {
        await Sql("""
            SET sql_mode='';
            CREATE DATABASE `my-shop`; CREATE DATABASE dst;
            CREATE TABLE `my-shop`.t (id BIGINT UNSIGNED, d DATETIME, part DATE);
            INSERT INTO `my-shop`.t VALUES (9007199254740993, '0000-00-00 00:00:00', '2020-00-00'), (7, '2026-01-02 03:04:05', '2026-01-02');
            """);
        var (status, body) = await Post("/api/databases/v2/my-shop/query", new { sql = "SELECT * FROM t; SELECT id FROM t", maxRows = "1" });
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        var set = body.GetProperty("results")[0];
        Assert.True(set.GetProperty("truncated").GetBoolean());
        Assert.Equal(["9007199254740993", "0000-00-00T00:00:00", "2020-00-00T00:00:00"],
            set.GetProperty("rows")[0].EnumerateArray().Select(v => v.GetString()));
        Assert.Equal(1, body.GetProperty("results")[1].GetProperty("rows").GetArrayLength());

        using var export = new HttpRequestMessage(HttpMethod.Get, "/api/databases/my-shop/export");
        export.Headers.Authorization = new AuthenticationHeaderValue("Bearer", GuiToken);
        using var res = await _client.SendAsync(export);
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        using var packed = new MemoryStream();
        await using (var gzip = new System.IO.Compression.GZipStream(packed, System.IO.Compression.CompressionLevel.Fastest))
            await res.Content.CopyToAsync(gzip);
        (status, body) = await Post("/api/databases/dst/import", new ByteArrayContent(packed.ToArray()));
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        Assert.Equal("2", (await Sql("SELECT COUNT(*) FROM dst.t")).Trim());

        using var drop = new HttpRequestMessage(HttpMethod.Delete, "/api/databases/my-shop");
        drop.Headers.Authorization = new AuthenticationHeaderValue("Bearer", GuiToken);
        using var dropped = await _client.SendAsync(drop);
        Assert.Equal(HttpStatusCode.NoContent, dropped.StatusCode);
        Assert.Equal("", (await Sql("SHOW DATABASES LIKE 'my-shop'")).Trim());
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> Get(string path)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", GuiToken);
        using var res = await _client.SendAsync(req);
        return (res.StatusCode, JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.Clone());
    }

    [MySqlLiveFact]
    public async Task A_table_with_a_space_shows_its_columns_indexes_and_filtered_rows()
    {
        var expressionIndex = !File.Exists(Path.Combine(_bin, "mysql_install_db.exe"));
        await Sql($"""
            CREATE DATABASE shop; CREATE TABLE shop.`order items` (id INT PRIMARY KEY, note VARCHAR(50));
            INSERT INTO shop.`order items` VALUES (1, 'a;b--c'), (2, 'other');
            {(expressionIndex ? "CREATE INDEX upper_note ON shop.`order items` ((UPPER(note)));" : "")}
            """);
        var table = "/api/databases/v2/shop/tables/order%20items";

        var (status, body) = await Get($"{table}/columns");
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        Assert.Equal(2, body.GetProperty("columns").GetArrayLength());

        (status, body) = await Get($"{table}/indexes");
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        var columns = body.GetProperty("indexes").EnumerateArray().Select(i => i.GetProperty("columns")[0].GetString()!).ToList();
        Assert.Contains("id", columns);
        if (expressionIndex) Assert.Contains(columns, c => c.Contains("upper", StringComparison.OrdinalIgnoreCase));

        (status, body) = await Get($"{table}/data?where={Uri.EscapeDataString("note = 'a;b--c'")}");
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        Assert.Equal(1, body.GetProperty("totalRows").GetInt64());

        (status, _) = await Get($"{table}/data?where={Uri.EscapeDataString("id = 1; DROP TABLE x")}");
        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [MySqlLiveFact]
    public async Task Restoring_a_snapshot_names_the_tables_it_does_not_hold()
    {
        await Sql("CREATE DATABASE site_db; CREATE TABLE site_db.t (v INT); INSERT INTO site_db.t VALUES (1)");
        var project = Directory.CreateDirectory(Path.Combine(_temp, "project")).FullName;
        File.WriteAllText(Path.Combine(project, ".env"),
            $"DB_CONNECTION=mysql\nDB_HOST=127.0.0.1\nDB_PORT={_port}\nDB_DATABASE=site_db\nDB_USERNAME=root\n");
        var sites = new Mock<ISiteRegistry>();
        sites.Setup(s => s.GetSite("shop.loc")).Returns(new NKS.WebDevConsole.Core.Models.SiteConfig
        {
            Domain = "shop.loc",
            DocumentRoot = Directory.CreateDirectory(Path.Combine(project, "www")).FullName,
        });
        var id = Guid.NewGuid().ToString("D");
        var snapshot = await new NKS.WebDevConsole.Daemon.Deploy.PreDeploySnapshotter(sites.Object,
            NullLogger<NKS.WebDevConsole.Daemon.Deploy.PreDeploySnapshotter>.Instance).CreateAsync("shop.loc", id, CancellationToken.None);
        try
        {
            await Sql("UPDATE site_db.t SET v = 2; CREATE TABLE site_db.`added by migration` (id INT)");
            var now = DateTimeOffset.UtcNow;
            var runs = new Mock<IDeployRunsRepository>();
            runs.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(new DeployRunRow(
                id, "shop.loc", "production", null, null, null, "completed", true, now, now, 0, null, 1, "gui", "test", now, now, snapshot.Path, 1));

            var result = await new NKS.WebDevConsole.Daemon.Deploy.SnapshotRestorer(sites.Object, runs.Object,
                NullLogger<NKS.WebDevConsole.Daemon.Deploy.SnapshotRestorer>.Instance).RestoreAsync("shop.loc", id, CancellationToken.None);

            Assert.Equal(["added by migration"], result.KeptTables);
            Assert.Equal("1", (await Sql("SELECT v FROM site_db.t")).Trim());
        }
        finally
        {
            NKS.WebDevConsole.Daemon.Deploy.SnapshotFiles.Delete(snapshot.Path);
        }
    }

    [MySqlLiveFact]
    public async Task Export_of_a_missing_database_is_an_error()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/databases/missing/export");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", GuiToken);
        using var res = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [MySqlLiveFact]
    public async Task Creating_an_account_that_exists_is_an_error_and_keeps_its_password()
    {
        var account = new { userName = "app", host = "localhost", password = "first-password" };
        var (status, body) = await Post("/api/plugins/mysql/users", account);
        Assert.True(status == HttpStatusCode.Created, body.ToString());
        var hash = await Sql("SELECT authentication_string FROM mysql.user WHERE User='app'");

        (status, body) = await Post("/api/plugins/mysql/users", account with { password = "second-password" });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("already exists", body.GetProperty("error").GetString());
        Assert.Equal(hash, await Sql("SELECT authentication_string FROM mysql.user WHERE User='app'"));
    }

    [MySqlLiveFact]
    public async Task Client_option_file_signs_in_with_any_password()
    {
        const string password = "a#b\\n\"c d'e";
        await Sql($"""
            CREATE DATABASE site_db; CREATE TABLE site_db.t (v INT); INSERT INTO site_db.t VALUES (1);
            CREATE USER 'app'@'%' IDENTIFIED BY '{password.Replace("\\", "\\\\").Replace("'", "''")}';
            GRANT ALL ON *.* TO 'app'@'%';
            """);
        var file = Path.Combine(_temp, "client.cnf");
        File.WriteAllText(file, MySqlOptionFile.Client("app", password, "127.0.0.1", _port));

        var value = await Run(Path.Combine(_bin, "mysql"), $"--defaults-file={file}", "-N", "-e", "SELECT v FROM site_db.t");

        Assert.Equal("1", value.Trim());
    }

    [MySqlLiveFact]
    public async Task Root_password_change_takes_effect()
    {
        // Left behind by an older WDC version; it must not stay without a password.
        await Sql("CREATE USER 'root'@'%'");
        // The accounts of a fresh server have no password, as WDC stores none.
        var (status, body) = await Post("/api/plugins/mysql/change-password", new { currentPwd = "", newPwd = "new-password-1" });
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        Assert.True(body.GetProperty("verified").GetBoolean());
        Assert.Equal("new-password-1", MySqlRootPassword.TryRead());
        Assert.Equal("1", (await Sql("SELECT 1", "new-password-1")).Trim());
        Assert.Equal("1", (await Sql("SELECT COUNT(*) FROM mysql.user WHERE user='root' AND host='%' AND LENGTH(authentication_string) > 20", "new-password-1")).Trim());

        (status, body) = await Post("/api/plugins/mysql/change-password", new { currentPwd = "new-password-1", newPwd = "second-password" });
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        Assert.Equal("1", (await Sql("SELECT 1", "second-password")).Trim());

        (status, body) = await Post("/api/databases", new { name = "after_change" });
        Assert.True((int)status is >= 200 and < 300, body.ToString());
    }

    [MySqlLiveFact]
    public async Task Grants_replace_the_previous_ones_and_treat_underscores_literally()
    {
        // The wildcard row is what earlier versions wrote.
        await Sql("""
            CREATE DATABASE my_app; CREATE DATABASE other;
            CREATE USER 'app'@'localhost' IDENTIFIED BY 'password1';
            GRANT ALL PRIVILEGES ON `my_app`.* TO 'app'@'localhost' WITH GRANT OPTION;
            GRANT SELECT ON other.* TO 'app'@'localhost';
            """);
        object Set(string database, string privileges) => new { userName = "app", host = "localhost", database, privileges };
        Task<string> Rows() => Sql("SELECT Db, Select_priv, Insert_priv, Drop_priv, Grant_priv FROM mysql.db WHERE User='app' ORDER BY Db");

        var (status, body) = await Post("/api/plugins/mysql/users/grants", Set("my_app", "read"));
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        Assert.Equal(["my\\_app\tY\tN\tN\tN", "other\tY\tN\tN\tN"], (await Rows()).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));

        foreach (var preset in new[] { "readWrite", "admin", "none" })
        {
            (status, body) = await Post("/api/plugins/mysql/users/grants", Set("my_app", preset));
            Assert.True(status == HttpStatusCode.OK, body.ToString());
        }
        Assert.Equal("other\tY\tN\tN\tN", (await Rows()).Trim());

        // Revoking what is not there is not an error.
        (status, body) = await Post("/api/plugins/mysql/users/grants", Set("my_app", "none"));
        Assert.True(status == HttpStatusCode.OK, body.ToString());

        (status, body) = await Post("/api/plugins/mysql/users/grants", Set("mysq_", "read"));
        Assert.Equal("", (await Sql("SELECT Db FROM mysql.db WHERE User='app' AND 'mysql' LIKE Db")).Trim());
    }

    /// <summary>Stores an approved intent and returns its token; a rule approved it when <paramref name="rule"/> is set.</summary>
    private string Approve(string kind, string database, string? subject, string? rule)
    {
        var id = Guid.NewGuid().ToString();
        using var conn = _app!.Services.GetRequiredService<Database>().CreateConnection();
        conn.Execute("INSERT INTO deploy_intents (id, domain, host, kind, nonce, expires_at, hmac_signature, subject, matched_grant_id) " +
                     "VALUES (@id, @database, '*db*', @kind, @id, '2030-01-01', 's', @subject, @rule)", new { id, database, kind, subject, rule });
        return $"{id}.n.s";
    }

    [MySqlLiveFact]
    public async Task Sql_nobody_read_stays_inside_its_database()
    {
        await Sql("CREATE DATABASE shop_dev; CREATE DATABASE shopxdev; CREATE DATABASE live; CREATE TABLE live.t (id INT)");
        Task<(HttpStatusCode Status, JsonElement Body)> Run(string sql, string? rule) =>
            Post("/api/databases/shop_dev/query", new { sql }, McpToken, Approve("database_query", "shop_dev", sql, rule));

        var (status, body) = await Run("CREATE TABLE t (id INT, name VARCHAR(20)); INSERT INTO t VALUES (1, 'a'); CREATE VIEW v AS SELECT id FROM t", "rule");
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        Assert.Equal("1", (await Sql("SELECT id FROM shop_dev.v")).Trim());

        foreach (var sql in new[]
                 {
                     "DROP DATABASE live", "INSERT INTO live.t VALUES (1)", "CREATE TABLE shopxdev.t (id INT)",
                     "CREATE USER 'x'@'localhost'", "SET GLOBAL max_connections = 5", "INSERT INTO t VALUES (1, LOAD_FILE('/etc/hosts')); DROP DATABASE live",
                     "SELECT 1 INTO OUTFILE 'out.txt'",
                 })
        {
            (status, body) = await Run(sql, "rule");
            Assert.True(status == HttpStatusCode.BadRequest, $"{sql}: {body}");
        }
        Assert.Equal("0", (await Sql("SELECT COUNT(*) FROM live.t")).Trim());

        // Between runs nobody can sign in with the account.
        var locked = await Sql($"SELECT Host FROM mysql.db WHERE User = '{ScopedMySqlAccount.NameFor("shop_dev")}'");
        Assert.Equal(2, locked.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        await Assert.ThrowsAsync<MySqlConnector.MySqlException>(() =>
            DbDriverFactory.CreateMySql(_port, "", ScopedMySqlAccount.NameFor("shop_dev")).ExecuteQueryAsync("shop_dev", "SELECT 1", default));

        // The user read this one.
        (status, body) = await Run("INSERT INTO live.t VALUES (1)", rule: null);
        Assert.True(status == HttpStatusCode.OK, body.ToString());

        // Other SQL than the approved one.
        (status, body) = await Post("/api/databases/shop_dev/query", new { sql = "DROP TABLE t" }, McpToken,
            Approve("database_query", "shop_dev", "DELETE FROM t WHERE id = 5", rule: null));
        Assert.Equal((HttpStatusCode.Forbidden, "subject_mismatch"), (status, body.GetProperty("reason").GetString()));
    }

    [MySqlLiveFact]
    public async Task Import_keeps_accents_and_a_dump_from_an_agent_stays_inside_its_database()
    {
        await Sql("CREATE DATABASE shop_dev; CREATE DATABASE live");
        HttpContent Dump(string sql) => new ByteArrayContent(Encoding.UTF8.GetBytes(sql));
        const string table = "CREATE TABLE t (name VARCHAR(50)) CHARACTER SET utf8mb4; INSERT INTO t VALUES ('Žluťoučký 🐴');";

        // No SET NAMES, as in a dump written by hand.
        var (status, body) = await Post("/api/databases/live/import", Dump(table));
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        Assert.Equal(Convert.ToHexString(Encoding.UTF8.GetBytes("Žluťoučký 🐴")), (await Sql("SELECT HEX(name) FROM live.t")).Trim());

        (status, body) = await Post("/api/databases/shop_dev/import", Dump(table), McpToken, Approve("database_import", "shop_dev", null, "rule"));
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        (status, body) = await Post("/api/databases/shop_dev/import", Dump("USE live; DROP TABLE t;"), McpToken, Approve("database_import", "shop_dev", null, null));
        Assert.True(status == HttpStatusCode.BadRequest, body.ToString());
        Assert.Equal("1", (await Sql("SELECT COUNT(*) FROM live.t")).Trim());
    }

    [MySqlLiveFact]
    public async Task Mcp_query_returns_every_value_as_stored()
    {
        await Sql("""
            CREATE DATABASE shop;
            CREATE TABLE shop.o (id INT, total DOUBLE, state TINYINT(1), t TIME, c INT);
            CREATE TABLE shop.c (id INT, name VARCHAR(20));
            INSERT INTO shop.o VALUES (17, 1.234, 2, '-36:00:05', 4); INSERT INTO shop.c VALUES (4, 'Firma');
            """);
        var culture = Thread.CurrentThread.CurrentCulture;
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = new("cs-CZ");
        try
        {
            var (status, body) = await Post("/api/databases/shop/query",
                new { sql = "SELECT o.id, o.total, o.state, o.t, c.id FROM o JOIN c ON c.id = o.c" }, McpToken);
            Assert.True(status == HttpStatusCode.OK, body.ToString());
            Assert.Equal(["id", "total", "state", "t", "id (2)"], body.GetProperty("columns").EnumerateArray().Select(c => c.GetString()));
            var row = body.GetProperty("rows")[0];
            Assert.Equal(["17", "1.234", "2", "-36:00:05", "4"], row.EnumerateObject().Select(p => p.Value.GetString()));
        }
        finally { System.Globalization.CultureInfo.DefaultThreadCurrentCulture = culture; }
    }
}
