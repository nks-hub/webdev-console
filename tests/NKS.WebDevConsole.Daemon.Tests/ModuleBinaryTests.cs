using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Core.Models;
using NKS.WebDevConsole.Daemon.Binaries;

namespace NKS.WebDevConsole.Daemon.Tests;

/// <summary>A module follows the installed versions instead of the one it found at start.</summary>
public class ModuleBinaryTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "wdc-module-binary", "apache");

    private sealed class FakeConfig
    {
        public string? ExecutablePath { get; set; }
        public string ServerRoot { get; set; } = "";
        public string DataDir { get; set; } = "";
        public int HttpPort { get; set; } = 80;
    }

    private sealed class FakeModule(ServiceState state) : IServiceModule
    {
        private readonly FakeConfig _config = new();
        public FakeConfig Config => _config;
        public int Detections { get; private set; }

        public string ServiceId => "apache";
        public string DisplayName => "Apache";
        public ServiceType Type => ServiceType.WebServer;
        public Task InitializeAsync(CancellationToken ct) { Detections++; return Task.CompletedTask; }
        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task ReloadAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<ServiceStatus> GetStatusAsync(CancellationToken ct) =>
            Task.FromResult(new ServiceStatus("apache", "Apache", state, null, 0, 0, null));
        public Task<ValidationResult> ValidateConfigAsync(CancellationToken ct) => Task.FromResult(new ValidationResult(true));
        public Task<IReadOnlyList<string>> GetLogsAsync(int lines, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
    }

    private static FakeModule On(string version, ServiceState state = ServiceState.Stopped)
    {
        var module = new FakeModule(state);
        module.Config.ExecutablePath = Path.Combine(Root, version, "bin", "httpd.exe");
        module.Config.ServerRoot = Path.Combine(Root, version);
        module.Config.DataDir = Path.Combine(Path.GetTempPath(), "wdc-module-binary", "data");
        module.Config.HttpPort = 8080;
        return module;
    }

    [Fact]
    public async Task Paths_into_another_version_are_dropped_and_looked_up_again()
    {
        var module = On("2.4.9");
        var dataDir = module.Config.DataDir;

        Assert.True(await ModuleBinary.RefreshAsync(module, Root, "2.4.66"));

        Assert.Equal((null, "", dataDir, 8080), (module.Config.ExecutablePath, module.Config.ServerRoot, module.Config.DataDir, module.Config.HttpPort));
        Assert.Equal(1, module.Detections);
    }

    [Fact]
    public async Task After_the_last_version_is_removed_nothing_points_at_it()
    {
        var module = On("2.4.66");

        Assert.True(await ModuleBinary.RefreshAsync(module, Root, null));
        Assert.Null(module.Config.ExecutablePath);
    }

    [Theory]
    [InlineData("2.4.66", ServiceState.Stopped)]
    [InlineData("2.4.9", ServiceState.Running)]
    public async Task The_newest_version_and_a_running_service_stay_as_they_are(string version, ServiceState state)
    {
        var module = On(version, state);

        Assert.False(await ModuleBinary.RefreshAsync(module, Root, "2.4.66"));
        Assert.NotNull(module.Config.ExecutablePath);
        Assert.Equal(0, module.Detections);
    }
}
