using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Daemon.Config;
using NKS.WebDevConsole.Daemon.Data;
using NKS.WebDevConsole.Daemon.Services;

namespace NKS.WebDevConsole.Daemon.Tests;

/// <summary>
/// A catalog address that is not allowed (plain http to another computer) stops
/// everything that would talk to a catalog. Falling back to the public one sent
/// it the token and site list of the user's own catalog.
/// </summary>
public sealed class CatalogUrlRefusedTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"wdc-catalog-url-{Guid.NewGuid():N}.db");
    private readonly List<string> _sent = [];
    private readonly Mock<IHttpClientFactory> _http = new();
    private SettingsStore _settings = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    private sealed class Recorder(List<string> sent) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            sent.Add($"{request.RequestUri} {request.Headers.Authorization}");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        }
    }

    public async Task InitializeAsync()
    {
        _settings = TestSettings.WithMcp(_dbPath);
        _settings.Set("sync", "accountToken", "company-token");
        _settings.Set("sync", "deviceId", "device-1");
        _http.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new Recorder(_sent)));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(new Database(_dbPath));
        builder.Services.AddSingleton(_settings);
        builder.Services.AddSingleton(_http.Object);
        builder.Services.AddSingleton(new Mock<IDeployEventBroadcaster>().Object);
        _app = builder.Build();
        _app.MapSettingsEndpoints();
        _app.MapSyncEndpoints();
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_dbPath);
    }

    private static async Task<string?> CodeOf(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString();

    [Fact]
    public async Task Saving_it_is_refused_and_nothing_of_the_request_is_stored()
    {
        var response = await _client.PutAsJsonAsync("/api/settings",
            new Dictionary<string, string> { ["ports.http"] = "8080", ["daemon.catalogUrl"] = "http://catalog.example.com" });

        Assert.Equal((HttpStatusCode.BadRequest, "catalog_url_not_allowed"), (response.StatusCode, await CodeOf(response)));
        Assert.Null(_settings.GetString("daemon", "catalogUrl"));
        Assert.Null(_settings.GetString("ports", "http"));
    }

    [Fact]
    public async Task A_port_nothing_can_listen_on_is_refused_before_anything_is_stored()
    {
        var response = await _client.PutAsJsonAsync("/api/settings",
            new Dictionary<string, object> { ["ports.mysql"] = 70000, ["deploy.enabled"] = false });

        Assert.Equal((HttpStatusCode.BadRequest, "port_not_allowed"), (response.StatusCode, await CodeOf(response)));
        Assert.Null(_settings.GetString("ports", "mysql"));
        Assert.Null(_settings.GetString("deploy", "enabled"));
    }

    [Fact]
    public async Task One_stored_by_an_older_version_does_not_block_saving_other_settings()
    {
        _settings.Set("daemon", "catalogUrl", "http://catalog.example.com");

        var response = await _client.PutAsJsonAsync("/api/settings",
            new Dictionary<string, string> { ["deploy.enabled"] = "false", ["daemon.catalogUrl"] = "http://catalog.example.com" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("false", _settings.GetString("deploy", "enabled"));
    }

    [Fact]
    public async Task One_stored_by_an_older_version_gets_and_sends_nothing()
    {
        _settings.Set("daemon", "catalogUrl", "http://catalog.example.com");

        foreach (var response in new[]
                 {
                     await _client.PostAsJsonAsync("/api/sync/push", new { device_id = "device-1" }),
                     await _client.PostAsJsonAsync("/api/sync/pull", new { device_id = "device-1" }),
                     await _client.GetAsync("/api/sync/exists?device_id=device-1"),
                 })
            Assert.Equal((HttpStatusCode.BadRequest, "catalog_url_not_allowed"), (response.StatusCode, await CodeOf(response)));
        await Assert.ThrowsAsync<CatalogUrlRejectedException>(() =>
            new CatalogHeartbeatService(_http.Object, _settings, NullLogger<CatalogHeartbeatService>.Instance)
                .SendHeartbeatAsync(CancellationToken.None));

        Assert.Empty(_sent);
    }
}
