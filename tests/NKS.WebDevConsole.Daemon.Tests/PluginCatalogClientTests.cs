using System.Net;
using Microsoft.Extensions.Logging;
using Moq;
using NKS.WebDevConsole.Daemon.Plugin;

namespace NKS.WebDevConsole.Daemon.Tests;

/// <summary>
/// Tests for <see cref="PluginCatalogClient"/>. The HTTP shape mirrors the
/// <c>plugins_catalog.py</c> generator contract in wdc-catalog-api:
/// <c>{ schema, plugin_count, plugins: [{ id, releases: [{ version, downloads: [{ url }] }] }] }</c>.
/// We verify parsing, base-URL provider resolution, and graceful failure on
/// non-200 responses (cache stays empty, no exception propagates).
/// </summary>
public sealed class PluginCatalogClientTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public int CallCount { get; private set; }
        public string? LastRequestUri { get; private set; }

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            CallCount++;
            LastRequestUri = request.RequestUri?.ToString();
            return Task.FromResult(_responder(request));
        }
    }

    private sealed class StubFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public StubFactory(HttpMessageHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private static PluginCatalogClient MakeClient(
        HttpStatusCode status,
        string? body,
        Func<string>? baseUrlProvider,
        out StubHandler handler)
    {
        handler = new StubHandler(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(body ?? "")
        });
        var factory = new StubFactory(handler);
        var logger = new Mock<ILogger<PluginCatalogClient>>();
        return new PluginCatalogClient(factory, logger.Object, baseUrlProvider);
    }

    [Fact]
    public async Task RefreshAsync_ParsesCatalogJson()
    {
        const string body = """
        {
          "schema": "wdc-plugins/v1",
          "plugin_count": 2,
          "plugins": [
            {
              "id": "nks.wdc.apache",
              "releases": [
                { "version": "1.0.0", "major_minor": "1.0", "downloads": [
                  { "url": "https://example/apache-1.0.0.zip", "os": "any", "arch": "any", "archive_type": "zip" }
                ] }
              ]
            },
            {
              "id": "nks.wdc.nginx",
              "releases": [
                { "version": "0.1.0", "downloads": [
                  { "url": "https://example/nginx-0.1.0.zip", "archive_type": "zip" }
                ] }
              ]
            }
          ]
        }
        """;
        var client = MakeClient(HttpStatusCode.OK, body, null, out _);
        var count = await client.RefreshAsync();
        Assert.Equal(2, count);
        Assert.Equal(2, client.Cached.Count);
        Assert.Contains(client.Cached, p => p.Id == "nks.wdc.apache");
        Assert.Contains(client.Cached, p => p.Id == "nks.wdc.nginx");
    }

    [Fact]
    public async Task RefreshAsync_ServerError_LeavesCacheEmpty_NoThrow()
    {
        var client = MakeClient(HttpStatusCode.InternalServerError, null, null, out _);
        var count = await client.RefreshAsync();
        Assert.Equal(0, count);
        Assert.Empty(client.Cached);
    }

    [Fact]
    public async Task LatestRelease_ReturnsFirstReleaseForMatchingId()
    {
        const string body = """
        {
          "plugins": [
            { "id": "nks.wdc.apache", "releases": [
              { "version": "1.2.0", "downloads": [{ "url": "u", "archive_type": "zip" }] },
              { "version": "1.1.0", "downloads": [{ "url": "u", "archive_type": "zip" }] }
            ]}
          ]
        }
        """;
        var client = MakeClient(HttpStatusCode.OK, body, null, out _);
        await client.RefreshAsync();
        var latest = client.LatestRelease("nks.wdc.apache");
        Assert.NotNull(latest);
        Assert.Equal("1.2.0", latest!.Version);
    }

    [Fact]
    public async Task LatestRelease_UnknownPluginId_ReturnsNull()
    {
        var client = MakeClient(HttpStatusCode.OK, """{"plugins":[]}""", null, out _);
        await client.RefreshAsync();
        Assert.Null(client.LatestRelease("does.not.exist"));
    }

    [Fact]
    public async Task RefreshAsync_UsesBaseUrlProviderOnEveryCall()
    {
        var currentUrl = "https://first.example";
        var client = MakeClient(HttpStatusCode.OK, """{"plugins":[]}""", () => currentUrl, out var handler);
        await client.RefreshAsync();
        Assert.Equal("https://first.example/api/v1/plugins/catalog", handler.LastRequestUri);

        currentUrl = "https://second.example";
        await client.RefreshAsync();
        Assert.Equal("https://second.example/api/v1/plugins/catalog", handler.LastRequestUri);
    }

    [Fact]
    public async Task RefreshAsync_MalformedJson_CatchesAndLeavesCacheEmpty()
    {
        var client = MakeClient(HttpStatusCode.OK, "not json at all", null, out _);
        var count = await client.RefreshAsync();
        Assert.Equal(0, count);
        Assert.Empty(client.Cached);
    }

    [Fact]
    public void CatalogMarketplace_MapsCatalogAndKeepsBundledPluginsItLacks()
    {
        var catalog = new List<PluginCatalogEntry>
        {
            new() { Id = "nks.wdc.apache", Releases = new() { new() { Version = "nks.wdc.apache-v1.0.15", Downloads = new() {
                new() { Url = "https://example/apache.zip", Os = "any", Arch = "any" } } } } },
            new() { Id = "acme.extra", Releases = new() { new() { Version = "acme.extra-v1.0.0", Downloads = new() {
                new() { Url = "https://example/extra.zip", Sha256 = new string('a', 64) } } } } },
            new() { Id = "nks.wdc.localrsync", Releases = new() { new() { Version = "nks.wdc.deploy.localrsync-v0.1.0", Downloads = new() {
                new() { Url = "https://example/rsync.zip" } } } } },
        };
        var installed = new Dictionary<string, (string Name, string Description)>(StringComparer.OrdinalIgnoreCase)
        {
            ["nks.wdc.apache"] = ("Apache HTTP Server", "httpd"),
            ["nks.wdc.cloudflare"] = ("Cloudflare Tunnel", ""),
            ["nks.wdc.deploy.localrsync"] = ("Local rsync deploy", "rsync"),
        };

        var rows = PluginEndpoints.CatalogMarketplace(catalog, installed);

        var apache = rows.Single(r => r.Id == "nks.wdc.apache");
        Assert.Equal("1.0.15", apache.Version);
        Assert.True(apache.Installed);
        Assert.True(apache.BuiltIn);
        Assert.Null(apache.DownloadUrl); // no SHA-256, the install endpoint would refuse it

        var extra = rows.Single(r => r.Id == "acme.extra");
        Assert.False(extra.Installed);
        Assert.False(extra.BuiltIn);
        Assert.Equal("https://example/extra.zip", extra.DownloadUrl);
        Assert.Equal(new string('a', 64), extra.Sha256);

        // Bundled but not in the catalog: still listed, named after the loaded plugin.
        var cf = rows.Single(r => r.Id == "nks.wdc.cloudflare");
        Assert.Equal("Cloudflare Tunnel", cf.Name);
        Assert.True(cf.Installed);
        Assert.True(cf.BuiltIn);
        // The release tag, not the archive-derived catalog id, names the installed plugin.
        var rsync = rows.Single(r => r.Id == "nks.wdc.deploy.localrsync");
        Assert.True(rsync.Installed);
        Assert.True(rsync.BuiltIn);
        Assert.Equal("Local rsync deploy", rsync.Name);
        Assert.DoesNotContain(rows, r => r.Id == "nks.wdc.localrsync");

        Assert.Equal(PluginEndpoints.BundledPlugins.Length + 1, rows.Count);
    }

    [Theory]
    [InlineData("nks.wdc.apache-v1.0.15", "nks.wdc.apache", "1.0.15")]
    [InlineData("nks.wdc.deploy.localrsync-v0.1.0", "nks.wdc.deploy.localrsync", "0.1.0")]
    [InlineData("1.2.0", null, "1.2.0")]
    [InlineData(null, null, "")]
    public void SplitCatalogTag_SeparatesIdAndVersion(string? tag, string? id, string version)
        => Assert.Equal((id, version), PluginEndpoints.SplitCatalogTag(tag));

    /// <summary>
    /// Regression: a transient HTTP failure (non-2xx, timeout, parse error)
    /// must NOT wipe the previous successful cache. Before the fix,
    /// RefreshAsync always replaced _cache with whatever `list` happened
    /// to be, so one failing tick erased the last known-good catalog and
    /// plugin auto-sync started reporting zero entries mid-session.
    /// </summary>
    [Fact]
    public async Task RefreshAsync_FailureAfterSuccess_PreservesPreviousCache()
    {
        const string body = """
        { "plugins": [
          { "id": "nks.wdc.apache",
            "releases": [{ "version": "1.0.0", "downloads": [{ "url": "u", "archive_type": "zip" }] }] }
        ]}
        """;

        var returnSuccess = true;
        var handler = new StubHandler(_ => returnSuccess
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }
            : new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("oops") });
        var factory = new StubFactory(handler);
        var logger = new Mock<ILogger<PluginCatalogClient>>();
        var client = new PluginCatalogClient(factory, logger.Object, null);

        var first = await client.RefreshAsync();
        Assert.Equal(1, first);
        Assert.Single(client.Cached);

        returnSuccess = false;
        var second = await client.RefreshAsync();
        Assert.Equal(1, second);
        Assert.Single(client.Cached);
        Assert.Equal("nks.wdc.apache", client.Cached[0].Id);
    }

    [Fact]
    public async Task LastError_TellsAnUnreachableCatalogFromAnEmptyOne()
    {
        var down = MakeClient(HttpStatusCode.BadGateway, null, () => "http://127.0.0.1:9999", out _);
        var empty = MakeClient(HttpStatusCode.OK, """{"plugins":[]}""", () => "http://127.0.0.1:9999", out _);

        await down.RefreshAsync();
        await empty.RefreshAsync();

        Assert.NotNull(down.LastError);
        Assert.Null(empty.LastError);
    }
}
