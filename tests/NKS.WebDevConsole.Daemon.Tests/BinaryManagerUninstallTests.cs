using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NKS.WebDevConsole.Core.Models;
using NKS.WebDevConsole.Daemon.Binaries;

namespace NKS.WebDevConsole.Daemon.Tests;

/// <summary>Removing a version that is in use must not take half of its files away.</summary>
public sealed class BinaryManagerUninstallTests : IDisposable
{
    // The binaries root is process-wide, so every test uses its own version.
    private readonly BinaryManager _bm = new(null!, null!, NullLogger<BinaryManager>.Instance);
    private readonly string _version = "0.0." + Random.Shared.Next(100000, 999999);
    private readonly string _dir;

    public BinaryManagerUninstallTests()
    {
        _dir = _bm.GetInstallPath("wdctest", _version);
        Directory.CreateDirectory(Path.Combine(_dir, "bin"));
        File.WriteAllText(Path.Combine(_dir, "bin", "tool.dll"), "x");
    }

    public void Dispose()
    {
        try { Directory.Delete(Path.GetDirectoryName(_dir)!, recursive: true); } catch { /* another test may use it */ }
    }

    [Fact]
    public void Windows_on_arm_uses_x64_where_there_is_no_arm_build()
    {
        static BinaryRelease Release(string app, string os, string arch) => new(app, "1.0.0", "1.0", "https://example.com/a.zip", os, arch, "zip", "test");
        BinaryRelease[] all = [Release("mkcert", "windows", "arm64"), Release("mkcert", "windows", "x64"), Release("php", "windows", "x64"), Release("php", "linux", "x64")];

        Assert.Equal([("mkcert", "arm64"), ("php", "x64")], BinaryManager.ForPlatform(all, "windows", "arm64").Select(r => (r.App, r.Arch)));
        Assert.Equal([("mkcert", "x64"), ("php", "x64")], BinaryManager.ForPlatform(all, "windows", "x64").Select(r => (r.App, r.Arch)));
        Assert.Empty(BinaryManager.ForPlatform(all, "linux", "arm64"));
    }

    [Fact]
    public void Removes_an_unused_version()
    {
        _bm.Uninstall("wdctest", _version);
        Assert.False(Directory.Exists(_dir));
        Assert.Empty(Directory.GetFileSystemEntries(Path.GetDirectoryName(_dir)!, $".removed-{_version}-*"));
    }

    [Fact]
    public void A_locked_file_keeps_the_whole_version()
    {
        if (!OperatingSystem.IsWindows()) return;
        File.WriteAllText(Path.Combine(_dir, "bin", "locked.exe"), "x");
        using (new FileStream(Path.Combine(_dir, "bin", "locked.exe"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Throws<BinaryInUseException>(() => _bm.Uninstall("wdctest", _version));
        Assert.True(File.Exists(Path.Combine(_dir, "bin", "tool.dll")));
    }

    [Fact]
    public void A_running_program_keeps_the_whole_version_and_is_named()
    {
        var source = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.SystemDirectory, "PING.EXE")
            : "/bin/sleep";
        var exe = Path.Combine(_dir, "bin", OperatingSystem.IsWindows() ? "wdcping.exe" : "wdcsleep");
        File.Copy(source, exe);
        using var p = Process.Start(new ProcessStartInfo(exe, OperatingSystem.IsWindows() ? "-n 30 127.0.0.1" : "30")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
        })!;
        try
        {
            var ex = Assert.Throws<BinaryInUseException>(() => _bm.Uninstall("wdctest", _version));
            Assert.Contains(Path.GetFileNameWithoutExtension(exe), ex.Message);
            Assert.True(File.Exists(Path.Combine(_dir, "bin", "tool.dll")));
        }
        finally
        {
            p.Kill();
            p.WaitForExit();
        }
    }

    [Fact]
    public void Leftovers_without_the_executable_do_not_count_as_installed()
    {
        var dir = _bm.GetInstallPath("mongodb", _version);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "README"), "x");
            Assert.False(_bm.IsInstalled("mongodb", _version));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
