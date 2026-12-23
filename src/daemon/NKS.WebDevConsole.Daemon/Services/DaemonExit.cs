namespace NKS.WebDevConsole.Daemon.Services;

/// <summary>
/// Ends the daemon with an exit code the desktop app acts on:
/// 99 = start a new daemon, 98 = wipe the data and start a new daemon.
/// </summary>
internal static class DaemonExit
{
    public const int FactoryReset = 98;
    public const int Restart = 99;

    /// <summary>Leaves time for the running request to be answered, then stops and exits.</summary>
    public static void Schedule(IHostApplicationLifetime lifetime, int exitCode) => _ = Task.Run(async () =>
    {
        await Task.Delay(300);
        StopAndExit(lifetime, exitCode, Environment.Exit);
    });

    /// <summary>
    /// StopApplication returns after its handlers finish, so databases are shut
    /// down properly and the port files are gone before the process ends. Exiting
    /// without it kills the services on Windows and orphans them elsewhere.
    /// </summary>
    internal static void StopAndExit(IHostApplicationLifetime lifetime, int exitCode, Action<int> exit)
    {
        // The host may leave Main first; it has to report the same code.
        Environment.ExitCode = exitCode;
        lifetime.StopApplication();
        exit(exitCode);
    }
}
