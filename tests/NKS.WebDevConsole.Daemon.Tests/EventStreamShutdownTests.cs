using System.Diagnostics;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Daemon.Services;

namespace NKS.WebDevConsole.Daemon.Tests;

/// <summary>An open window must not hold the daemon back when it stops.</summary>
public sealed class EventStreamShutdownTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private string _address = "";

    public async Task InitializeAsync()
    {
        var module = new Mock<IServiceModule>();
        module.Setup(m => m.ServiceId).Returns("web");
        module.Setup(m => m.GetLogsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(["started"]);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(new SseService());
        builder.Services.AddSingleton<WebSocketLogStreamer>();
        builder.Services.AddSingleton<ServiceLogBuffer>();
        builder.Services.AddSingleton(module.Object);
        _app = builder.Build();
        _app.UseWebSockets();
        _app.MapEventStreamEndpoints();
        await _app.StartAsync();
        _address = _app.Urls.First();
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    [Fact]
    public async Task An_open_event_stream_ends_with_the_daemon()
    {
        using var client = new HttpClient();
        await using var events = await client.GetStreamAsync(_address + "/api/events");
        Assert.True(await events.ReadAsync(new byte[256]) > 0);

        await AssertStopsQuicklyAsync();
    }

    [Fact]
    public async Task An_open_log_view_ends_with_the_daemon_even_when_it_does_not_answer()
    {
        using var logs = new ClientWebSocket();
        await logs.ConnectAsync(new Uri(_address.Replace("http", "ws") + "/api/logs/web/stream"), CancellationToken.None);
        await logs.ReceiveAsync(new byte[256], CancellationToken.None);

        await AssertStopsQuicklyAsync();
    }

    private async Task AssertStopsQuicklyAsync()
    {
        var time = Stopwatch.StartNew();
        await _app.StopAsync();
        Assert.True(time.Elapsed < TimeSpan.FromSeconds(10), $"stopping took {time.Elapsed}");
    }
}
