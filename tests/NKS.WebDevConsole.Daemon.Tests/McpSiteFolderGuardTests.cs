using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Moq;
using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Daemon.Mcp;

namespace NKS.WebDevConsole.Daemon.Tests;

/// <summary>Which folders an AI client may publish as a site, on real folders and links.</summary>
public sealed class McpSiteFolderGuardTests : IDisposable
{
    // The guard names real folders, and the temp folder of macOS is behind the /var link.
    private readonly string _base = (OperatingSystem.IsMacOS() ? "/private" : "")
        + Path.Combine(Path.GetTempPath(), "wdc-guard-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly McpSiteFolderGuard _guard;

    private string Home => Path.Combine(_base, "home");
    private string Closed => Path.Combine(Home, "app-data");
    private string Projects => Path.Combine(_base, "projects");
    private string[] Sites => [Path.Combine(Projects, "shop")];

    public McpSiteFolderGuardTests()
    {
        Directory.CreateDirectory(Path.Combine(Closed, "temp"));
        Directory.CreateDirectory(Path.Combine(Projects, "shop", "www"));
        _guard = new McpSiteFolderGuard([Closed], Home);
    }

    public void Dispose()
    {
        // Links first: a recursive delete must not follow one.
        foreach (var dir in Directory.EnumerateDirectories(Projects).Where(d => new DirectoryInfo(d).LinkTarget is not null))
            Directory.Delete(dir);
        Directory.Delete(_base, recursive: true);
    }

    /// <summary>A junction on Windows (needs no rights), a symbolic link elsewhere.</summary>
    private static void Link(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    [Fact]
    public void FolderNextToAnExistingSite_IsFree_AnyOtherNeedsApproval()
    {
        Assert.Equal((null, false), Verdict(Path.Combine(Projects, "blog", "www")));
        Assert.Equal((null, false), Verdict(Path.Combine(Projects, "shop", "www")));
        Assert.Equal((null, true), Verdict(Path.Combine(_base, "projects-old", "blog")));
        Assert.Equal((null, true), Verdict(Path.Combine(Home, "Sites", "blog")));
        Assert.True(_guard.Check(Path.Combine(Projects, "blog"), []).NeedsApproval);
    }

    [Fact]
    public void SensitiveFolders_AreRefused()
    {
        string[] refused =
        [
            Closed, Path.Combine(Closed, "temp"), Home, _base, Path.Combine(Home, ".ssh"), Path.GetPathRoot(_base)!,
            Path.Combine(Projects, "x", "..", "..", "home", "app-data"), Path.Combine(Projects, "${HOMEPATH}"),
            "relative/www", @"\\localhost\c$\Users", "//localhost/share",
        ];
        Assert.All(refused, f => Assert.NotNull(_guard.Check(f, Sites).Refusal));
        if (OperatingSystem.IsWindows()) Assert.NotNull(_guard.Check(Closed.ToUpperInvariant(), Sites).Refusal);
    }

    [Fact]
    public void LinkToASensitiveFolder_IsRefused_AndTheRealFolderIsNamed()
    {
        Link(Path.Combine(Projects, "innocent"), Closed);
        Assert.NotNull(_guard.Check(Path.Combine(Projects, "innocent", "temp"), Sites).Refusal);

        var elsewhere = Path.Combine(_base, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        Link(Path.Combine(Projects, "linked"), elsewhere);
        var verdict = _guard.Check(Path.Combine(Projects, "linked", "www"), Sites);
        Assert.True(verdict.NeedsApproval);
        Assert.Equal(Path.Combine(elsewhere, "www"), verdict.RealPath);
    }

    [Fact]
    public void AnExistingSiteInABroadFolder_DoesNotOpenIt()
    {
        // A site right in the home folder must not make the whole home folder free.
        Assert.True(_guard.Check(Path.Combine(Home, "blog"), [Path.Combine(Home, "shop")]).NeedsApproval);
    }

    [Fact]
    public void ThisMachine_KeepsTheDaemonsFilesClosed()
    {
        var guard = McpSiteFolderGuard.ForThisMachine();
        Assert.NotNull(guard.Check(Path.GetTempPath(), []).Refusal);
        Assert.NotNull(guard.Check(Core.Services.WdcPaths.Root, []).Refusal);
        Assert.NotNull(guard.Check(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), []).Refusal);
    }

    // --- through the token policy ----------------------------------------------

    private async Task<McpDenial?> Create(object site, IDeployIntentValidator? validator, string token = "a.b.c", params string[] on)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "POST";
        ctx.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/api/sites"), 0, EndpointMetadataCollection.Empty, null));
        ctx.Request.ContentType = "application/json";
        ctx.Request.Headers["X-Intent-Token"] = token;
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(site)));
        return await McpTokenPolicy.EvaluateAsync(ctx, on.Contains, validator, null, Sites, _guard);
    }

    private static string? Error(McpDenial? denial) =>
        denial is null ? null : JsonSerializer.SerializeToElement(denial.Body).GetProperty("error").GetString();

    [Fact]
    public async Task Policy_FreeFolderNeedsNoToken_SensitiveOneCannotBeApproved()
    {
        Assert.Null(await Create(new { domain = "b.loc", documentRoot = Path.Combine(Projects, "blog") }, null));

        var validator = new Mock<IDeployIntentValidator>(MockBehavior.Strict);
        Assert.Equal("mcp_forbidden", Error(await Create(new { domain = "b.loc", documentRoot = Closed }, validator.Object)));
        Assert.Equal("mcp_forbidden", Error(await Create(new Dictionary<string, string>
        {
            ["documentRoot"] = Path.Combine(Projects, "blog"), ["DocumentRoot"] = Path.Combine(Projects, "shop"),
        }, validator.Object)));
    }

    [Fact]
    public async Task Policy_NewFolderAndStartCommand_TakeTheirOwnTokenFromTheHeader()
    {
        var folder = Path.Combine(_base, "elsewhere", "app");
        var used = new List<string>();
        var validator = new Mock<IDeployIntentValidator>();
        validator.Setup(v => v.ValidateAndConsumeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string token, string kind, string domain, string _, bool _, CancellationToken _) =>
            {
                if (token != kind) return IntentValidationResult.Deny("kind_mismatch");
                used.Add($"{kind}:{domain}");
                return IntentValidationResult.Allow();
            });
        var site = new { domain = "app.loc", documentRoot = folder, nodeStartCommand = "npm start" };

        Assert.Null(await Create(site, validator.Object, "node_process, site_root", McpCapabilities.NodeProcess));
        Assert.Equal([$"site_root:{folder}", "node_process:app.loc"], used);
        Assert.Equal("intent_rejected", Error(await Create(site, validator.Object, "node_process", McpCapabilities.NodeProcess)));
    }

    private (string? Refusal, bool NeedsApproval) Verdict(string folder)
    {
        var v = _guard.Check(folder, Sites);
        return (v.Refusal, v.NeedsApproval);
    }
}
