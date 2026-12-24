using Microsoft.Extensions.Logging.Abstractions;
using NKS.WebDevConsole.Daemon.Services;

namespace NKS.WebDevConsole.Daemon.Tests;

public sealed class PhpExtensionIniTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"nks-wdc-ext-ini-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* best-effort */ }
    }

    private string Ini(params string[] parts)
    {
        var path = Path.Combine([_root, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "memory_limit = 256M\nextension=curl\n;zend_extension=\"C:/php/ext/php_xdebug.dll\"\n");
        return path;
    }

    [Fact]
    public void Files_FindsWindowsUnixAndProfileFiles_OfThatLineOnly()
    {
        var windows = Ini("binaries", "php", "8.1.34", "php.ini");
        var unix = Ini("binaries", "php", "8.1.30", "bin", "php.ini");
        var web = Ini("data", "php", "8.1", "php.ini");
        var cli = Ini("data", "php", "8.1", "php-cli.ini");
        Ini("binaries", "php", "8.10.2", "php.ini");

        Assert.Equal(new[] { windows, unix, web, cli }.Order(), PhpExtensionIni.Files("8.1", _root).Order());
        Assert.Empty(PhpExtensionIni.Files("7.4", _root));
    }

    [Fact]
    public void Reapply_PutsTheStoredSwitchesBack_AfterThePluginRewroteTheFile()
    {
        var overrides = new PhpExtensionOverrides();
        overrides.SetOverride("71.1", "xdebug", true);
        overrides.SetOverride("71.1", "curl", false);
        try
        {
            var ini = Ini("binaries", "php", "71.1.0", "php.ini");
            PhpExtensionIni.Reapply(new PhpExtensionOverrides(), NullLogger.Instance, _root);

            var lines = File.ReadAllLines(ini);
            Assert.Contains(";extension=curl", lines);
            Assert.Contains("zend_extension=\"C:/php/ext/php_xdebug.dll\"", lines);

            var written = File.GetLastWriteTimeUtc(ini);
            PhpExtensionIni.Reapply(overrides, NullLogger.Instance, _root);
            Assert.Equal(written, File.GetLastWriteTimeUtc(ini));
        }
        finally
        {
            overrides.ClearOverride("71.1", "xdebug");
            overrides.ClearOverride("71.1", "curl");
        }
    }
}
