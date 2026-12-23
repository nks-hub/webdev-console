using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NKS.WebDevConsole.Core.Interfaces;

namespace NKS.WebDevConsole.Daemon.Services;

/// <summary>
/// Streams new log lines of plugin-managed services (Apache, MySQL, PHP,
/// Redis, …) to the UI.
///
/// Those services run their own processes and only expose
/// <see cref="IServiceModule.GetLogsAsync"/>; nothing ever pushed their
/// output, so the log viewer showed the initial history and then stayed
/// silent, and the per-service WebSocket stream never received a line.
/// This tails each module's log window every couple of seconds, but only
/// while someone is listening (an open log viewer that renewed its
/// <see cref="Watch"/> lease, or WebSocket subscribers for that service),
/// and forwards the lines that are new since the last poll
/// as <c>log</c> SSE events and to <see cref="WebSocketLogStreamer"/>.
/// </summary>
public sealed class ServiceLogTailer : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan WatchLease = TimeSpan.FromSeconds(30);

    private readonly IServiceProvider _sp;
    private readonly SseService _sse;
    private readonly WebSocketLogStreamer _streamer;
    private readonly ILogger<ServiceLogTailer> _logger;
    private readonly ServiceLogBuffer _buffer;
    private readonly ConcurrentDictionary<string, ViewerLease> _viewers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Open log viewers of one service and the first line one of them still misses.</summary>
    private sealed record ViewerLease(DateTime Until, long? Position)
    {
        public bool IsOpen => Until > DateTime.UtcNow;
    }

    public ServiceLogTailer(IServiceProvider sp, SseService sse, WebSocketLogStreamer streamer, ILogger<ServiceLogTailer> logger, ServiceLogBuffer? buffer = null)
    {
        _sp = sp;
        _sse = sse;
        _streamer = streamer;
        _logger = logger;
        _buffer = buffer ?? new ServiceLogBuffer();
    }

    /// <summary>
    /// A log viewer for <paramref name="serviceId"/> is open; it renews this
    /// while it stays open, and the lease lapses on its own when it closes.
    /// <paramref name="after"/> is the position the viewer has read up to. Events
    /// go to every viewer, so the one furthest behind decides what is sent and
    /// the others skip the numbers they already have.
    /// </summary>
    public void Watch(string serviceId, long? after = null)
    {
        var until = DateTime.UtcNow + WatchLease;
        _viewers.AddOrUpdate(serviceId,
            _ => new ViewerLease(until, after),
            (_, open) => new ViewerLease(until, !open.IsOpen || open.Position is null ? after
                : after is null ? open.Position : Math.Min(open.Position.Value, after.Value)));
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await TickAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { _logger.LogDebug(ex, "Service log tail tick failed"); }

            try { await Task.Delay(Interval, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    internal async Task TickAsync(CancellationToken ct)
    {
        // The UI log viewer reads the shared /api/events stream, which the
        // app keeps open all the time, so an SSE client alone is no listener:
        // the viewer also holds a Watch lease for its service. WebSocket
        // subscribers are tracked per service.
        var sseClients = _sse.ClientCount > 0;
        foreach (var module in _sp.GetServices<IServiceModule>())
        {
            var id = module.ServiceId;
            var lease = sseClients && _viewers.TryGetValue(id, out var open) && open.IsOpen ? open : null;
            var wsListening = _streamer.SubscriberCount(id) > 0;
            if (lease is null && !wsListening) continue;

            try { await _buffer.PullAsync(module, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Reading the log window of {ServiceId} failed", id);
                continue;
            }

            if (wsListening) _streamer.Deliver(id, position => _buffer.Since(id, position));
            if (lease is null) continue;

            var news = _buffer.Since(id, lease.Position);
            var seq = news.Position - news.Lines.Count;
            foreach (var line in news.Lines)
                await _sse.BroadcastAsync("log", new { serviceId = id, level = "info", message = line, seq = seq++ });
            // A viewer that renewed meanwhile may need older lines; its lease stays as it is.
            _viewers.TryUpdate(id, lease with { Position = news.Position }, lease);
        }
    }

    /// <summary>
    /// Lines in <paramref name="next"/> that follow the longest suffix of
    /// <paramref name="previous"/> appearing as a prefix of <paramref name="next"/>
    /// (both are tail windows of the same log). No overlap means the log
    /// rotated or more than a full window was written: everything is new.
    /// Window content alone cannot tell "unchanged" from "the same lines were
    /// appended again" once a full window is periodic (for example all lines
    /// identical); such repeats are not reported.
    /// </summary>
    public static IReadOnlyList<string> NewLines(IReadOnlyList<string> previous, IReadOnlyList<string> next)
    {
        if (next.Count == 0) return Array.Empty<string>();
        if (previous.Count == 0) return next;
        for (var overlap = Math.Min(previous.Count, next.Count); overlap > 0; overlap--)
        {
            var match = true;
            for (var i = 0; i < overlap && match; i++)
                match = string.Equals(previous[previous.Count - overlap + i], next[i], StringComparison.Ordinal);
            if (match)
                return next.Skip(overlap).ToList();
        }
        return next;
    }
}
