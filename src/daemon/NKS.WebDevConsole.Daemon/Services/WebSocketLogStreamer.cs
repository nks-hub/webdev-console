using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using NKS.WebDevConsole.Core.Interfaces;

namespace NKS.WebDevConsole.Daemon.Services;

/// <summary>
/// Manages WebSocket connections for real-time log streaming.
/// Each connected client gets its own <see cref="Channel{String}"/> for
/// fan-out: <see cref="Deliver"/> writes the lines each subscriber still
/// misses into its own channel, so no client steals lines from another.
/// </summary>
public sealed class WebSocketLogStreamer : IDisposable
{
    // Set semantics per service (the byte value is unused) so a subscriber
    // is removed by identity. Deliver enumerates lock-free; adding a subscriber
    // and removing one (plus dropping the service key once it is empty) go
    // through _membershipLock so a connect can never land in a set that a
    // concurrent disconnect is about to unlink from the dictionary.
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<SubscriberChannel, byte>> _subscribers = new();
    private readonly object _membershipLock = new();

    /// <summary>
    /// Sends every WebSocket client of a service the lines it has not had yet.
    /// <paramref name="since"/> returns the lines from a position on, or none
    /// and the current end of the log when the client has no position.
    /// </summary>
    public void Deliver(string serviceId, Func<long?, LogSlice> since)
    {
        var key = serviceId.ToLowerInvariant();
        if (!_subscribers.TryGetValue(key, out var set)) return;

        foreach (var (sub, _) in set)
        {
            var news = since(sub.Position);
            foreach (var line in news.Lines) sub.Channel.Writer.TryWrite(line);
            sub.Position = news.Position;
        }
    }

    /// <summary>
    /// Register a WebSocket client for log streaming on a service.
    /// Blocks until the socket closes or the token is cancelled.
    /// Each client gets its own channel for independent fan-out.
    /// <paramref name="after"/> is the log position the client already has.
    /// </summary>
    public async Task StreamAsync(string serviceId, WebSocket socket, CancellationToken ct, long? after = null)
    {
        var key = serviceId.ToLowerInvariant();
        var sub = new SubscriberChannel(socket) { Position = after };

        Subscribe(key, sub);

        try
        {
            var reader = sub.Channel.Reader;
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                string line;
                try
                {
                    line = await reader.ReadAsync(ct);
                }
                catch (OperationCanceledException) { break; }
                catch (ChannelClosedException) { break; }

                if (socket.State != WebSocketState.Open) break;

                var payload = JsonSerializer.Serialize(new { line, ts = DateTime.UtcNow });
                var bytes = Encoding.UTF8.GetBytes(payload);
                try
                {
                    await socket.SendAsync(
                        new ArraySegment<byte>(bytes),
                        WebSocketMessageType.Text,
                        endOfMessage: true,
                        ct);
                }
                catch { break; }
            }
        }
        finally
        {
            sub.Channel.Writer.TryComplete();
            Unsubscribe(key, sub);

            if (socket.State == WebSocketState.Open)
            {
                try
                {
                    // CloseAsync waits for the client's answer, which may never come.
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", limit.Token);
                }
                catch { /* best-effort close */ }
            }
        }
    }

    private void Subscribe(string key, SubscriberChannel sub)
    {
        lock (_membershipLock)
        {
            _subscribers.GetOrAdd(key, static _ => new ConcurrentDictionary<SubscriberChannel, byte>())
                .TryAdd(sub, 0);
        }
    }

    private void Unsubscribe(string key, SubscriberChannel sub)
    {
        lock (_membershipLock)
        {
            if (!_subscribers.TryGetValue(key, out var set)) return;
            set.TryRemove(sub, out _);
            // Drop the key once the last subscriber leaves so a service that
            // churns subscribers does not keep an empty set around forever.
            if (set.IsEmpty)
                _subscribers.TryRemove(new KeyValuePair<string, ConcurrentDictionary<SubscriberChannel, byte>>(key, set));
        }
    }

    public int SubscriberCount(string serviceId)
    {
        var key = serviceId.ToLowerInvariant();
        return _subscribers.TryGetValue(key, out var set) ? set.Count : 0;
    }

    /// <summary>Number of service ids that currently have at least one subscriber.</summary>
    internal int ServiceKeyCount => _subscribers.Count;

    public void Dispose()
    {
        lock (_membershipLock)
        {
            foreach (var set in _subscribers.Values)
                foreach (var sub in set.Keys)
                    sub.Channel.Writer.TryComplete();
            _subscribers.Clear();
        }
    }

    private sealed class SubscriberChannel
    {
        public WebSocket Socket { get; }
        /// <summary>First line the client has not had. Written only by the tailer once subscribed.</summary>
        public long? Position { get; set; }
        public Channel<string> Channel { get; } = System.Threading.Channels.Channel.CreateBounded<string>(
            new BoundedChannelOptions(2000) { FullMode = BoundedChannelFullMode.DropOldest });

        public SubscriberChannel(WebSocket socket) => Socket = socket;
    }
}
