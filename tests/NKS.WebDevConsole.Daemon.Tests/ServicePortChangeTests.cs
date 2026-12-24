using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Core.Models;
using NKS.WebDevConsole.Daemon.Config;
using NKS.WebDevConsole.Daemon.Services;

namespace NKS.WebDevConsole.Daemon.Tests;

/// <summary>
/// A service follows a changed port: it is stopped where it listens, not where it is going to,
/// and only a service that was running is started again.
/// </summary>
public class ServicePortChangeTests
{
    private sealed class FakeConfig
    {
        public int Port { get; set; } = 3306;
    }

    private sealed class FakeModule(string id, ServiceState state) : IServiceModule
    {
        private readonly FakeConfig _config = new();
        public List<string> Calls { get; } = [];
        public Exception? StartError { get; init; }
        public int Port => _config.Port;

        public string ServiceId => id;
        public string DisplayName => id;
        public ServiceType Type => ServiceType.Database;
        public Task InitializeAsync(CancellationToken ct) => Log("init");
        public Task StopAsync(CancellationToken ct) => Log("stop");
        public Task ReloadAsync(CancellationToken ct) => Log("reload");
        public Task StartAsync(CancellationToken ct) =>
            StartError is null ? Log("start") : Task.FromException(StartError);
        public Task<ServiceStatus> GetStatusAsync(CancellationToken ct) =>
            Task.FromResult(new ServiceStatus(id, id, state, null, 0, 0, TimeSpan.Zero));
        public Task<ValidationResult> ValidateConfigAsync(CancellationToken ct) => Task.FromResult(new ValidationResult(true));
        public Task<IReadOnlyList<string>> GetLogsAsync(int lines, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        private Task Log(string call)
        {
            Calls.Add($"{call}@{_config.Port}");
            return Task.CompletedTask;
        }
    }

    private static string? NewPort(string key) => key is "ports.mysql" or "ports.redis" ? "3307" : null;

    [Fact]
    public async Task A_running_service_stops_on_the_old_port_and_starts_on_the_new_one()
    {
        var module = new FakeModule("mysql", ServiceState.Running);

        var outcome = await ServicePortChange.ApplyAsync(module, NewPort, new ServiceRunTracker(),
            () => { module.Calls.Add("vhosts"); return Task.CompletedTask; });

        Assert.True(outcome.Restarted);
        Assert.Null(outcome.Error);
        Assert.Equal(["stop@3306", "init@3307", "vhosts", "start@3307"], module.Calls);
    }

    [Fact]
    public async Task A_stopped_service_takes_the_port_and_stays_stopped()
    {
        var module = new FakeModule("mysql", ServiceState.Stopped);

        var outcome = await ServicePortChange.ApplyAsync(module, NewPort, new ServiceRunTracker());

        Assert.False(outcome.Restarted);
        Assert.Equal(3307, module.Port);
        Assert.Equal(["init@3307"], module.Calls);
    }

    [Fact]
    public async Task A_stopped_service_is_started_when_the_caller_asks_for_it()
    {
        var module = new FakeModule("mysql", ServiceState.Stopped);

        Assert.True((await ServicePortChange.ApplyAsync(module, NewPort, new ServiceRunTracker(), startStopped: true)).Restarted);
        Assert.Equal(["init@3307", "start@3307"], module.Calls);
    }

    [Fact]
    public async Task A_service_that_does_not_come_back_is_reported()
    {
        var module = new FakeModule("mysql", ServiceState.Running) { StartError = new InvalidOperationException("port in use") };

        var outcome = await ServicePortChange.ApplyAsync(module, NewPort, new ServiceRunTracker());

        Assert.False(outcome.Restarted);
        Assert.Equal("port in use", outcome.Error);
    }

    [Fact]
    public async Task Writing_the_config_at_boot_starts_nothing()
    {
        var apache = new FakeModule("apache", ServiceState.Stopped);
        var php = new FakeModule("php", ServiceState.Stopped);

        await ServicePortChange.RegenerateAsync(apache);
        await ServicePortChange.RegenerateAsync(php);

        Assert.Equal(["init@3306"], apache.Calls);
        // PHP has no server of its own; its reload is what rewrites php.ini.
        Assert.Equal(["reload@3306"], php.Calls);
    }
}
