using NKS.WebDevConsole.Daemon.Sites;

namespace NKS.WebDevConsole.Daemon.Hosts;

/// <summary>
/// Route registrations for the /api/hosts surface, plus the hosts-file
/// parsing and elevation helpers they own.
///
/// Lifted verbatim out of Program.cs, which carried all 191 endpoints inline.
/// </summary>
internal static class HostsEndpoints
{
    /// <summary>Set on GET /api/hosts when the file is empty, which a file of comments only is not.</summary>
    internal const string BlankFileHeader = "X-Hosts-Blank";

    /// <summary>Where <c>POST /api/hosts/backup</c> writes its <c>hosts-*.bak</c> copies.</summary>
    internal static string HostsBackupsDir =>
        Path.Combine(NKS.WebDevConsole.Core.Services.WdcPaths.BackupsRoot, "hosts");

    /// <summary>
    /// Resolves the <c>path</c> of a hosts restore request. Only a
    /// <c>hosts-*.bak</c> file directly inside <paramref name="backupsDir"/> is
    /// accepted; anything else (another folder, a traversal, a different file
    /// name) returns null so the hosts file can never be overwritten with an
    /// arbitrary file the daemon can read.
    /// </summary>
    internal static string? ResolveBackupPath(string path, string backupsDir)
    {
        string full;
        try { full = Path.GetFullPath(path, backupsDir); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }

        if (!NKS.WebDevConsole.Daemon.Config.PathContainment.IsUnder(backupsDir, full))
            return null;
        var dir = Path.GetDirectoryName(full);
        if (dir is null || !string.Equals(
                Path.TrimEndingDirectorySeparator(dir),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(backupsDir)),
                OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return null;
        var name = Path.GetFileName(full);
        return name.StartsWith("hosts-", StringComparison.OrdinalIgnoreCase)
               && name.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)
            ? full
            : null;
    }

    // F82 helper: detect IP-like tokens so ParseHostsEntries can skip
    // comment headers (`## MAMP PRO hosts`) that would otherwise be
    // parsed as ip="MAMP" hostname="PRO".
    private static bool LooksLikeIp(string token)
    {
        if (string.IsNullOrEmpty(token)) return false;
        // IPv6 has at least one ':' and no spaces.
        if (token.Contains(':')) return true;
        // IPv4 dotted-quad: 4 dot-separated decimal octets 0-255.
        var octets = token.Split('.');
        if (octets.Length != 4) return false;
        foreach (var o in octets)
        {
            if (!byte.TryParse(o, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out _))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Parses the hosts file into entries. Commented-out lines count only inside
    /// the WDC block (as disabled WDC entries); outside it they are plain
    /// comments, e.g. the rhino.acme.com samples in the stock Windows file.
    /// </summary>
    internal static List<HostsEntryDto> ParseHostsEntries(string content)
    {
        // Well-known external entries that ship with Windows
        var windowsDefaults = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "localhost", "ip6-localhost", "ip6-loopback", "broadcasthost",
        };
        var windowsDefaultIps = new HashSet<string> { "127.0.0.1", "::1", "255.255.255.255", "fe80::1%lo0" };

        var entries = new List<HostsEntryDto>();
        var lines = content.Split('\n');
        bool inWdc = false;

        for (int i = 0; i < lines.Length; i++)
        {
            var raw = lines[i].TrimEnd('\r');
            var trimmed = raw.Trim();

            if (trimmed == ManagedHostsBlock.Begin) { inWdc = ManagedHostsBlock.EndOf(lines, i) > 0; continue; }
            if (trimmed == ManagedHostsBlock.End)   { inWdc = false; continue; }

            // Skip fully-empty lines
            if (trimmed.Length == 0) continue;

            bool enabled = !trimmed.StartsWith('#');
            if (!enabled && !inWdc) continue;
            var working = enabled ? trimmed : trimmed.TrimStart('#').Trim();

            // Extract inline comment
            string? comment = null;
            var commentIdx = working.IndexOf('#');
            if (commentIdx >= 0)
            {
                comment = working[(commentIdx + 1)..].Trim();
                if (comment.Length == 0) comment = null;
                working = working[..commentIdx].Trim();
            }

            var parts = working.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;

            var ip = parts[0];
            // F82: reject lines whose first token doesn't look like an IP. MAMP /
            // XAMPP dump section headers like `## MAMP PRO hosts` into the file —
            // after strip-# + trim the working content becomes `MAMP PRO hosts`
            // and the old parser happily created an entry with ip="MAMP"
            // hostname="PRO", which is the "bordel" showing up in the UI table.
            // Treat such lines as pure comments (skip them). IPv4 dotted-quad OR
            // any token with a colon (IPv6) is accepted; everything else is junk.
            if (!LooksLikeIp(ip)) continue;

            for (int j = 1; j < parts.Length; j++)
            {
                var hostname = parts[j];
                string source;
                if (inWdc)
                    source = "wdc";
                else if (windowsDefaults.Contains(hostname) || windowsDefaultIps.Contains(ip))
                    source = "external";
                else
                    source = "custom";

                entries.Add(new HostsEntryDto(
                    Enabled:    enabled,
                    Ip:         ip,
                    Hostname:   hostname,
                    Source:     source,
                    Comment:    comment,
                    LineNumber: i + 1));
            }
        }
        return entries;
    }

    /// <summary>
    /// New hosts content for an apply request. The WDC block is rebuilt from
    /// the request's wdc rows. Outside the block only new rows (no
    /// <c>LineNumber</c>, not in the file yet) are appended; existing lines are
    /// never rewritten, so a changed existing row is counted in
    /// <c>NotApplied</c> instead of being added as a duplicate.
    /// </summary>
    internal static (string Content, int Added, int NotApplied) BuildAppliedContent(
        string content, IReadOnlyList<HostsApplyEntry> requestEntries)
    {
        var wdcRows = requestEntries.Where(e => e.Source == "wdc")
            .Select(e => ManagedHostsBlock.Row(e.Enabled, e.Ip, e.Hostname, e.Comment)).ToList();

        static string Key(string ip, string host) => $"{ip.Trim()}\u0000{host.Trim()}".ToLowerInvariant();
        var existingOutside = ParseHostsEntries(content).Where(x => x.Source != "wdc").ToList();
        var existingKeys = existingOutside.Select(x => Key(x.Ip, x.Hostname)).ToHashSet();
        var requested = requestEntries.Where(e => e.Source != "wdc").ToList();
        var addedLines = new List<string>();
        foreach (var e in requested.Where(q => (q.LineNumber is null or <= 0) && !existingKeys.Contains(Key(q.Ip, q.Hostname))))
        {
            addedLines.Add(ManagedHostsBlock.Row(e.Enabled, e.Ip, e.Hostname, e.Comment));
            existingKeys.Add(Key(e.Ip, e.Hostname));
        }
        var requestedByKey = requested
            .GroupBy(e => Key(e.Ip, e.Hostname))
            .ToDictionary(g => g.Key, g => g.First());
        var notApplied = existingOutside.Count(x =>
            !requestedByKey.TryGetValue(Key(x.Ip, x.Hostname), out var r)
            || r.Enabled != x.Enabled
            || !string.Equals((r.Comment ?? "").Trim(), x.Comment ?? "", StringComparison.Ordinal));
        // Existing rows whose ip/hostname were edited no longer match any line.
        var fileKeys = existingOutside.Select(x => Key(x.Ip, x.Hostname)).ToHashSet();
        notApplied += requested.Count(e => e.LineNumber > 0 && !fileKeys.Contains(Key(e.Ip, e.Hostname)));

        var parts = ManagedHostsBlock.Split(content, ownDomains: []);
        if (addedLines.Count > 0)
        {
            var before = parts.Before.TrimEnd();
            parts = parts with { Before = string.Join(Environment.NewLine, before.Length > 0 ? [before, .. addedLines] : addedLines) };
        }
        return (ManagedHostsBlock.Compose(parts, wdcRows), addedLines.Count, notApplied);
    }

    /// <summary>
    /// True when the WDC block in <paramref name="content"/> still has the rows the client started from.
    /// Applying rebuilds the whole block, so rows a site added since would silently disappear.
    /// </summary>
    internal static bool BlockMatches(string content, IReadOnlyList<HostsApplyEntry> baseline)
    {
        static string Row(bool enabled, string ip, string host, string? comment) =>
            $"{enabled}\0{ip.Trim()}\0{host.Trim()}\0{comment?.Trim()}".ToLowerInvariant();
        return ParseHostsEntries(content).Where(e => e.Source == "wdc")
            .Select(e => Row(e.Enabled, e.Ip, e.Hostname, e.Comment)).ToHashSet()
            .SetEquals(baseline.Where(e => e.Source == "wdc").Select(e => Row(e.Enabled, e.Ip, e.Hostname, e.Comment)));
    }

    /// <summary>
    /// Number of the first line that is neither blank, a comment nor "address host...", or null. Restoring
    /// some other text file would leave the PC without name resolution for the sites.
    /// </summary>
    internal static int? FirstInvalidLine(string content)
    {
        var lines = content.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Contains('\0')) return i + 1;
            var line = lines[i].Split('#')[0].Trim().TrimStart('\uFEFF');
            if (line.Length == 0) continue;
            var tokens = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 2 || !LooksLikeIp(tokens[0])) return i + 1;
        }
        return null;
    }

    public static void MapHostsEndpoints(this WebApplication app)
    {
        static string GetHostsPath() => HostsFileWriter.SystemPath;

        static IResult? SaveProblem(HostsWriteOutcome outcome) => outcome switch
        {
            HostsWriteOutcome.Written => null,
            HostsWriteOutcome.Skipped => Results.Problem("Hosts file writes are turned off (NKS_WDC_SKIP_HOSTS_UAC).", statusCode: 409),
            _ => Results.Json(new { error = "The hosts file was not changed: administrator permission was not given." }, statusCode: 403),
        };

        static bool IsIpValid(string ip)
        {
            return System.Net.IPAddress.TryParse(ip.Trim(), out _);
        }

        static bool IsHostnameValid(string h)
        {
            if (string.IsNullOrWhiteSpace(h)) return false;
            h = h.Trim();
            if (h.Length > 253) return false;
            return System.Text.RegularExpressions.Regex.IsMatch(
                h, @"^[a-zA-Z0-9_]([a-zA-Z0-9_\-]{0,61}[a-zA-Z0-9_])?(\.[a-zA-Z0-9_]([a-zA-Z0-9_\-]{0,61}[a-zA-Z0-9_])?)*$");
        }

        app.MapGet("/api/hosts", async (HttpContext ctx) =>
        {
            var hostsPath = GetHostsPath();
            if (!File.Exists(hostsPath))
                return Results.Problem("Hosts file not found");

            try
            {
                var (content, _) = await HostsFileWriter.ReadAsync(hostsPath);
                if (string.IsNullOrWhiteSpace(content)) ctx.Response.Headers[BlankFileHeader] = "true";
                return Results.Ok(ParseHostsEntries(content));
            }
            catch (Exception ex)
            {
                return Results.Problem($"Cannot read hosts file: {ex.Message}");
            }
        });

        app.MapPost("/api/hosts/apply", async (HttpContext ctx, ILoggerFactory lf) =>
        {
            HostsApplyRequest? req;
            try { req = await ctx.Request.ReadFromJsonAsync<HostsApplyRequest>(); }
            catch { return Results.BadRequest(new { error = "Invalid JSON body" }); }

            if (req?.Entries is null)
                return Results.BadRequest(new { error = "Missing entries array" });

            // Rows already in the file outside the WDC block are never written, so an unusual
            // one of the user's must not stand in the way.
            foreach (var e in req.Entries.Where(e => e.Source == "wdc" || e.LineNumber is null or <= 0))
            {
                if (!IsIpValid(e.Ip))
                    return Results.BadRequest(new { error = $"Invalid IP: {e.Ip}" });
                if (!IsHostnameValid(e.Hostname))
                    return Results.BadRequest(new { error = $"Invalid hostname: {e.Hostname}" });
                // A CR/LF (or another control char) in a comment would end the line
                // and let the request append arbitrary entries to the hosts file.
                // TAB is allowed: GET returns comments with inner tabs verbatim.
                if (e.Comment is not null && e.Comment.Any(c => c != '\t' && char.IsControl(c)))
                    return Results.BadRequest(new { error = $"Invalid comment for {e.Hostname}" });
            }

            var hostsPath = GetHostsPath();

            // Held across read → rewrite → write so a concurrent site apply
            // cannot write back hosts content read before this save.
            // A site apply holds the gate while it waits for UAC; don't hang the request behind it.
            if (!await HostsFileWriter.Gate.WaitAsync(TimeSpan.FromSeconds(30), ctx.RequestAborted))
                return Results.Problem("The hosts file is busy (a site apply may be waiting for elevation). Try again.", statusCode: 409);
            try
            {
                var (content, encoding) = await HostsFileWriter.ReadAsync(hostsPath);
                if (req.Baseline is not null && !BlockMatches(content, req.Baseline))
                    return Results.Json(
                        new { error = "The hosts file has changed since it was loaded.", reason = "changed" }, statusCode: 409);
                var (newContent, added, notApplied) = BuildAppliedContent(content, req.Entries);

                // Safety check
                if (newContent.Length < content.Length / 4 && content.Length > 200)
                    return Results.Problem("Safety abort: new content suspiciously small");

                if (newContent != content
                    && SaveProblem(await HostsFileWriter.SaveAsync(hostsPath, newContent, encoding, lf.CreateLogger("Hosts"))) is { } problem)
                    return problem;

                return Results.Ok(new { applied = true, entryCount = req.Entries.Count, added, notApplied });
            }
            catch (Exception ex)
            {
                return Results.Problem($"Failed to apply hosts: {ex.Message}");
            }
            finally
            {
                HostsFileWriter.Gate.Release();
            }
        });

        app.MapPost("/api/hosts/backup", () =>
        {
            var hostsPath = GetHostsPath();
            if (!File.Exists(hostsPath))
                return Results.NotFound(new { error = "Hosts file not found" });

            var backupsDir = HostsBackupsDir;
            Directory.CreateDirectory(backupsDir);

            var ts = DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssZ");
            var destPath = Path.Combine(backupsDir, $"hosts-{ts}.bak");

            try
            {
                File.Copy(hostsPath, destPath, overwrite: false);
                return Results.Ok(new { path = destPath, timestamp = ts });
            }
            catch (Exception ex)
            {
                return Results.Problem($"Backup failed: {ex.Message}");
            }
        });

        app.MapPost("/api/hosts/restore", async (HttpContext ctx, ILoggerFactory lf) =>
        {
            HostsRestoreRequest? req;
            try { req = await ctx.Request.ReadFromJsonAsync<HostsRestoreRequest>(); }
            catch { return Results.BadRequest(new { error = "Invalid JSON body" }); }

            if (req is null || (string.IsNullOrWhiteSpace(req.Path) && string.IsNullOrWhiteSpace(req.Content)))
                return Results.BadRequest(new { error = "Provide path or content" });

            // F58: Clamp content size to 10 MiB — defense-in-depth against malicious
            // or accidental oversized upload. A real hosts file is never more than a
            // few hundred KiB; anything north of 10 MiB is a bug or abuse.
            const int MaxHostsBytes = 10 * 1024 * 1024;

            var hostsPath = GetHostsPath();
            // A site apply holds the gate while it waits for UAC; don't hang the request behind it.
            if (!await HostsFileWriter.Gate.WaitAsync(TimeSpan.FromSeconds(30), ctx.RequestAborted))
                return Results.Problem("The hosts file is busy (a site apply may be waiting for elevation). Try again.", statusCode: 409);
            try
            {
                string newContent;
                System.Text.Encoding encoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                if (!string.IsNullOrWhiteSpace(req.Path))
                {
                    var backupPath = ResolveBackupPath(req.Path, HostsBackupsDir);
                    if (backupPath is null)
                        return Results.BadRequest(new { error = "path must name a hosts backup (hosts-*.bak) in the WDC hosts backup folder" });
                    if (!File.Exists(backupPath))
                        return Results.NotFound(new { error = $"Backup file not found: {req.Path}" });
                    var fi = new FileInfo(backupPath);
                    if (fi.LinkTarget is not null)
                        return Results.BadRequest(new { error = "Backup file must not be a link" });
                    if (fi.Length > MaxHostsBytes)
                        return Results.BadRequest(new { error = $"Backup file too large ({fi.Length} bytes, max {MaxHostsBytes})" });
                    (newContent, encoding) = await HostsFileWriter.ReadAsync(backupPath);
                }
                else
                {
                    if (req.Content!.Length > MaxHostsBytes)
                        return Results.BadRequest(new { error = $"Content too large ({req.Content.Length} chars, max {MaxHostsBytes})" });
                    newContent = req.Content!;
                }

                if (FirstInvalidLine(newContent) is { } invalid)
                    return Results.BadRequest(new { error = $"This is not a hosts file: line {invalid} is not an address followed by a name." });

                if (SaveProblem(await HostsFileWriter.SaveAsync(hostsPath, newContent, encoding, lf.CreateLogger("Hosts"))) is { } problem)
                    return problem;

                return Results.Ok(new { restored = true });
            }
            catch (Exception ex)
            {
                return Results.Problem($"Restore failed: {ex.Message}");
            }
            finally
            {
                HostsFileWriter.Gate.Release();
            }
        });
    }
}
