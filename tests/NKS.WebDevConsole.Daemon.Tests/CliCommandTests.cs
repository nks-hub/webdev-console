using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace NKS.WebDevConsole.Daemon.Tests;

/// <summary>Runs the built <c>wdc</c> executable against a fake daemon and checks what it sends.</summary>
public sealed class CliCommandTests : IAsyncLifetime
{
    private const string Site = """
        {"domain":"shop.loc","documentRoot":"/srv/shop","phpVersion":"8.1","sslEnabled":true,"httpPort":8080,"httpsPort":8443,
         "aliases":["www.shop.loc"],"environment":{"APP_ENV":"dev"},"enabled":false,"bindAddress":"127.0.0.1",
         "phpSettings":{"memoryLimit":"512M"},"cloudflare":{"enabled":true,"subdomain":"shop"},"nodeUpstreamPort":0}
        """;

    private readonly string _dir = Directory.CreateTempSubdirectory("wdc-cli-test-").FullName;
    private readonly List<(string Route, JsonElement Body)> _requests = [];
    private readonly List<(string FileName, string Content)> _uploads = [];
    private WebApplication _app = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.MapGet("/api/sites", () => Results.Text($"[{Site}]", "application/json"));
        _app.MapGet("/api/sites/{domain}", () => Results.Text(Site, "application/json"));
        _app.MapPut("/api/sites/{domain}", async (string domain, HttpRequest r) => await Record($"PUT {domain}", r));
        _app.MapPut("/api/settings", async (HttpRequest r) => await Record("PUT settings", r));
        _app.MapPost("/api/sites", async (HttpRequest r) =>
        {
            var answer = await Record("POST sites", r);
            return _requests[^1].Body.GetProperty("domain").GetString() == "bad.loc"
                ? Results.BadRequest(new { error = "domain refused" })
                : answer;
        });
        _app.MapPost("/api/restore", async (HttpRequest r) =>
        {
            if (!r.HasFormContentType) await Record("POST restore", r);
            else
            {
                var file = (await r.ReadFormAsync()).Files.Single();
                using var reader = new StreamReader(file.OpenReadStream());
                _uploads.Add((file.FileName, await reader.ReadToEndAsync()));
            }
            return Results.Ok(new { restored = 3, safetyBackup = "before.zip" });
        });
        _app.MapGet("/api/sites/{d}/docker-compose", () => Results.Ok(new { hasCompose = false }));
        _app.MapGet("/healthz", () => Results.Ok(new { service = _service }));
        _app.MapGet("/api/php/versions", () => Results.Ok(new[]
        {
            new { version = "8.4.2", isActive = false, path = LongPath },
            new { version = "8.3.9", isActive = true, path = LongPath },
        }));
        _app.MapGet("/api/settings", () => Results.Text("{\"sync.deviceId\":\"device-1\"}", "application/json"));
        _app.MapPost("/api/sync/pull", () => Results.Text("{\"payload\":{\"sites\":[]}}", "application/json"));
        _app.MapPost("/api/databases", () => Results.Json(new { error = "Database name is reserved" }, statusCode: 400));
        _app.MapGet("/api/binaries/installed", () => Results.Text(
            """[{"app":"php","version":"8.3.9"},{"app":"php","version":"8.4.2"},{"app":"redis","version":"7.2.0"}]""", "application/json"));
        _app.MapGet("/api/binaries/catalog", (bool? currentPlatform) => currentPlatform == true ? Results.Text(
            """[{"app":"php","version":"8.3.9"},{"app":"php","version":"8.4.10"},{"app":"redis","version":"7.2.0"}]""", "application/json")
            : Results.BadRequest());
        _app.MapGet("/api/cloudflare/zones/{id}/dns", () => Results.Text(
            """{"success":true,"result":[{"type":"CNAME","name":"shop.example.com","content":"x.cfargotunnel.com","proxied":true}]}""", "application/json"));
        _app.MapPost("/api/backup", () =>
        {
            var created = Path.Combine(_dir, "created.zip");
            File.WriteAllText(created, "new-backup");
            return Results.Ok(new { path = created, files = 1, size = 10 });
        });
        await _app.StartAsync();
        var portFile = Path.Combine(_dir, "nks-wdc-daemon.port");
        File.WriteAllLines(portFile, [new Uri(_app.Urls.First()).Port.ToString(), "token"]);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(portFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        Directory.Delete(_dir, recursive: true);
    }

    private async Task<IResult> Record(string route, HttpRequest request)
    {
        _requests.Add((route, await request.ReadFromJsonAsync<JsonElement>()));
        return Results.Ok(new { ok = true });
    }

    private async Task<(int Exit, string Output)> Wdc(params string[] args)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir!.FullName, "WebDevConsole.sln"))) dir = dir.Parent;
        var configuration = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}") ? "Release" : "Debug";
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(Path.Combine(dir.FullName, "src", "daemon", "NKS.WebDevConsole.Cli", "bin", configuration, "net9.0", "wdc.dll"));
        foreach (var arg in args) start.ArgumentList.Add(arg);
        // The client reads the port file from the temp folder; the data root must not be the real one.
        foreach (var name in new[] { "TMP", "TEMP", "TMPDIR" }) start.Environment[name] = _dir;
        start.Environment["WDC_DATA_DIR"] = Path.Combine(_dir, "wdc");
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
        return (process.ExitCode, await output + await error);
    }

    private const string LongPath = "C:/Program Files/A folder with spaces/and a long name/so that the line is wider than eighty columns/php.exe";
    private string _service = "nks-wdc-daemon";

    [Fact]
    public async Task Json_IsNotWrappedAndNotEncodedTwice()
    {
        var (exit, versions) = await Wdc("php", "versions", "--json");
        var (_, snapshot) = await Wdc("sync", "pull", "--json");

        Assert.Equal(0, exit);
        Assert.Equal(LongPath, JsonDocument.Parse(versions).RootElement[0].GetProperty("path").GetString());
        Assert.Equal(JsonValueKind.Object, JsonDocument.Parse(snapshot).RootElement.GetProperty("payload").ValueKind);
    }

    [Fact]
    public async Task NewSites_UseTheDefaultPhp_AndAnUnknownTemplateIsRefused()
    {
        await Wdc("new", "a.loc", "--docroot", _dir);
        await Wdc("sites", "create", "--domain", "b.loc", "--docroot", _dir, "--template", "Laravel");
        await Wdc("sites", "create", "--domain", "c.loc", "--docroot", _dir, "--template", "Node");
        var (exit, output) = await Wdc("sites", "create", "--domain", "d.loc", "--docroot", _dir, "--template", "rails");

        Assert.Equal(["8.3", "8.3", "none"], _requests.Select(r => r.Body.GetProperty("phpVersion").GetString()));
        Assert.Equal(3000, _requests[2].Body.GetProperty("nodeUpstreamPort").GetInt32());
        Assert.Equal(1, exit);
        Assert.Contains("rails", output);
    }

    [Fact]
    public async Task StatusQuiet_AsksTheDaemonBehindThePortFile()
    {
        Assert.Equal(0, (await Wdc("status", "-q")).Exit);
        _service = "something-else";
        Assert.Equal(1, (await Wdc("status", "-q")).Exit);
    }

    [Fact]
    public async Task ARefusal_ShowsTheReasonOfTheDaemon()
    {
        var (exit, output) = await Wdc("databases", "create", "mysql");

        Assert.Equal(1, exit);
        Assert.Contains("Database name is reserved", output);
        Assert.Equal(2, (await Wdc("compose", "check", "shop.loc")).Exit);
    }

    [Theory]
    [InlineData("powershell")]
    [InlineData("zsh")]
    public async Task Completion_PrintsWholeLines(string shell)
    {
        var (exit, output) = shell == "powershell" ? await Wdc("completion") : await Wdc("completion", shell);

        Assert.True(exit == 0, output);
        Assert.Contains(shell == "powershell" ? "Register-ArgumentCompleter" : "bashcompinit", output);
        if (shell == "zsh") Assert.Contains(output.Split('\n'), l => l.Contains("new open") && l.Contains("activity"));
    }

    [Fact]
    public async Task SitesUpdate_KeepsEverythingItWasNotAskedToChange()
    {
        var (exit, output) = await Wdc("sites", "update", "shop.loc", "--php", "8.3");

        Assert.True(exit == 0, output);
        var (route, sent) = Assert.Single(_requests);
        Assert.Equal("PUT shop.loc", route);
        using var original = JsonDocument.Parse(Site);
        foreach (var field in original.RootElement.EnumerateObject())
            Assert.Equal(field.Name == "phpVersion" ? "\"8.3\"" : field.Value.GetRawText(), sent.GetProperty(field.Name).GetRawText());
    }

    [Fact]
    public async Task BinariesOutdated_ComparesTheNewestInstalledWithTheNewestAvailable()
    {
        var (exit, output) = await Wdc("binaries", "outdated");

        Assert.True(exit == 0, output);
        Assert.Equal("php\t8.4.2\t8.4.10", output.Trim());
    }

    [Fact]
    public async Task CloudflareDns_ListsTheRecordsOfTheAnswer()
    {
        var (exit, output) = await Wdc("cloudflare", "dns", "zone-1");

        Assert.True(exit == 0, output);
        Assert.Equal("CNAME\tshop.example.com\tx.cfargotunnel.com\tproxied", output.Trim());
    }

    [Fact]
    public async Task Backup_ReplacesTheFileFromThePreviousRun()
    {
        var target = Path.Combine(_dir, "daily.zip");
        File.WriteAllText(target, "old-backup");

        var (exit, output) = await Wdc("backup", "--out", target);

        Assert.True(exit == 0, output);
        Assert.Equal("new-backup", File.ReadAllText(target));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public async Task CatalogUrl_RefusesPlainHttpToAnotherComputer()
    {
        var (exit, output) = await Wdc("binaries", "catalog-url", "http://catalog.example.com");

        Assert.Equal(1, exit);
        Assert.Contains("https://", output);
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task Restore_UploadsAnArchiveFromOutsideTheBackupFolder()
    {
        var archive = Path.Combine(_dir, "moved.zip");
        File.WriteAllText(archive, "zip-bytes");

        var (exit, output) = await Wdc("restore", "--from", archive, "--yes");

        Assert.True(exit == 0, output);
        Assert.Equal(("moved.zip", "zip-bytes"), Assert.Single(_uploads));
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task Restore_NamesAnArchiveInTheBackupFolder()
    {
        var backups = Directory.CreateDirectory(Path.Combine(_dir, "wdc", "backups")).FullName;
        var archive = Path.Combine(backups, "own.zip");
        File.WriteAllText(archive, "zip-bytes");

        var (exit, output) = await Wdc("restore", "--from", archive, "--yes");

        Assert.True(exit == 0, output);
        Assert.Equal(archive, Assert.Single(_requests).Body.GetProperty("path").GetString());
        Assert.Empty(_uploads);
    }

    [Fact]
    public async Task SyncImport_CreatesNewSites_MergesKnownOnes_AndReportsFailures()
    {
        var file = Path.Combine(_dir, "export.json");
        File.WriteAllText(file, """
            {"settings":{},"sites":[
              {"domain":"new.loc","phpVersion":"8.4"},
              {"domain":"shop.loc","phpVersion":"8.4","documentRoot":"/other/pc"},
              {"domain":"bad.loc"}]}
            """);

        var (exit, output) = await Wdc("sync", "import", file);

        Assert.Equal(1, exit);
        Assert.Contains("domain refused", output);
        Assert.Contains("1 new sites, 1 updated sites", output);
        var created = _requests.Single(r => r.Route == "POST sites" && r.Body.GetProperty("domain").GetString() == "new.loc").Body;
        Assert.EndsWith("new.loc", created.GetProperty("documentRoot").GetString());
        var merged = _requests.Single(r => r.Route == "PUT shop.loc").Body;
        Assert.Equal("8.4", merged.GetProperty("phpVersion").GetString());
        Assert.Equal("/srv/shop", merged.GetProperty("documentRoot").GetString());
        Assert.Equal(8080, merged.GetProperty("httpPort").GetInt32());
        Assert.Equal("512M", merged.GetProperty("phpSettings").GetProperty("memoryLimit").GetString());
    }
}
