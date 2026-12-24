using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NKS.WebDevConsole.Daemon.Services;

namespace NKS.WebDevConsole.Daemon.Tests;

/// <summary>A heartbeat sent to the config-sync route would replace the user's cloud backup.</summary>
public sealed class CatalogHeartbeatTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"wdc-heartbeat-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_dbPath);
    }

    private sealed class Recorder(HttpStatusCode status) : HttpMessageHandler
    {
        public List<(string Url, string Body)> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.RequestUri!.AbsolutePath, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(status);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Heartbeat_TouchesTheDeviceAndSendsNoConfiguration(HttpStatusCode answer)
    {
        var settings = TestSettings.WithMcp(_dbPath);
        settings.Set("sync", "accountToken", "test-token");
        settings.Set("sync", "deviceId", "device-1");
        var recorder = new Recorder(answer);
        var http = new Mock<IHttpClientFactory>();
        http.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(recorder));

        await new CatalogHeartbeatService(http.Object, settings, NullLogger<CatalogHeartbeatService>.Instance)
            .SendHeartbeatAsync(CancellationToken.None);

        Assert.Equal(("/api/v1/devices/device-1/heartbeat", ""), Assert.Single(recorder.Requests));
    }
}
