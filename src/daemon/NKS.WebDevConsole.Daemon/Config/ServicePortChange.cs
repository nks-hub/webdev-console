using System.Reflection;
using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Core.Models;
using NKS.WebDevConsole.Daemon.Services;

namespace NKS.WebDevConsole.Daemon.Config;

/// <summary>
/// Moves a service module to the ports in the settings. The modules read them from a private
/// <c>_config</c>, and both stopping and reloading address the running process by those values,
/// so a running service is stopped before they change and started again afterwards.
/// </summary>
internal static class ServicePortChange
{
    /// <summary>What happened: whether the service runs again, and why it does not when it should.</summary>
    public readonly record struct Outcome(bool Restarted, string? Error = null);

    public static object? ConfigOf(IServiceModule module) =>
        module.GetType().GetField("_config", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(module);

    /// <summary>
    /// Makes the module write its config files for the current <c>_config</c>. Never starts it:
    /// reloading does that for a stopped web server, so only PHP, which rewrites php.ini there, is reloaded.
    /// </summary>
    public static async Task RegenerateAsync(IServiceModule module)
    {
        if (IsPhp(module))
        {
            await module.ReloadAsync(CancellationToken.None);
            PhpExtensionIni.Reapply(new PhpExtensionOverrides(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            return;
        }
        await DetectAsync(module);
    }

    /// <summary>Makes the module look for its installed binaries again, which also writes its config files.</summary>
    public static async Task DetectAsync(IServiceModule module)
    {
        var initialize = module.GetType().GetMethod("InitializeAsync", [typeof(CancellationToken)]);
        if (initialize?.Invoke(module, [CancellationToken.None]) is Task task) await task;
    }

    /// <param name="read">Value of a <c>ports.*</c> key, null for keys to leave alone.</param>
    /// <param name="beforeStart">Runs with the new ports in place, before the service starts.</param>
    /// <param name="startStopped">Start the service even when it was not running.</param>
    public static async Task<Outcome> ApplyAsync(IServiceModule module, Func<string, string?> read,
        ServiceRunTracker tracker, Func<Task>? beforeStart = null, bool startStopped = false)
    {
        // The move is finished even when the client goes away; it would leave the service stopped.
        var ct = CancellationToken.None;
        var running = (await module.GetStatusAsync(ct)).State is ServiceState.Running or ServiceState.Starting;
        if (running && !IsPhp(module)) await module.StopCleanlyAsync(ct);

        if (ConfigOf(module) is { } config) ServicePortSettings.Apply(config, module.ServiceId, read);
        string? error = null;
        try
        {
            await RegenerateAsync(module);
            if (beforeStart is not null) await beforeStart();
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        if (IsPhp(module) || !(running || startStopped)) return new Outcome(false, error);

        try
        {
            tracker.MarkStartRequested(module.ServiceId);
            await module.StartAsync(ct);
            return new Outcome(true, error);
        }
        catch (Exception ex)
        {
            tracker.RecordStartFailure(module.ServiceId, ex.Message);
            return new Outcome(false, ex.Message);
        }
    }

    private static bool IsPhp(IServiceModule module) => module.ServiceId.Equals("php", StringComparison.OrdinalIgnoreCase);
}
