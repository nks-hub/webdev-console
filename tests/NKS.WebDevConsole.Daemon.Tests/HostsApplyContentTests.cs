using NKS.WebDevConsole.Daemon.Hosts;

namespace NKS.WebDevConsole.Daemon.Tests;

/// <summary>
/// Pure-string tests for hosts parsing and the apply rewrite. Nothing here
/// touches a real hosts file.
/// </summary>
public sealed class HostsApplyContentTests
{
    private const string StockWindowsHosts =
        "# Copyright (c) 1993-2009 Microsoft Corp.\r\n" +
        "#\r\n" +
        "#      102.54.94.97     rhino.acme.com          # source server\r\n" +
        "#       38.25.63.10     x.acme.com              # x client host\r\n" +
        "\r\n" +
        "# localhost name resolution is handled within DNS itself.\r\n" +
        "#\t127.0.0.1       localhost\r\n" +
        "#\t::1             localhost\r\n" +
        "10.0.0.7 intranet.loc api.intranet.loc\r\n" +
        "\r\n" +
        "# BEGIN NKS WebDev Console\r\n" +
        "127.0.0.1\tshop.loc\r\n" +
        "# 127.0.0.1\told.loc\r\n" +
        "# END NKS WebDev Console\r\n";

    [Fact]
    public void Parse_IgnoresCommentedSampleLinesOutsideTheWdcBlock()
    {
        var entries = HostsEndpoints.ParseHostsEntries(StockWindowsHosts);

        Assert.DoesNotContain(entries, e => e.Hostname.EndsWith("acme.com"));
        Assert.DoesNotContain(entries, e => e.Hostname == "localhost");
        Assert.Equal(new[] { "intranet.loc", "api.intranet.loc" },
            entries.Where(e => e.Source == "custom").Select(e => e.Hostname));
        var wdc = entries.Where(e => e.Source == "wdc").ToList();
        Assert.Equal(2, wdc.Count);
        Assert.False(wdc.Single(e => e.Hostname == "old.loc").Enabled);
    }

    private static List<HostsApplyEntry> RoundTrip(string content) =>
        HostsEndpoints.ParseHostsEntries(content)
            .Select(e => new HostsApplyEntry(e.Enabled, e.Ip, e.Hostname, e.Source, e.Comment, e.LineNumber))
            .ToList();

    [Fact]
    public void Apply_EditedExistingRow_IsReportedNotAppendedAsADuplicate()
    {
        var entries = RoundTrip(StockWindowsHosts);
        var i = entries.FindIndex(e => e.Hostname == "intranet.loc");
        entries[i] = entries[i] with { Ip = "10.0.0.8" };

        var (content, added, notApplied) = HostsEndpoints.BuildAppliedContent(StockWindowsHosts, entries);

        Assert.Equal(0, added);
        Assert.Equal(2, notApplied); // the untouched old line plus the edit that was not written
        Assert.DoesNotContain("10.0.0.8", content);
        Assert.Single(content.Split('\n'), l => l.Contains("intranet.loc api.intranet.loc"));
    }

    [Fact]
    public void Apply_NewRow_IsAppendedOnceAndAgainIsANoOp()
    {
        var entries = RoundTrip(StockWindowsHosts);
        entries.Add(new HostsApplyEntry(true, "127.0.0.1", "tool.loc", "custom", null));

        var (first, added, notApplied) = HostsEndpoints.BuildAppliedContent(StockWindowsHosts, entries);
        var (second, addedAgain, _) = HostsEndpoints.BuildAppliedContent(first, RoundTrip(first));

        Assert.Equal(1, added);
        Assert.Equal(0, notApplied);
        Assert.Equal(0, addedAgain);
        Assert.Single(second.Split('\n'), l => l.Contains("tool.loc"));
        Assert.Contains("rhino.acme.com", second); // stock comments survive untouched
    }

    [Theory]
    [InlineData("# comment\r\n127.0.0.1 a.loc b.loc # note\r\n\r\n::1\tlocalhost\r\nfe80::1%lo0 localhost\r\n", null)]
    [InlineData("127.0.0.1 a.loc\nhello world\n", 2)]
    [InlineData("127.0.0.1\n", 1)]
    [InlineData("{\n  \"name\": 1\n}", 1)]
    [InlineData("127.0.0.1 a\0b.loc", 1)]
    public void Restore_AcceptsOnlyAHostsFile(string content, int? invalidLine) =>
        Assert.Equal(invalidLine, HostsEndpoints.FirstInvalidLine(content));

    [Fact]
    public async Task ReadAndWrite_KeepBytesOfAnOldCodePage_AndTheFilesAccessRights()
    {
        var path = Path.Combine(Path.GetTempPath(), "nks-hosts-" + Guid.NewGuid().ToString("N"));
        try
        {
            var original = System.Text.Encoding.Latin1.GetBytes("127.0.0.1\tlocalhost # \u00F8\u00E8\r\n");
            await File.WriteAllBytesAsync(path, original);
            if (OperatingSystem.IsWindows())
            {
                var file = new FileInfo(path);
                var security = System.IO.FileSystemAclExtensions.GetAccessControl(file);
                security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinGuestsSid, null),
                    System.Security.AccessControl.FileSystemRights.Read, System.Security.AccessControl.AccessControlType.Allow));
                System.IO.FileSystemAclExtensions.SetAccessControl(file, security);
            }

            var (content, encoding) = await HostsFileWriter.ReadAsync(path);
            await HostsFileWriter.WriteAsync(path, content + "127.0.0.1\ta.loc\r\n", encoding);

            Assert.Equal(original.Concat(System.Text.Encoding.ASCII.GetBytes("127.0.0.1\ta.loc\r\n")), await File.ReadAllBytesAsync(path));
            if (OperatingSystem.IsWindows())
                Assert.Contains("BG", System.IO.FileSystemAclExtensions.GetAccessControl(new FileInfo(path))
                    .GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ElevatedScript_WritesTheExactBytes_KeepsABackup_AndRefusesAChangedFile()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory("nks-hosts-'q ").FullName;
        try
        {
            var hosts = Path.Combine(dir, "hosts");
            var script = Path.Combine(dir, "update.ps1");
            var old = "127.0.0.1\tlocalhost # $(throw 'x') `\"@\r\n"u8.ToArray();
            var updated = System.Text.Encoding.UTF8.GetBytes("127.0.0.1\ta.loc # čeština '@ $env:PATH\r\n");
            await File.WriteAllBytesAsync(hosts, old);
            await File.WriteAllTextAsync(script, HostsFileWriter.ElevatedScript(hosts, old, updated));

            Assert.Equal(0, await RunAsync());
            Assert.Equal(updated, await File.ReadAllBytesAsync(hosts));
            Assert.Equal(old, await File.ReadAllBytesAsync(hosts + ".wdc-backup.1"));
            // The file is no longer the one the content was made from.
            Assert.Equal(4, await RunAsync());

            async Task<int> RunAsync()
            {
                using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powershell.exe",
                    $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\"") { UseShellExecute = false, CreateNoWindow = true })!;
                await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
                return p.ExitCode;
            }
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Apply_RewritesOnlyTheWdcBlock()
    {
        var entries = RoundTrip(StockWindowsHosts)
            .Select(e => e.Hostname == "shop.loc" ? e with { Enabled = false } : e)
            .ToList();

        var (content, _, notApplied) = HostsEndpoints.BuildAppliedContent(StockWindowsHosts, entries);

        Assert.Equal(0, notApplied);
        Assert.Contains("# 127.0.0.1\tshop.loc", content);
        Assert.Single(content.Split('\n'), l => l.Contains("# BEGIN NKS WebDev Console"));
    }

    [Fact]
    public void BlockMatches_OnlyWhileTheWdcRowsAreTheOnesTheClientLoaded()
    {
        const string content = """
            192.0.2.1	nas.example.com
            # BEGIN NKS WebDev Console
            127.0.0.1	shop.loc
            # 127.0.0.1	old.loc # paused
            # END NKS WebDev Console
            """;
        var loaded = HostsEndpoints.ParseHostsEntries(content)
            .Select(e => new HostsApplyEntry(e.Enabled, e.Ip, e.Hostname, e.Source, e.Comment, e.LineNumber)).ToList();

        Assert.True(HostsEndpoints.BlockMatches(content, loaded));
        // A line outside the block is never rewritten, so its change does not matter.
        Assert.True(HostsEndpoints.BlockMatches(content.Replace("nas.example.com", "nas2.example.com"), loaded));
        Assert.False(HostsEndpoints.BlockMatches(content.Replace("127.0.0.1	shop.loc", "127.0.0.1	shop.loc\n127.0.0.1	new.loc"), loaded));
        Assert.False(HostsEndpoints.BlockMatches(content.Replace("# 127.0.0.1	old.loc", "127.0.0.1	old.loc"), loaded));
    }
}
