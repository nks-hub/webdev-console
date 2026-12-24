using System.Runtime.CompilerServices;

namespace NKS.WebDevConsole.Daemon.Tests;

/// <summary>Process-wide settings for the test run, applied before any test executes.</summary>
internal static class TestEnvironment
{
    /// <summary>
    /// Points WdcPaths at a per-process temp folder so no test writes into the
    /// developer's real ~/.wdc, and keeps the orchestrator off the system hosts
    /// file: on a PC with WDC installed a test would raise a UAC prompt to rewrite it.
    /// </summary>
    [ModuleInitializer]
    internal static void Init()
    {
        Environment.SetEnvironmentVariable("NKS_WDC_SKIP_HOSTS_UAC", "1");
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WDC_DATA_DIR"))) return;
        var root = Path.Combine(Path.GetTempPath(), $"nks-wdc-tests-{Environment.ProcessId}");
        Directory.CreateDirectory(root);
        Environment.SetEnvironmentVariable("WDC_DATA_DIR", root);
    }
}
