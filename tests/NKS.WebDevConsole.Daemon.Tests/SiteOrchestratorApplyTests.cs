using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Core.Models;
using NKS.WebDevConsole.Daemon.Sites;

namespace NKS.WebDevConsole.Daemon.Tests;

/// <summary>
/// Covers the disabled-site apply result (vhost removal and reload failures
/// must be reported) and the per-domain apply lock.
/// </summary>
public sealed class SiteOrchestratorApplyTests
{
    private sealed class ControllableHttpdModule : IServiceModule
    {
        private int _active;
        private int _maxActive;

        public ControllableHttpdModule(string id) => ServiceId = id;

        public string ServiceId { get; }
        public string DisplayName => ServiceId;
        public ServiceType Type => ServiceType.WebServer;

        public Exception? RemoveError { get; set; }
        public Exception? ReloadError { get; set; }

        /// <summary>When set, RemoveVhostAsync waits on this before returning.</summary>
        public TaskCompletionSource? Gate { get; set; }

        /// <summary>Completed once <see cref="EnteredTarget"/> removals are in flight at the same time.</summary>
        public TaskCompletionSource ReachedTarget { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int EnteredTarget { get; set; } = int.MaxValue;

        public int MaxConcurrentRemovals => Volatile.Read(ref _maxActive);
        public int RemoveCount;
        public int ReloadCount;
        public List<string> Generated { get; } = [];

        public Task GenerateVhostAsync(SiteConfig site, CancellationToken ct = default)
        {
            Generated.Add(site.Domain);
            return Task.CompletedTask;
        }

        public async Task RemoveVhostAsync(string domain, CancellationToken ct = default)
        {
            Interlocked.Increment(ref RemoveCount);
            var now = Interlocked.Increment(ref _active);
            int seen;
            while (now > (seen = Volatile.Read(ref _maxActive)))
                Interlocked.CompareExchange(ref _maxActive, now, seen);
            if (now >= EnteredTarget) ReachedTarget.TrySetResult();
            try
            {
                if (Gate is not null) await Gate.Task.WaitAsync(ct);
                if (RemoveError is not null) throw RemoveError;
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        public Task<ServiceStatus> GetStatusAsync(CancellationToken ct) =>
            Task.FromResult(new ServiceStatus(ServiceId, DisplayName, ServiceState.Running, null, 0, 0, TimeSpan.Zero));

        public Task ReloadAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref ReloadCount);
            return ReloadError is null ? Task.CompletedTask : Task.FromException(ReloadError);
        }

        public Task InitializeAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<ValidationResult> ValidateConfigAsync(CancellationToken ct) => Task.FromResult(new ValidationResult(true));
        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> GetLogsAsync(int lines, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }

    [Fact]
    public async Task Batch_LeavesTheHostsFileToOneUpdateAtTheEnd()
    {
        var orchestrator = Build(new ControllableHttpdModule("apache"));
        var site = new SiteConfig { Domain = "a.loc", DocumentRoot = "/srv/a", PhpVersion = "none", SslEnabled = false };

        var result = await orchestrator.ApplyAsync(site, reloadWebServer: false, updateHosts: false);
        Assert.Contains("once after all sites", result.Steps.Single(s => s.Name == "hosts").Detail);

        var final = Assert.Single(await orchestrator.UpdateHostsAfterBatchAsync([result]));
        Assert.DoesNotContain("once after all sites", final.Steps.Single(s => s.Name == "hosts").Detail);
        Assert.Same(final, Assert.Single(orchestrator.LastApplyResults));
        // The result published first may be in the middle of being sent somewhere.
        Assert.Contains("once after all sites", result.Steps.Single(s => s.Name == "hosts").Detail);
    }

    private static SiteOrchestrator Build(params IServiceModule[] modules) => Build(null, modules);

    private static SiteOrchestrator Build(SiteManager? registry, params IServiceModule[] modules)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (registry is not null) services.AddSingleton(registry);
        foreach (var m in modules) services.AddSingleton(m);
        var sp = services.BuildServiceProvider();
        return new SiteOrchestrator(sp.GetRequiredService<ILogger<SiteOrchestrator>>(), sp);
    }

    private static SiteConfig Disabled(string domain) => new()
    {
        Domain = domain,
        DocumentRoot = "C:/sites/" + domain,
        Enabled = false,
    };

    [Fact]
    public async Task ApplyAsync_Disabled_AllStepsSucceed_ReportsVhostOk()
    {
        var orchestrator = Build(new ControllableHttpdModule("apache"));

        var result = await orchestrator.ApplyAsync(Disabled("ok.loc"));

        Assert.True(result.Success);
        var step = Assert.Single(result.Steps);
        Assert.Equal("vhost", step.Name);
        Assert.Equal(SiteApplyStep.Succeeded, step.Status);
    }

    [Fact]
    public async Task ApplyAsync_Disabled_RemoveVhostFails_ReportsVhostFailure()
    {
        var apache = new ControllableHttpdModule("apache") { RemoveError = new IOException("file locked") };
        var orchestrator = Build(apache);

        var result = await orchestrator.ApplyAsync(Disabled("locked.loc"));

        Assert.False(result.Success);
        var vhost = Assert.Single(result.Steps, s => s.Name == "vhost");
        Assert.Equal(SiteApplyStep.Failed, vhost.Status);
        Assert.Contains("apache", vhost.Detail);
        Assert.Contains("file locked", vhost.Detail);
        Assert.DoesNotContain(result.Steps, s => s.Status == SiteApplyStep.Succeeded);
    }

    [Fact]
    public async Task ApplyAsync_Disabled_ReloadFails_ReportsReloadFailure()
    {
        var nginx = new ControllableHttpdModule("nginx") { ReloadError = new InvalidOperationException("bad config") };
        var orchestrator = Build(nginx);

        var result = await orchestrator.ApplyAsync(Disabled("reload.loc"));

        Assert.False(result.Success);
        var reload = Assert.Single(result.Steps, s => s.Name == "reload");
        Assert.Equal(SiteApplyStep.Failed, reload.Status);
        Assert.Contains("nginx", reload.Detail);
        Assert.Contains("bad config", reload.Detail);
        // The vhost itself was removed, so that step still reports success.
        Assert.Contains(result.Steps, s => s.Name == "vhost" && s.Status == SiteApplyStep.Succeeded);
    }

    [Fact]
    public async Task ApplyAsync_DisabledSitesInABatch_ReloadOnlyOnceAtTheEnd()
    {
        var apache = new ControllableHttpdModule("apache");
        var nginx = new ControllableHttpdModule("nginx");
        var orchestrator = Build(apache, nginx);

        foreach (var domain in new[] { "a.loc", "b.loc", "c.loc" })
            Assert.True((await orchestrator.ApplyAsync(Disabled(domain), reloadWebServer: false)).Success);
        Assert.Equal((3, 0, 0), (apache.RemoveCount, apache.ReloadCount, nginx.ReloadCount));

        Assert.True(await orchestrator.ReloadWebServerAsync());
        Assert.Equal((1, 1), (apache.ReloadCount, nginx.ReloadCount));
    }

    [Fact]
    public async Task RefreshVhosts_RemovesTheVhostOfAMissingPhp_AndReloadsOnce()
    {
        if (!OperatingSystem.IsWindows()) return; // elsewhere a vhost names only the PHP port
        var apache = new ControllableHttpdModule("apache");
        var orchestrator = Build(apache);
        SiteConfig Site(string domain, string php, int nodePort = 0) => new()
        {
            Domain = domain, DocumentRoot = "C:/sites/" + domain, Enabled = true, PhpVersion = php, NodeUpstreamPort = nodePort,
        };

        await orchestrator.RefreshVhostsAsync([Site("old.loc", "5.1"), Site("static.loc", "none"), Site("node.loc", "5.1", 3000)]);

        Assert.Equal(["static.loc", "node.loc"], apache.Generated);
        Assert.Equal((1, 1), (apache.RemoveCount, apache.ReloadCount));
        var failed = Assert.Single(orchestrator.LastApplyResults);
        Assert.Equal("old.loc", failed.Domain);
        Assert.Contains("PHP 5.1 is not installed", Assert.Single(failed.Steps).Detail);
    }

    [Fact]
    public async Task RefreshVhosts_AnnouncesAVhostThatWorksAgain_AndKeepsTheOtherSteps()
    {
        var apache = new ControllableHttpdModule("apache") { RemoveError = new IOException("file locked") };
        var orchestrator = Build(apache);
        await orchestrator.ApplyAsync(Disabled("shop.loc"));
        Assert.False(Assert.Single(orchestrator.LastApplyResults).Success);

        await orchestrator.RefreshVhostsAsync([new SiteConfig { Domain = "shop.loc", DocumentRoot = "C:/sites/shop", PhpVersion = "none" }]);

        var now = Assert.Single(orchestrator.LastApplyResults);
        Assert.True(now.Success);
        Assert.Equal(SiteApplyStep.Succeeded, Assert.Single(now.Steps, s => s.Name == "vhost").Status);
    }

    [Fact]
    public async Task ApplyAsync_UsesTheRegistry_NotTheObjectTheCallerStillHolds()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nks-apply-" + Guid.NewGuid().ToString("N"));
        try
        {
            var registry = new SiteManager(Microsoft.Extensions.Logging.Abstractions.NullLogger<SiteManager>.Instance,
                new NKS.WebDevConsole.Daemon.Config.TemplateEngine(), new NKS.WebDevConsole.Daemon.Config.AtomicWriter(),
                Path.Combine(dir, "sites"), Path.Combine(dir, "generated"));
            SiteConfig Site(string domain, bool enabled) => new() { Domain = domain, DocumentRoot = "C:/sites/" + domain, PhpVersion = "none", SslEnabled = false, Enabled = enabled };
            var stale = await registry.CreateAsync(Site("shop.loc", enabled: true));
            var deleted = await registry.CreateAsync(Site("old.loc", enabled: true));
            await registry.SetEnabledAsync(stale, false);
            registry.Delete("old.loc");
            var apache = new ControllableHttpdModule("apache");
            var orchestrator = Build(registry, apache);

            foreach (var site in new[] { stale, deleted })
                await orchestrator.ApplyAsync(site, reloadWebServer: false, updateHosts: false);

            Assert.Empty(apache.Generated);
            Assert.Equal(["shop.loc"], orchestrator.LastApplyResults.Select(r => r.Domain));

            // Created again under the same name before the removal got its turn.
            await registry.CreateAsync(Site("old.loc", enabled: true));
            var removals = apache.RemoveCount;
            await orchestrator.RemoveAsync("old.loc");
            Assert.Equal(removals, apache.RemoveCount);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>Like the Node plugin: a failed start is recorded in the state, never thrown.</summary>
    private sealed class FakeNodeModule(ServiceState state) : IServiceModule
    {
        public sealed record SiteStatus(string Domain, ServiceState State);

        public string ServiceId => "node";
        public string DisplayName => "Node.js";
        public ServiceType Type => ServiceType.Other;
        public List<string> Stopped { get; } = [];
        public Task StopSiteAsync(string domain, CancellationToken ct) { Stopped.Add(domain); return Task.CompletedTask; }
        public Task StartSiteAsync(string domain, string documentRoot, int port, string startCommand, CancellationToken ct) => Task.CompletedTask;
        public SiteStatus? GetSiteStatus(string domain) => new(domain, state);
        public Task<ServiceStatus> GetStatusAsync(CancellationToken ct) =>
            Task.FromResult(new ServiceStatus(ServiceId, DisplayName, state, null, 0, 0, TimeSpan.Zero));
        public Task ReloadAsync(CancellationToken ct) => Task.CompletedTask;
        public Task InitializeAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<ValidationResult> ValidateConfigAsync(CancellationToken ct) => Task.FromResult(new ValidationResult(true));
        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> GetLogsAsync(int lines, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
    }

    [Theory]
    [InlineData(ServiceState.Running, SiteApplyStep.Succeeded)]
    [InlineData(ServiceState.Crashed, SiteApplyStep.Failed)]
    public async Task ApplyAsync_NodeSite_ReportsWhetherTheAppIsRunning(ServiceState state, string expected)
    {
        var orchestrator = Build(new ControllableHttpdModule("apache"), new FakeNodeModule(state));
        var result = await orchestrator.ApplyAsync(new SiteConfig
        {
            Domain = "node.loc", DocumentRoot = "C:/sites/node.loc", Enabled = true, SslEnabled = false,
            PhpVersion = "none", NodeUpstreamPort = 3000,
        });
        Assert.Equal(expected, Assert.Single(result.Steps, s => s.Name == "node").Status);
    }

    [Fact]
    public async Task ApplyAsync_DisabledNodeSite_StopsItsApp()
    {
        var node = new FakeNodeModule(ServiceState.Running);
        var site = Disabled("node.loc");
        site.NodeUpstreamPort = 3000;

        await Build(new ControllableHttpdModule("apache"), node).ApplyAsync(site);

        Assert.Equal(["node.loc"], node.Stopped);
    }

    [Fact]
    public async Task RemoveAsync_ReportsWhatStayedBehind()
    {
        var nginx = new ControllableHttpdModule("nginx") { RemoveError = new IOException("file locked") };

        var result = await Build(nginx).RemoveAsync("shop.loc");

        Assert.Contains("file locked", Assert.Single(result.Steps, s => s.Name == "vhost").Detail);
    }

    [Fact]
    public async Task LastApplyResults_KeepsLatestResultPerSite_AndForgetsRemovedSites()
    {
        var apache = new ControllableHttpdModule("apache") { RemoveError = new IOException("file locked") };
        var orchestrator = Build(apache);
        Assert.Empty(orchestrator.LastApplyResults);

        await orchestrator.ApplyAsync(Disabled("Shop.loc"));
        var failed = Assert.Single(orchestrator.LastApplyResults);
        Assert.False(failed.Success);
        Assert.True(failed.At > 0);

        // The next apply of the same site (any letter case) replaces the failed result.
        apache.RemoveError = null;
        await orchestrator.ApplyAsync(Disabled("shop.loc"));
        await orchestrator.ApplyAsync(Disabled("other.loc"));
        Assert.Equal(2, orchestrator.LastApplyResults.Count);
        Assert.True(orchestrator.LastApplyResults.Single(r => r.Domain == "shop.loc").Success);

        await orchestrator.RemoveAsync("SHOP.loc");
        Assert.Equal(new[] { "other.loc" }, orchestrator.LastApplyResults.Select(r => r.Domain));
    }

    [Fact]
    public async Task ApplyAsync_SameDomain_DifferentCase_Serializes()
    {
        var apache = new ControllableHttpdModule("apache")
        {
            Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var orchestrator = Build(apache);

        var first = orchestrator.ApplyAsync(Disabled("shop.loc"));
        var second = orchestrator.ApplyAsync(Disabled("SHOP.loc"));

        // Give the second apply time to run if the lock were missing.
        await Task.Delay(200);
        Assert.Equal(1, Volatile.Read(ref apache.RemoveCount));
        Assert.False(second.IsCompleted);

        apache.Gate.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(2, apache.RemoveCount);
        Assert.Equal(1, apache.MaxConcurrentRemovals);
    }

    [Fact]
    public async Task ApplyAsync_DifferentDomains_RunInParallel()
    {
        var apache = new ControllableHttpdModule("apache")
        {
            Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            EnteredTarget = 2,
        };
        var orchestrator = Build(apache);

        var a = orchestrator.ApplyAsync(Disabled("a.loc"));
        var b = orchestrator.ApplyAsync(Disabled("b.loc"));

        // Both removals must be in flight at once while the gate is still closed.
        await apache.ReachedTarget.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, apache.MaxConcurrentRemovals);

        apache.Gate.SetResult();
        await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ApplyAsync_CancelledWhileWaitingForLock_DoesNotRun()
    {
        var apache = new ControllableHttpdModule("apache")
        {
            Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var orchestrator = Build(apache);

        var first = orchestrator.ApplyAsync(Disabled("wait.loc"));
        using var cts = new CancellationTokenSource();
        var second = orchestrator.ApplyAsync(Disabled("wait.loc"), cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);

        apache.Gate.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, apache.RemoveCount);

        // The lock was released, so a later apply still goes through.
        await orchestrator.ApplyAsync(Disabled("wait.loc")).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, apache.RemoveCount);
    }
}
