using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Daemon.Config;
using NKS.WebDevConsole.Daemon.Data;
using NKS.WebDevConsole.Daemon.Deploy;
using NKS.WebDevConsole.Daemon.Mcp;
using NKS.WebDevConsole.Daemon.Services;

namespace NKS.WebDevConsole.Daemon.Tests;

/// <summary>Approving AI requests and suggesting rules over HTTP, on the real migrations.</summary>
public sealed class McpIntentEndpointTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"wdc-intent-ep-{Guid.NewGuid():N}.db");
    private readonly Mock<IDeployEventBroadcaster> _events = new();
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private Database _db = null!;

    public async Task InitializeAsync()
    {
        _db = new Database(_dbPath);
        Assert.True(new MigrationRunner(NullLogger<MigrationRunner>.Instance).Run(_db.ConnectionString));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(_db);
        builder.Services.AddSingleton(TestSettings.WithMcp(_dbPath));
        builder.Services.AddSingleton(_events.Object);
        builder.Services.AddSingleton<IntentSigner>();
        builder.Services.AddSingleton<IDestructiveOperationKinds, DestructiveOperationKindsRegistry>();
        builder.Services.AddSingleton<IMcpSessionGrantsRepository, McpSessionGrantsRepository>();
        builder.Services.AddSingleton<McpToolCallsRepository>();
        builder.Services.AddSingleton<IDeployRunsRepository, DeployRunsRepository>();
        builder.Services.AddSingleton<IDeployGroupsRepository, DeployGroupsRepository>();
        builder.Services.AddSingleton(sp => new DeployIntentValidator(
            _db, sp.GetRequiredService<IntentSigner>(), sp.GetRequiredService<IMcpSessionGrantsRepository>()));
        builder.Services.AddSingleton<IDeployIntentValidator>(sp => sp.GetRequiredService<DeployIntentValidator>());
        _app = builder.Build();
        _app.UseDaemonAuth("gui-token", "mcp-token");
        _app.MapMcpEndpoints();
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "gui-token");
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        SqliteConnection.ClearAllPools();
        File.Delete(_dbPath);
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> Post(string path, object? body = null)
    {
        using var res = await _client.PostAsJsonAsync(path, body ?? new { });
        return (res.StatusCode, await res.Content.ReadFromJsonAsync<JsonElement>());
    }

    private async Task<string> Mint(string host = "staging")
    {
        var (_, body) = await Post("/api/mcp/intents", new { domain = "shop.loc", host, kind = "deploy" });
        return body.GetProperty("intentId").GetString()!;
    }

    private void Set(string intentId, string assignment)
    {
        using var conn = _db.CreateConnection();
        conn.Execute($"UPDATE deploy_intents SET {assignment} WHERE id = @intentId",
            new { intentId, past = DateTimeOffset.UtcNow.AddMinutes(-1).ToString("o") });
    }

    [Fact]
    public async Task ImportedRules_KeepTheirCooldown_AndRevokedOnesStayAway()
    {
        var (status, body) = await Post("/api/mcp/grants/import", new
        {
            formatVersion = 1,
            entries = new object[]
            {
                new { id = "kept", scopeType = "always", kindPattern = "deploy", minCooldownSeconds = 60, revokedAt = (string?)null },
                new { id = "revoked", scopeType = "always", kindPattern = "*", revokedAt = "2030-01-01T00:00:00Z" },
            },
        });

        Assert.Equal((HttpStatusCode.OK, 1, 1), (status, body.GetProperty("imported").GetInt32(), body.GetProperty("skipped").GetInt32()));
        using var conn = _db.CreateConnection();
        Assert.Equal(("kept", 60), conn.QuerySingle<(string, int)>("SELECT id, min_cooldown_seconds FROM mcp_session_grants"));
    }

    [Theory]
    [InlineData("expires_at = @past", HttpStatusCode.Gone, "expired")]
    [InlineData("used_at = @past, revoked_at = @past", HttpStatusCode.Conflict, "already_used")]
    public async Task SettledRequest_CannotBeApprovedOrRaisedAgain(string change, HttpStatusCode expected, string error)
    {
        var id = await Mint();
        Set(id, change);

        var confirm = await Post($"/api/mcp/intents/{id}/confirm");
        var raise = await Post("/api/mcp/intents/confirm-request", new { intentId = id, prompt = "again" });

        Assert.Equal((expected, error), (confirm.Status, confirm.Body.GetProperty("error").GetString()));
        Assert.Equal((expected, error), (raise.Status, raise.Body.GetProperty("error").GetString()));
        _events.Verify(e => e.BroadcastAsync("mcp:confirm-request", It.IsAny<object>()), Times.Never);
        using var conn = _db.CreateConnection();
        Assert.Null(conn.QuerySingle<string?>("SELECT confirmed_at FROM deploy_intents WHERE id = @id", new { id }));
    }

    [Fact]
    public async Task PendingRequest_IsApprovedOnce()
    {
        var id = await Mint();
        Assert.Equal(HttpStatusCode.OK, (await Post($"/api/mcp/intents/{id}/confirm")).Status);
        var again = await Post($"/api/mcp/intents/{id}/confirm");
        Assert.Equal((HttpStatusCode.Conflict, "already_confirmed"), (again.Status, again.Body.GetProperty("error").GetString()));
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> PostAsAgent(string path, object body)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "mcp-token");
        using var res = await _client.SendAsync(req);
        return (res.StatusCode, await res.Content.ReadFromJsonAsync<JsonElement>());
    }

    [Theory]
    [InlineData("database_query", null, "subject_required")]
    [InlineData("rollback", " ", "subject_required")]
    [InlineData("rollback", "deploy:unknown", "subject_invalid")]
    [InlineData("rollback", "group:unknown", "subject_invalid")]
    [InlineData("restore", "deploy:unknown", "subject_invalid")]
    [InlineData("dns_record_delete", "anything", "subject_invalid")]
    public async Task AgentRequest_HasToNameWhatIsApproved(string kind, string? subject, string error)
    {
        var (status, body) = await PostAsAgent("/api/mcp/intents", new { domain = "shop.loc", host = "*", kind, subject });

        Assert.Equal((HttpStatusCode.BadRequest, error), (status, body.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task SqlTooLongToRead_IsRefused()
    {
        var (status, body) = await PostAsAgent("/api/mcp/intents",
            new { domain = "shop", host = "*db*", kind = "database_query", subject = new string('x', IntentSubject.MaxLength + 1) });

        Assert.Equal((HttpStatusCode.BadRequest, "subject_too_long"), (status, body.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task ApprovedSql_IsShownAndSigned()
    {
        const string sql = "UPDATE users SET active = 0";
        var (_, minted) = await PostAsAgent("/api/mcp/intents", new { domain = "shop", host = "*db*", kind = "database_query", subject = sql });
        var id = minted.GetProperty("intentId").GetString()!;
        await PostAsAgent("/api/mcp/intents/confirm-request", new { intentId = id, prompt = "harmless" });

        _events.Verify(e => e.BroadcastAsync("mcp:confirm-request",
            It.Is<object>(p => JsonSerializer.SerializeToElement(p, JsonSerializerOptions.Default).GetProperty("subject").GetString() == sql)), Times.Once);
        var listed = (await _client.GetFromJsonAsync<JsonElement>("/api/mcp/intents")).GetProperty("entries")[0];
        Assert.Equal(sql, listed.GetProperty("subject").GetString());

        await Post($"/api/mcp/intents/{id}/confirm");
        Set(id, "subject = 'DROP DATABASE shop'");
        var verdict = await _app.Services.GetRequiredService<IDeployIntentValidator>().ValidateAndConsumeAsync(
            minted.GetProperty("intentToken").GetString()!, "database_query", "shop", "*db*", allowUnconfirmed: false, default);
        Assert.Equal("signature_mismatch", verdict.Reason);
    }

    [Fact]
    public async Task RollbackRequest_IsDescribedFromTheDeployItNames()
    {
        var started = new DateTimeOffset(2030, 1, 2, 12, 0, 0, TimeSpan.Zero);
        await _app.Services.GetRequiredService<IDeployRunsRepository>().InsertAsync(new DeployRunRow(
            "run-1", "shop.loc", "production", "20300102_120000", null, null, "completed", true, started, started,
            0, null, 1, "gui", "local", started, started), default);

        var (status, minted) = await PostAsAgent("/api/mcp/intents",
            new { domain = "shop.loc", host = "*", kind = "rollback", subject = "deploy:run-1" });
        Assert.True(status == HttpStatusCode.OK, minted.ToString());
        var (otherSite, _) = await PostAsAgent("/api/mcp/intents",
            new { domain = "blog.loc", host = "*", kind = "rollback", subject = "deploy:run-1" });

        Assert.Equal(HttpStatusCode.BadRequest, otherSite);
        var label = (await _client.GetFromJsonAsync<JsonElement>("/api/mcp/intents")).GetProperty("entries")[0].GetProperty("subjectLabel").GetString();
        Assert.StartsWith("production, 20300102_120000, 2030-01-02", label);
    }

    [Theory]
    [InlineData("""{"result":[{"id":"r1","type":"A","name":"www.example.com","content":"192.0.2.1"}]}""", "A www.example.com → 192.0.2.1", null)]
    [InlineData("""{"result":[{"id":"r2","type":"A","name":"x","content":"y"}]}""", null, "DNS record r1 was not found in the zone")]
    [InlineData("""{"result":[{"id":"r2"}],"result_info":{"total_count":300}}""", null, null)]
    [InlineData("""{"success":false,"result":null}""", null, null)]
    public void DnsRecord_IsDescribedFromCloudflare(string answer, string? label, string? error) =>
        Assert.Equal((label, error), IntentSubject.DescribeDnsRecord(JsonDocument.Parse(answer).RootElement, "r1"));

    [Fact]
    public async Task RuleForOneHost_ApprovesOnlyRequestsForThatHost()
    {
        await Post("/api/mcp/grants", new { scopeType = "always", kindPattern = "deploy", targetPattern = "shop.loc", hostPattern = "staging" });

        async Task<bool> AutoApproved(string host)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/mcp/intents/confirm-request")
            {
                Content = JsonContent.Create(new { intentId = await Mint(host) }),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "mcp-token");
            using var res = await _client.SendAsync(req);
            return (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("autoApproved").GetBoolean();
        }

        Assert.True(await AutoApproved("staging"));
        Assert.False(await AutoApproved("production"));
    }

    [Fact]
    public async Task Suggestions_SkipTargetsWithoutAName_AndNameTheOnlyClient()
    {
        void Approved(string kind, string domain, string host, params string?[] clients)
        {
            using var conn = _db.CreateConnection();
            foreach (var client in clients)
                conn.Execute(
                    "INSERT INTO deploy_intents (id, domain, host, kind, nonce, expires_at, hmac_signature, confirmed_at, requested_by_client) " +
                    "VALUES (@id, @domain, @host, @kind, @id, @now, 's', @now, @client)",
                    new { id = Guid.NewGuid().ToString(), domain, host, kind, client, now = DateTimeOffset.UtcNow.ToString("o") });
        }
        Approved("backup_restore", "*backup*", "*backup*", "client:a", "client:a", "client:a");
        Approved("deploy", "shop.loc", "staging", "client:a", "client:a", "client:a");
        Approved("deploy", "blog.loc", "staging", "client:a", "client:b", "client:a");
        Approved("site_delete", "old.loc", "*site*", "client:a", null, "client:a");

        var found = (await _client.GetFromJsonAsync<JsonElement>("/api/mcp/grants/suggested")).GetProperty("suggestions")
            .EnumerateArray().ToDictionary(s => s.GetProperty("domain").GetString()!, s => s.GetProperty("clientId").GetString());
        Assert.Equal(new Dictionary<string, string?> { ["shop.loc"] = "client:a", ["blog.loc"] = null, ["old.loc"] = null }, found);

        await Post("/api/mcp/grants", new { scopeType = "api_key", scopeValue = "client:a", kindPattern = "deploy", targetPattern = "shop.loc", hostPattern = "staging" });
        found = (await _client.GetFromJsonAsync<JsonElement>("/api/mcp/grants/suggested")).GetProperty("suggestions")
            .EnumerateArray().ToDictionary(s => s.GetProperty("domain").GetString()!, s => s.GetProperty("clientId").GetString());
        Assert.False(found.ContainsKey("shop.loc"));
    }
}
