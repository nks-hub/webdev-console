using Microsoft.Extensions.Logging;
using NKS.WebDevConsole.Core.Interfaces;

namespace NKS.WebDevConsole.Daemon.Deploy;

/// <summary>
/// Phase 7.5+++ — REAL local-loopback deploy backend modelled on the
/// nksdeploy folder convention (releases/, current symlink, shared/ with
/// per-release symlinks, retention, .dep/ state). Replaces the prior
/// "copy files + symlink" minimum implementation that lacked shared/
/// and retention semantics.
///
/// Resulting target tree:
/// <code>
///   {target}/
///   ├── releases/
///   │   ├── 20260427_010500/
///   │   ├── 20260427_011200/
///   │   └── 20260427_011900/    ← latest
///   ├── current → releases/20260427_011900/   (symlink, atomic swap)
///   ├── shared/
///   │   ├── log/                (configurable shared dirs)
///   │   ├── temp/
///   │   └── .env                (configurable shared files)
///   └── .dep/                   (release manifest, previous_release ptr)
/// </code>
///
/// Pipeline:
///   1. Validate + setup target tree (releases/, shared/, .dep/).
///   2. Create release dir at <c>{target}/releases/{releaseId}/</c>.
///   3. Recursive copy of source → release dir (skips .git/, node_modules/, etc.).
///   4. Apply shared symlinks: each shared dir/file is moved to shared/
///      on first deploy (seed), then symlinked into the release.
///   5. composer install and database migrations when the host asks for them.
///   6. <c>current</c> symlink swap (or a full copy on Windows without
///      DevMode/admin), see <see cref="ReleaseTree.SwitchTo"/>.
///   7. Health check. When it fails, the previous release is made live again
///      and the run ends as failed.
///   8. Cleanup: keep N most recent releases, delete the rest, never
///      touching the one that <c>current</c> points to.
///
/// A database snapshot, when requested, is taken before step 2; if it fails the
/// deploy stops there.
///
/// Each step broadcasts a `deploy:phase` SSE event so the GUI drawer
/// renders progress. Errors mark the run as failed and broadcast
/// <c>deploy:complete{success:false}</c> with the message.
///
/// Triggered when POST /api/nks.wdc.deploy/sites/{domain}/deploy
/// resolves <c>localPaths.{source,target}</c> (body or host settings).
/// </summary>
public sealed class LocalDeployBackend
{
    private static readonly string[] SkipDirs = { ".git", "node_modules", ".vs", ".next" };

    /// <summary>Default shared paths used when host config doesn't override.
    /// Mirrors the nksdeploy default for a typical Nette/PHP project.</summary>
    private static readonly string[] DefaultSharedDirs = { "log", "temp" };
    private static readonly string[] DefaultSharedFiles = Array.Empty<string>();

    /// <summary>Default retention: keep last 5 releases including current.
    /// Matches nksdeploy default and DeployAdvancedConfig.keepReleases.</summary>
    private const int DefaultKeepReleases = 5;

    /// <summary>Limit for composer install and for the migrations, each.</summary>
    private static readonly TimeSpan BuildStepTimeout = TimeSpan.FromMinutes(30);

    /// <summary>A rollback answers the HTTP caller, so it does not queue behind a long deploy.</summary>
    private static readonly TimeSpan RollbackLockWait = TimeSpan.FromSeconds(10);

    private const int MinHealthSeconds = 5;

    private readonly IDeployRunsRepository _runs;
    private readonly IDeployEventBroadcaster _events;
    private readonly PreDeploySnapshotter _snapshotter;
    private readonly ISiteRegistry _sites;
    private readonly ILogger<LocalDeployBackend> _logger;

    /// <summary>
    /// In-flight deploy registry → CancellationTokenSource keyed by
    /// deployId so the cancel endpoint can interrupt a running backend
    /// task. Entry added when RunAsync starts, removed when it ends
    /// (success/fail/cancel). ConcurrentDictionary because cancel may
    /// fire from another HTTP request thread mid-deploy.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource>
        _inflight = new();

    /// <summary>
    /// Trip the cancellation token for a given deploy if it's still
    /// in flight. Returns true when a CTS was found + cancelled, false
    /// when the deploy already finished. The HTTP cancel endpoint calls
    /// this BEFORE its own DB-status update so the backend has a chance
    /// to bail at its next ct.ThrowIfCancellationRequested check.
    /// </summary>
    public bool TryCancel(string deployId)
    {
        if (_inflight.TryGetValue(deployId, out var cts))
        {
            try { cts.Cancel(); } catch { }
            return true;
        }
        return false;
    }

    public LocalDeployBackend(
        IDeployRunsRepository runs,
        IDeployEventBroadcaster events,
        PreDeploySnapshotter snapshotter,
        ISiteRegistry sites,
        ILogger<LocalDeployBackend> logger)
    {
        _runs = runs;
        _events = events;
        _snapshotter = snapshotter;
        _sites = sites;
        _logger = logger;
    }

    /// <summary>
    /// Deploy options resolved from per-domain settings JSON before the
    /// backend runs. Optional — empty record uses nksdeploy-equivalent
    /// defaults (shared: log/+temp/, retention: 5). With <c>ExportCommit</c> the release
    /// holds the files of that git commit instead of a copy of the source folder.
    /// </summary>
    public sealed record Options(
        IReadOnlyList<string>? SharedDirs = null,
        IReadOnlyList<string>? SharedFiles = null,
        int? KeepReleases = null,
        IReadOnlyList<HookSpec>? Hooks = null,
        IReadOnlyDictionary<string, string>? EnvVars = null,
        NotificationsConfig? Notifications = null,
        string? Domain = null,
        string? Host = null,
        string? HealthCheckUrl = null,
        int SoakSeconds = 0,
        bool AutoRollback = true,
        bool ComposerInstall = false,
        bool RunMigrations = false,
        string? PhpBinaryPath = null,
        bool Snapshot = false,
        int SnapshotRetentionDays = 30,
        int LockTimeoutSeconds = 600,
        string? ExportCommit = null);

    /// <summary>
    /// How a run ended. <paramref name="Status"/> is <c>completed</c>, <c>failed</c> or
    /// <c>cancelled</c>; <paramref name="PreviousRelease"/> is the release that was live before it.
    /// </summary>
    public sealed record Outcome(string Status, string? Error, string? PreviousRelease)
    {
        public bool Succeeded => Status == "completed";
    }

    /// <summary>Result of a rollback; <paramref name="SwitchedTo"/> is null when nothing was switched.</summary>
    public sealed record RollbackResult(string? SwitchedTo, string? Error);

    /// <summary>
    /// Notifications config resolved from settings.notifications. Empty
    /// fields → that channel is silent. notifyOn values are matched to
    /// the deploy outcome (success / failure / awaiting_soak / cancelled).
    /// Mail goes through <paramref name="SmtpHost"/>, by default the local Mailpit.
    /// </summary>
    public sealed record NotificationsConfig(
        string? SlackWebhook = null,
        IReadOnlyList<string>? EmailRecipients = null,
        IReadOnlyList<string>? NotifyOn = null,
        string? SmtpHost = null,
        int? SmtpPort = null,
        string? MailFrom = null);

    /// <summary>
    /// One configured deploy hook. Mirrors DeployHookConfig in api/deploy.ts.
    /// Event values: pre_deploy, post_fetch, pre_switch, post_switch, on_failure, on_rollback.
    /// Type values: shell, http, php.
    /// </summary>
    public sealed record HookSpec(
        string Event, string Type, string Command,
        int TimeoutSeconds = 60,
        bool Enabled = true,
        string? Description = null);

    /// <summary>
    /// Options of a deploy to one host of the settings. Values the request may override
    /// (shared folders, retention, snapshot) are changed by the caller with <c>with</c>.
    /// </summary>
    internal static Options OptionsFor(DeploySiteSettings settings, DeployHostSettings? host, string domain, string hostName) => new(
        SharedDirs: host?.SharedDirs,
        SharedFiles: host?.SharedFiles,
        KeepReleases: settings.KeepReleases,
        Hooks: settings.Hooks,
        EnvVars: settings.EnvVars,
        Notifications: settings.Notifications,
        Domain: domain,
        Host: hostName,
        HealthCheckUrl: host?.HealthCheckUrl,
        SoakSeconds: host?.SoakSeconds ?? 0,
        AutoRollback: host?.AutoRollback ?? true,
        ComposerInstall: host?.ComposerInstall ?? false,
        RunMigrations: host?.RunMigrations ?? false,
        PhpBinaryPath: host?.PhpBinaryPath,
        Snapshot: settings.SnapshotEnabled,
        SnapshotRetentionDays: settings.SnapshotRetentionDays,
        LockTimeoutSeconds: settings.LockTimeoutSeconds);

    /// <summary>
    /// Run the full pipeline and report how it ended. Failures are recorded on the run and
    /// returned, never thrown. Single deploys start it with Task.Run since the
    /// HTTP request returns 202 Accepted before this finishes.
    /// </summary>
    public async Task<Outcome> RunAsync(
        string deployId,
        string releaseId,
        string sourcePath,
        string targetPath,
        Options? options = null,
        CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        options ??= new Options();
        var sharedDirs = options.SharedDirs ?? DefaultSharedDirs;
        var sharedFiles = options.SharedFiles ?? DefaultSharedFiles;
        var keepReleases = Math.Max(1, options.KeepReleases ?? DefaultKeepReleases);
        var hooks = options.Hooks ?? Array.Empty<HookSpec>();
        var envVars = options.EnvVars ?? new Dictionary<string, string>();
        var php = PhpFor(options);
        string? releaseDir = null;
        string? previousRelease = null;
        var switched = false;

        // Phase 7.5+++ — register cancellation source so the cancel
        // endpoint can interrupt this run. Linked CTS combines the
        // caller's ct with our own so external cancel still works.
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var deployCt = runCts.Token;
        _inflight[deployId] = runCts;
        IDisposable? targetLock = null;

        try
        {
            // ── 1. Validate + setup target tree ──────────────────────────
            await PhaseAsync(deployId, "Building", $"Validating source {sourcePath}");
            if (!Directory.Exists(sourcePath))
                throw new DirectoryNotFoundException($"Source path does not exist: {sourcePath}");
            if (sharedDirs.Concat(sharedFiles).FirstOrDefault(LeavesRelease) is { } outside)
                throw new InvalidOperationException($"Shared path '{outside}' must lie inside the release.");

            var tree = new ReleaseTree(targetPath);
            targetLock = await tree.LockAsync(TimeSpan.FromSeconds(Math.Max(1, options.LockTimeoutSeconds)), deployCt);
            await _runs.UpdateStatusAsync(deployId, "running", ct);
            tree.Create();
            previousRelease = tree.ActiveRelease();

            if (options.Snapshot) await TakeSnapshotAsync(deployId, options, deployCt);

            var newRelease = Path.Combine(tree.Releases, releaseId);
            if (Directory.Exists(newRelease))
                throw new IOException($"Release {releaseId} already exists in {tree.Root}.");
            Directory.CreateDirectory(newRelease);
            releaseDir = newRelease;

            // Phase 7.5+++ — pre_deploy hooks fire before any file work.
            await RunHooksAsync(hooks, "pre_deploy", deployId, releaseDir, envVars, php, deployCt);
            deployCt.ThrowIfCancellationRequested();

            // ── 2. Copy source → release dir ─────────────────────────────
            if (options.ExportCommit is { } commit)
            {
                await PhaseAsync(deployId, "Fetching", $"Exporting commit {commit[..Math.Min(8, commit.Length)]} to {releaseDir}");
                await GitSource.ExportAsync(sourcePath, commit, releaseDir, deployCt);
            }
            else
            {
                await PhaseAsync(deployId, "Fetching", $"Copying files to {releaseDir}");
                CopyDirectory(sourcePath, releaseDir, tree.Root, deployCt);
            }

            // post_fetch hooks: copy is done, shared not linked yet.
            await RunHooksAsync(hooks, "post_fetch", deployId, releaseDir, envVars, php, deployCt);
            deployCt.ThrowIfCancellationRequested();

            // ── 3. Apply shared symlinks ─────────────────────────────────
            await PhaseAsync(deployId, "Building",
                $"Linking shared resources ({sharedDirs.Count} dirs, {sharedFiles.Count} files)");
            foreach (var dir in sharedDirs)
                LinkSharedDir(releaseDir, tree.Shared, dir);
            foreach (var file in sharedFiles)
                LinkSharedFile(releaseDir, tree.Shared, file);

            if (options.ComposerInstall) await ComposerInstallAsync(deployId, releaseDir, php, envVars, deployCt);
            if (options.RunMigrations) await MigrateAsync(deployId, releaseDir, php, envVars, deployCt);

            // pre_switch hooks: release is fully prepared, current still old.
            await RunHooksAsync(hooks, "pre_switch", deployId, releaseDir, envVars, php, deployCt);
            if (options.ExportCommit is not null
                && File.Exists(Path.Combine(sourcePath, "vendor", "autoload.php"))
                && !File.Exists(Path.Combine(releaseDir, "vendor", "autoload.php")))
                throw new InvalidOperationException(
                    "The branch has no vendor/ folder, so the site would not start. Turn on composer install for this host.");
            // Last cancellation checkpoint BEFORE the symlink swap (PONR).
            // After this point we don't honor cancel — the deploy is committed.
            deployCt.ThrowIfCancellationRequested();

            // ── 4. Switch ────────────────────────────────────────────────
            await PhaseAsync(deployId, "Switching", "Switching current to the new release");
            tree.SwitchTo(releaseDir);
            switched = true;
            await _runs.MarkPastPonrAsync(deployId, ct);

            // post_switch hooks: current now points at the new release.
            await RunHooksAsync(hooks, "post_switch", deployId, releaseDir, envVars, php, ct);

            // ── 5. Health check ──────────────────────────────────────────
            await PhaseAsync(deployId, "AwaitingSoak", "Soak window started");
            await _runs.UpdateStatusAsync(deployId, "awaiting_soak", ct);
            if (!string.IsNullOrEmpty(options.HealthCheckUrl))
            {
                await DispatchNotificationsAsync(options, deployId, "awaiting_soak", sw.ElapsedMilliseconds, null, ct);
                // Cancel is not honoured here: the release is already live.
                var health = await ProbeHealthAsync(options.HealthCheckUrl,
                    Math.Max(MinHealthSeconds, options.SoakSeconds), default);
                await PhaseAsync(deployId, "AwaitingSoak", health.ok
                    ? $"Health check OK ({health.statusCode}, {health.latencyMs} ms)"
                    : $"Health check FAILED: {health.error}");
                if (!health.ok)
                    throw new InvalidOperationException(await RecoverFromFailedHealthCheckAsync(
                        deployId, tree, previousRelease, health.error, options, hooks, envVars, php, ct));
            }

            // ── 6. Cleanup old releases ──────────────────────────────────
            await PhaseAsync(deployId, "Building", $"Cleaning up old releases (keep: {keepReleases})");
            CleanupOldReleases(tree.Releases, releaseDir, keepReleases > 1 ? previousRelease : null, keepReleases);

            sw.Stop();
            await _runs.MarkCompletedAsync(deployId, success: true, exitCode: 0,
                errorMessage: null, durationMs: sw.ElapsedMilliseconds, ct);
            await _events.BroadcastAsync("deploy:complete",
                new { deployId, domain = options.Domain, host = options.Host, success = true,
                      durationMs = sw.ElapsedMilliseconds, releaseDir });
            await DispatchNotificationsAsync(options, deployId, "success", sw.ElapsedMilliseconds, null, ct);
            return new Outcome("completed", null, previousRelease);
        }
        catch (OperationCanceledException) when (deployCt.IsCancellationRequested && !switched)
        {
            // Cancelled by the operator: not a failure, so no on_failure hooks.
            sw.Stop();
            _logger.LogInformation("Local deploy {DeployId} cancelled by operator", deployId);
            DiscardUnusedRelease(releaseDir);
            try { await _runs.MarkCompletedAsync(deployId, success: false, exitCode: -2,
                errorMessage: "cancelled by operator", durationMs: sw.ElapsedMilliseconds, default); } catch { }
            // Last, because MarkCompletedAsync writes "failed".
            try { await _runs.UpdateStatusAsync(deployId, "cancelled", default); } catch { }
            try { await _events.BroadcastAsync("deploy:complete",
                new { deployId, domain = options.Domain, host = options.Host, success = false, error = "cancelled" }); } catch { }
            await DispatchNotificationsAsync(options, deployId, "cancelled", sw.ElapsedMilliseconds, null, default);
            return new Outcome("cancelled", "cancelled by operator", previousRelease);
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogWarning(ex, "Local deploy {DeployId} failed: {Msg}", deployId, ex.Message);
            // on_failure hooks — best-effort, never block reporting the failure.
            try { await RunHooksAsync(hooks, "on_failure", deployId, releaseDir ?? targetPath, envVars, php, default); }
            catch { }
            if (!switched) DiscardUnusedRelease(releaseDir);
            try { await _runs.MarkCompletedAsync(deployId, success: false, exitCode: -1,
                errorMessage: ex.Message, durationMs: sw.ElapsedMilliseconds, default); } catch { }
            try { await _events.BroadcastAsync("deploy:complete",
                new { deployId, domain = options.Domain, host = options.Host, success = false, error = ex.Message }); } catch { }
            await DispatchNotificationsAsync(options, deployId, "failure", sw.ElapsedMilliseconds, ex.Message, default);
            return new Outcome("failed", ex.Message, previousRelease);
        }
        finally
        {
            targetLock?.Dispose();
            // Always remove from registry so cancel of a finished deploy
            // returns false rather than triggering ghost cancellations.
            _inflight.TryRemove(deployId, out _);
        }
    }

    /// <summary>
    /// Makes another release of the target live: <paramref name="releaseDir"/>, or the one that
    /// was live before when it is null. Runs the on_rollback hooks after a real switch.
    /// </summary>
    /// <param name="expectedLive">Refuse unless this release is the live one.</param>
    internal async Task<RollbackResult> RollbackAsync(
        string runId, string targetPath, string? releaseDir, string? expectedLive, Options options, CancellationToken ct)
    {
        var tree = new ReleaseTree(targetPath);
        try
        {
            using var held = await tree.LockAsync(RollbackLockWait, ct);
            var live = tree.ActiveRelease();
            if (expectedLive is not null && !ReleaseTree.SamePath(live, expectedLive))
                return new RollbackResult(null,
                    $"Release {Path.GetFileName(expectedLive)} is not live; the live one is {Path.GetFileName(live) ?? "unknown"}.");
            var goal = releaseDir ?? tree.PreviousRelease();
            if (goal is null)
                return new RollbackResult(null, "There is no previous release to roll back to.");
            if (ReleaseTree.SamePath(goal, live))
                return new RollbackResult(null, $"Release {Path.GetFileName(goal)} is already live.");
            tree.SwitchTo(goal);
            await RunHooksAsync(options.Hooks ?? [], "on_rollback", runId, goal,
                options.EnvVars ?? new Dictionary<string, string>(), PhpFor(options), ct);
            return new RollbackResult(goal, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            _logger.LogWarning(ex, "Rollback of {Target} failed", targetPath);
            return new RollbackResult(null, ex.Message);
        }
    }

    /// <summary>Goes back to the previous release when allowed. Returns the error text for the run.</summary>
    private async Task<string> RecoverFromFailedHealthCheckAsync(
        string deployId, ReleaseTree tree, string? previousRelease, string? healthError, Options options,
        IReadOnlyList<HookSpec> hooks, IReadOnlyDictionary<string, string> envVars, string php, CancellationToken ct)
    {
        var reason = $"Health check of {options.HealthCheckUrl} failed: {healthError}.";
        if (!options.AutoRollback) return $"{reason} Automatic rollback is off, so the new release stays live.";
        if (previousRelease is null) return $"{reason} There is no previous release to go back to.";
        try
        {
            await PhaseAsync(deployId, "RollingBack", $"Switching back to {Path.GetFileName(previousRelease)}");
            tree.SwitchTo(previousRelease);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Automatic rollback of deploy {DeployId} failed", deployId);
            return $"{reason} Switching back to {Path.GetFileName(previousRelease)} failed too: {ex.Message}";
        }
        await RunHooksAsync(hooks, "on_rollback", deployId, previousRelease, envVars, php, ct);
        return $"{reason} Switched back to release {Path.GetFileName(previousRelease)}.";
    }

    private async Task TakeSnapshotAsync(string deployId, Options options, CancellationToken ct)
    {
        await PhaseAsync(deployId, "Building", "Taking a database snapshot");
        PreDeploySnapshotResult snapshot;
        try
        {
            snapshot = await _snapshotter.CreateAsync(options.Domain ?? "", deployId, options.Host,
                PreDeploySnapshotter.PreDeployFolder, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException($"Database snapshot failed, nothing was deployed. {ex.Message}", ex);
        }
        await _runs.UpdatePreDeployBackupAsync(deployId, snapshot.Path, snapshot.SizeBytes, ct);
        SnapshotFiles.Purge(await _runs.ListForDomainAsync(options.Domain ?? "", 1000, ct),
            options.SnapshotRetentionDays, DateTimeOffset.UtcNow);
    }

    private async Task ComposerInstallAsync(
        string deployId, string releaseDir, string php, IReadOnlyDictionary<string, string> envVars, CancellationToken ct)
    {
        if (!File.Exists(Path.Combine(releaseDir, "composer.json")))
        {
            await PhaseAsync(deployId, "Building", "composer install skipped: the project has no composer.json");
            return;
        }
        await PhaseAsync(deployId, "Building", "Running composer install");
        string[] arguments = ["install", "--no-dev", "--no-interaction", "--no-progress", "--prefer-dist", "--optimize-autoloader"];
        if (DeployTools.FindComposerPhar() is { } phar)
            await RunProcessAsync(php, [phar, .. arguments], releaseDir, envVars, BuildStepTimeout, ct);
        else if (DeployTools.FindInPath(OperatingSystem.IsWindows() ? "composer.bat" : "composer") is { } composer)
            await RunProcessAsync(composer, arguments, releaseDir, envVars, BuildStepTimeout, ct);
        else
            throw new InvalidOperationException(
                "composer install is on for this host, but Composer is not installed. Install it on the Composer page or turn the step off.");
    }

    private async Task MigrateAsync(
        string deployId, string releaseDir, string php, IReadOnlyDictionary<string, string> envVars, CancellationToken ct)
    {
        if (DeployTools.MigrationCommand(releaseDir) is not { } command)
        {
            await PhaseAsync(deployId, "Building",
                "Migrations skipped: no Laravel, Doctrine, Nextras or Phinx migrations found in the project");
            return;
        }
        await PhaseAsync(deployId, "Building", $"Running migrations: {string.Join(' ', command)}");
        await RunProcessAsync(php, command, releaseDir, envVars, BuildStepTimeout, ct);
    }

    internal string PhpFor(Options options) =>
        options.PhpBinaryPath ?? DeployTools.FindPhp(_sites.GetSite(options.Domain ?? "")?.PhpVersion);

    private Task PhaseAsync(string deployId, string phase, string message) =>
        _events.BroadcastAsync("deploy:phase", new { deployId, phase, message });

    /// <summary>
    /// A release that never went live must not stay in releases/: retention would count it and
    /// the Releases tab would offer it for a rollback. Links to shared/ are removed, not followed.
    /// </summary>
    private void DiscardUnusedRelease(string? releaseDir)
    {
        if (releaseDir is null) return;
        try { ReleaseTree.Remove(releaseDir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Unfinished release {Dir} could not be removed", releaseDir);
        }
    }

    /// <summary>
    /// Tells the configured channels how a deploy went. A channel that fails is logged and does
    /// not stop the others or change the result of the deploy.
    /// </summary>
    /// <param name="outcome">success, failure, awaiting_soak or cancelled, as in settings.notifyOn.</param>
    internal async Task DispatchNotificationsAsync(
        Options options, string deployId, string outcome, long durationMs, string? error, CancellationToken ct)
    {
        if (options.Notifications is not { } cfg) return;
        var notifyOn = cfg.NotifyOn ?? ["success", "failure"];
        if (!notifyOn.Contains(outcome, StringComparer.OrdinalIgnoreCase)) return;
        var message = new DeployNotification(options.Domain ?? "?", options.Host ?? "?", deployId, outcome, durationMs, error);

        if (!string.IsNullOrEmpty(cfg.SlackWebhook))
        {
            try { await message.PostToSlackAsync(cfg.SlackWebhook, ct); }
            catch (Exception ex) { _logger.LogWarning(ex, "Slack notification of deploy {DeployId} failed", deployId); }
        }
        if (cfg.EmailRecipients is { Count: > 0 })
        {
            try { await message.SendMailAsync(cfg, ct); }
            catch (Exception ex) { _logger.LogWarning(ex, "E-mail notification of deploy {DeployId} failed", deployId); }
        }
    }

    /// <summary>
    /// Probe healthCheckUrl with HTTP GET. Returns the resolved status
    /// code + latency on success, error message on failure. Soak window
    /// is the upper bound; we retry until success or timeout. NEVER
    /// throws — soak failures shouldn't crash the backend.
    /// </summary>
    public static async Task<(bool ok, int statusCode, long latencyMs, string? error)> ProbeHealthAsync(
        string url, int soakSeconds, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(Math.Max(2, soakSeconds));
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        Exception? lastEx = null;
        int lastStatus = 0;
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            try
            {
                using var resp = await http.GetAsync(url, ct);
                lastStatus = (int)resp.StatusCode;
                if (resp.IsSuccessStatusCode)
                {
                    sw.Stop();
                    return (true, lastStatus, sw.ElapsedMilliseconds, null);
                }
            }
            catch (Exception ex) { lastEx = ex; }
            try { await Task.Delay(500, ct); } catch { break; }
        }
        sw.Stop();
        return (false, lastStatus, sw.ElapsedMilliseconds,
            lastEx?.Message ?? $"HTTP {lastStatus}");
    }

    /// <summary>
    /// Execute every enabled hook matching the given event in declared
    /// order. Each hook runs sequentially (parallelism would mask which
    /// step failed in operator logs). Failures broadcast a `deploy:hook`
    /// SSE event but do NOT abort the deploy — the operator can
    /// configure on_failure hooks for that. Honors per-hook timeout.
    /// </summary>
    private async Task RunHooksAsync(
        IReadOnlyList<HookSpec> hooks, string evt,
        string deployId, string releaseDir,
        IReadOnlyDictionary<string, string> envVars, string php,
        CancellationToken ct)
    {
        var matched = hooks.Where(h => h.Enabled && string.Equals(h.Event, evt, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matched.Count == 0) return;

        await _events.BroadcastAsync("deploy:phase",
            new { deployId, phase = "Building",
                  message = $"Running {matched.Count} {evt} hook(s)" });

        foreach (var hook in matched)
        {
            var hookSw = System.Diagnostics.Stopwatch.StartNew();
            var label = hook.Description ?? hook.Command;
            try
            {
                await ExecuteHookAsync(hook, releaseDir, envVars, php, ct);
                hookSw.Stop();
                await _events.BroadcastAsync("deploy:hook",
                    new { deployId, evt, type = hook.Type, label,
                          ok = true, durationMs = hookSw.ElapsedMilliseconds });
                _logger.LogInformation("Hook {Event}/{Type} OK in {Ms}ms: {Label}",
                    evt, hook.Type, hookSw.ElapsedMilliseconds, label);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                hookSw.Stop();
                _logger.LogWarning(ex, "Hook {Event}/{Type} FAILED: {Label} — {Msg}",
                    evt, hook.Type, label, ex.Message);
                await _events.BroadcastAsync("deploy:hook",
                    new { deployId, evt, type = hook.Type, label,
                          ok = false, error = ex.Message, durationMs = hookSw.ElapsedMilliseconds });
                // Continue to next hook — failure-isolation. on_failure
                // hooks intentionally fall through so the operator's
                // notification still fires when a recovery hook errors.
            }
        }
    }

    /// <summary>
    /// Public entry for test-hook flows. Wraps ExecuteHookAsync with a
    /// stopwatch + try/catch so the daemon endpoint can return a clean
    /// shape `{ok, durationMs, error?}` to the GUI's Test button.
    /// </summary>
    public async Task<(bool ok, long durationMs, string? error)> TestHookAsync(
        HookSpec hook, string workingDir,
        IReadOnlyDictionary<string, string>? envVars = null,
        string php = "php",
        CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await ExecuteHookAsync(hook, workingDir,
                envVars ?? new Dictionary<string, string>(), php, ct);
            sw.Stop();
            return (true, sw.ElapsedMilliseconds, null);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return (false, sw.ElapsedMilliseconds, ex.Message);
        }
    }

    /// <summary>
    /// Dispatch one hook by type. shell → cmd.exe (Windows) or sh -c
    /// (POSIX). http → POST to URL with deploy context as body. php →
    /// `php -r {command}` if no path-like first token, else php {file}.
    /// All paths run with the release dir as working directory + envVars
    /// merged into the process environment.
    /// </summary>
    private static async Task ExecuteHookAsync(
        HookSpec hook, string releaseDir,
        IReadOnlyDictionary<string, string> envVars, string php,
        CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(Math.Max(1, hook.TimeoutSeconds));

        switch (hook.Type.ToLowerInvariant())
        {
            case "http":
                using (var http = new HttpClient { Timeout = timeout })
                {
                    var payload = System.Text.Json.JsonSerializer.Serialize(
                        new { releaseDir, hook.Event });
                    using var req = new HttpRequestMessage(HttpMethod.Post, hook.Command)
                    {
                        Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json"),
                    };
                    using var resp = await http.SendAsync(req, ct);
                    if (!resp.IsSuccessStatusCode)
                        throw new InvalidOperationException(
                            $"HTTP hook returned {(int)resp.StatusCode} {resp.ReasonPhrase}");
                }
                return;

            case "php":
                {
                    // First token decides: looks-like-path → run as script,
                    // else treat the whole command as inline code via -r.
                    var firstToken = hook.Command.Split(' ', 2)[0];
                    var isPath = firstToken.EndsWith(".php", StringComparison.OrdinalIgnoreCase)
                                 || File.Exists(firstToken)
                                 || File.Exists(Path.Combine(releaseDir, firstToken));
                    var args = isPath ? hook.Command : $"-r \"{hook.Command.Replace("\"", "\\\"")}\"";
                    await RunProcessAsync(php, args, releaseDir, envVars, timeout, ct);
                }
                return;

            case "shell":
            default:
                if (OperatingSystem.IsWindows())
                    await RunProcessAsync("cmd.exe", $"/c {hook.Command}", releaseDir, envVars, timeout, ct);
                else
                    await RunProcessAsync("sh", $"-c \"{hook.Command.Replace("\"", "\\\"")}\"", releaseDir, envVars, timeout, ct);
                return;
        }
    }

    private static Task RunProcessAsync(
        string fileName, IEnumerable<string> arguments, string workingDir,
        IReadOnlyDictionary<string, string> envVars, TimeSpan timeout, CancellationToken ct) =>
        RunProcessAsync(new System.Diagnostics.ProcessStartInfo(fileName, arguments), workingDir, envVars, timeout, ct);

    private static Task RunProcessAsync(
        string fileName, string arguments, string workingDir,
        IReadOnlyDictionary<string, string> envVars, TimeSpan timeout, CancellationToken ct) =>
        RunProcessAsync(new System.Diagnostics.ProcessStartInfo(fileName, arguments), workingDir, envVars, timeout, ct);

    /// <summary>
    /// Runs a child process to its end. Both output streams are read all the time, otherwise a
    /// process that prints more than the pipe holds would wait forever. On timeout or cancel the
    /// whole process tree is killed. Throws on a non-zero exit code with the end of the output.
    /// </summary>
    private static async Task RunProcessAsync(
        System.Diagnostics.ProcessStartInfo psi, string workingDir,
        IReadOnlyDictionary<string, string> envVars, TimeSpan timeout, CancellationToken ct)
    {
        psi.WorkingDirectory = workingDir;
        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.CreateNoWindow = true;
        foreach (var (k, v) in envVars) psi.Environment[k] = v;

        var name = Path.GetFileName(psi.FileName);
        using var proc = System.Diagnostics.Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start {name}");
        var stdout = ReadTailAsync(proc.StandardOutput);
        var stderr = ReadTailAsync(proc.StandardError);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            await proc.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* already gone */ }
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"{name} did not finish within {(int)timeout.TotalSeconds} s and was stopped");
        }
        if (proc.ExitCode == 0) return;

        // A background child can keep the pipes open after the process ended, so do not wait for it long.
        var output = Task.WhenAll(stderr, stdout);
        await Task.WhenAny(output, Task.Delay(TimeSpan.FromSeconds(5), ct));
        var text = output.IsCompletedSuccessfully
            ? output.Result.FirstOrDefault(s => s.Length > 0) ?? ""
            : "";
        throw new InvalidOperationException($"{name} exited with {proc.ExitCode}: {text}");
    }

    /// <summary>Reads a stream to its end and keeps the last few KB for the error message.</summary>
    private static async Task<string> ReadTailAsync(StreamReader reader)
    {
        const int Keep = 4000;
        var tail = new System.Text.StringBuilder();
        var buffer = new char[4096];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer)) > 0)
            {
                tail.Append(buffer, 0, read);
                if (tail.Length > Keep * 2) tail.Remove(0, tail.Length - Keep);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { /* process was killed */ }
        if (tail.Length > Keep) tail.Remove(0, tail.Length - Keep);
        return tail.ToString().Trim();
    }

    /// <summary>
    /// Recursive directory copy excluding well-known build artefact dirs.
    /// Optional cancellation token checked between entries so a mid-copy
    /// cancel doesn't have to wait for the whole tree to finish before
    /// the next phase checkpoint can fire. Throws OperationCanceledException
    /// when tripped — caller's catch handles audit + cleanup.
    /// <paramref name="skip"/> is the deploy target, which may lie inside the source.
    /// </summary>
    private static void CopyDirectory(string source, string dest, string skip, CancellationToken ct = default)
    {
        Directory.CreateDirectory(dest);
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(entry);
            if (IsBuildFolder(source, name) || ReleaseTree.SamePath(entry, skip)) continue;
            var dst = Path.Combine(dest, name);
            if (Directory.Exists(entry)) CopyDirectory(entry, dst, skip, ct);
            else File.Copy(entry, dst, overwrite: true);
        }
    }

    /// <summary>
    /// bin/ and obj/ are build output only next to a .NET project; in a PHP project bin/ holds
    /// the console script the migrations need.
    /// </summary>
    private static bool IsBuildFolder(string parent, string name) =>
        Array.Exists(SkipDirs, s => string.Equals(s, name, StringComparison.OrdinalIgnoreCase))
        || ((name.Equals("bin", StringComparison.OrdinalIgnoreCase) || name.Equals("obj", StringComparison.OrdinalIgnoreCase))
            && Directory.EnumerateFiles(parent, "*.??proj").Any());

    /// <summary>True for a shared path that is not strictly below the release folder (<c>../other</c>, <c>.</c>).</summary>
    private static bool LeavesRelease(string relPath)
    {
        var root = Path.Combine(Path.GetTempPath(), "release");
        return !Config.PathContainment.IsUnder(root, Path.Combine(root, relPath.TrimStart('/', '\\')));
    }

    /// <summary>
    /// Replaces a release-side directory with a link into shared/. The first deploy that has the
    /// folder seeds shared/ with it; from then on the data in shared/ belongs to the deployed app
    /// and the copy that came with the source is thrown away.
    /// </summary>
    private void LinkSharedDir(string releaseDir, string sharedRoot, string relPath)
    {
        var relTrim = relPath.TrimStart('/', '\\');
        var releasePath = Path.Combine(releaseDir, relTrim);
        var sharedPath = Path.Combine(sharedRoot, relTrim);
        var seeded = Directory.Exists(sharedPath);

        if (Directory.Exists(releasePath) && new DirectoryInfo(releasePath).LinkTarget is null && !seeded)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(sharedPath)!);
            Directory.Move(releasePath, sharedPath);
        }
        ReleaseTree.Remove(releasePath);
        Directory.CreateDirectory(sharedPath);

        var parent = Path.GetDirectoryName(releasePath);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

        try
        {
            Directory.CreateSymbolicLink(releasePath, sharedPath);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            _logger.LogInformation(
                "Shared dir symlink failed for {Path}; copying instead. Reason: {Msg}",
                relTrim, ex.Message);
            CopyDirectory(sharedPath, releasePath, skip: sharedPath + ".none");
        }
    }

    /// <summary>
    /// Move a file out of the release into shared/ on first deploy then
    /// symlink it back. If the file doesn't exist anywhere yet, an empty
    /// placeholder is created in shared/ — matches nksdeploy behaviour
    /// for files like <c>.env</c> that the operator populates manually.
    /// </summary>
    private void LinkSharedFile(string releaseDir, string sharedRoot, string relPath)
    {
        var relTrim = relPath.TrimStart('/', '\\');
        var releasePath = Path.Combine(releaseDir, relTrim);
        var sharedPath = Path.Combine(sharedRoot, relTrim);

        var sharedParent = Path.GetDirectoryName(sharedPath);
        if (!string.IsNullOrEmpty(sharedParent)) Directory.CreateDirectory(sharedParent);

        if (!File.Exists(sharedPath))
        {
            if (File.Exists(releasePath))
                File.Move(releasePath, sharedPath); // seed from release
            else
                File.WriteAllText(sharedPath, string.Empty); // placeholder
        }
        else if (File.Exists(releasePath))
        {
            File.Delete(releasePath); // stale copy from prior seed
        }

        var releaseParent = Path.GetDirectoryName(releasePath);
        if (!string.IsNullOrEmpty(releaseParent)) Directory.CreateDirectory(releaseParent);

        try
        {
            File.CreateSymbolicLink(releasePath, sharedPath);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            _logger.LogInformation(
                "Shared file symlink failed for {Path}; copying instead. Reason: {Msg}",
                relTrim, ex.Message);
            File.Copy(sharedPath, releasePath, overwrite: true);
        }
    }

    /// <summary>
    /// Lexicographic-sorted retention. Release IDs are timestamped
    /// (<c>yyyyMMdd_HHmmss</c>) so name ordering matches chronological
    /// ordering. Keeps the N newest, never deletes the directory that
    /// <c>current</c> points to (defensive — under normal conditions
    /// the just-created release IS the newest so this is the same path,
    /// but during edge cases like manual rollback they diverge) nor
    /// <paramref name="rollbackRelease"/>, the one a rollback would return to.
    /// </summary>
    private void CleanupOldReleases(string releasesDir, string activeRelease, string? rollbackRelease, int keep)
    {
        if (!Directory.Exists(releasesDir)) return;
        var all = Directory.EnumerateDirectories(releasesDir)
            .OrderBy(d => Path.GetFileName(d), StringComparer.Ordinal)
            .ToList();
        if (all.Count <= keep) return;

        var toDelete = all.Take(all.Count - keep).ToList();
        foreach (var dir in toDelete)
        {
            if (ReleaseTree.SamePath(dir, activeRelease) || ReleaseTree.SamePath(dir, rollbackRelease))
                continue;
            try
            {
                Directory.Delete(dir, recursive: true);
                _logger.LogInformation("Pruned old release {Dir}", dir);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to prune release {Dir}: {Msg}", dir, ex.Message);
            }
        }
    }
}
