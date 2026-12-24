using NKS.WebDevConsole.Core.Services;
using NKS.WebDevConsole.Daemon.Config;

namespace NKS.WebDevConsole.Daemon.Services;

/// <summary>
/// Puts the extension switches from <see cref="PhpExtensionOverrides"/> into the php.ini files.
/// The PHP plugin writes those files from its default set on every start, after a PHP install and
/// on reload, so the stored switches have to be applied again after each of them.
/// </summary>
internal static class PhpExtensionIni
{
    /// <summary>
    /// The php.ini files of one PHP line that exist: next to the binary (<c>bin/</c> on macOS and
    /// Linux builds) and the web and CLI profiles in the data folder.
    /// </summary>
    internal static List<string> Files(string majorMinor, string? wdcRoot = null)
    {
        var root = wdcRoot ?? WdcPaths.Root;
        var phpRoot = Path.Combine(wdcRoot is null ? WdcPaths.BinariesRoot : Path.Combine(root, "binaries"), "php");
        var profile = Path.Combine(wdcRoot is null ? WdcPaths.DataRoot : Path.Combine(root, "data"), "php", majorMinor);
        var installed = Directory.Exists(phpRoot)
            ? Directory.GetDirectories(phpRoot).Where(d => Path.GetFileName(d) is var name
                && (name == majorMinor || name.StartsWith(majorMinor + ".", StringComparison.Ordinal)))
            : [];
        return installed
            .SelectMany(d => new[] { Path.Combine(d, "php.ini"), Path.Combine(d, "bin", "php.ini") })
            .Where(File.Exists)
            .Concat(new[] { "php.ini", "php-cli.ini" }.Select(n => Path.Combine(profile, n)).Where(File.Exists))
            .ToList();
    }

    /// <summary>Sets one extension in <paramref name="iniPath"/>; the file is left alone when it already says so.</summary>
    internal static void Set(string iniPath, string extension, bool enabled)
    {
        var before = File.ReadAllLines(iniPath);
        var after = PhpEndpoints.PatchExtensionLines(before, extension, enabled);
        if (!before.SequenceEqual(after))
            AtomicWriter.WriteAllTextAtomic(iniPath, string.Join(Environment.NewLine, after) + Environment.NewLine);
    }

    /// <summary>Applies every stored switch again. A file that cannot be written is logged and skipped.</summary>
    internal static void Reapply(PhpExtensionOverrides overrides, ILogger logger, string? wdcRoot = null)
    {
        foreach (var version in overrides.Versions)
        {
            var switches = overrides.GetOverrides(version);
            if (switches.Count == 0) continue;
            foreach (var ini in Files(version, wdcRoot))
            {
                try
                {
                    foreach (var (name, enabled) in switches) Set(ini, name, enabled);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(ex, "Could not apply the stored extension switches to {Path}", ini);
                }
            }
        }
    }

    /// <summary>
    /// After a PHP install the plugin rewrites the ini files of all versions in the background and
    /// does not say when it is done: wait until they have been left alone for a moment.
    /// </summary>
    internal static async Task ReapplyAfterInstallAsync(PhpExtensionOverrides overrides, ILogger logger, CancellationToken ct)
    {
        var quiet = TimeSpan.FromSeconds(3);
        for (var waited = TimeSpan.Zero; waited < TimeSpan.FromMinutes(1); waited += quiet)
        {
            await Task.Delay(quiet, ct);
            var lastWrite = overrides.Versions.SelectMany(v => Files(v))
                .Select(File.GetLastWriteTimeUtc).DefaultIfEmpty(DateTime.MinValue).Max();
            if (DateTime.UtcNow - lastWrite >= quiet) break;
        }
        Reapply(overrides, logger);
    }
}
