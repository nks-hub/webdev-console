using System.Text.Json;
using System.Text.Json.Nodes;
using NKS.WebDevConsole.Core.Services;
using NKS.WebDevConsole.Daemon.Services;

namespace NKS.WebDevConsole.Daemon.Plugin;

/// <summary>A plugin folder outside the app; the version is null when nobody recorded it.</summary>
internal sealed record PluginCopy(string Id, string? Version, string Dir);

/// <summary>
/// Plugins the user or the catalog sync downloaded. They live in the data folder, because an app
/// update replaces the app folder and an AppImage cannot be written to.
/// </summary>
internal static class PluginCopies
{
    /// <summary>Marketplace installs, one folder per plugin id.</summary>
    public static string InstalledRoot => Path.Combine(WdcPaths.Root, "installed-plugins");

    public static IEnumerable<PluginCopy> All()
    {
        foreach (var dir in PluginDownloader.EnumerateLatestVersionDirs())
            yield return new PluginCopy(Path.GetFileName(Path.GetDirectoryName(dir)!), Path.GetFileName(dir), dir);
        if (!Directory.Exists(InstalledRoot)) yield break;
        foreach (var dir in Directory.GetDirectories(InstalledRoot))
        {
            if (!dir.EndsWith(".staging", StringComparison.OrdinalIgnoreCase))
                yield return new PluginCopy(Path.GetFileName(dir), PluginFolders.ReadManifest(dir)?.Version, dir);
        }
    }

    /// <summary>
    /// Loads every plugin once. A copy is used for a plugin that did not come with the app and for
    /// a version newer than the one in the app; when it does not load, the one in the app does.
    /// </summary>
    public static void LoadAll(PluginLoader loader, string bundledRoot, IEnumerable<PluginCopy> copies, PluginState state, ILogger logger)
    {
        var bundled = PluginFolders.WithManifest(bundledRoot);
        var newest = copies
            .GroupBy(c => c.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(c => c.Version ?? "", SemverVersionComparer.Instance).First())
            .ToList();

        foreach (var copy in newest)
        {
            if (copy.Version is null || !bundled.TryGetValue(copy.Id, out var ours)
                || SemverVersionComparer.Instance.Compare(copy.Version, ours.Manifest.Version ?? "") <= 0) continue;
            try
            {
                Complete(copy, ours.Dir);
                loader.LoadPlugins(copy.Dir, state);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                logger.LogWarning(ex, "Plugin {Id} {Version} could not be prepared, using the one in the app", copy.Id, copy.Version);
            }
        }

        loader.LoadPlugins(bundledRoot, state);

        foreach (var copy in newest)
        {
            if (!bundled.ContainsKey(copy.Id)
                && !loader.Plugins.Any(p => p.Instance.Id.Equals(copy.Id, StringComparison.OrdinalIgnoreCase)))
                loader.LoadPlugins(copy.Dir, state);
        }
    }

    /// <summary>
    /// Release archives hold only the build output. The manifest and files such as nksdeploy.phar
    /// are added when the app is packaged, so a copy takes them from there.
    /// </summary>
    private static void Complete(PluginCopy copy, string bundledDir)
    {
        foreach (var file in Directory.EnumerateFiles(bundledDir, "*", SearchOption.AllDirectories))
        {
            if (Path.GetExtension(file).ToLowerInvariant() is ".dll" or ".pdb") continue;
            var target = Path.Combine(copy.Dir, Path.GetRelativePath(bundledDir, file));
            if (File.Exists(target)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        var path = Path.Combine(copy.Dir, PluginFolders.ManifestName);
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(bundledDir, PluginFolders.ManifestName)))!.AsObject();
        foreach (var (key, value) in JsonNode.Parse(File.ReadAllText(path))!.AsObject()) manifest[key] = value?.DeepClone();
        manifest["version"] = copy.Version;
        File.WriteAllText(path, manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}
