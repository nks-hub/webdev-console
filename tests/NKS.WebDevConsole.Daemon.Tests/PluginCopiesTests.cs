using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Daemon.Plugin;
using NKS.WebDevConsole.Daemon.Services;

namespace NKS.WebDevConsole.Daemon.Tests;

/// <summary>Which copy of a plugin is loaded when the app brings one and another was downloaded.</summary>
public sealed class PluginCopiesTests : IDisposable
{
    private const string Id = "nks.wdc.copytest";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"wdc-copies-{Guid.NewGuid():N}");
    private readonly PluginState _state = new();
    private readonly PluginLoader _loader = new(NullLogger<PluginLoader>.Instance);

    private string Bundled => Path.Combine(_root, "bundled");

    public PluginCopiesTests() => Directory.CreateDirectory(Bundled);

    public void Dispose()
    {
        _state.ClearUninstalled(Id);
        // The loaded DLLs stay locked until the test process ends.
        try { Directory.Delete(_root, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Compiles a plugin whose Version property returns the given text.</summary>
    private static void WritePlugin(string dir, string version)
    {
        Directory.CreateDirectory(dir);
        var name = new AssemblyName("NKS.WebDevConsole.Plugin.CopyTest");
        var assembly = new PersistedAssemblyBuilder(name, typeof(object).Assembly);
        var type = assembly.DefineDynamicModule(name.Name!)
            .DefineType("CopyTestPlugin", TypeAttributes.Public | TypeAttributes.Class, typeof(object), [typeof(IWdcPlugin)]);
        type.DefineDefaultConstructor(MethodAttributes.Public);
        foreach (var method in typeof(IWdcPlugin).GetMethods().Where(m => m.IsAbstract))
        {
            var il = type.DefineMethod(method.Name, MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig,
                method.ReturnType, method.GetParameters().Select(p => p.ParameterType).ToArray()).GetILGenerator();
            if (method.ReturnType == typeof(string)) il.Emit(OpCodes.Ldstr, method.Name == "get_Version" ? version : Id);
            else if (method.ReturnType != typeof(void)) il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ret);
        }
        type.CreateType();
        assembly.Save(Path.Combine(dir, name.Name + ".dll"));
    }

    private void Bundle(string version)
    {
        var dir = Path.Combine(Bundled, "NKS.WebDevConsole.Plugin.CopyTest");
        WritePlugin(dir, version);
        File.WriteAllText(Path.Combine(dir, "plugin.json"), JsonSerializer.Serialize(new { id = Id, version, description = "from the app" }));
        File.WriteAllText(Path.Combine(dir, "tool.phar"), "helper");
    }

    private PluginCopy Copy(string version, bool broken = false)
    {
        var dir = Path.Combine(_root, "copies", version);
        WritePlugin(dir, version);
        if (broken) File.WriteAllText(Path.Combine(dir, "NKS.WebDevConsole.Plugin.CopyTest.dll"), "cut short");
        return new PluginCopy(Id, version, dir);
    }

    private LoadedPlugin Load(params PluginCopy[] copies)
    {
        PluginCopies.LoadAll(_loader, Bundled, copies, _state, NullLogger.Instance);
        return Assert.Single(_loader.Plugins);
    }

    [Fact]
    public void A_newer_copy_replaces_the_bundled_one_and_gets_the_files_only_the_app_has()
    {
        Bundle("1.0.9");
        var copy = Copy("1.0.10");

        var loaded = Load(Copy("1.0.2"), copy);

        Assert.Equal("1.0.10", loaded.Instance.Version);
        Assert.Equal("1.0.10", loaded.Manifest!.Version);
        Assert.Equal("from the app", loaded.Manifest.Description);
        Assert.Equal("helper", File.ReadAllText(Path.Combine(copy.Dir, "tool.phar")));
    }

    [Theory]
    [InlineData("1.0.9")]
    [InlineData("1.0.10")]
    public void An_older_or_equal_copy_is_ignored(string version)
    {
        Bundle("1.0.10");
        var copy = Copy(version);

        var loaded = Load(copy);

        Assert.StartsWith(Bundled, loaded.Assembly.Location);
        Assert.False(File.Exists(Path.Combine(copy.Dir, "plugin.json")));
    }

    [Fact]
    public void A_newer_copy_that_does_not_load_leaves_the_bundled_one_in_use()
    {
        Bundle("1.0.9");

        Assert.Equal("1.0.9", Load(Copy("2.0.0", broken: true)).Instance.Version);
    }

    [Fact]
    public void A_plugin_the_app_does_not_bring_is_loaded_from_its_copy()
    {
        Assert.Equal("1.0.0", Load(Copy("1.0.0")).Instance.Version);
    }

    [Fact]
    public void An_uninstalled_plugin_is_loaded_from_neither_place()
    {
        Bundle("1.0.9");
        _state.MarkUninstalled(Id);

        PluginCopies.LoadAll(_loader, Bundled, [Copy("2.0.0")], _state, NullLogger.Instance);

        Assert.Empty(_loader.Plugins);
    }
}
