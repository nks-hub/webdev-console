using System.Text.RegularExpressions;

namespace NKS.WebDevConsole.Daemon.Hosts;

/// <summary>
/// The part of the hosts file between the WDC markers. Everything outside it belongs to the
/// user and is carried over byte for byte (apart from blank lines next to the block).
/// </summary>
internal static class ManagedHostsBlock
{
    internal const string Begin = "# BEGIN NKS WebDev Console";
    internal const string End = "# END NKS WebDev Console";

    internal sealed record Parts(string Before, IReadOnlyList<string> Rows, string After);

    private static readonly Regex LinePattern = new(@"[^\n]*\n|[^\n]+$", RegexOptions.Compiled);
    private static readonly Regex DefaultRow = new(@"^127\.0\.0\.1\t(\S+)$", RegexOptions.Compiled);

    /// <summary>
    /// Splits the file around the block. A begin marker without its end marker owns only the
    /// rows directly below it that WDC wrote for <paramref name="ownDomains"/>; taking everything
    /// up to a later end marker would delete the user's lines in between.
    /// </summary>
    internal static Parts Split(string content, IReadOnlyCollection<string> ownDomains)
    {
        var lines = LinePattern.Matches(content).Select(m => m.Value).ToList();
        var own = ownDomains.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var before = new List<string>();
        var rows = new List<string>();
        var after = new List<string>();
        var current = before;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i].Trim();
            if (line == End) continue;
            if (line != Begin) { current.Add(lines[i]); continue; }

            current = after;
            var end = EndOf(lines, i);
            if (end > 0)
            {
                rows.AddRange(lines.Skip(i + 1).Take(end - i - 1).Select(l => l.Trim()));
                i = end;
                continue;
            }
            while (i + 1 < lines.Count && DefaultRow.Match(lines[i + 1].Trim()) is { Success: true } m && own.Contains(m.Groups[1].Value))
                rows.Add(lines[++i].Trim());
        }
        return new Parts(string.Concat(before), rows, string.Concat(after));
    }

    /// <summary>Index of the end marker that closes the begin marker at <paramref name="begin"/>, or -1.</summary>
    internal static int EndOf(IReadOnlyList<string> lines, int begin)
    {
        for (var i = begin + 1; i < lines.Count; i++)
        {
            var line = lines[i].Trim();
            if (line == End) return i;
            if (line == Begin) return -1;
        }
        return -1;
    }

    /// <summary>Puts a new block (none when <paramref name="rows"/> is empty) in the place of the old one.</summary>
    internal static string Compose(Parts parts, IReadOnlyCollection<string> rows)
    {
        var block = rows.Count == 0 ? "" : string.Join(Environment.NewLine, [Begin, .. rows, End]);
        var pieces = new[] { parts.Before.TrimEnd(), block, parts.After.Trim('\r', '\n').TrimEnd() }.Where(p => p.Length > 0).ToList();
        return pieces.Count == 0 ? "" : string.Join(Environment.NewLine + Environment.NewLine, pieces) + Environment.NewLine;
    }

    /// <summary>
    /// Rows for the given domains. A row the user changed in the hosts editor (turned off, sent
    /// to another address, commented) stays as it is.
    /// </summary>
    internal static List<string> RowsFor(IReadOnlyList<string> existingRows, IEnumerable<string> domains)
    {
        var changed = HostsEndpoints.ParseHostsEntries(string.Join('\n', [Begin, .. existingRows, End]))
            .GroupBy(e => e.Hostname, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Any(e => !e.Enabled || e.Ip != "127.0.0.1" || e.Comment is not null))
            .ToDictionary(g => g.Key, g => g.Select(e => Row(e.Enabled, e.Ip, e.Hostname, e.Comment)).Distinct().ToList(), StringComparer.OrdinalIgnoreCase);
        return domains.SelectMany(d => changed.TryGetValue(d, out var rows) ? rows : [Row(true, "127.0.0.1", d, null)]).ToList();
    }

    internal static string Row(bool enabled, string ip, string hostname, string? comment) =>
        $"{(enabled ? "" : "# ")}{ip.Trim()}\t{hostname.Trim()}{(string.IsNullOrWhiteSpace(comment) ? "" : $" # {comment.Trim()}")}";
}
