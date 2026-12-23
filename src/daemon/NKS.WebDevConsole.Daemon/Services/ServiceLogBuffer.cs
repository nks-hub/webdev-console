using System.Collections.Concurrent;
using NKS.WebDevConsole.Core.Interfaces;

namespace NKS.WebDevConsole.Daemon.Services;

/// <summary>
/// Consecutive log lines. <paramref name="Position"/> is the number of the
/// line that will follow them, so the next read can continue from there.
/// </summary>
public sealed record LogSlice(IReadOnlyList<string> Lines, long Position);

/// <summary>
/// The daemon's copy of each service's recent log lines. Several plugins
/// (Mailpit, Redis, PostgreSQL, Caddy, Node, Cloudflare) hand out their log
/// from a queue, so <see cref="IServiceModule.GetLogsAsync"/> removes what it
/// returns: the first viewer got the history and every later one an empty
/// log. Other plugins return a tail window that repeats earlier lines. All
/// log reads go through here, so every reader sees the same history either way,
/// and numbered lines let each reader keep its own place in it.
/// </summary>
public sealed class ServiceLogBuffer
{
    private const int Capacity = 2000;

    // Numbering starts at the clock, so a position from an earlier daemon run
    // is always older than anything numbered by this one.
    private readonly long _start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private readonly ConcurrentDictionary<string, Log> _logs = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Log(long start)
    {
        public readonly SemaphoreSlim ReadGate = new(1, 1);
        public readonly List<string> Lines = [];
        public long Next = start;
    }

    private Log Of(string serviceId) => _logs.GetOrAdd(serviceId, _ => new Log(_start));

    /// <summary>Reads the module's log and keeps the lines not seen before.</summary>
    public async Task PullAsync(IServiceModule module, CancellationToken ct)
    {
        var log = Of(module.ServiceId);
        // An older read merged after a newer one would look like a rotated log.
        await log.ReadGate.WaitAsync(ct);
        try
        {
            // Always the whole window: a longer read after a shorter one could not
            // be told from new lines.
            var read = await module.GetLogsAsync(Capacity, ct);
            lock (log.Lines)
            {
                // A tail window overlaps what is already kept; a drained queue does not.
                var tail = log.Lines.GetRange(Math.Max(0, log.Lines.Count - read.Count), Math.Min(read.Count, log.Lines.Count));
                var fresh = ServiceLogTailer.NewLines(tail, read);
                log.Lines.AddRange(fresh);
                log.Next += fresh.Count;
                if (log.Lines.Count > Capacity) log.Lines.RemoveRange(0, log.Lines.Count - Capacity);
            }
        }
        finally
        {
            log.ReadGate.Release();
        }
    }

    /// <summary>Reads the module's log, then returns the last <paramref name="lines"/> lines kept for it.</summary>
    public async Task<LogSlice> TailAsync(IServiceModule module, int lines, CancellationToken ct)
    {
        await PullAsync(module, ct);
        var log = Of(module.ServiceId);
        lock (log.Lines) return new LogSlice(log.Lines.TakeLast(Math.Max(lines, 0)).ToList(), log.Next);
    }

    /// <summary>
    /// Kept lines from <paramref name="position"/> on. No position, or one this
    /// daemon run never handed out, starts at the end of the log.
    /// </summary>
    public LogSlice Since(string serviceId, long? position)
    {
        var log = Of(serviceId);
        lock (log.Lines)
        {
            if (position is not { } from || from < _start || from >= log.Next) return new LogSlice([], log.Next);
            return new LogSlice(log.Lines.TakeLast((int)Math.Min(log.Next - from, Capacity)).ToList(), log.Next);
        }
    }
}
