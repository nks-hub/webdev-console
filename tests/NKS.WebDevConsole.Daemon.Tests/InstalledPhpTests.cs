using NKS.WebDevConsole.Daemon.Sites;

namespace NKS.WebDevConsole.Daemon.Tests;

public sealed class InstalledPhpTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("wdc-php-test-").FullName;

    public InstalledPhpTests()
    {
        foreach (var version in new[] { "8.1.34", "8.3.9", "8.3.36", "8.5.12" })
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(_root, version)).FullName, "php.exe"), "");
        Directory.CreateDirectory(Path.Combine(_root, "8.3.99")); // interrupted install without an executable
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("8.3", "8.3.36")]
    [InlineData("8.3.9", "8.3.9")]
    [InlineData("8.1", "8.1.34")]
    [InlineData("8", "8.5.12")]
    [InlineData("8.4", null)]
    [InlineData("8.30", null)]
    [InlineData("none", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Find_PicksTheHighestInstalledPatch(string? requested, string? folder) =>
        Assert.Equal(folder is null ? null : Path.Combine(_root, folder, "php.exe"),
            InstalledPhp.Find(requested, ["php.exe"], _root));
}
