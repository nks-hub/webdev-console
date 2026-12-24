using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Daemon.Config;
using NKS.WebDevConsole.Daemon.Plugin;
using NKS.WebDevConsole.Daemon.Services;

namespace NKS.WebDevConsole.Daemon.Tests;

/// <summary>Plugin install and restore routes, with the archive and the catalog served locally.</summary>
public sealed class PluginEndpointTests : IAsyncLifetime
{
    private const string GuiToken = "gui-token-0123456789";
    private const string McpToken = "mcp-token-0123456789";
    private const string PluginId = "nks.wdc.sample";

    private readonly string _plugins = Path.Combine(Path.GetTempPath(), $"wdc-plugins-ep-{Guid.NewGuid():N}");
    private readonly string _installed = Path.Combine(Path.GetTempPath(), $"wdc-plugins-in-{Guid.NewGuid():N}");
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"wdc-plugins-ep-{Guid.NewGuid():N}.db");
    private readonly Mock<IDeployIntentValidator> _validator = new();
    private readonly PluginState _state = new();
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private byte[] _archive = [];

    private string BaseUrl => _app.Urls.First();
    private string InstalledDir => Path.Combine(_installed, PluginId);

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_plugins);
        Directory.CreateDirectory(_installed);
        _validator.Setup(x => x.ValidateAndConsumeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(IntentValidationResult.Allow());
        _archive = Zip(("NKS.WebDevConsole.Plugin.Sample.dll", "not a real assembly"));

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddHttpClient();
        builder.Services.AddSingleton(_state);
        builder.Services.AddSingleton(TestSettings.WithMcp(_dbPath, "plugin_install"));
        builder.Services.AddSingleton(_validator.Object);
        builder.Services.AddSingleton(sp => new PluginCatalogClient(
            sp.GetRequiredService<IHttpClientFactory>(), NullLogger<PluginCatalogClient>.Instance, () => $"{BaseUrl}/catalog"));
        _app = builder.Build();
        _app.UseDaemonAuth(GuiToken, McpToken);
        _app.MapGet("/sample.zip", () => Results.Bytes(_archive));
        _app.MapGet("/other.zip", () => Results.Bytes(_archive));
        _app.MapGet("/catalog/api/v1/plugins/catalog", () => Results.Json(Catalog()));
        _app.MapPluginEndpoints(new PluginLoader(NullLogger<PluginLoader>.Instance), _plugins, _installed);
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(BaseUrl) };
    }

    public async Task DisposeAsync()
    {
        _state.ClearUninstalled(PluginId);
        _client.Dispose();
        await _app.DisposeAsync();
        Directory.Delete(_plugins, recursive: true);
        Directory.Delete(_installed, recursive: true);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_dbPath);
    }

    private object Catalog() => new
    {
        plugins = new[]
        {
            new
            {
                id = PluginId,
                releases = new[]
                {
                    new
                    {
                        version = "1.0.0",
                        downloads = new[] { new { url = $"{BaseUrl}/sample.zip", sha256 = Convert.ToHexString(SHA256.HashData(_archive)) } },
                    },
                },
            },
        },
    };

    private static byte[] Zip(params (string Name, string Content)[] files)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(content);
            }
        }
        return ms.ToArray();
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(string path, string token, object? body = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = body is null ? null : JsonContent.Create(body) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (token == McpToken) req.Headers.Add("X-Intent-Token", "intent.token.sig");
        using var res = await _client.SendAsync(req);
        return (res.StatusCode, JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.Clone());
    }

    private Task<(HttpStatusCode Status, JsonElement Body)> InstallAsync() =>
        PostAsync("/api/plugins/install", GuiToken, new { id = PluginId, downloadUrl = $"{BaseUrl}/sample.zip" });

    [Fact]
    public async Task Install_MakesAReleaseArchiveWithoutManifestLoadable_AndForgetsTheUninstall()
    {
        _state.MarkUninstalled(PluginId);

        var (status, body) = await InstallAsync();

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("installed").GetBoolean());
        // The app folder is replaced by an update, so nothing goes there.
        Assert.Empty(Directory.GetDirectories(_plugins));
        Assert.Single(PluginLoader.EnumeratePluginCandidates(_installed));
        Assert.True(PluginFolders.Exists(_installed, PluginId));
        Assert.False(_state.IsUninstalled(PluginId));
    }

    [Fact]
    public async Task Install_RefusesAnArchiveTheLoaderWouldSkip()
    {
        _archive = Zip(("nested/NKS.WebDevConsole.Plugin.Sample.dll", "x"), ("Other.dll", "x"));
        var (noDll, _) = await InstallAsync();
        _archive = Zip(("NKS.WebDevConsole.Plugin.Sample.dll", "x"), ("plugin.json", """{"id":"nks.wdc.else"}"""));
        var (wrongId, body) = await InstallAsync();

        Assert.Equal(HttpStatusCode.BadRequest, noDll);
        Assert.Equal(HttpStatusCode.BadRequest, wrongId);
        Assert.Contains("nks.wdc.else", body.GetProperty("error").GetString());
        Assert.Empty(Directory.GetDirectories(_installed));
    }

    [Fact]
    public async Task Install_McpTokenGetsOnlyTheCatalogArchive()
    {
        var (foreign, body) = await PostAsync("/api/plugins/install", McpToken,
            new { id = PluginId, downloadUrl = $"{BaseUrl}/other.zip", sha256 = Convert.ToHexString(SHA256.HashData(_archive)) });
        var (unlisted, _) = await PostAsync("/api/plugins/install", McpToken,
            new { id = "nks.wdc.unlisted", downloadUrl = $"{BaseUrl}/sample.zip" });

        Assert.Equal(HttpStatusCode.Forbidden, foreign);
        Assert.Equal("not_from_catalog", body.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.NotFound, unlisted);
        // Refused before the approval is spent.
        _validator.Verify(x => x.ValidateAndConsumeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);

        var (listed, _) = await PostAsync("/api/plugins/install", McpToken, new { id = PluginId });
        Assert.Equal(HttpStatusCode.OK, listed);
        Assert.True(File.Exists(Path.Combine(InstalledDir, "NKS.WebDevConsole.Plugin.Sample.dll")));
        Assert.Equal("1.0.0", PluginFolders.ReadManifest(InstalledDir)!.Version);
    }

    [Fact]
    public async Task Restore_WithoutFiles_LeavesThePluginUninstalled()
    {
        _state.MarkUninstalled(PluginId);

        var (_, body) = await PostAsync($"/api/plugins/restore/{PluginId}", GuiToken);

        Assert.False(body.GetProperty("restored").GetBoolean());
        Assert.True(_state.IsUninstalled(PluginId));
    }

    [Fact]
    public void Loader_KeepsBundledFilesOfAnUninstalledPlugin_AndDeletesAMarketplaceCopy()
    {
        _state.MarkUninstalled(PluginId);
        var bundled = Path.Combine(_plugins, "NKS.WebDevConsole.Plugin.Sample");
        var marketplace = Path.Combine(_plugins, PluginId);
        foreach (var dir in new[] { bundled, marketplace })
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "NKS.WebDevConsole.Plugin.Sample.dll"), "x");
            File.WriteAllText(Path.Combine(dir, "plugin.json"), $$"""{"id":"{{PluginId}}"}""");
        }
        var loader = new PluginLoader(NullLogger<PluginLoader>.Instance);

        loader.LoadPlugins(_plugins, _state);

        Assert.Empty(loader.Plugins);
        Assert.False(Directory.Exists(marketplace));
        Assert.True(PluginFolders.Exists(_plugins, PluginId));
        Assert.True(_state.IsUninstalled(PluginId));
    }

    [Fact]
    public void DaemonExit_StopsTheServicesBeforeTheProcessEnds()
    {
        var steps = new List<string>();
        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.Setup(l => l.StopApplication()).Callback(() => steps.Add("stopped"));
        var before = Environment.ExitCode;
        try
        {
            DaemonExit.StopAndExit(lifetime.Object, DaemonExit.Restart, code => steps.Add($"exit {code}"));
        }
        finally
        {
            Environment.ExitCode = before;
        }

        Assert.Equal(["stopped", "exit 99"], steps);
    }
}
