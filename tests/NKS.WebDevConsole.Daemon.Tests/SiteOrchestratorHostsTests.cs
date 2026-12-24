using NKS.WebDevConsole.Daemon.Sites;

namespace NKS.WebDevConsole.Daemon.Tests;

public sealed class SiteOrchestratorHostsTests
{
    [Fact]
    public void RewriteManagedHostsContent_AppendsManagedBlock_WhenMissing()
    {
        var original = "127.0.0.1\tlocalhost\r\n# custom\r\n10.0.0.5\tintranet\r\n";

        var rewritten = SiteOrchestrator.RewriteManagedHostsContent(original, ["app.loc", "api.app.loc"]);

        Assert.Contains("127.0.0.1\tlocalhost", rewritten);
        Assert.Contains("10.0.0.5\tintranet", rewritten);
        Assert.Contains(SiteOrchestrator.HostsBlockBegin, rewritten);
        Assert.Contains("127.0.0.1\tapp.loc", rewritten);
        Assert.Contains("127.0.0.1\tapi.app.loc", rewritten);
        Assert.Contains(SiteOrchestrator.HostsBlockEnd, rewritten);
    }

    [Fact]
    public void RewriteManagedHostsContent_ReplacesExistingManagedBlock_WithoutTouchingOtherLines()
    {
        var original = """
127.0.0.1	localhost
# BEGIN NKS WebDev Console
127.0.0.1	old.loc
# END NKS WebDev Console
192.168.1.10	router.loc
""";

        var rewritten = SiteOrchestrator.RewriteManagedHostsContent(original, ["new.loc"]);

        Assert.DoesNotContain("old.loc", rewritten);
        Assert.Contains("127.0.0.1\tnew.loc", rewritten);
        Assert.Contains("192.168.1.10\trouter.loc", rewritten);
    }

    [Fact]
    public void RewriteManagedHostsContent_RemovesManagedBlock_WhenDomainSetEmpty()
    {
        var original = """
127.0.0.1	localhost

# BEGIN NKS WebDev Console
127.0.0.1	old.loc
# END NKS WebDev Console

192.168.1.10	router.loc
""";

        var rewritten = SiteOrchestrator.RewriteManagedHostsContent(original, Array.Empty<string>());

        Assert.DoesNotContain(SiteOrchestrator.HostsBlockBegin, rewritten);
        Assert.DoesNotContain("old.loc", rewritten);
        Assert.Contains("127.0.0.1\tlocalhost", rewritten);
        Assert.Contains("192.168.1.10\trouter.loc", rewritten);
    }

    [Fact]
    public void RewriteManagedHostsContent_EmptyOriginal_CreatesBlock()
    {
        var rewritten = SiteOrchestrator.RewriteManagedHostsContent("", ["test.loc"]);
        Assert.Contains(SiteOrchestrator.HostsBlockBegin, rewritten);
        Assert.Contains("127.0.0.1\ttest.loc", rewritten);
    }

    [Fact]
    public void RewriteManagedHostsContent_MultipleDomains_AllPresent()
    {
        var rewritten = SiteOrchestrator.RewriteManagedHostsContent("", ["a.loc", "b.loc", "c.loc"]);
        Assert.Contains("a.loc", rewritten);
        Assert.Contains("b.loc", rewritten);
        Assert.Contains("c.loc", rewritten);
    }

    [Fact]
    public void RewriteManagedHostsContent_PreservesComments()
    {
        var original = "# My custom hosts\n127.0.0.1\tlocalhost\n";
        var rewritten = SiteOrchestrator.RewriteManagedHostsContent(original, ["x.loc"]);
        Assert.Contains("# My custom hosts", rewritten);
    }

    [Fact]
    public void RewriteManagedHostsContent_SafetyAbort_OnLineLoss()
    {
        var original = "127.0.0.1\tlocalhost\n10.0.0.1\timportant-server\n";
        var rewritten = SiteOrchestrator.RewriteManagedHostsContent(original, ["site.loc"]);
        Assert.Contains("important-server", rewritten);
    }

    private const string Edited =
        "127.0.0.1\tlocalhost\n" +
        "# BEGIN NKS WebDev Console\n" +
        "# 127.0.0.1\toff.loc\n" +
        "192.0.2.10\tremote.loc # staging\n" +
        "127.0.0.1\told.loc\n" +
        "# END NKS WebDev Console\n" +
        "# mine\n";

    [Fact]
    public void RowsTheUserChangedInTheEditor_SurviveARewrite()
    {
        string[] domains = ["off.loc", "remote.loc", "new.loc"];
        var rewritten = SiteOrchestrator.RewriteManagedHostsContent(Edited, domains);

        Assert.Contains("# 127.0.0.1\toff.loc", rewritten);
        Assert.Contains("192.0.2.10\tremote.loc # staging", rewritten);
        Assert.Contains("127.0.0.1\tnew.loc", rewritten);
        Assert.DoesNotContain("old.loc", rewritten);
        Assert.Contains("# mine", rewritten);
        Assert.Equal(rewritten, SiteOrchestrator.RewriteManagedHostsContent(rewritten, domains));
    }

    [Fact]
    public void BlockWithoutItsEndMarker_DoesNotSwallowTheUsersLines()
    {
        const string broken =
            "127.0.0.1\tlocalhost\n# BEGIN NKS WebDev Console\n127.0.0.1\tshop.loc\n192.0.2.7\tnas\n127.0.0.1\ttool.loc\n";
        var once = SiteOrchestrator.RewriteManagedHostsContent(broken, ["shop.loc"]);
        var twice = SiteOrchestrator.RewriteManagedHostsContent(once, ["shop.loc"]);

        Assert.Equal(once, twice);
        Assert.Contains("192.0.2.7\tnas", twice);
        Assert.Contains("127.0.0.1\ttool.loc", twice);
        Assert.Single(twice.Split('\n'), l => l.Contains("shop.loc"));
        Assert.Single(twice.Split('\n'), l => l.Contains(SiteOrchestrator.HostsBlockBegin));

        // The state an older version left: a second, complete block below the broken one.
        var doubled = broken + "# BEGIN NKS WebDev Console\n127.0.0.1\tshop.loc\n# END NKS WebDev Console\n";
        var repaired = SiteOrchestrator.RewriteManagedHostsContent(doubled, ["shop.loc"]);
        Assert.Contains("192.0.2.7\tnas", repaired);
        Assert.Single(repaired.Split('\n'), l => l.Contains("shop.loc"));
    }

    [Fact]
    public void LargeBlock_CanBeRemoved()
    {
        var hosts = SiteOrchestrator.RewriteManagedHostsContent("127.0.0.1\tlocalhost\n", Enumerable.Range(1, 60).Select(i => $"site{i}.loc").ToList());
        Assert.Equal("127.0.0.1\tlocalhost", SiteOrchestrator.RewriteManagedHostsContent(hosts, []).Trim());
    }

    [Fact]
    public void HostsBlockBegin_IsExpectedString()
    {
        Assert.Equal("# BEGIN NKS WebDev Console", SiteOrchestrator.HostsBlockBegin);
    }

    [Fact]
    public void HostsBlockEnd_IsExpectedString()
    {
        Assert.Equal("# END NKS WebDev Console", SiteOrchestrator.HostsBlockEnd);
    }

    [Fact]
    public void RewriteManagedHostsContent_Idempotent()
    {
        var original = "127.0.0.1\tlocalhost\n";
        var domains = new[] { "foo.loc", "bar.loc" };

        var first = SiteOrchestrator.RewriteManagedHostsContent(original, domains);
        var second = SiteOrchestrator.RewriteManagedHostsContent(first, domains);

        Assert.Equal(first, second);
    }

    [Fact]
    public void RewriteManagedHostsContent_HashSetCallerDedupes()
    {
        // The production call site WriteHostsFileDirectAsync passes a HashSet<string>,
        // so deduplication happens at the caller. This test documents that contract —
        // when the caller passes a HashSet, output has no duplicates.
        var domains = new HashSet<string> { "x.loc", "x.loc", "y.loc" };
        Assert.Equal(2, domains.Count);
        var rewritten = SiteOrchestrator.RewriteManagedHostsContent("", domains);
        var occurrences = 0;
        var index = 0;
        while ((index = rewritten.IndexOf("x.loc", index, StringComparison.Ordinal)) != -1)
        {
            occurrences++;
            index++;
        }
        Assert.Equal(1, occurrences);
    }
}
