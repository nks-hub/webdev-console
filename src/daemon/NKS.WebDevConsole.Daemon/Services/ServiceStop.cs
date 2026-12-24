using CliWrap;
using CliWrap.Buffered;
using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Core.Services;
using NKS.WebDevConsole.Daemon.Config;

namespace NKS.WebDevConsole.Daemon.Services;

/// <summary>Stops a service module so that its server can finish writing.</summary>
internal static class ServiceStop
{
    /// <summary>
    /// The MySQL plugin asks the server to shut down as root without a password and kills it after
    /// 30 s. Root has a password since the first start, so without the request sent from here every
    /// stop was a kill followed by crash recovery.
    /// </summary>
    public static async Task StopCleanlyAsync(this IServiceModule module, CancellationToken ct, ILogger? logger = null)
    {
        // The module marks itself as stopping before it first waits. A server that ended before that
        // would be taken for a crash, so the module goes first.
        var stop = module.StopAsync(ct);
        if (!stop.IsCompleted && module.ServiceId.Equals("mysql", StringComparison.OrdinalIgnoreCase))
            await ShutDownMySqlAsync(module, logger, ct);
        await stop;
    }

    private static async Task ShutDownMySqlAsync(IServiceModule module, ILogger? logger, CancellationToken ct)
    {
        try
        {
            if (MySqlRootPassword.TryRead() is not { Length: > 0 } password
                || ServicePortChange.ConfigOf(module) is not { } config
                || config.GetType().GetProperty("MysqladminPath")?.GetValue(config) is not string mysqladmin
                || !File.Exists(mysqladmin)
                || config.GetType().GetProperty("Port")?.GetValue(config) is not int port)
                return;

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            var result = await Cli.Wrap(mysqladmin)
                .WithArguments(["--no-defaults", "-h", "127.0.0.1", "-P", port.ToString(), "-u", "root", "--connect-timeout=5", "shutdown"])
                .WithEnvironmentVariables(new Dictionary<string, string?> { ["MYSQL_PWD"] = password })
                .WithValidation(CommandResultValidation.None)
                .ExecuteBufferedAsync(limit.Token);
            if (result.ExitCode != 0)
                logger?.LogWarning("MySQL refused the shutdown request: {Error}", result.StandardError.Trim());
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "The shutdown request did not reach MySQL");
        }
    }
}
