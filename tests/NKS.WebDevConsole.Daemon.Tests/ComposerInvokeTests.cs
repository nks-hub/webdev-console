using NKS.WebDevConsole.Daemon.Sites;

namespace NKS.WebDevConsole.Daemon.Tests;

/// <summary>
/// The daemon calls the Composer plugin by reflection. The published plugin
/// has no per-site PHP parameter, and passing one used to fail every call
/// with "Parameter count mismatch".
/// </summary>
public sealed class ComposerInvokeTests
{
    public sealed record FakeResult(int ExitCode, string Stdout, string Stderr);

    /// <summary>Same shape as ComposerInvoker in the published 1.0.x plugin.</summary>
    public sealed class PublishedInvoker
    {
        public List<string> Calls { get; } = [];

        public Task<FakeResult> InstallAsync(string siteRoot, CancellationToken ct = default)
        {
            Calls.Add($"install {siteRoot}");
            return Task.FromResult(new FakeResult(0, "ok", ""));
        }

        public Task<FakeResult> RunAsync(string siteRoot, IReadOnlyList<string> argv, CancellationToken ct = default)
        {
            Calls.Add($"run {siteRoot} {string.Join(' ', argv)}");
            return Task.FromResult(new FakeResult(0, "Composer version 2.8.12", ""));
        }
    }

    /// <summary>Same shape as ComposerInvoker from Composer plugin 1.0.2 (per-site PHP).</summary>
    public sealed class OverrideInvoker
    {
        public List<string?> PhpSeen { get; } = [];

        public Task<FakeResult> InstallAsync(string siteRoot, string? phpPathOverride = null, CancellationToken ct = default)
        {
            PhpSeen.Add(phpPathOverride);
            return Task.FromResult(new FakeResult(0, "", ""));
        }

        public Task<FakeResult> RequireAsync(string siteRoot, string package, string? phpPathOverride = null, CancellationToken ct = default)
        {
            PhpSeen.Add(phpPathOverride);
            return Task.FromResult(new FakeResult(0, "", ""));
        }

        public Task<FakeResult> RunAsync(string siteRoot, IReadOnlyList<string> argv, string? phpPathOverride = null, CancellationToken ct = default)
        {
            PhpSeen.Add(phpPathOverride);
            return Task.FromResult(new FakeResult(3, "", "boom"));
        }
    }

    [Fact]
    public async Task PublishedPlugin_RunsWithoutThePhpOverride()
    {
        var invoker = new PublishedInvoker();

        var (ok, code, stdout, _) = await ComposerEndpoints.InvokeComposerAsync(invoker, "RunAsync",
            ["C:/site", new[] { "--version" }, "C:/php/8.4/php.exe", CancellationToken.None]);
        await ComposerEndpoints.InvokeComposerAsync(invoker, "InstallAsync", ["C:/site", null, CancellationToken.None]);

        Assert.True(ok);
        Assert.Equal(0, code);
        Assert.Equal("Composer version 2.8.12", stdout);
        Assert.Equal(["run C:/site --version", "install C:/site"], invoker.Calls);
    }

    [Fact]
    public async Task PluginWithOverride_GetsThePhpPath()
    {
        var invoker = new OverrideInvoker();

        var (ok, code, _, stderr) = await ComposerEndpoints.InvokeComposerAsync(invoker, "RunAsync",
            ["C:/site", new[] { "diagnose" }, "C:/php/7.4/php.exe", CancellationToken.None]);
        await ComposerEndpoints.InvokeComposerAsync(invoker, "InstallAsync", ["C:/site", "C:/php/8.1/php.exe", CancellationToken.None]);
        await ComposerEndpoints.InvokeComposerAsync(invoker, "RequireAsync", ["C:/site", "nette/utils", "C:/php/8.4/php.exe", CancellationToken.None]);

        Assert.False(ok);
        Assert.Equal(3, code);
        Assert.Equal("boom", stderr);
        Assert.Equal(["C:/php/7.4/php.exe", "C:/php/8.1/php.exe", "C:/php/8.4/php.exe"], invoker.PhpSeen);
    }

    [Fact]
    public void Conflicts_are_the_reasons_composer_lists()
    {
        // Composer 2.10, "composer install --dry-run" of a project that cannot be installed.
        const string output = """
            No composer.lock file present. Updating dependencies to latest instead of installing from lock file.
            Loading composer repositories with package information
            Updating dependencies
            Your requirements could not be resolved to an installable set of packages.

              Problem 1
                - Root composer.json requires php <8.0 but your php version (8.4.27) does not satisfy that requirement.
              Problem 2
                - Root composer.json requires PHP extension ext-nosuch * but it is missing from your system.

            To enable extensions, verify that they are enabled in your .ini files:
                - C:\php\php.ini
            You can also run `php --ini` in a terminal to see which files are used by PHP in CLI mode.
            """;

        var (warnings, errors) = ComposerEndpoints.InstallProblems(2, output);

        Assert.Empty(warnings);
        Assert.Equal(
        [
            "Root composer.json requires php <8.0 but your php version (8.4.27) does not satisfy that requirement.",
            "Root composer.json requires PHP extension ext-nosuch * but it is missing from your system.",
        ], errors);
    }

    [Fact]
    public void A_failure_without_listed_problems_shows_the_end_of_the_output()
    {
        var (_, errors) = ComposerEndpoints.InstallProblems(1,
            "In JsonFile.php line 398:\n\n  \"./composer.json\" does not contain valid JSON  \n\ninstall [--prefer-source] [--dry-run]\n");

        Assert.Equal(["In JsonFile.php line 398:", "\"./composer.json\" does not contain valid JSON"], errors);
        Assert.Equal(["composer install failed with exit code 1"], ComposerEndpoints.InstallProblems(1, "").Errors);
    }

    [Fact]
    public void An_outdated_lock_file_is_a_warning()
    {
        var (warnings, errors) = ComposerEndpoints.InstallProblems(0,
            "Installing dependencies from lock file\nWarning: The lock file is not up to date with the latest changes in composer.json.\nNothing to install");

        Assert.Single(warnings);
        Assert.Empty(errors);
    }
}
