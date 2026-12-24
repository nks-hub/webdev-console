using System.Text.Json;

namespace NKS.WebDevConsole.Daemon.Plugin;

/// <summary>
/// Where plugins live under the plugins root. A plugin installed from the
/// marketplace has its own folder named by its id; everything else came with
/// the app, either in a folder named by project or loose in the root.
/// </summary>
internal static class PluginFolders
{
    internal const string ManifestName = "plugin.json";

    /// <summary>Folder of the marketplace copy of a plugin, whether or not it exists.</summary>
    public static string InstalledDir(string pluginsRoot, string id) =>
        Path.GetFullPath(Path.Combine(pluginsRoot, id));

    /// <summary>True when the DLL belongs to a marketplace copy of <paramref name="id"/>.</summary>
    public static bool IsInstalledCopy(string dllPath, string id) =>
        string.Equals(Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(dllPath))), id, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the loader would find a DLL for the plugin on its next start.</summary>
    public static bool Exists(string pluginsRoot, string id)
    {
        if (!Directory.Exists(pluginsRoot)) return false;
        foreach (var dll in PluginLoader.EnumeratePluginCandidates(pluginsRoot))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(dll))!;
            var manifestId = ReadManifestId(dir);
            if (manifestId is not null
                ? string.Equals(manifestId, id, StringComparison.OrdinalIgnoreCase)
                : Path.GetFileNameWithoutExtension(dll).EndsWith("." + id.Split('.')[^1], StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Makes an extracted archive loadable: the loader needs a plugin DLL and
    /// plugin.json side by side in the folder. Release archives carry no
    /// manifest, so a missing one is written. Returns what is wrong, or null.
    /// </summary>
    public static string? PrepareInstalled(string dir, string id, string? version = null)
    {
        if (!Directory.EnumerateFiles(dir, "NKS.WebDevConsole.Plugin.*.dll")
                .Any(f => !f.EndsWith("Plugin.SDK.dll", StringComparison.OrdinalIgnoreCase)))
            return "Archive has no NKS.WebDevConsole.Plugin.*.dll in its root, WDC could not load it";

        var manifest = Path.Combine(dir, ManifestName);
        if (!File.Exists(manifest))
        {
            File.WriteAllText(manifest, JsonSerializer.Serialize(new { id, version }));
            return null;
        }
        var actual = ReadManifestId(dir);
        return string.Equals(actual, id, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"Archive contains plugin '{actual ?? "unknown"}', not '{id}'";
    }

    /// <summary>Plugins under the root that have a folder of their own with a manifest, by id.</summary>
    public static IReadOnlyDictionary<string, (string Dir, PluginManifestData Manifest)> WithManifest(string pluginsRoot)
    {
        var found = new Dictionary<string, (string, PluginManifestData)>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(pluginsRoot)) return found;
        foreach (var dir in Directory.GetDirectories(pluginsRoot))
        {
            if (!dir.EndsWith(".staging", StringComparison.OrdinalIgnoreCase) && ReadManifest(dir) is { Id: { Length: > 0 } id } manifest)
                found.TryAdd(id, (dir, manifest));
        }
        return found;
    }

    private static string? ReadManifestId(string dir) => ReadManifest(dir)?.Id;

    internal static PluginManifestData? ReadManifest(string dir)
    {
        try
        {
            var path = Path.Combine(dir, ManifestName);
            return File.Exists(path) ? PluginLoader.ParseManifest(File.ReadAllText(path)) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
