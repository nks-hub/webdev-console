using NKS.WebDevConsole.Daemon.Services;
using Microsoft.AspNetCore.Http;

namespace NKS.WebDevConsole.Daemon.Tests;

public class SseServiceTests
{
    private readonly SseService _service = new();

    private static HttpResponse CreateMockResponse()
    {
        var context = new DefaultHttpContext();
        return context.Response;
    }

    [Fact]
    public void NewService_HasZeroClients()
    {
        Assert.Equal(0, _service.ClientCount);
    }

    [Fact]
    public void AddClient_IncrementsCount()
    {
        _service.AddClient(CreateMockResponse());
        Assert.Equal(1, _service.ClientCount);
    }

    [Fact]
    public void AddClient_ReturnsNonEmptyId()
    {
        var id = _service.AddClient(CreateMockResponse());
        Assert.False(string.IsNullOrEmpty(id));
    }

    [Fact]
    public void AddClient_ReturnsUniqueIds()
    {
        var id1 = _service.AddClient(CreateMockResponse());
        var id2 = _service.AddClient(CreateMockResponse());
        Assert.NotEqual(id1, id2);
    }

    [Fact]
    public void RemoveClient_DecrementsCount()
    {
        var id = _service.AddClient(CreateMockResponse());
        Assert.Equal(1, _service.ClientCount);

        _service.RemoveClient(id);
        Assert.Equal(0, _service.ClientCount);
    }

    [Fact]
    public void RemoveClient_UnknownId_DoesNotThrow()
    {
        _service.RemoveClient("nonexistent-id");
        Assert.Equal(0, _service.ClientCount);
    }

    [Fact]
    public void MultipleClients_CountIsCorrect()
    {
        _service.AddClient(CreateMockResponse());
        _service.AddClient(CreateMockResponse());
        _service.AddClient(CreateMockResponse());

        Assert.Equal(3, _service.ClientCount);
    }

    [Fact]
    public async Task BroadcastAsync_NoClients_DoesNotThrow()
    {
        await _service.BroadcastAsync("test-event", new { message = "hello" });
    }

    [Fact]
    public void AddAndRemove_SameClient_ReturnsToZero()
    {
        var id = _service.AddClient(CreateMockResponse());
        Assert.Equal(1, _service.ClientCount);
        _service.RemoveClient(id);
        Assert.Equal(0, _service.ClientCount);
    }

    [Fact]
    public void RemoveClient_CalledTwice_DoesNotThrow()
    {
        var id = _service.AddClient(CreateMockResponse());
        _service.RemoveClient(id);
        _service.RemoveClient(id);
        Assert.Equal(0, _service.ClientCount);
    }

    [Fact]
    public void AddClient_MultipleThenRemoveOne_CountCorrect()
    {
        var id1 = _service.AddClient(CreateMockResponse());
        var id2 = _service.AddClient(CreateMockResponse());
        var id3 = _service.AddClient(CreateMockResponse());
        Assert.Equal(3, _service.ClientCount);
        _service.RemoveClient(id2);
        Assert.Equal(2, _service.ClientCount);
    }

    [Fact]
    public async Task Broadcast_SurvivesClientRemovedConcurrently()
    {
        for (var i = 0; i < 50; i++)
        {
            var ids = Enumerable.Range(0, 5).Select(_ => _service.AddClient(CreateMockResponse())).ToList();
            var broadcast = _service.BroadcastAsync("test", new { i });
            foreach (var id in ids) _service.RemoveClient(id);
            await broadcast; // must not throw ObjectDisposedException
        }
    }

    [Fact]
    public async Task ConnectClientAsync_SendsConnectedBeforeABroadcastThatRunsMeanwhile()
    {
        var body = new GatedStream();
        var context = new DefaultHttpContext();
        context.Response.Body = body;

        var connecting = _service.ConnectClientAsync(context.Response, CancellationToken.None);
        var broadcast = _service.BroadcastAsync("service", new { id = "apache" });
        body.Open.SetResult();
        var id = await connecting;
        await broadcast;

        var text = System.Text.Encoding.UTF8.GetString(body.ToArray());
        Assert.StartsWith($"event: connected\ndata: {{\"clientId\":\"{id}\"}}\n\nevent: service\n", text);
    }

    private sealed class GatedStream : MemoryStream
    {
        public TaskCompletionSource Open { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            await Open.Task;
            await base.WriteAsync(buffer, ct);
        }

        public override async Task FlushAsync(CancellationToken ct)
        {
            await Open.Task;
            await base.FlushAsync(ct);
        }
    }
}
