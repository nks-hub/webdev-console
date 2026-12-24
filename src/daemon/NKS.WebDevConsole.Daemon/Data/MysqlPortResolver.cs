using CliWrap.Buffered;
using NKS.WebDevConsole.Core.Services;
using NKS.WebDevConsole.Daemon.Binaries;
using NKS.WebDevConsole.Daemon.Plugin;
using NKS.WebDevConsole.Daemon.Services;

namespace NKS.WebDevConsole.Daemon.Data;

/// <summary>
/// The port of the MySQL server WDC manages: the saved <c>ports.mysql</c>, then
/// whichever of the usual ports accepts the WDC root password (MAMP or XAMPP may
/// hold 3306), then the plugin's own default.
/// </summary>
public sealed class MysqlPortResolver(SettingsStore settings, IServiceProvider services, PluginLoader plugins, BinaryManager binaries)
{
    // A port that authenticated is kept for the daemon's lifetime; the fallback
    // only briefly, so a mysqld that comes up after the first probe is found.
    private static readonly TimeSpan FallbackTtl = TimeSpan.FromSeconds(30);

    private readonly object _probeLock = new();
    private int? _found;
    private int? _fallback;
    private DateTime _fallbackUntil = DateTime.MinValue;

    public int Resolve()
    {
        if (settings.TryReadMysqlPort(out var configured)) return configured;
        lock (_probeLock)
        {
            if (_found is { } found) return found;
            if (_fallback is { } recent && DateTime.UtcNow < _fallbackUntil) return recent;

            if (Probe() is { } port)
            {
                _found = port;
                return port;
            }
            _fallback = PluginDefault();
            _fallbackUntil = DateTime.UtcNow + FallbackTtl;
            return _fallback.Value;
        }
    }

    private int? Probe()
    {
        var password = MySqlRootPassword.TryRead();
        var mysqld = binaries.ListInstalled("mysql").FirstOrDefault()?.Executable;
        if (string.IsNullOrEmpty(password) || mysqld is null) return null;
        if (MySqlPasswordHelper.ResolveMysqladmin(mysqld) is not { } mysqladmin) return null;

        // In parallel, so the worst case is one timeout rather than four.
        int[] candidates = [3306, 3307, 3308, 3309];
        var alive = Task.Run(() => Task.WhenAll(candidates.Select(port => PingAsync(mysqladmin, port, password))))
            .GetAwaiter().GetResult();
        var index = Array.IndexOf(alive, true);
        return index < 0 ? null : candidates[index];
    }

    /// <summary>Bounded by 3 s: a listener that is not MySQL would hang the probe.</summary>
    private static async Task<bool> PingAsync(string mysqladmin, int port, string password)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            var result = await CliWrap.Cli.Wrap(mysqladmin)
                .WithArguments(["--no-defaults", "-h", "127.0.0.1", "-P", port.ToString(), "-u", "root", "--connect-timeout=2", "ping"])
                .WithEnvironmentVariables(new Dictionary<string, string?> { ["MYSQL_PWD"] = password })
                .WithValidation(CliWrap.CommandResultValidation.None)
                .ExecuteBufferedAsync(timeout.Token)
                .ConfigureAwait(false);
            // `mysqladmin ping` exits 0 and prints "mysqld is alive" even when
            // authentication fails, so an external mysqld would win the probe.
            return result.ExitCode == 0
                && result.StandardOutput.Contains("mysqld is alive", StringComparison.OrdinalIgnoreCase)
                && !result.StandardError.Contains("Access denied", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private int PluginDefault()
    {
        try
        {
            var plugin = plugins.Plugins.FirstOrDefault(p => p.Instance.Id == "nks.wdc.mysql");
            var type = plugin?.Assembly.GetType("NKS.WebDevConsole.Plugin.MySQL.MySqlModule");
            var module = type is null ? null : services.GetService(type);
            if (module is not null && type!.GetProperty("Port")?.GetValue(module) is int port and > 0) return port;
        }
        catch { /* the plugin is absent or not initialised */ }
        return 3306;
    }
}
