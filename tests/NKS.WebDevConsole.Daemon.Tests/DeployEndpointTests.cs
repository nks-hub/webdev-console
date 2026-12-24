using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Core.Models;
using NKS.WebDevConsole.Core.Services;
using NKS.WebDevConsole.Daemon.Config;
using NKS.WebDevConsole.Daemon.Data;
using NKS.WebDevConsole.Daemon.Deploy;
using NKS.WebDevConsole.Daemon.Services;

namespace NKS.WebDevConsole.Daemon.Tests;

/// <summary>
/// Drives the deploy routes over HTTP with the real backend, repositories, migrations and
/// folders on disk. Only the site registry, the SSE channel and the intent check are fakes.
/// </summary>
public abstract class DeployEndpointTestBase : IAsyncLifetime
{
    private protected readonly string _domain = $"shop-{Guid.NewGuid():N}"[..13] + ".loc";
    private protected readonly string _temp = Path.Combine(Path.GetTempPath(), "wdc-deploy-" + Guid.NewGuid().ToString("N")[..8]);
    private protected readonly RecordingBroadcaster _events = new();
    private protected WebApplication _app = null!;
    private HttpClient _client = null!;
    private protected readonly Mock<IDeployIntentValidator> _validator = new();
    private protected string _base = "";
    private protected HttpStatusCode _health = HttpStatusCode.OK;
    private long _lastDeploy;

    private protected string Source => Path.Combine(_temp, "site");
    private protected string Target(string host) => Path.Combine(_temp, "targets", host);
    private protected string Live(string host, string file) => Path.Combine(Target(host), "current", file);
    private protected string Api => $"/api/nks.wdc.deploy/sites/{_domain}";

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(Source, "www"));
        var database = new Database(Path.Combine(_temp, "state.db"));
        Assert.True(new MigrationRunner(NullLogger<MigrationRunner>.Instance).Run(database.ConnectionString));

        var sites = new Mock<ISiteRegistry>();
        sites.Setup(s => s.GetSite(_domain)).Returns(
            new SiteConfig { Domain = _domain, DocumentRoot = Path.Combine(Source, "www") });
        _validator.Setup(x => x.ValidateAndConsumeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(IntentValidationResult.Allow());

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(database);
        builder.Services.AddSingleton(TestSettings.WithMcp(Path.Combine(_temp, "state.db")));
        builder.Services.AddSingleton(sites.Object);
        builder.Services.AddSingleton(_validator.Object);
        builder.Services.AddSingleton<IDeployEventBroadcaster>(_events);
        builder.Services.AddSingleton<IDeployRunsRepository, DeployRunsRepository>();
        builder.Services.AddSingleton<IDeployGroupsRepository, DeployGroupsRepository>();
        builder.Services.AddSingleton<PreDeploySnapshotter>();
        builder.Services.AddSingleton<ISnapshotRestorer, SnapshotRestorer>();
        builder.Services.AddSingleton<LocalDeployBackend>();
        builder.Services.AddSingleton<DeployGroupRunner>();
        _app = builder.Build();
        _app.UseDaemonAuth("gui-token", "mcp-token");
        _app.MapDeployEndpoints(legacyHostHandlersAtBoot: true);
        _app.MapGet("/healthz", () => Results.StatusCode((int)_health));
        await _app.StartAsync();
        _base = _app.Urls.First();
        _client = new HttpClient { BaseAddress = new Uri(_base) };
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "gui-token");
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        SqliteConnection.ClearAllPools();
        // Git keeps its objects read-only and Windows does not delete such files.
        foreach (var file in new DirectoryInfo(_temp).EnumerateFiles("*",
                     new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            if (file.IsReadOnly) file.IsReadOnly = false;
        try { Directory.Delete(_temp, recursive: true); } catch (IOException) { }
    }

    private protected sealed record RunView(string Id, string Phase, string? Error);

    private protected void Write(string file, string content)
    {
        var path = Path.Combine(Source, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private protected Dictionary<string, object> Host(string name, params (string Key, object Value)[] extra)
    {
        var host = new Dictionary<string, object>
        {
            ["name"] = name, ["localSourcePath"] = Source, ["localTargetPath"] = Target(name),
        };
        foreach (var (key, value) in extra) host[key] = value;
        return host;
    }

    private protected void SaveSettings(object[] hosts, object[]? hooks = null, bool snapshot = false,
        object? advanced = null, object? notifications = null) =>
        File.WriteAllText(DeploySiteSettings.PathFor(_domain), JsonSerializer.Serialize(new
        {
            hosts, hooks = hooks ?? [], snapshot = new { enabled = snapshot, retentionDays = 30 },
            advanced = advanced ?? new { }, notifications = notifications ?? new { },
        }));

    private protected async Task<RunView> DeployVersion(string version, bool expectSuccess = true, string host = "production",
        string? branch = null)
    {
        Write("version.txt", version);
        await NextReleaseId();
        var (status, body) = await Post($"{Api}/deploy", new { host, branch });
        Assert.Equal(HttpStatusCode.Accepted, status);
        return await Finished(body.GetProperty("deployId").GetString()!, expectSuccess);
    }

    private protected async Task<RunView> Finished(string id, bool expectSuccess = true)
    {
        for (var i = 0; i < 300; i++)
        {
            var run = await Run(id);
            if (run.Phase is "Done" or "Failed" or "Cancelled")
            {
                // The daemon may have started it in a later second than NextReleaseId saw.
                _lastDeploy = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (expectSuccess) Assert.True(run.Phase == "Done", run.Error);
                return run;
            }
            await Task.Delay(100);
        }
        throw new TimeoutException($"Deploy {id} did not finish");
    }

    private protected async Task<RunView> Run(string id)
    {
        var body = await Get($"{Api}/deploys/{id}");
        return new RunView(id, body.GetProperty("finalPhase").GetString()!, body.GetProperty("error").GetString());
    }

    /// <summary>Release ids have a resolution of one second, so two deploys need different seconds.</summary>
    private async Task NextReleaseId()
    {
        while (DateTimeOffset.UtcNow.ToUnixTimeSeconds() <= _lastDeploy) await Task.Delay(20);
        _lastDeploy = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    private protected async Task<JsonElement> StartGroup(params string[] hosts)
    {
        await NextReleaseId();
        var (status, started) = await Post($"{Api}/groups", new { hosts });
        Assert.Equal(HttpStatusCode.OK, status);
        for (var i = 0; i < 300; i++)
        {
            var group = (await Get($"{Api}/groups")).GetProperty("entries").EnumerateArray()
                .Single(g => g.GetProperty("id").GetString() == started.GetProperty("groupId").GetString());
            if (group.GetProperty("completedAt").ValueKind != JsonValueKind.Null
                && _events.Of("deploy:group-complete").Count > 0) return group;
            await Task.Delay(100);
        }
        throw new TimeoutException("The group did not finish");
    }

    private protected Task<JsonElement> Get(string path) => _client.GetFromJsonAsync<JsonElement>(path);

    private protected async Task<(HttpStatusCode Status, JsonElement Body)> Post(string path, object? body = null)
    {
        using var resp = await _client.PostAsJsonAsync(path, body ?? new { });
        return (resp.StatusCode, await resp.Content.ReadFromJsonAsync<JsonElement>());
    }

    /// <summary>Same as <see cref="Post"/>, as an AI client with an approved intent.</summary>
    private protected async Task<(HttpStatusCode Status, JsonElement Body)> PostAsAgent(string path, object body, string token = "intent.token.sig")
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "mcp-token");
        req.Headers.Add("X-Intent-Token", token);
        using var resp = await _client.SendAsync(req);
        return (resp.StatusCode, await resp.Content.ReadFromJsonAsync<JsonElement>());
    }

    private protected static void Sql(string file, string sql)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using var conn = new SqliteConnection($"Data Source={file};Pooling=False");
        conn.Execute(sql);
    }

    private protected static long Count(string file)
    {
        using var conn = new SqliteConnection($"Data Source={file};Pooling=False");
        return conn.ExecuteScalar<long>("SELECT COUNT(*) FROM orders");
    }

    private protected sealed class RecordingBroadcaster : IDeployEventBroadcaster
    {
        private readonly ConcurrentQueue<(string Type, JsonElement Payload)> _sent = new();

        public Task BroadcastAsync(string eventType, object payload)
        {
            _sent.Enqueue((eventType, JsonSerializer.SerializeToElement(payload)));
            return Task.CompletedTask;
        }

        public List<JsonElement> Of(string type) => _sent.Where(e => e.Type == type).Select(e => e.Payload).ToList();
    }

    /// <summary>Accepts one mail and returns the whole SMTP conversation of the client.</summary>
    private protected sealed class SmtpSink : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public SmtpSink()
        {
            _listener.Start();
            Message = ReceiveAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public Task<string> Message { get; }

        private async Task<string> ReceiveAsync()
        {
            using var client = await _listener.AcceptTcpClientAsync();
            using var reader = new StreamReader(client.GetStream(), Encoding.ASCII);
            await using var writer = new StreamWriter(client.GetStream(), Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
            var log = new StringBuilder();
            await writer.WriteLineAsync("220 sink");
            var inData = false;
            while (await reader.ReadLineAsync() is { } line)
            {
                log.AppendLine(line);
                if (inData)
                {
                    if (line != ".") continue;
                    inData = false;
                    await writer.WriteLineAsync("250 ok");
                    return log.ToString();
                }
                inData = line == "DATA";
                await writer.WriteLineAsync(inData ? "354 go" : "250 ok");
            }
            return log.ToString();
        }

        public void Dispose() => _listener.Stop();
    }
}

/// <summary>A single deploy: files, shared data, health check, hooks, build steps, notifications.</summary>
public sealed class DeployRunEndpointTests : DeployEndpointTestBase
{
    [Fact]
    public async Task Deploy_ThenRollback_SwitchesTheFilesBothWays()
    {
        SaveSettings([Host("production")]);
        await DeployVersion("one");
        var second = await DeployVersion("two");
        Assert.Equal("two", File.ReadAllText(Live("production", "version.txt")));

        var (status, body) = await Post($"{Api}/deploys/{second.Id}/rollback");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("rolled_back", body.GetProperty("status").GetString());
        Assert.Equal("one", File.ReadAllText(Live("production", "version.txt")));
        Assert.Equal("RolledBack", (await Run(second.Id)).Phase);
    }

    [Fact]
    public async Task SharedData_OfTheDeployedApp_IsNotReplacedByTheSourceCopy()
    {
        SaveSettings([Host("production", ("sharedDirs", new[] { "data" }))]);
        Write("data/orders.txt", "seed");
        await DeployVersion("one");
        File.WriteAllText(Live("production", "data/orders.txt"), "live orders");
        Write("data/new-file.txt", "from source");

        await DeployVersion("two");

        Assert.Equal("live orders", File.ReadAllText(Live("production", "data/orders.txt")));
        Assert.False(File.Exists(Live("production", "data/new-file.txt")));
    }

    [Fact]
    public async Task FailedHealthCheck_GoesBackToThePreviousRelease_AndFailsTheRun()
    {
        SaveSettings([Host("production", ("healthCheckUrl", $"{_base}/healthz"), ("soakSeconds", 1))]);
        await DeployVersion("one");

        _health = HttpStatusCode.InternalServerError;
        var run = await DeployVersion("two", expectSuccess: false);

        Assert.Equal("Failed", run.Phase);
        Assert.Contains("HTTP 500", run.Error);
        Assert.Contains("Switched back to release", run.Error);
        Assert.Equal("one", File.ReadAllText(Live("production", "version.txt")));
        Assert.Contains(_events.Of("deploy:complete"), e => !e.GetProperty("success").GetBoolean());
    }

    [Fact]
    public async Task FailedHealthCheck_WithAutoRollbackOff_KeepsTheNewRelease()
    {
        SaveSettings([Host("production", ("healthCheckUrl", $"{_base}/healthz"), ("soakSeconds", 1), ("autoRollback", false))]);
        await DeployVersion("one");

        _health = HttpStatusCode.InternalServerError;
        var run = await DeployVersion("two", expectSuccess: false);

        Assert.Equal("Failed", run.Phase);
        Assert.Contains("Automatic rollback is off", run.Error);
        Assert.Equal("two", File.ReadAllText(Live("production", "version.txt")));
    }

    [Fact]
    public async Task HookWithALotOfOutput_Finishes()
    {
        var print = OperatingSystem.IsWindows()
            ? "for /L %i in (1,1,4000) do @echo line %i of a long build log that fills the pipe"
            : "i=0; while [ $i -lt 4000 ]; do echo line $i of a long build log that fills the pipe; i=$((i+1)); done";
        SaveSettings([Host("production")], hooks: [new { @event = "post_fetch", type = "shell", command = print, timeoutSeconds = 60 }]);

        await DeployVersion("one");

        Assert.True(Assert.Single(_events.Of("deploy:hook")).GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task HookOverItsTimeLimit_IsStoppedAndReported()
    {
        var marker = Path.Combine(_temp, "late.txt");
        var wait = OperatingSystem.IsWindows()
            ? $"ping -n 5 127.0.0.1 >nul & echo late> \"{marker}\""
            : $"sleep 4; echo late > {marker}";
        var (_, body) = await Post($"{Api}/hooks/test", new { type = "shell", command = wait, timeoutSeconds = 1, workingDir = _temp });

        Assert.False(body.GetProperty("ok").GetBoolean());
        Assert.Contains("did not finish within 1 s", body.GetProperty("error").GetString());
        await Task.Delay(TimeSpan.FromSeconds(5));
        Assert.False(File.Exists(marker), "the hook kept running after its time limit");
    }

    [Fact]
    public async Task FailedDeploy_LeavesNoReleaseBehind()
    {
        SaveSettings([Host("production", ("composerInstall", true))]);
        Write("composer.json", "{ this is not json");
        var run = await DeployVersion("one", expectSuccess: false);

        Assert.Equal("Failed", run.Phase);
        Assert.Empty(Directory.GetDirectories(Path.Combine(Target("production"), "releases")));
        Assert.False(Directory.Exists(Path.Combine(Target("production"), "current")));
    }

    [Fact]
    public async Task BuildSteps_ThatDoNotApply_AreReportedAsSkipped()
    {
        SaveSettings([Host("production", ("composerInstall", true), ("runMigrations", true))]);
        await DeployVersion("one");

        var messages = _events.Of("deploy:phase").Select(e => e.GetProperty("message").GetString()).ToList();
        Assert.Contains(messages, m => m!.StartsWith("composer install skipped", StringComparison.Ordinal));
        Assert.Contains(messages, m => m!.StartsWith("Migrations skipped", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SecondDeployToTheSameTarget_WaitsAndThenGivesUp()
    {
        SaveSettings([Host("production")], advanced: new { lockTimeoutSeconds = 1 });
        using (await new ReleaseTree(Target("production")).LockAsync(TimeSpan.Zero, default))
        {
            var run = await DeployVersion("one", expectSuccess: false);
            Assert.Contains("Another deploy or rollback is still running", run.Error);
        }
        await DeployVersion("one");
    }

    [Fact]
    public async Task FailedDeploy_IsMailedToTheRecipients()
    {
        using var smtp = new SmtpSink();
        SaveSettings([Host("production", ("localSourcePath", Path.Combine(_temp, "missing")))],
            notifications: new
            {
                emailRecipients = new[] { "dev@example.com" }, notifyOn = new[] { "failure" },
                smtpHost = "127.0.0.1", smtpPort = smtp.Port,
            });
        await DeployVersion("one", expectSuccess: false);

        var mail = await smtp.Message.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("RCPT TO:<dev@example.com>", mail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("deploy FAILED on production", mail);
    }
}

/// <summary>Deploys of a git branch, and what the daemon says about the repository before one.</summary>
public sealed class DeployGitEndpointTests : DeployEndpointTestBase
{
    private string Git(params string[] arguments)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git", ["-c", "user.name=Test", "-c", "user.email=test@example.com", .. arguments])
        {
            WorkingDirectory = Source, RedirectStandardOutput = true, UseShellExecute = false,
        };
        using var git = System.Diagnostics.Process.Start(psi)!;
        var output = git.StandardOutput.ReadToEnd().Trim();
        git.WaitForExit();
        Assert.Equal(0, git.ExitCode);
        return output;
    }

    /// <summary>main holds version "main", release holds "release"; main is checked out.</summary>
    private void CreateRepository(string file = "version.txt")
    {
        Git("init", "--quiet", "--initial-branch=main");
        Commit("release", file, "initial");
        Git("branch", "release");
        Commit("main", file, "second");
    }

    private void Commit(string content, string file, string message)
    {
        Write(file, content);
        Git("add", "-A");
        Git("commit", "--quiet", "-m", message);
    }

    [Fact]
    public async Task Branch_IsDeployedAsCommitted_AndTheSourceStaysUntouched()
    {
        SaveSettings([Host("production")]);
        CreateRepository();

        var run = await DeployVersion("not committed", branch: "release");

        Assert.Equal("release", File.ReadAllText(Live("production", "version.txt")));
        Assert.Equal("not committed", File.ReadAllText(Path.Combine(Source, "version.txt")));
        Assert.Equal("main", Git("symbolic-ref", "--short", "HEAD"));
        Assert.Equal("M version.txt", Git("status", "--porcelain"));
        var entry = (await Get($"{Api}/history")).GetProperty("entries").EnumerateArray().Single(e => e.GetProperty("deployId").GetString() == run.Id);
        Assert.Equal("release", entry.GetProperty("branch").GetString());
        Assert.Equal(Git("rev-parse", "release"), entry.GetProperty("commitSha").GetString());
    }

    [Fact]
    public async Task HostSetToABranch_DeploysIt_AndWithoutOneTheFolderAsItIs()
    {
        SaveSettings([Host("production", ("branch", "release")), Host("staging", ("branch", "release"), ("deployFromBranch", true))]);
        CreateRepository();

        await DeployVersion("not committed");
        await DeployVersion("not committed", host: "staging");

        Assert.Equal("not committed", File.ReadAllText(Live("production", "version.txt")));
        Assert.Equal("release", File.ReadAllText(Live("staging", "version.txt")));
    }

    [Fact]
    public async Task Group_DeploysTheRequestedBranchEverywhere()
    {
        SaveSettings([Host("production"), Host("staging")]);
        CreateRepository();

        var (status, _) = await Post($"{Api}/groups", new { hosts = new[] { "production", "staging" }, branch = "release" });
        Assert.Equal(HttpStatusCode.OK, status);
        for (var i = 0; i < 300 && _events.Of("deploy:group-complete").Count == 0; i++) await Task.Delay(100);

        foreach (var host in new[] { "production", "staging" })
            Assert.Equal("release", File.ReadAllText(Live(host, "version.txt")));
    }

    [Fact]
    public async Task ProjectInASubfolderOfTheRepository_IsDeployedWithoutTheRest()
    {
        CreateRepository("app/version.txt");
        var host = Host("production");
        host["localSourcePath"] = Path.Combine(Source, "app");
        SaveSettings([host]);

        await DeployVersion("x", branch: "release");

        Assert.Equal("release", File.ReadAllText(Live("production", "version.txt")));
        Assert.False(Directory.Exists(Live("production", "app")));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("--upload-pack=x")]
    public async Task UnknownBranch_IsRefused_BeforeUsingTheApproval(string branch)
    {
        SaveSettings([Host("production")]);
        CreateRepository();

        var (status, body) = await PostAsAgent($"{Api}/deploy", new { host = "production", branch });

        Assert.Equal((HttpStatusCode.BadRequest, "branch_not_found"), (status, body.GetProperty("error").GetString()));
        Assert.Empty(_validator.Invocations);
    }

    [Fact]
    public async Task Branch_OfAFolderWithoutGit_IsRefused()
    {
        SaveSettings([Host("production")]);
        var (status, body) = await Post($"{Api}/deploy", new { host = "production", branch = "main" });
        Assert.Equal((HttpStatusCode.BadRequest, "not_a_git_repository"), (status, body.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task BranchWithoutVendor_DoesNotGoLive()
    {
        SaveSettings([Host("production")]);
        Write(".gitignore", "vendor/");
        CreateRepository();
        Write("vendor/autoload.php", "<?php");
        await DeployVersion("folder");

        var run = await DeployVersion("x", expectSuccess: false, branch: "release");

        Assert.Contains("composer install", run.Error);
        Assert.Equal("folder", File.ReadAllText(Live("production", "version.txt")));
    }

    [Fact]
    public async Task ApprovalOfOneBranch_CannotBeSpentOnAnother()
    {
        SaveSettings([Host("production")]);
        CreateRepository();
        using (var conn = _app.Services.GetRequiredService<Database>().CreateConnection())
            foreach (var (id, subject) in new[] { ("release", "branch:release"), ("plain", null) })
                conn.Execute("INSERT INTO deploy_intents (id, domain, host, kind, nonce, expires_at, hmac_signature, subject) " +
                             "VALUES (@id, @domain, 'production', 'deploy', @id, '2030-01-01', 's', @subject)", new { id, domain = _domain, subject });

        async Task<string> Try(string id, string? branch)
        {
            var (status, body) = await PostAsAgent($"{Api}/deploy",
                new { host = "production", branch, dryRun = true, intentToken = $"{id}.n.s" }, $"{id}.n.s");
            return status == HttpStatusCode.OK ? "ok" : body.GetProperty("reason").GetString()!;
        }

        Assert.Equal("subject_mismatch", await Try("release", "main"));
        Assert.Equal("subject_mismatch", await Try("release", null));
        Assert.Equal("subject_mismatch", await Try("plain", "release"));
        Assert.Equal("ok", await Try("release", "release"));
        Assert.Equal("ok", await Try("plain", null));
    }

    [Fact]
    public async Task RepeatedRequest_WithTheSameKey_StartsOneDeploy()
    {
        SaveSettings([Host("production")]);
        Write("version.txt", "one");
        var request = new { host = "production", idempotencyKey = Guid.NewGuid() };

        var (_, first) = await Post($"{Api}/deploy", request);
        var (status, second) = await Post($"{Api}/deploy", request);

        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Equal(first.GetProperty("deployId").GetString(), second.GetProperty("deployId").GetString());
        await Finished(first.GetProperty("deployId").GetString()!);
        Assert.Equal(1, (await Get($"{Api}/history")).GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Changes_AreCountedFromTheLiveRelease()
    {
        SaveSettings([Host("production")]);
        var path = $"{Api}/hosts/production/changes";
        Assert.Equal("no_git", (await Get(path)).GetProperty("reason").GetString());
        CreateRepository();
        Assert.Equal("nothing_to_compare", (await Get(path)).GetProperty("reason").GetString());

        Git("checkout", "--quiet", "release");
        await DeployVersion("release");
        Git("checkout", "--quiet", "main");
        await DeployVersion("main");
        await Post($"{Api}/rollback-to", new { host = "production", releaseId = ReleaseIds("production")[0] });
        Commit("{}", "composer.lock", "lock");
        Write("new.php", "<?php");

        var changes = await Get(path);

        Assert.True(changes.GetProperty("known").GetBoolean());
        Assert.Equal(["lock", "second"], changes.GetProperty("commits").EnumerateArray().Select(c => c.GetProperty("message").GetString()));
        Assert.Equal((2, 1, 1), (changes.GetProperty("filesAdded").GetInt32(), changes.GetProperty("filesModified").GetInt32(),
            changes.GetProperty("uncommitted").GetInt32()));
        Assert.True(changes.GetProperty("composerLockChanged").GetBoolean());
    }

    private string[] ReleaseIds(string host) =>
        [.. Directory.GetDirectories(Path.Combine(Target(host), "releases")).Select(d => Path.GetFileName(d)!).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task Checks_ReportWhatTheyFound_AndAreNotForAgents()
    {
        SaveSettings([Host("production")]);
        CreateRepository();
        Write("vite.config.js", "");
        Write("www/manifest.json", """{ "name": "App", "icons": [] }""");

        async Task<Dictionary<string, string>> Codes()
        {
            var (status, body) = await Post($"{Api}/hosts/production/checks");
            Assert.Equal(HttpStatusCode.OK, status);
            return body.GetProperty("checks").EnumerateArray().ToDictionary(c => c.GetProperty("name").GetString()!, c => c.GetProperty("code").GetString()!);
        }

        var codes = await Codes();
        Assert.Equal(("git_dirty", "lint_nothing", "console_none", "schema_none", "manifest_missing"),
            (codes["git_status"], codes["php_lint"], codes["di_container"], codes["schema_validate"], codes["manifest_check"]));

        Write("www/build/.vite/manifest.json", """{ "src/main.js": { "file": "assets/main.js" } }""");
        Git("add", "-A");
        Git("commit", "--quiet", "-m", "built");
        codes = await Codes();
        Assert.Equal(("git_clean", "manifest_ok"), (codes["git_status"], codes["manifest_check"]));

        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsAgent($"{Api}/hosts/production/checks", new { })).Status);
    }
}

/// <summary>What an approval given to an AI client covers.</summary>
public sealed class DeployAgentEndpointTests : DeployEndpointTestBase
{
    [Theory]
    [InlineData("localPaths")]
    [InlineData("localOptions")]
    public async Task Deploy_RefusesPathsFromTheRequest_BeforeUsingTheApproval(string field)
    {
        SaveSettings([Host("staging")]);
        var (status, body) = await PostAsAgent($"{Api}/deploy", new Dictionary<string, object>
        {
            ["host"] = "staging", [field] = new { source = Source, target = Target("production"), keepReleases = 1 },
        });

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal("mcp_forbidden", body.GetProperty("error").GetString());
        Assert.Empty(_validator.Invocations);
        Assert.False(Directory.Exists(Target("production")));
    }

    [Fact]
    public async Task Group_NeedsAnApprovalThatNamesEveryHost()
    {
        SaveSettings([Host("staging"), Host("production")]);
        _validator.Setup(x => x.ValidateAndConsumeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(IntentValidationResult.Deny("host_mismatch"));

        var (status, _) = await PostAsAgent($"{Api}/groups", new { hosts = new[] { "staging", "Production" } });

        Assert.Equal(HttpStatusCode.Forbidden, status);
        _validator.Verify(x => x.ValidateAndConsumeAsync("intent.token.sig", "deploy_group", _domain,
            "production, staging", false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("../other")]
    [InlineData("log/../../other")]
    [InlineData(".")]
    public async Task Deploy_RefusesASharedFolderOutsideTheRelease(string shared)
    {
        var other = Path.Combine(Target("production"), "releases", "other");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "keep.txt"), "keep");
        SaveSettings([Host("production", ("sharedDirs", new[] { shared }))]);

        var run = await DeployVersion("1", expectSuccess: false);

        Assert.Equal("Failed", run.Phase);
        Assert.Contains("must lie inside the release", run.Error);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(other, "keep.txt")));
    }
}

/// <summary>Rollbacks of single deploys and deploy groups.</summary>
public sealed class DeployRollbackEndpointTests : DeployEndpointTestBase
{
    [Fact]
    public async Task Rollback_WithoutAPreviousRelease_FailsAndKeepsTheRunCompleted()
    {
        SaveSettings([Host("production")]);
        var first = await DeployVersion("one");

        var (status, body) = await Post($"{Api}/deploys/{first.Id}/rollback");

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("rollback_failed", body.GetProperty("error").GetString());
        Assert.Equal("Done", (await Run(first.Id)).Phase);
        Assert.Equal("one", File.ReadAllText(Live("production", "version.txt")));
    }

    [Fact]
    public async Task Rollback_ApprovedForOneDeploy_CannotBeSpentOnAnother()
    {
        SaveSettings([Host("staging"), Host("production")]);
        foreach (var host in new[] { "staging", "production" }) await DeployVersion("one", host: host);
        var staging = await DeployVersion("two", host: "staging");
        var production = await DeployVersion("two", host: "production");
        void Approve(string id, string? subject)
        {
            using var conn = _app.Services.GetRequiredService<Database>().CreateConnection();
            conn.Execute("INSERT INTO deploy_intents (id, domain, host, kind, nonce, expires_at, hmac_signature, subject) " +
                         "VALUES (@id, @domain, '*', 'rollback', @id, '2030-01-01', 's', @subject)", new { id, domain = _domain, subject });
        }
        Approve("bound", $"deploy:{staging.Id}");
        Approve("unbound", null);

        foreach (var token in new[] { "bound.n.s", "unbound.n.s" })
        {
            var (status, body) = await PostAsAgent($"{Api}/deploys/{production.Id}/rollback", new { }, token);
            Assert.Equal((HttpStatusCode.Forbidden, "subject_mismatch"), (status, body.GetProperty("reason").GetString()));
        }
        Assert.Equal("two", File.ReadAllText(Live("production", "version.txt")));

        Assert.Equal(HttpStatusCode.OK, (await PostAsAgent($"{Api}/deploys/{staging.Id}/rollback", new { }, "bound.n.s")).Status);
        Assert.Equal("one", File.ReadAllText(Live("staging", "version.txt")));
    }

    [Fact]
    public async Task Rollback_OfAnOlderDeploy_IsRefused()
    {
        SaveSettings([Host("production")]);
        var first = await DeployVersion("one");
        await DeployVersion("two");

        var (status, _) = await Post($"{Api}/deploys/{first.Id}/rollback");

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("two", File.ReadAllText(Live("production", "version.txt")));
    }

    [Fact]
    public async Task Rollback_WithoutATargetFolder_IsRefused()
    {
        SaveSettings([Host("production")]);
        var run = await DeployVersion("one");
        SaveSettings([new Dictionary<string, object> { ["name"] = "production" }]);

        var (status, body) = await Post($"{Api}/deploys/{run.Id}/rollback");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("no_local_target_configured", body.GetProperty("error").GetString());
        Assert.Equal("Done", (await Run(run.Id)).Phase);
    }

    [Theory]
    [InlineData("../../outside")]
    [InlineData("..\\..\\outside")]
    [InlineData("..")]
    public async Task RollbackTo_DoesNotLeaveTheReleasesFolder(string releaseId)
    {
        SaveSettings([Host("production")]);
        await DeployVersion("one");
        Directory.CreateDirectory(Path.Combine(_temp, "targets", "outside"));

        var (status, _) = await Post($"{Api}/rollback-to", new { host = "production", releaseId });

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal("one", File.ReadAllText(Live("production", "version.txt")));
    }

    [Fact]
    public async Task Group_AllHostsDeployed_Succeeds_AndCanBeRolledBack()
    {
        SaveSettings([Host("a"), Host("b")]);
        await DeployVersion("one", host: "a");
        await DeployVersion("one", host: "b");
        Write("version.txt", "two");

        var group = await StartGroup("a", "b");
        Assert.Equal("all_succeeded", group.GetProperty("phase").GetString());
        Assert.Equal("two", File.ReadAllText(Live("a", "version.txt")));

        var (status, body) = await Post($"{Api}/groups/{group.GetProperty("id").GetString()}/rollback");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("rolled_back", body.GetProperty("status").GetString());
        Assert.Equal("one", File.ReadAllText(Live("a", "version.txt")));
        Assert.Equal("one", File.ReadAllText(Live("b", "version.txt")));
    }

    [Fact]
    public async Task Group_WhenOneHostFails_TheOthersGoBack()
    {
        SaveSettings([Host("a"), Host("b")]);
        await DeployVersion("one", host: "a");
        SaveSettings([Host("a"), Host("b", ("localSourcePath", Path.Combine(_temp, "missing")))]);
        Write("version.txt", "two");

        var group = await StartGroup("a", "b");

        Assert.Equal("rolled_back", group.GetProperty("phase").GetString());
        Assert.Contains("b: Source path does not exist", group.GetProperty("errorMessage").GetString());
        Assert.Equal("one", File.ReadAllText(Live("a", "version.txt")));
        Assert.False(Assert.Single(_events.Of("deploy:group-complete")).GetProperty("success").GetBoolean());
    }

    [Fact]
    public async Task Group_InSequence_DoesNotTouchHostsAfterAFailure()
    {
        SaveSettings([Host("a", ("localSourcePath", Path.Combine(_temp, "missing"))), Host("b")],
            advanced: new { allowConcurrentHosts = false });
        Write("version.txt", "one");

        var group = await StartGroup("a", "b");

        Assert.Equal("group_failed", group.GetProperty("phase").GetString());
        Assert.False(Directory.Exists(Target("b")));
    }

    [Fact]
    public async Task Group_WithAHostWithoutPaths_IsRefused()
    {
        SaveSettings([Host("a"), new Dictionary<string, object> { ["name"] = "b" }]);

        var (status, body) = await Post($"{Api}/groups", new { hosts = new[] { "a", "b" } });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("b", body.GetProperty("hosts")[0].GetString());
        Assert.False(Directory.Exists(Target("a")));
    }
}

/// <summary>Database snapshots and their restore.</summary>
public sealed class DeploySnapshotEndpointTests : DeployEndpointTestBase
{
    [Fact]
    public async Task SnapshotNow_WithoutADatabase_FailsAndIsNotListed()
    {
        SaveSettings([Host("production")]);

        var (status, body) = await Post($"{Api}/snapshot-now");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
        Assert.Contains("No database found", body.GetProperty("detail").GetString());
        Assert.Equal(0, (await Get($"{Api}/snapshots")).GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task SnapshotNow_ThenRestore_BringsTheRowsBack()
    {
        var db = Path.Combine(Source, "app.sqlite");
        Sql(db, "CREATE TABLE orders (id INTEGER); INSERT INTO orders VALUES (1), (2);");
        SaveSettings([Host("production")]);

        var (status, snapshot) = await Post($"{Api}/snapshot-now");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(File.Exists(snapshot.GetProperty("path").GetString()));
        Sql(db, "DELETE FROM orders;");

        var id = snapshot.GetProperty("snapshotId").GetString();
        (status, var restored) = await Post($"{Api}/snapshots/{id}/restore", new { confirm = true });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(restored.GetProperty("restored").GetBoolean());
        Assert.Equal("sqlite", restored.GetProperty("mode").GetString());
        Assert.Equal(2, Count(db));
    }

    [Fact]
    public async Task SnapshotBeforeDeploy_DumpsTheDatabaseOfTheDeployedCopy()
    {
        SaveSettings([Host("production", ("sharedDirs", new[] { "data" }))], snapshot: true);
        Sql(Path.Combine(Source, "data", "app.sqlite"), "CREATE TABLE orders (id INTEGER);");
        await DeployVersion("one");
        Sql(Live("production", "data/app.sqlite"), "INSERT INTO orders VALUES (1), (2), (3);");
        var second = await DeployVersion("two");
        Sql(Live("production", "data/app.sqlite"), "DELETE FROM orders;");

        var (status, _) = await Post($"{Api}/snapshots/{second.Id}/restore", new { confirm = true });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(3, Count(Live("production", "data/app.sqlite")));
        Assert.Equal(0, Count(Path.Combine(Source, "data", "app.sqlite")));
    }

    [Fact]
    public async Task SnapshotOfTheFirstDeploy_GoesBackToTheSitesOwnDatabase()
    {
        var own = Path.Combine(Source, "data", "app.sqlite");
        SaveSettings([Host("production", ("sharedDirs", new[] { "data" }))], snapshot: true);
        Sql(own, "CREATE TABLE orders (id INTEGER); INSERT INTO orders VALUES (1), (2);");
        var first = await DeployVersion("one");
        Sql(own, "DELETE FROM orders;");
        Sql(Live("production", "data/app.sqlite"), "INSERT INTO orders VALUES (3);");

        var (status, body) = await Post($"{Api}/snapshots/{first.Id}/restore", new { confirm = true });

        Assert.True(status == HttpStatusCode.OK, body.ToString());
        Assert.Equal(2, Count(own));
        Assert.Equal(3, Count(Live("production", "data/app.sqlite")));
    }

    [Fact]
    public async Task SnapshotBeforeDeploy_ThatFails_StopsTheDeploy()
    {
        SaveSettings([Host("production")], snapshot: true);
        var run = await DeployVersion("one", expectSuccess: false);

        Assert.Contains("nothing was deployed", run.Error);
        Assert.False(Directory.Exists(Path.Combine(Target("production"), "current")));
        Assert.Equal(0, (await Get($"{Api}/snapshots")).GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Restore_OfASnapshotWhoseFileIsGone_IsAnError()
    {
        Sql(Path.Combine(Source, "app.sqlite"), "CREATE TABLE orders (id INTEGER);");
        SaveSettings([]);
        var (_, snapshot) = await Post($"{Api}/snapshot-now");
        File.Delete(snapshot.GetProperty("path").GetString()!);

        var (status, body) = await Post($"{Api}/snapshots/{snapshot.GetProperty("snapshotId").GetString()}/restore", new { });

        Assert.Equal(HttpStatusCode.Gone, status);
        Assert.False(body.TryGetProperty("restored", out _));
        Assert.Equal(0, (await Get($"{Api}/snapshots")).GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Restore_OfAnotherSitesSnapshot_IsNotFound()
    {
        Sql(Path.Combine(Source, "app.sqlite"), "CREATE TABLE orders (id INTEGER);");
        SaveSettings([]);
        var (_, snapshot) = await Post($"{Api}/snapshot-now");

        var (status, _) = await Post(
            $"/api/nks.wdc.deploy/sites/other.loc/snapshots/{snapshot.GetProperty("snapshotId").GetString()}/restore", new { });

        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task Restore_OfAnOlderFileSnapshot_MakesItTheLiveRelease()
    {
        SaveSettings([Host("production")]);
        await DeployVersion("one");
        var runs = _app.Services.GetRequiredService<IDeployRunsRepository>();
        var id = Guid.NewGuid().ToString("D");
        var now = DateTimeOffset.UtcNow;
        await runs.InsertAsync(new DeployRunRow(id, _domain, "production", "x", null, null, "completed", true,
            now, now, 0, null, 1, "gui", "local", now, now), default);
        var zip = Path.Combine(WdcPaths.BackupsRoot, "pre-deploy", _domain, $"{id}.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(zip)!);
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        using (var w = new StreamWriter(archive.CreateEntry("version.txt").Open()))
            w.Write("zipped");
        await runs.UpdatePreDeployBackupAsync(id, $"~/.wdc/backups/pre-deploy/{_domain}/{id}.zip", 1, default);

        var (status, body) = await Post($"{Api}/snapshots/{id}/restore", new { });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("files", body.GetProperty("mode").GetString());
        Assert.Equal("zipped", File.ReadAllText(Live("production", "version.txt")));
    }
}
