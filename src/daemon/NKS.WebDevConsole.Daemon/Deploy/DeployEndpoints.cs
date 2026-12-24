using Dapper;
using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Daemon.Data;
using NKS.WebDevConsole.Daemon.Services;

namespace NKS.WebDevConsole.Daemon.Deploy;

/// <summary>
/// Route registrations for the /api/nks.wdc.deploy/* surface — deploy runs,
/// rollback, groups, snapshots and the hook/notification test probes.
///
/// Lifted verbatim out of Program.cs. Several registrations sit behind
/// <c>if (legacyHostHandlersAtBoot)</c>: that is the plugin-cutover
/// switch, read once at boot. When it is false the daemon leaves those routes
/// unregistered so the deploy plugin's own handlers win the conflict guard, so
/// the guards have to stay exactly where they are.
/// </summary>
internal static class DeployEndpoints
{
    /// <summary>
    /// Phase 7.1a deploy subsystem toggle. Shared with Program.cs, whose
    /// pre-auth gate middleware short-circuits /api/nks.wdc.deploy/* to 404
    /// using the same flag.
    /// </summary>
    internal static bool IsDeployEnabled(HttpContext ctx) =>
        ctx.RequestServices.GetRequiredService<SettingsStore>()
            .GetBool("deploy", "enabled", defaultValue: true);

    /// <summary>
    /// Saved deploy settings of a site, or the error to answer with when the file is damaged.
    /// Mail goes to the managed Mailpit unless the site names its own SMTP server.
    /// </summary>
    private static bool TryLoadSettings(
        HttpContext ctx, string domain,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out DeploySiteSettings? settings,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out IResult? problem)
    {
        problem = null;
        settings = null;
        try
        {
            settings = DeploySiteSettings.Load(domain);
        }
        catch (InvalidDataException ex)
        {
            problem = Results.Json(new { error = "settings_unreadable", detail = ex.Message }, statusCode: 500);
            return false;
        }
        var mail = settings.Notifications;
        if (mail.SmtpHost is null && mail.SmtpPort is null
            && ctx.RequestServices.GetRequiredService<SettingsStore>().GetInt("ports", "mailpitSmtp", 0) is > 0 and var port)
            settings = settings with { Notifications = mail with { SmtpPort = port } };
        return true;
    }

    /// <summary>Who asked for the operation, as stored in <c>deploy_runs.triggered_by</c>.</summary>
    private static string Trigger(string? intentToken) =>
        !string.IsNullOrEmpty(intentToken) || NKS.WebDevConsole.Daemon.Mcp.McpCallerContext.IsMcpToken ? "mcp" : "gui";

    /// <summary>
    /// Branch and commit a deploy of the folder records, or the error to answer with. A requested
    /// branch must exist; without one it is whatever the folder has checked out, if it uses git.
    /// </summary>
    private static async Task<(string? Branch, string? Commit, IResult? Problem)> ResolveCommitAsync(
        string source, string? branch, CancellationToken ct)
    {
        var head = await GitSource.HeadAsync(source, ct);
        if (branch is null) return (head?.Branch, head?.Commit, null);
        if (head is null)
            return (null, null, Results.BadRequest(new
            {
                error = "not_a_git_repository",
                detail = $"Branch {branch} cannot be deployed: {source} is not in a git repository, or git is not installed.",
            }));
        return await GitSource.FindBranchAsync(source, branch, ct) is { } commit
            ? (branch, commit, null)
            : (null, null, Results.BadRequest(new
            {
                error = "branch_not_found",
                detail = $"The repository in {source} has no branch {branch}.",
            }));
    }

    private static string? RequestedBranch(System.Text.Json.JsonElement root) =>
        root.TryGetProperty("branch", out var el) && el.ValueKind == System.Text.Json.JsonValueKind.String
        && !string.IsNullOrWhiteSpace(el.GetString()) ? el.GetString()!.Trim() : null;

    /// <summary>Commit of the release that is live on the host, when its deploy recorded one.</summary>
    private static async Task<string?> LiveCommitAsync(
        IDeployRunsRepository runs, string domain, string host, string target, CancellationToken ct)
    {
        if (Path.GetFileName(new ReleaseTree(target).ActiveRelease()) is not { Length: > 0 } live) return null;
        return (await runs.ListForDomainAsync(domain, 200, ct))
            .FirstOrDefault(r => string.Equals(r.Host, host, StringComparison.OrdinalIgnoreCase)
                && r.BackendId == "local" && r.ReleaseId == live)?.CommitSha;
    }

    /// <summary>
    /// Deploys already started, by the idempotency key of their request, so that a client that
    /// repeats a request it got no answer to does not deploy twice. A restart ends running
    /// deploys anyway, so memory is enough.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string DeployId, DateTimeOffset At)> StartedByKey = new();

    private static string? StartedDeploy(string? key)
    {
        foreach (var (old, entry) in StartedByKey)
            if (entry.At < DateTimeOffset.UtcNow.AddDays(-1)) StartedByKey.TryRemove(old, out _);
        return key is not null && StartedByKey.TryGetValue(key, out var started) ? started.DeployId : null;
    }

    /// <summary>History row for a rollback or a file restore; both are finished when it is written.</summary>
    private static DeployRunRow FinishedRun(
        string id, string domain, string host, string releaseId, string backendId, string triggeredBy,
        DateTimeOffset startedAt, string? error)
    {
        var now = DateTimeOffset.UtcNow;
        return new DeployRunRow(
            Id: id, Domain: domain, Host: host, ReleaseId: releaseId, Branch: null, CommitSha: null,
            Status: error is null ? "completed" : "failed",
            IsPastPonr: error is null,
            StartedAt: startedAt, CompletedAt: now,
            ExitCode: error is null ? 0 : -1,
            ErrorMessage: error,
            DurationMs: (long)(now - startedAt).TotalMilliseconds,
            TriggeredBy: triggeredBy, BackendId: backendId,
            CreatedAt: startedAt, UpdatedAt: now);
    }

    public static void MapDeployEndpoints(this WebApplication app, bool legacyHostHandlersAtBoot)
    {
        if (legacyHostHandlersAtBoot)
        {
        app.MapPost("/api/nks.wdc.deploy/sites/{domain}/hooks/test", async (
            string domain, HttpContext ctx,
            NKS.WebDevConsole.Daemon.Deploy.LocalDeployBackend localBackend,
            NKS.WebDevConsole.Core.Interfaces.IDeployIntentValidator intentValidator,
            ISiteRegistry sites,
            CancellationToken ct) =>
        {
            if (!IsDeployEnabled(ctx)) return Results.NotFound(new { error = "deploy_disabled" });
            // Phase 7.5+++ — optional MCP intent gate. test-hook runs arbitrary
            // shell/http/php commands; if AI can call this without a confirmed
            // intent, the operator's intent gates on deploy/rollback/restore are
            // bypassable. Validate-before-not-found ordering keeps the oracle
            // shape consistent with the rest of the gated endpoints.
            var thIntentToken = ctx.Request.Headers["X-Intent-Token"].FirstOrDefault();
            if (!string.IsNullOrEmpty(thIntentToken) || NKS.WebDevConsole.Daemon.Mcp.McpCallerContext.IsMcpToken)
            {
                var thAllowUnconfirmed = string.Equals(
                    ctx.Request.Headers["X-Allow-Unconfirmed"].FirstOrDefault(), "true",
                    StringComparison.OrdinalIgnoreCase);
                var thVerdict = await intentValidator.ValidateAndConsumeAsync(
                    thIntentToken ?? "", "test_hook", domain, host: "*", thAllowUnconfirmed, ct);
                if (!thVerdict.Ok)
                    return Results.Json(new { error = "intent_rejected", reason = thVerdict.Reason, detail = thVerdict.Detail },
                        statusCode: thVerdict.Reason == "pending_confirmation" ? 425 : 403);
            }
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
            var root = doc.RootElement;
            var ty = root.TryGetProperty("type", out var tEl) ? tEl.GetString() ?? "shell" : "shell";
            var cmd = root.TryGetProperty("command", out var cEl) ? cEl.GetString() ?? "" : "";
            if (string.IsNullOrEmpty(cmd))
                return Results.BadRequest(new { error = "command_required" });
            var to = root.TryGetProperty("timeoutSeconds", out var toEl) && toEl.TryGetInt32(out var toVal) ? toVal : 30;
            var desc = root.TryGetProperty("description", out var dEl) ? dEl.GetString() : null;

            if (!TryLoadSettings(ctx, domain, out var settings, out var problem)) return problem;

            // Resolve working dir: body override → the first deployed host's current/
            // → system temp. Falling all the way through to temp lets the operator
            // smoke-test a hook even when no host is configured yet.
            string? workingDir = root.TryGetProperty("workingDir", out var wdEl) ? wdEl.GetString() : null;
            if (string.IsNullOrEmpty(workingDir))
                workingDir = settings.Hosts
                    .Where(h => h.LocalTargetPath is not null)
                    .Select(h => new ReleaseTree(h.LocalTargetPath!).Current)
                    .FirstOrDefault(Directory.Exists) ?? Path.GetTempPath();

            var spec = new NKS.WebDevConsole.Daemon.Deploy.LocalDeployBackend.HookSpec(
                Event: "test", Type: ty, Command: cmd, TimeoutSeconds: to, Enabled: true, Description: desc);
            var php = settings.Hosts.FirstOrDefault(h => h.PhpBinaryPath is not null)?.PhpBinaryPath
                ?? DeployTools.FindPhp(sites.GetSite(domain)?.PhpVersion);
            var (ok, durationMs, error) = await localBackend.TestHookAsync(spec, workingDir, settings.EnvVars, php, ct);
            return Results.Ok(new { ok, durationMs, error, workingDir });
        });

        // Sends one test message so the operator can check a channel without a real
        // deploy. Body: { channel?: "slack" | "email", slackWebhook?, emailRecipients?,
        // smtpHost?, smtpPort?, mailFrom?, host? }; missing values come from the settings.
        app.MapPost("/api/nks.wdc.deploy/sites/{domain}/notifications/test", async (
            string domain, HttpContext ctx,
            CancellationToken ct) =>
        {
            if (!IsDeployEnabled(ctx)) return Results.NotFound(new { error = "deploy_disabled" });
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
            var root = doc.RootElement;
            if (!TryLoadSettings(ctx, domain, out var settings, out var problem)) return problem;

            string? Field(string name) =>
                root.TryGetProperty(name, out var el) && el.ValueKind == System.Text.Json.JsonValueKind.String
                && !string.IsNullOrWhiteSpace(el.GetString()) ? el.GetString() : null;

            var message = new DeployNotification(domain, Field("host") ?? "test",
                "test-" + Guid.NewGuid().ToString("D")[..8], "test", 0, null);
            Func<Task> send;
            if (string.Equals(Field("channel"), "email", StringComparison.OrdinalIgnoreCase))
            {
                var cfg = settings.Notifications;
                cfg = cfg with
                {
                    EmailRecipients = DeploySiteSettings.Strings(root, "emailRecipients") ?? cfg.EmailRecipients,
                    SmtpHost = Field("smtpHost") ?? cfg.SmtpHost,
                    SmtpPort = root.TryGetProperty("smtpPort", out var spEl) && spEl.TryGetInt32(out var sp) ? sp : cfg.SmtpPort,
                    MailFrom = Field("mailFrom") ?? cfg.MailFrom,
                };
                if (cfg.EmailRecipients is not { Count: > 0 })
                    return Results.BadRequest(new { error = "email_recipients_not_configured" });
                send = () => message.SendMailAsync(cfg, ct);
            }
            else
            {
                var slack = Field("slackWebhook") ?? settings.Notifications.SlackWebhook;
                if (string.IsNullOrEmpty(slack))
                    return Results.BadRequest(new { error = "slack_webhook_not_configured" });
                send = () => message.PostToSlackAsync(slack, ct);
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            string? err = null;
            try { await send(); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { err = ex.Message; }
            return Results.Ok(new { ok = err is null, durationMs = sw.ElapsedMilliseconds, error = err });
        });

        app.MapPost("/api/nks.wdc.deploy/test-host-connection", async (
            HttpContext ctx,
            CancellationToken ct) =>
        {
            if (!IsDeployEnabled(ctx)) return Results.NotFound(new { error = "deploy_disabled" });
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
            var root = doc.RootElement;
            var host = root.TryGetProperty("host", out var hEl) ? hEl.GetString() : null;
            var port = root.TryGetProperty("port", out var pEl) && pEl.TryGetInt32(out var p) ? p : 22;

            if (string.IsNullOrWhiteSpace(host))
                return Results.BadRequest(new { error = "host is required" });
            if (port < 1 || port > 65535)
                return Results.BadRequest(new { error = "port must be in [1, 65535]" });

            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var probe = new System.Net.Sockets.TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await probe.ConnectAsync(host!, port, cts.Token);
                sw.Stop();
                return Results.Ok(new { ok = true, latencyMs = sw.ElapsedMilliseconds });
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                sw.Stop();
                return Results.Ok(new
                {
                    ok = false, code = "timeout",
                    error = $"TCP probe to {host}:{port} timed out after 5s",
                });
            }
            catch (System.Net.Sockets.SocketException ex)
            {
                sw.Stop();
                return Results.Ok(new
                {
                    ok = false, code = "socket_error",
                    error = $"{host}:{port} unreachable: {ex.Message}",
                });
            }
            catch (Exception ex)
            {
                sw.Stop();
                return Results.Ok(new
                {
                    ok = false, code = "unexpected",
                    error = $"Probe failed: {ex.Message}",
                });
            }
        });
        } // end if (legacyHostHandlersAtBoot) — closes the 3 host-only daemon handler block

        // + DeploySiteTab's hasConfig probe (returns 404→empty when zero rows
        // would be returned, so frontend keeps showing the wizard CTA).
        //
        // Phase D: gated by legacyHostHandlersAtBoot. Plugin's history
        // route in NksDeployRoutes.cs reads the same IDeployRunsRepository
        // (cross-ALC shared) so the projection shape matches when plugin
        // authority kicks in. Pure read, no destructive surface.
        if (legacyHostHandlersAtBoot)
        {
        app.MapGet("/api/nks.wdc.deploy/sites/{domain}/history", async (
            string domain,
            int? limit,
            string? triggeredBy,
            NKS.WebDevConsole.Core.Interfaces.IDeployRunsRepository runs,
            CancellationToken ct) =>
        {
            var rows = await runs.ListForDomainAsync(domain, limit ?? 50, ct);
            // Phase 7.5+++ — optional triggeredBy filter (gui|mcp|cli|other).
            // In-memory filter is fine since the rowcount is already capped by
            // the limit param (default 50). Empty string = no filter applied.
            if (!string.IsNullOrWhiteSpace(triggeredBy))
            {
                rows = rows.Where(r => string.Equals(r.TriggeredBy, triggeredBy,
                    StringComparison.OrdinalIgnoreCase)).ToList();
            }
            var entries = rows.Select(r => new
            {
                deployId   = r.Id,
                domain     = r.Domain,
                host       = r.Host,
                branch     = r.Branch ?? "",
                finalPhase = MapStatusToPhase(r.Status),
                startedAt  = r.StartedAt.ToString("o"),
                completedAt = r.CompletedAt?.ToString("o"),
                commitSha  = r.CommitSha,
                releaseId  = r.ReleaseId,
                error      = r.ErrorMessage,
                // Phase 7.5+++ — surface trigger source so operators can audit
                // which deploys came from AI/MCP vs GUI vs CI/CLI.
                triggeredBy = r.TriggeredBy,
                backendId   = r.BackendId,
            }).ToList();
            return Results.Ok(new { domain, count = entries.Count, entries });
        });
        } // end if (legacyHostHandlersAtBoot) — history GET block

        // Snapshots of this site that can still be restored: runs with a recorded
        // file that exists. Files removed by the retention disappear from the list.
        //
        // Phase D: gated, pure read, plugin's ListSnapshots handler
        // reads the same shared IDeployRunsRepository.
        if (legacyHostHandlersAtBoot)
        {
        app.MapGet("/api/nks.wdc.deploy/sites/{domain}/snapshots", async (
            string domain,
            NKS.WebDevConsole.Core.Interfaces.IDeployRunsRepository runs,
            CancellationToken ct) =>
        {
            var rows = await runs.ListForDomainAsync(domain, limit: 200, ct);
            var entries = rows
                .Where(SnapshotFiles.Exists)
                .Select(r => new
                {
                    id          = r.Id,
                    createdAt   = r.StartedAt.ToString("o"),
                    sizeBytes   = r.PreDeployBackupSizeBytes ?? 0,
                    path        = SnapshotFiles.Resolve(r.PreDeployBackupPath!),
                    kind        = r.BackendId == "manual-snapshot" ? "manual" : "pre-deploy",
                })
                .ToList();
            return Results.Ok(new { domain, count = entries.Count, entries });
        });
        } // end if (legacyHostHandlersAtBoot) — snapshots list GET block

        // Deploy settings persistence — JSON file under
        // {WdcPaths.DataRoot}/deploy-settings/{domain}.json. Frontend's
        // DeploySettingsPanel writes here when operator clicks Save in any tab.
        // Setup wizard's Finish button stores its first-host config here too,
        // which transitions the site from "wizard CTA" empty state to the full
        // command center on next page load (DeploySiteTab.refreshAll() now
        // has a hasConfig truthy signal).
        //
        // File-per-site keeps the schema dumb: we serialise the body the
        // frontend posts verbatim (Phase 7.5 stub). When the real backend ships
        // it can validate against a schema before persist.
        static string DeploySettingsPath(string domain) => DeploySiteSettings.PathFor(domain);

        // Phase D: gated, pure read of per-site deploy-settings.json.
        // PUT counterpart stays daemon-authoritative (intent-gated, mutates
        // state — gating it would also need plugin to honour the same intent
        // validator path; deferred to a future iter).
        if (legacyHostHandlersAtBoot)
        {
        app.MapGet("/api/nks.wdc.deploy/sites/{domain}/settings", (string domain) =>
        {
            var path = DeploySettingsPath(domain);
            if (!File.Exists(path))
            {
                // 404 lets the frontend fall back to defaultDeploySettings() —
                // keeps existing behaviour from when this endpoint didn't exist.
                return Results.NotFound(new { error = "no_settings_yet", domain });
            }
            try
            {
                var json = File.ReadAllText(path);
                // Stream the raw JSON back rather than re-deserialising —
                // frontend's DeploySettings shape is what we wrote, what we
                // read should round-trip byte-equivalent.
                return Results.Content(json, "application/json");
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = "read_failed", message = ex.Message }, statusCode: 500);
            }
        });
        } // end if (legacyHostHandlersAtBoot) — settings GET block

        app.MapPut("/api/nks.wdc.deploy/sites/{domain}/settings", async (
            string domain, HttpContext ctx,
            NKS.WebDevConsole.Core.Interfaces.IDeployIntentValidator intentValidator,
            CancellationToken ct) =>
        {
            // Phase 7.5+++ — optional MCP intent gate. settings_write rewrites
            // the per-site deploy config file; uncontrolled access lets an AI
            // plant hook payloads or change deploy targets. Validate-before-
            // write so a bogus token is denied without touching the file.
            var swIntentToken = ctx.Request.Headers["X-Intent-Token"].FirstOrDefault();
            if (!string.IsNullOrEmpty(swIntentToken) || NKS.WebDevConsole.Daemon.Mcp.McpCallerContext.IsMcpToken)
            {
                var swAllowUnconfirmed = string.Equals(
                    ctx.Request.Headers["X-Allow-Unconfirmed"].FirstOrDefault(), "true",
                    StringComparison.OrdinalIgnoreCase);
                var swVerdict = await intentValidator.ValidateAndConsumeAsync(
                    swIntentToken ?? "", "settings_write", domain, host: "*", swAllowUnconfirmed, ct);
                if (!swVerdict.Ok)
                    return Results.Json(new { error = "intent_rejected", reason = swVerdict.Reason, detail = swVerdict.Detail },
                        statusCode: swVerdict.Reason == "pending_confirmation" ? 425 : 403);
            }

            // Read and validate body is JSON-shaped — anything past that is the
            // frontend's contract; we don't enforce per-field rules here so a new
            // setting can land without daemon restart.
            string body;
            using (var reader = new StreamReader(ctx.Request.Body))
                body = await reader.ReadToEndAsync(ct);
            try { System.Text.Json.JsonDocument.Parse(body); }
            catch { return Results.BadRequest(new { error = "invalid_json" }); }

            var path = DeploySettingsPath(domain);
            // Atomic write: temp file in same dir + File.Move with overwrite.
            // Avoids leaving a half-written file if the daemon crashes mid-flush.
            // Delete-then-move left a window with no settings file at all and
            // raced concurrent saves on the shared ".tmp" name.
            NKS.WebDevConsole.Daemon.Config.AtomicWriter.WriteAllTextAtomic(path, body);
            return Results.Ok(new { domain, status = "saved", bytes = body.Length });
        });

        // Single deploy status — used by the drawer's status polling fallback.
        // Phase D: gated, pure read, plugin's GetDeploy handler in
        // NksDeployRoutes.cs reads the same shared repository.
        if (legacyHostHandlersAtBoot)
        {
        app.MapGet("/api/nks.wdc.deploy/sites/{domain}/deploys/{deployId}", async (
            string domain,
            string deployId,
            NKS.WebDevConsole.Core.Interfaces.IDeployRunsRepository runs,
            CancellationToken ct) =>
        {
            var row = await runs.GetByIdAsync(deployId, ct);
            if (row is null || !string.Equals(row.Domain, domain, StringComparison.OrdinalIgnoreCase))
                return Results.NotFound(new { error = "deploy_not_found", deployId });
            return Results.Ok(new
            {
                deployId   = row.Id,
                domain     = row.Domain,
                host       = row.Host,
                finalPhase = MapStatusToPhase(row.Status),
                startedAt  = row.StartedAt.ToString("o"),
                completedAt = row.CompletedAt?.ToString("o"),
                commitSha  = row.CommitSha,
                releaseId  = row.ReleaseId,
                error      = row.ErrorMessage,
                success    = row.Status == "completed",
                isPastPonr = row.IsPastPonr,
                groupId    = row.GroupId,
            });
        });
        } // end if (legacyHostHandlersAtBoot) — deploys/{deployId} GET block

        // Rolls the live release back to the one before the given deploy. The deploy has
        // to be the live one: rewinding from an older deploy would replace a release the
        // caller did not name. Nothing is recorded as rolled back unless `current` really
        // moved; a refused or failed rollback answers 4xx with the reason.
        app.MapPost("/api/nks.wdc.deploy/sites/{domain}/deploys/{deployId}/rollback", async (
            string domain, string deployId, HttpContext rbCtx,
            NKS.WebDevConsole.Core.Interfaces.IDeployRunsRepository runs,
            NKS.WebDevConsole.Core.Interfaces.IDeployIntentValidator intentValidator,
            NKS.WebDevConsole.Core.Interfaces.IDeployEventBroadcaster eventsBus,
            LocalDeployBackend localBackend,
            CancellationToken ct) =>
        {
            // Phase 7.5+++ — optional MCP intent gate. Validate BEFORE the
            // not-found check so a bogus token can't be probed against arbitrary
            // deployIds to learn which exist (token validity 403 vs deploy
            // existence 404 would otherwise leak that signal to an attacker).
            // When X-Intent-Token header is present, validator enforces
            // kind=rollback + scope match. Without a token the endpoint stays
            // open (back-compat with GUI flows that don't request a token).
            // Host scope is validated as wildcard "*" since we don't yet know
            // the source row's host before the not-found check runs.
            var rbIntentToken = rbCtx.Request.Headers["X-Intent-Token"].FirstOrDefault();
            if (!string.IsNullOrEmpty(rbIntentToken) || NKS.WebDevConsole.Daemon.Mcp.McpCallerContext.IsMcpToken)
            {
                var rbAllowUnconfirmed = string.Equals(
                    rbCtx.Request.Headers["X-Allow-Unconfirmed"].FirstOrDefault(), "true",
                    StringComparison.OrdinalIgnoreCase);
                if (await NKS.WebDevConsole.Daemon.Mcp.IntentSubject.CheckAsync(rbCtx, rbIntentToken,
                        NKS.WebDevConsole.Daemon.Mcp.IntentSubject.Deploy(deployId)) is { } otherSubject) return otherSubject;
                var verdict = await intentValidator.ValidateAndConsumeAsync(
                    rbIntentToken ?? "", "rollback", domain, "*", rbAllowUnconfirmed, ct);
                if (!verdict.Ok)
                    return Results.Json(new { error = "intent_rejected", reason = verdict.Reason, detail = verdict.Detail },
                        statusCode: verdict.Reason == "pending_confirmation" ? 425 : 403);
            }

            var source = await runs.GetByIdAsync(deployId, ct);
            if (source is null || !string.Equals(source.Domain, domain, StringComparison.OrdinalIgnoreCase))
                return Results.NotFound(new { error = "deploy_not_found", deployId });

            if (!TryLoadSettings(rbCtx, domain, out var settings, out var problem)) return problem;
            var hostSettings = settings.FindHost(source.Host);
            if (string.IsNullOrWhiteSpace(hostSettings?.LocalTargetPath))
                return Results.BadRequest(new
                {
                    error = "no_local_target_configured", host = source.Host,
                    detail = $"Host {source.Host} has no target folder in the deploy settings, so there is nothing to switch.",
                });

            string? expectedLive = null;
            if (source.BackendId == "local")
            {
                if (source.Status != "completed")
                    return Results.Conflict(new
                    {
                        error = "deploy_not_live", currentStatus = source.Status,
                        detail = $"Deploy {source.ReleaseId} is {source.Status}, so it is not the live release.",
                    });
                expectedLive = Path.Combine(new ReleaseTree(hostSettings.LocalTargetPath).Releases, source.ReleaseId ?? "");
            }

            var startedAt = DateTimeOffset.UtcNow;
            var rollbackId = Guid.NewGuid().ToString("D");
            var result = await localBackend.RollbackAsync(rollbackId, hostSettings.LocalTargetPath,
                releaseDir: null, expectedLive,
                LocalDeployBackend.OptionsFor(settings, hostSettings, domain, source.Host), ct);
            await runs.InsertAsync(FinishedRun(rollbackId, domain, source.Host,
                $"{startedAt:yyyyMMdd_HHmmss}-rollback-of-{deployId[..8]}", "local-rollback",
                Trigger(rbIntentToken), startedAt, result.Error), ct);
            if (result.SwitchedTo is not null)
                await runs.UpdateStatusAsync(deployId, "rolled_back", ct);

            await eventsBus.BroadcastAsync("deploy:complete", new
            {
                deployId = rollbackId, domain, host = source.Host,
                success = result.SwitchedTo is not null,
                sourceDeployId = deployId,
                kind = "rollback",
                swappedTo = result.SwitchedTo,
                error = result.Error,
            });
            if (result.SwitchedTo is null)
                return Results.Conflict(new { error = "rollback_failed", sourceDeployId = deployId, detail = result.Error });
            return Results.Ok(new { sourceDeployId = deployId, status = "rolled_back", swappedTo = result.SwitchedTo });
        });

        // Phase 7.5+++ — rollback to a SPECIFIC historical release. Useful when
        // previous_release is itself broken (operator picks an earlier known-good
        // release from the Releases tab). Body: { host, releaseId }. Looks up
        // the host's localTargetPath, verifies releases/{releaseId} exists, then
        // switches the same way as the deploy-id rollback path.
        app.MapPost("/api/nks.wdc.deploy/sites/{domain}/rollback-to", async (
            string domain, HttpContext ctx,
            NKS.WebDevConsole.Core.Interfaces.IDeployRunsRepository runs,
            NKS.WebDevConsole.Core.Interfaces.IDeployIntentValidator intentValidator,
            NKS.WebDevConsole.Core.Interfaces.IDeployEventBroadcaster eventsBus,
            LocalDeployBackend localBackend,
            CancellationToken ct) =>
        {
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
            var root = doc.RootElement;
            var host = root.TryGetProperty("host", out var hEl) ? hEl.GetString() : null;
            var releaseId = root.TryGetProperty("releaseId", out var rEl) ? rEl.GetString() : null;
            if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(releaseId))
                return Results.BadRequest(new { error = "host_and_releaseId_required" });

            // Phase 7.5+++ — optional MCP intent gate. Same shape as the deploy-id
            // rollback endpoint above. Token may also be provided in body for
            // clients that can't set custom headers (older HTTP libs).
            var rtIntentToken = ctx.Request.Headers["X-Intent-Token"].FirstOrDefault();
            if (string.IsNullOrEmpty(rtIntentToken)
                && root.TryGetProperty("intentToken", out var rtTokenEl))
                rtIntentToken = rtTokenEl.GetString();
            if (!string.IsNullOrEmpty(rtIntentToken) || NKS.WebDevConsole.Daemon.Mcp.McpCallerContext.IsMcpToken)
            {
                var rtAllowUnconfirmed = string.Equals(
                    ctx.Request.Headers["X-Allow-Unconfirmed"].FirstOrDefault(), "true",
                    StringComparison.OrdinalIgnoreCase);
                if (await NKS.WebDevConsole.Daemon.Mcp.IntentSubject.CheckAsync(ctx, rtIntentToken,
                        NKS.WebDevConsole.Daemon.Mcp.IntentSubject.Release(host, releaseId)) is { } otherSubject) return otherSubject;
                var verdict = await intentValidator.ValidateAndConsumeAsync(
                    rtIntentToken ?? "", "rollback", domain, host, rtAllowUnconfirmed, ct);
                if (!verdict.Ok)
                    return Results.Json(new { error = "intent_rejected", reason = verdict.Reason, detail = verdict.Detail },
                        statusCode: verdict.Reason == "pending_confirmation" ? 425 : 403);
            }

            if (!TryLoadSettings(ctx, domain, out var settings, out var problem)) return problem;
            var hostSettings = settings.FindHost(host);
            if (string.IsNullOrWhiteSpace(hostSettings?.LocalTargetPath))
                return Results.BadRequest(new { error = "no_local_target_configured", host });

            var releaseDir = new ReleaseTree(hostSettings.LocalTargetPath).FindRelease(releaseId);
            if (releaseDir is null)
                return Results.NotFound(new { error = "release_not_found", releaseId, host });

            var startedAt = DateTimeOffset.UtcNow;
            var rollbackId = Guid.NewGuid().ToString("D");
            var result = await localBackend.RollbackAsync(rollbackId, hostSettings.LocalTargetPath, releaseDir,
                expectedLive: null, LocalDeployBackend.OptionsFor(settings, hostSettings, domain, host), ct);
            await runs.InsertAsync(FinishedRun(rollbackId, domain, host,
                $"{startedAt:yyyyMMdd_HHmmss}-rollback-to-{releaseId}", "local-rollback-to",
                Trigger(rtIntentToken), startedAt, result.Error), ct);

            await eventsBus.BroadcastAsync("deploy:complete", new
            {
                deployId = rollbackId, domain,
                success = result.SwitchedTo is not null,
                kind = "rollback-to",
                host, releaseId, swappedTo = result.SwitchedTo, error = result.Error,
            });
            if (result.SwitchedTo is null)
                return Results.Conflict(new { error = "rollback_failed", host, releaseId, detail = result.Error });
            return Results.Ok(new { status = "rolled_back", host, releaseId, swappedTo = result.SwitchedTo });
        });

        // DELETE /sites/{domain}/deploys/{deployId} — cancel an in-flight deploy.
        // Phase 7.5+++ — actually trips the LocalDeployBackend's CancellationToken
        // so the running task bails at the next checkpoint (rather than just
        // flipping the DB row that the backend then overwrites with completed).
        // Pre-PONR only — past_point_of_no_return → use rollback instead.
        app.MapDelete("/api/nks.wdc.deploy/sites/{domain}/deploys/{deployId}", async (
            string domain, string deployId, HttpContext ctx,
            NKS.WebDevConsole.Core.Interfaces.IDeployRunsRepository runs,
            NKS.WebDevConsole.Core.Interfaces.IDeployIntentValidator intentValidator,
            NKS.WebDevConsole.Core.Interfaces.IDeployEventBroadcaster eventsBus,
            NKS.WebDevConsole.Daemon.Deploy.LocalDeployBackend localBackend,
            CancellationToken ct) =>
        {
            // Phase 7.5+++ — optional MCP intent gate. Cancel interrupts an
            // in-flight deploy; it's reversible (the operator can just re-deploy)
            // but counts as a destructive override of an active operation.
            // Validate-before-not-found prevents an oracle leak (bogus token
            // can't enumerate deployIds via 403 vs 404).
            var intentToken = ctx.Request.Headers["X-Intent-Token"].FirstOrDefault();
            if (!string.IsNullOrEmpty(intentToken) || NKS.WebDevConsole.Daemon.Mcp.McpCallerContext.IsMcpToken)
            {
                var allowUnconfirmed = string.Equals(
                    ctx.Request.Headers["X-Allow-Unconfirmed"].FirstOrDefault(), "true",
                    StringComparison.OrdinalIgnoreCase);
                if (await NKS.WebDevConsole.Daemon.Mcp.IntentSubject.CheckAsync(ctx, intentToken,
                        NKS.WebDevConsole.Daemon.Mcp.IntentSubject.Deploy(deployId)) is { } otherSubject) return otherSubject;
                // Best-effort host resolution from the row (after we look it up
                // below, but for the intent we accept "*" host since cancel can
                // legitimately fire on any host the deploy was started against).
                var verdict = await intentValidator.ValidateAndConsumeAsync(
                    intentToken ?? "", "cancel", domain, host: "*", allowUnconfirmed, ct);
                if (!verdict.Ok)
                {
                    return Results.Json(
                        new { error = "intent_rejected", reason = verdict.Reason, detail = verdict.Detail },
                        statusCode: verdict.Reason == "pending_confirmation" ? 425 : 403);
                }
            }

            var row = await runs.GetByIdAsync(deployId, ct);
            if (row is null || !string.Equals(row.Domain, domain, StringComparison.OrdinalIgnoreCase))
                return Results.NotFound(new { error = "deploy_not_found", deployId });
            if (row.IsPastPonr)
                return Results.Conflict(new { error = "past_point_of_no_return", detail = "Use rollback instead" });
            if (row.Status is "completed" or "failed" or "cancelled" or "rolled_back")
                return Results.Conflict(new { error = "deploy_already_terminal", currentStatus = row.Status });

            // Real cancel — trip the backend's CTS BEFORE writing DB rows so the
            // backend's catch (OperationCanceledException) handles its own
            // status flip. tripped=false means the backend already finished
            // (race) so we still mark cancelled in DB for audit consistency.
            var tripped = localBackend.TryCancel(deployId);
            if (!tripped)
            {
                // Backend not in-flight (test fixture, dummy row, or finished
                // racing): fall back to legacy DB-only flip so the audit trail
                // still shows operator intent.
                await runs.MarkCompletedAsync(deployId, success: false, exitCode: -1,
                    errorMessage: "cancelled by operator", durationMs: 0, ct);
                await runs.UpdateStatusAsync(deployId, "cancelled", ct);
                await eventsBus.BroadcastAsync("deploy:complete",
                    new { deployId, success = false, error = "cancelled" });
            }
            return Results.Ok(new { deployId, status = "cancelled", interrupted = tripped });
        });

        // GET /sites/{domain}/groups — list multi-host deploy groups for site.
        // Phase D: gated, pure read.
        if (legacyHostHandlersAtBoot)
        {
        app.MapGet("/api/nks.wdc.deploy/sites/{domain}/groups", async (
            string domain, int? limit,
            NKS.WebDevConsole.Core.Interfaces.IDeployGroupsRepository groups,
            CancellationToken ct) =>
        {
            var rows = await groups.ListForDomainAsync(domain, limit ?? 50, ct);
            var entries = rows.Select(g => new
            {
                id          = g.Id,
                domain      = g.Domain,
                hosts       = g.Hosts,
                hostDeployIds = g.HostDeployIds,
                phase       = g.Phase,
                startedAt   = g.StartedAt.ToString("o"),
                completedAt = g.CompletedAt?.ToString("o"),
                errorMessage = g.ErrorMessage,
                triggeredBy = g.TriggeredBy,
            }).ToList();
            return Results.Ok(new { domain, count = entries.Count, entries });
        });
        } // end if (legacyHostHandlersAtBoot) — groups list GET block

        // POST /sites/{domain}/groups — deploy one site to several hosts together.
        // Every host needs local paths in the settings, as a single deploy does; the
        // group is refused otherwise. When a host fails, the hosts that already switched
        // are rolled back (see DeployGroupRunner). Fewer than 2 hosts → 400.
        app.MapPost("/api/nks.wdc.deploy/sites/{domain}/groups", async (
            string domain, HttpContext ctx,
            NKS.WebDevConsole.Core.Interfaces.IDeployGroupsRepository groups,
            NKS.WebDevConsole.Core.Interfaces.IDeployRunsRepository runs,
            NKS.WebDevConsole.Core.Interfaces.IDeployIntentValidator intentValidator,
            NKS.WebDevConsole.Core.Interfaces.IDeployEventBroadcaster eventsBus,
            DeployGroupRunner groupRunner,
            CancellationToken ct) =>
        {
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
            var root = doc.RootElement;
            var hosts = root.TryGetProperty("hosts", out var hEl) && hEl.ValueKind == System.Text.Json.JsonValueKind.Array
                ? hEl.EnumerateArray().Select(h => h.GetString() ?? "").Where(s => s.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : new List<string>();
            if (hosts.Count < 2)
                return Results.BadRequest(new { error = "groups_require_2_or_more_hosts", got = hosts.Count });

            // Optional MCP intent gate. One token approves the whole group, so it
            // names every host: kind deploy_group, host = the sorted list. Token can
            // come from header X-Intent-Token or body.intentToken.
            var grpIntentToken = ctx.Request.Headers["X-Intent-Token"].FirstOrDefault();
            if (string.IsNullOrEmpty(grpIntentToken)
                && root.TryGetProperty("intentToken", out var grpTokenEl))
                grpIntentToken = grpTokenEl.GetString();
            var branch = RequestedBranch(root);
            if (!string.IsNullOrEmpty(grpIntentToken) || NKS.WebDevConsole.Daemon.Mcp.McpCallerContext.IsMcpToken)
            {
                if (await NKS.WebDevConsole.Daemon.Mcp.IntentSubject.CheckAsync(ctx, grpIntentToken,
                        branch is null ? null : NKS.WebDevConsole.Daemon.Mcp.IntentSubject.Branch(branch)) is { } otherSubject) return otherSubject;
                if (hosts.Any(h => h.Contains(',')))
                    return Results.BadRequest(new { error = "invalid_host_name", detail = "A host name may not contain a comma." });
                var grpAllowUnconfirmed = string.Equals(
                    ctx.Request.Headers["X-Allow-Unconfirmed"].FirstOrDefault(), "true",
                    StringComparison.OrdinalIgnoreCase);
                var verdict = await intentValidator.ValidateAndConsumeAsync(
                    grpIntentToken ?? "", "deploy_group", domain, GroupIntentHost(hosts), grpAllowUnconfirmed, ct);
                if (!verdict.Ok)
                    return Results.Json(new { error = "intent_rejected", reason = verdict.Reason, detail = verdict.Detail },
                        statusCode: verdict.Reason == "pending_confirmation" ? 425 : 403);
            }

            if (!TryLoadSettings(ctx, domain, out var settings, out var problem)) return problem;
            var unready = hosts.Where(h => settings.FindHost(h) is not { HasLocalPaths: true }).ToList();
            if (unready.Count > 0)
                return Results.BadRequest(new
                {
                    error = "localPaths_required", hosts = unready,
                    detail = $"Set localSourcePath and localTargetPath in the deploy settings for: {string.Join(", ", unready)}.",
                });

            var groupId = Guid.NewGuid().ToString("D");
            var now = DateTimeOffset.UtcNow;
            var releaseId = now.ToString("yyyyMMdd_HHmmss");
            var triggeredBy = Trigger(grpIntentToken);
            var snapshotRequested = SnapshotRequested(root);
            var members = new List<DeployGroupRunner.Member>();
            foreach (var h in hosts.Select(name => settings.FindHost(name)!))
            {
                var wanted = branch ?? h.Branch;
                var (sourceBranch, commit, refused) = await ResolveCommitAsync(h.LocalSourcePath!, wanted, ct);
                if (refused is not null) return refused;
                var options = LocalDeployBackend.OptionsFor(settings, h, domain, h.Name);
                members.Add(new DeployGroupRunner.Member(Guid.NewGuid().ToString("D"), h.Name,
                    h.LocalSourcePath!, h.LocalTargetPath!,
                    options with { Snapshot = options.Snapshot || snapshotRequested, ExportCommit = wanted is null ? null : commit },
                    sourceBranch, commit));
            }

            await groups.InsertAsync(new NKS.WebDevConsole.Core.Interfaces.DeployGroupRow(
                Id: groupId, Domain: domain, Hosts: members.Select(m => m.Host).ToList(),
                HostDeployIds: members.ToDictionary(m => m.Host, m => m.DeployId),
                Phase: "deploying",
                StartedAt: now, CompletedAt: null,
                ErrorMessage: null, TriggeredBy: triggeredBy,
                CreatedAt: now, UpdatedAt: now), ct);
            foreach (var m in members)
            {
                await runs.InsertAsync(new NKS.WebDevConsole.Core.Interfaces.DeployRunRow(
                    Id: m.DeployId, Domain: domain, Host: m.Host,
                    ReleaseId: releaseId,
                    Branch: m.Branch, CommitSha: m.Commit,
                    Status: "queued", IsPastPonr: false,
                    StartedAt: now, CompletedAt: null,
                    ExitCode: null, ErrorMessage: null, DurationMs: null,
                    TriggeredBy: triggeredBy, BackendId: "local",
                    CreatedAt: now, UpdatedAt: now), ct);
                await runs.SetGroupIdAsync(m.DeployId, groupId, ct);
            }

            await eventsBus.BroadcastAsync("deploy:group-started",
                new { groupId, domain, hosts });
            foreach (var m in members)
                await eventsBus.BroadcastAsync("deploy:started",
                    new { deployId = m.DeployId, domain, host = m.Host, triggeredBy, groupId, backend = "local" });

            _ = Task.Run(() => groupRunner.RunAsync(groupId, domain, releaseId, members, settings.AllowConcurrentHosts));

            return Results.Ok(new
            {
                groupId,
                idempotencyKey = Guid.NewGuid().ToString("D"),
                hostCount = members.Count,
            });
        });

        // POST /sites/{domain}/groups/{groupId}/rollback — rolls back every host of the
        // group that still runs its release. Hosts whose deploy never switched are skipped.
        // The group is rolled_back only when all remaining hosts really went back.
        app.MapPost("/api/nks.wdc.deploy/sites/{domain}/groups/{groupId}/rollback", async (
            string domain, string groupId, HttpContext grbCtx,
            NKS.WebDevConsole.Core.Interfaces.IDeployGroupsRepository groups,
            NKS.WebDevConsole.Core.Interfaces.IDeployRunsRepository runs,
            NKS.WebDevConsole.Core.Interfaces.IDeployIntentValidator intentValidator,
            LocalDeployBackend localBackend,
            CancellationToken ct) =>
        {
            var grp = await groups.GetByIdAsync(groupId, ct);
            if (grp is null || !string.Equals(grp.Domain, domain, StringComparison.OrdinalIgnoreCase))
                return Results.NotFound(new { error = "group_not_found", groupId });

            // Optional MCP intent gate (kind=rollback, host=*).
            var grbIntentToken = grbCtx.Request.Headers["X-Intent-Token"].FirstOrDefault();
            if (!string.IsNullOrEmpty(grbIntentToken) || NKS.WebDevConsole.Daemon.Mcp.McpCallerContext.IsMcpToken)
            {
                var grbAllowUnconfirmed = string.Equals(
                    grbCtx.Request.Headers["X-Allow-Unconfirmed"].FirstOrDefault(), "true",
                    StringComparison.OrdinalIgnoreCase);
                if (await NKS.WebDevConsole.Daemon.Mcp.IntentSubject.CheckAsync(grbCtx, grbIntentToken,
                        NKS.WebDevConsole.Daemon.Mcp.IntentSubject.Group(groupId)) is { } otherSubject) return otherSubject;
                var verdict = await intentValidator.ValidateAndConsumeAsync(
                    grbIntentToken ?? "", "rollback", domain, "*", grbAllowUnconfirmed, ct);
                if (!verdict.Ok)
                    return Results.Json(new { error = "intent_rejected", reason = verdict.Reason, detail = verdict.Detail },
                        statusCode: verdict.Reason == "pending_confirmation" ? 425 : 403);
            }

            if (grp.CompletedAt is null)
                return Results.Conflict(new
                {
                    error = "group_in_progress", currentPhase = grp.Phase,
                    detail = "Wait until the group finishes before rolling it back.",
                });
            if (!TryLoadSettings(grbCtx, domain, out var settings, out var problem)) return problem;

            var results = new List<GroupRollbackHost>();
            var skipped = new List<string>();
            foreach (var (host, deployId) in grp.HostDeployIds)
            {
                var run = await runs.GetByIdAsync(deployId, ct);
                if (run is not { Status: "completed", BackendId: "local" })
                {
                    skipped.Add(host);
                    continue;
                }
                var hostSettings = settings.FindHost(host);
                if (string.IsNullOrWhiteSpace(hostSettings?.LocalTargetPath))
                {
                    results.Add(new GroupRollbackHost(host, null, "The host has no target folder in the deploy settings."));
                    continue;
                }
                var result = await localBackend.RollbackAsync(deployId, hostSettings.LocalTargetPath, releaseDir: null,
                    expectedLive: Path.Combine(new ReleaseTree(hostSettings.LocalTargetPath).Releases, run.ReleaseId ?? ""),
                    LocalDeployBackend.OptionsFor(settings, hostSettings, domain, host), ct);
                if (result.SwitchedTo is not null) await runs.UpdateStatusAsync(deployId, "rolled_back", ct);
                results.Add(new GroupRollbackHost(host, result.SwitchedTo, result.Error));
            }

            var failures = results.Where(x => x.Error is not null).Select(x => $"{x.Host}: {x.Error}").ToList();
            if (results.All(x => x.SwappedTo is null))
                return Results.Conflict(new
                {
                    error = "rollback_failed", groupId, hosts = results,
                    detail = failures.Count > 0
                        ? string.Join("\n", failures)
                        : "No host of this group runs a release that could be rolled back.",
                });

            await groups.UpdatePhaseAsync(groupId, failures.Count == 0 ? "rolled_back" : "partial_failure",
                isTerminal: true, errorMessage: failures.Count == 0 ? null : string.Join("\n", failures), ct);
            return Results.Ok(new
            {
                groupId,
                status = failures.Count == 0 ? "rolled_back" : "partially_rolled_back",
                hostCount = grp.Hosts.Count,
                hosts = results,
                skippedHosts = skipped,
                error = failures.Count == 0 ? null : string.Join("\n", failures),
            });
        });

        // On-demand database snapshot, without a deploy. Recorded as a deploy_runs row
        // with backend_id='manual-snapshot' so it shows up in the snapshot list. When the
        // dump cannot be made the call fails and no row is written.
        //
        // Phase D: gated by legacyHostHandlersAtBoot. Plugin's
        // PostSnapshotNow ships an FS-ZIP-first path (commit 6cd22a5/6608838)
        // which captures the resolved host's current/ release directly without
        // shelling out to phar, so this endpoint is safe to delegate to plugin
        // authority when operator flips useLegacyHostHandlers=false. The DB
        // snapshotter fallback in plugin-mode handles sites without
        // localTargetPath the same way the daemon does.
        if (legacyHostHandlersAtBoot)
        {
        app.MapPost("/api/nks.wdc.deploy/sites/{domain}/snapshot-now", async (
            string domain, HttpContext ctx,
            NKS.WebDevConsole.Core.Interfaces.IDeployRunsRepository runs,
            NKS.WebDevConsole.Core.Interfaces.IDeployIntentValidator intentValidator,
            PreDeploySnapshotter snapshotter,
            CancellationToken ct) =>
        {
            // Phase 7.5+++ — optional MCP intent gate. snapshot_create is
            // disk-fill territory if AI spams it; gate keeps the operator's
            // grant + always-confirm controls effective.
            var snIntentToken = ctx.Request.Headers["X-Intent-Token"].FirstOrDefault();
            if (!string.IsNullOrEmpty(snIntentToken) || NKS.WebDevConsole.Daemon.Mcp.McpCallerContext.IsMcpToken)
            {
                var snAllowUnconfirmed = string.Equals(
                    ctx.Request.Headers["X-Allow-Unconfirmed"].FirstOrDefault(), "true",
                    StringComparison.OrdinalIgnoreCase);
                var snVerdict = await intentValidator.ValidateAndConsumeAsync(
                    snIntentToken ?? "", "snapshot_create", domain, host: "*", snAllowUnconfirmed, ct);
                if (!snVerdict.Ok)
                    return Results.Json(new { error = "intent_rejected", reason = snVerdict.Reason, detail = snVerdict.Detail },
                        statusCode: snVerdict.Reason == "pending_confirmation" ? 425 : 403);
            }

            var snapshotId = Guid.NewGuid().ToString("D");
            var now = DateTimeOffset.UtcNow;

            // Optional body { host } picks the host whose deployed copy says which database
            // to dump. Without it the first deployed host wins, then the site itself.
            string? wantedHost = null;
            if (ctx.Request.ContentLength is > 0)
            {
                try
                {
                    using var body = await System.Text.Json.JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
                    if (body.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                        && body.RootElement.TryGetProperty("host", out var hEl))
                        wantedHost = hEl.GetString();
                }
                catch (System.Text.Json.JsonException) { return Results.BadRequest(new { error = "invalid_json" }); }
            }
            if (!TryLoadSettings(ctx, domain, out var settings, out var problem)) return problem;
            if (!string.IsNullOrEmpty(wantedHost) && settings.FindHost(wantedHost) is null)
                return Results.BadRequest(new { error = "host_not_configured", host = wantedHost });
            var hostName = !string.IsNullOrEmpty(wantedHost)
                ? settings.FindHost(wantedHost)!.Name
                : settings.Hosts.FirstOrDefault(h => h.LocalTargetPath is not null
                    && Directory.Exists(new ReleaseTree(h.LocalTargetPath).Current))?.Name;

            PreDeploySnapshotResult snapshot;
            try
            {
                snapshot = await snapshotter.CreateAsync(domain, snapshotId, hostName, PreDeploySnapshotter.ManualFolder, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                return Results.Json(new { error = "snapshot_failed", detail = ex.Message }, statusCode: 422);
            }

            await runs.InsertAsync(FinishedRun(snapshotId, domain, hostName ?? "manual",
                now.ToString("yyyyMMdd_HHmmss") + "-manual", "manual-snapshot", Trigger(snIntentToken), now, null), ct);
            await runs.UpdatePreDeployBackupAsync(snapshotId, snapshot.Path, snapshot.SizeBytes, ct);
            SnapshotFiles.Purge(await runs.ListForDomainAsync(domain, 1000, ct), settings.SnapshotRetentionDays, now);

            return Results.Ok(new
            {
                snapshotId, domain,
                path = snapshot.Path,
                sizeBytes = snapshot.SizeBytes,
                durationMs = (long)snapshot.Duration.TotalMilliseconds,
                host = hostName,
            });
        });
        } // end if (legacyHostHandlersAtBoot) — snapshot-now block

        // Phase 7.5+ — restore a previous snapshot. The kind on the intent token
        // MUST be 'restore' (validator enforces) which the registry tags as
        // Destructive — banner uses the typed-host-name confirmation flow.
        //
        // Two route shapes accepted (both fixed to frontend expectations):
        //   POST /sites/{domain}/restore                       — body { snapshotId, intentToken }
        //   POST /sites/{domain}/snapshots/{snapshotId}/restore — header X-Intent-Token, body { confirm: true }
        // Both lower into the same handler below.
        //
        // A database dump (.sql.gz) goes back into the site's database through
        // ISnapshotRestorer. Older snapshots are a .zip of the release files; those are
        // unpacked as a new release and made live. Anything that was not restored is an
        // error status, never `restored: true`.
        static async Task<IResult> HandleRestoreAsync(
            string domain, string? snapshotIdFromRoute, HttpContext ctx,
            NKS.WebDevConsole.Core.Interfaces.IDeployRunsRepository runs,
            NKS.WebDevConsole.Core.Interfaces.IDeployIntentValidator intentValidator,
            NKS.WebDevConsole.Core.Interfaces.IDeployEventBroadcaster eventsBus,
            ISnapshotRestorer restorer,
            CancellationToken ct)
        {
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
            var root = doc.RootElement;
            // snapshotId can come from route path OR body — route wins (more specific).
            var snapshotId = !string.IsNullOrEmpty(snapshotIdFromRoute)
                ? snapshotIdFromRoute
                : (root.TryGetProperty("snapshotId", out var sEl) ? sEl.GetString() : null);
            // Intent token from header X-Intent-Token (frontend convention) OR body field.
            var intentToken = ctx.Request.Headers["X-Intent-Token"].FirstOrDefault();
            if (string.IsNullOrEmpty(intentToken) && root.TryGetProperty("intentToken", out var tEl))
                intentToken = tEl.GetString();
            // Restore intents are minted for the synthetic host "*restore*" (GUI and
            // plugin route convention). Defaulting a missing body host to "production"
            // made every GUI restore fail with host_mismatch, so the intent check uses
            // the marker and the target host comes from the snapshot's own deploy run
            // unless the caller names one explicitly.
            var bodyHost = root.TryGetProperty("host", out var hEl) ? hEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(bodyHost)) bodyHost = null;
            var intentHost = bodyHost ?? "*restore*";
            if (string.IsNullOrEmpty(snapshotId))
                return Results.BadRequest(new { error = "snapshotId is required" });

            // MCP intent gate — restore requires kind='restore' specifically (NOT
            // kind='deploy'); validator enforces the kind_match check. Caller
            // can pass X-Allow-Unconfirmed for headless flows.
            if (!string.IsNullOrEmpty(intentToken) || NKS.WebDevConsole.Daemon.Mcp.McpCallerContext.IsMcpToken)
            {
                var allowUnconfirmed = string.Equals(
                    ctx.Request.Headers["X-Allow-Unconfirmed"].FirstOrDefault(), "true",
                    StringComparison.OrdinalIgnoreCase);
                if (await NKS.WebDevConsole.Daemon.Mcp.IntentSubject.CheckAsync(ctx, intentToken,
                        NKS.WebDevConsole.Daemon.Mcp.IntentSubject.Snapshot(snapshotId)) is { } otherSubject) return otherSubject;
                var verdict = await intentValidator.ValidateAndConsumeAsync(
                    intentToken ?? "", "restore", domain, intentHost, allowUnconfirmed, ct);
                if (!verdict.Ok)
                {
                    return Results.Json(
                        new { error = "intent_rejected", reason = verdict.Reason, detail = verdict.Detail },
                        statusCode: verdict.Reason == "pending_confirmation" ? 425 : 403);
                }
            }

            // Verify the snapshot row exists and actually has a backup path —
            // otherwise the restore would have nothing to restore from.
            var sourceRow = await runs.GetByIdAsync(snapshotId, ct);
            if (sourceRow is null || !string.Equals(sourceRow.Domain, domain, StringComparison.OrdinalIgnoreCase))
                return Results.NotFound(new { error = "snapshot_not_found", snapshotId });
            if (string.IsNullOrEmpty(sourceRow.PreDeployBackupPath))
                return Results.BadRequest(new
                {
                    error = "snapshot_has_no_backup",
                    detail = $"Deploy {snapshotId} did not capture a snapshot.",
                });
            var host = bodyHost ?? sourceRow.Host;
            var file = SnapshotFiles.Resolve(sourceRow.PreDeployBackupPath);
            if (!File.Exists(file))
                return Results.Json(new
                {
                    error = "snapshot_file_missing",
                    detail = $"The snapshot file {file} no longer exists, so there is nothing to restore.",
                }, statusCode: StatusCodes.Status410Gone);

            if (!TryLoadSettings(ctx, domain, out var settings, out var problem)) return problem;
            var target = settings.FindHost(host)?.LocalTargetPath;
            if (string.IsNullOrWhiteSpace(target)) target = null;
            string? swappedTo = null;
            string mode;
            IReadOnlyList<string> keptTables = [];
            try
            {
                if (file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    mode = "files";
                    if (target is null)
                        return Results.BadRequest(new { error = "no_local_target_configured", host });
                    var startedAt = DateTimeOffset.UtcNow;
                    var releaseId = $"{startedAt:yyyyMMdd_HHmmss}-restored-{snapshotId[..Math.Min(8, snapshotId.Length)]}";
                    swappedTo = await RestoreFilesAsync(file, target, releaseId, ct);
                    await runs.InsertAsync(FinishedRun(Guid.NewGuid().ToString("D"), domain, host, releaseId,
                        "local-restore", Trigger(intentToken), startedAt, null), ct);
                }
                else if (file.EndsWith(".sql.gz", StringComparison.OrdinalIgnoreCase))
                {
                    // Not while a deploy runs its migrations on the same database. Once started, the
                    // restore is finished even when the client disconnects: half a dump is no database.
                    using var held = target is null ? null : await new ReleaseTree(target).LockAsync(TimeSpan.FromSeconds(10), ct);
                    var restored = await restorer.RestoreAsync(domain, snapshotId, CancellationToken.None);
                    mode = restored.Mode;
                    keptTables = restored.KeptTables;
                }
                else
                {
                    return Results.BadRequest(new
                    {
                        error = "snapshot_unsupported",
                        detail = $"{Path.GetFileName(file)} is neither a database dump (.sql.gz) nor a release archive (.zip).",
                    });
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                await eventsBus.BroadcastAsync("restore:complete",
                    new { domain, snapshotId, host, backupPath = file, error = ex.Message });
                return Results.Json(new { error = "restore_failed", detail = ex.Message }, statusCode: 500);
            }

            await eventsBus.BroadcastAsync("restore:complete", new
            {
                domain, snapshotId, host, mode,
                backupPath = file,
                backupSizeBytes = sourceRow.PreDeployBackupSizeBytes ?? 0,
                swappedTo,
            });
            return Results.Ok(new
            {
                restored = true,
                mode,
                sourceDeployId = snapshotId,
                backupPath = file,
                backupSizeBytes = sourceRow.PreDeployBackupSizeBytes ?? 0,
                swappedTo,
                keptTables,
            });
        }

        static async Task<string> RestoreFilesAsync(string zip, string target, string releaseId, CancellationToken ct)
        {
            var tree = new ReleaseTree(target);
            using var held = await tree.LockAsync(TimeSpan.FromSeconds(10), ct);
            tree.Create();
            var releaseDir = Path.Combine(tree.Releases, releaseId);
            try
            {
                System.IO.Compression.ZipFile.ExtractToDirectory(zip, releaseDir, overwriteFiles: false);
                tree.SwitchTo(releaseDir);
            }
            catch
            {
                if (!ReleaseTree.SamePath(tree.ActiveRelease(), releaseDir)) ReleaseTree.Remove(releaseDir);
                throw;
            }
            return releaseDir;
        }

        // Both routes alias HandleRestoreAsync.
        //
        // Phase D: gated by legacyHostHandlersAtBoot. The plugin ships an equivalent PostSnapshotRestore
        // (NksDeployRoutes.cs) that validates the same intent kind 'restore'
        // against the shared validator. Safe for plugin to take over in
        // plugin-mode boot. Both alias routes flip together for consistency.
        if (legacyHostHandlersAtBoot)
        {
        app.MapPost("/api/nks.wdc.deploy/sites/{domain}/restore",
            (string domain, HttpContext ctx,
             NKS.WebDevConsole.Core.Interfaces.IDeployRunsRepository runs,
             NKS.WebDevConsole.Core.Interfaces.IDeployIntentValidator intentValidator,
             NKS.WebDevConsole.Core.Interfaces.IDeployEventBroadcaster eventsBus,
             ISnapshotRestorer restorer,
             CancellationToken ct) =>
                HandleRestoreAsync(domain, null, ctx, runs, intentValidator, eventsBus, restorer, ct));

        app.MapPost("/api/nks.wdc.deploy/sites/{domain}/snapshots/{snapshotId}/restore",
            (string domain, string snapshotId, HttpContext ctx,
             NKS.WebDevConsole.Core.Interfaces.IDeployRunsRepository runs,
             NKS.WebDevConsole.Core.Interfaces.IDeployIntentValidator intentValidator,
             NKS.WebDevConsole.Core.Interfaces.IDeployEventBroadcaster eventsBus,
             ISnapshotRestorer restorer,
             CancellationToken ct) =>
                HandleRestoreAsync(domain, snapshotId, ctx, runs, intentValidator, eventsBus, restorer, ct));
        } // end if (legacyHostHandlersAtBoot) — restore alias block

        // Deploys the site to one host. POST body:
        //   { "host": "...", "branch": "...", "idempotencyKey": "...", "intentToken": "<id>.<nonce>.<sig>" }
        // With a branch (or a host set to deploy one) the release is that branch as committed;
        // without it the source folder is copied as it is.
        // If intentToken is provided, validator runs first (kind='deploy' enforced).
        // Answers 202 + deployId at once; LocalDeployBackend runs in the background and
        // reports each phase over SSE.
        app.MapPost("/api/nks.wdc.deploy/sites/{domain}/deploy", async (
            string domain,
            HttpContext ctx,
            NKS.WebDevConsole.Core.Interfaces.IDeployRunsRepository runs,
            NKS.WebDevConsole.Core.Interfaces.IDeployIntentValidator intentValidator,
            NKS.WebDevConsole.Core.Interfaces.IDeployEventBroadcaster eventsBus,
            NKS.WebDevConsole.Daemon.Deploy.LocalDeployBackend localBackend,
            SettingsStore drSettings,
            CancellationToken ct) =>
        {
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
            var root = doc.RootElement;
            var host = root.TryGetProperty("host", out var hEl) ? hEl.GetString() ?? "production" : "production";
            var branch = RequestedBranch(root);
            var dryRun = root.TryGetProperty("dryRun", out var drEl)
                         && drEl.ValueKind == System.Text.Json.JsonValueKind.True;
            var intentToken = root.TryGetProperty("intentToken", out var tEl) ? tEl.GetString() : null;
            var triggeredBy = Trigger(intentToken);

            // Answered before the approval is looked at: the first request has already spent it.
            var requestKey = !dryRun && root.TryGetProperty("idempotencyKey", out var ikEl)
                             && ikEl.ValueKind == System.Text.Json.JsonValueKind.String && ikEl.GetString() is { Length: > 0 } ik
                ? $"{domain}|{host}|{ik}".ToLowerInvariant() : null;
            if (StartedDeploy(requestKey) is { } running)
                return Results.Accepted($"/api/nks.wdc.deploy/sites/{domain}/deploys/{running}",
                    new { deployId = running, status = "queued", note = "this request was already accepted" });

            // An approval names the site and the host, so an AI client deploys what the
            // operator configured for that host and nothing else.
            if (NKS.WebDevConsole.Daemon.Mcp.McpCallerContext.IsMcpToken
                && root.EnumerateObject().Any(p => p.Name is "localPaths" or "localOptions"))
                return Results.Json(new
                {
                    error = "mcp_forbidden",
                    detail = "localPaths and localOptions are not available to the MCP token; the host's deploy settings decide.",
                }, statusCode: 403);

            // `localPaths: {source, target}` resolved in priority:
            //   1) Body wins (ad-hoc / E2E override).
            //   2) Fallback to per-host settings on disk so the GUI can dispatch
            //      a deploy with just `host` once the operator has configured
            //      localSourcePath/localTargetPath in the host edit dialog.
            // Without resolvable paths the deploy endpoint refuses with 400.
            string? localSource = null;
            string? localTarget = null;
            if (root.TryGetProperty("localPaths", out var lpEl) && lpEl.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                if (lpEl.TryGetProperty("source", out var srcEl)) localSource = srcEl.GetString();
                if (lpEl.TryGetProperty("target", out var tgtEl)) localTarget = tgtEl.GetString();
            }

            if (!TryLoadSettings(ctx, domain, out var settings, out var problem)) return problem;
            var hostSettings = settings.FindHost(host);
            localSource = string.IsNullOrEmpty(localSource) ? hostSettings?.LocalSourcePath : localSource;
            localTarget = string.IsNullOrEmpty(localTarget) ? hostSettings?.LocalTargetPath : localTarget;

            var deployOptions = LocalDeployBackend.OptionsFor(settings, hostSettings, domain, host);
            if (SnapshotRequested(root)) deployOptions = deployOptions with { Snapshot = true };
            // Body can override shared dirs/files and retention via `localOptions: {...}`.
            if (root.TryGetProperty("localOptions", out var loEl) && loEl.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                deployOptions = deployOptions with
                {
                    SharedDirs = DeploySiteSettings.Strings(loEl, "sharedDirs") ?? deployOptions.SharedDirs,
                    SharedFiles = DeploySiteSettings.Strings(loEl, "sharedFiles") ?? deployOptions.SharedFiles,
                    KeepReleases = loEl.TryGetProperty("keepReleases", out var krEl) && krEl.TryGetInt32(out var krVal)
                        ? krVal : deployOptions.KeepReleases,
                };
            }
            if (string.IsNullOrEmpty(localSource) || string.IsNullOrEmpty(localTarget))
            {
                return Results.BadRequest(new
                {
                    error = "localPaths_required",
                    detail = "Provide localPaths: {source, target} in body, or configure localSourcePath + localTargetPath on the host in deploy settings.",
                });
            }

            var subject = branch is null ? null : NKS.WebDevConsole.Daemon.Mcp.IntentSubject.Branch(branch);
            if (await NKS.WebDevConsole.Daemon.Mcp.IntentSubject.CheckAsync(ctx, intentToken, subject) is { } otherSubject)
                return otherSubject;
            var wantedBranch = branch ?? hostSettings?.Branch;
            var (sourceBranch, commit, refused) = await ResolveCommitAsync(localSource, wantedBranch, ct);
            if (refused is not null) return refused;
            if (wantedBranch is not null) deployOptions = deployOptions with { ExportCommit = commit };

            // Optional MCP gate. When token provided, must be valid + confirmed
            // (or the caller passes X-Allow-Unconfirmed for CI). Plugin-extensible
            // via the kinds registry — if mcp.strict_kinds is on, only registered
            // kinds pass.
            if (!string.IsNullOrEmpty(intentToken) || NKS.WebDevConsole.Daemon.Mcp.McpCallerContext.IsMcpToken)
            {
                var allowUnconfirmed = string.Equals(
                    ctx.Request.Headers["X-Allow-Unconfirmed"].FirstOrDefault(), "true",
                    StringComparison.OrdinalIgnoreCase);
                var verdict = await intentValidator.ValidateAndConsumeAsync(
                    intentToken ?? "", "deploy", domain, host, allowUnconfirmed, ct);
                if (!verdict.Ok)
                {
                    return Results.Json(
                        new { error = "intent_rejected", reason = verdict.Reason, detail = verdict.Detail },
                        statusCode: verdict.Reason == "pending_confirmation" ? 425 : 403);
                }
            }

            var deployId = Guid.NewGuid().ToString("D");
            var now = DateTimeOffset.UtcNow;
            var releaseId = now.ToString("yyyyMMdd_HHmmss");

            // Phase 7.5+++ — dry-run preview. Body `dryRun:true` returns the
            // resolved plan WITHOUT inserting deploy_runs row, broadcasting SSE,
            // copying files, or running hooks. Operator uses this to inspect
            // what a deploy WOULD do (which hooks fire, retention impact,
            // shared symlinks to apply) before committing.
            if (dryRun)
            {
                var existingReleases = Directory.Exists(Path.Combine(localTarget!, "releases"))
                    ? Directory.EnumerateDirectories(Path.Combine(localTarget!, "releases"))
                        .Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToList()
                    : new List<string?>();
                var keep = deployOptions.KeepReleases ?? 5;
                var prunedCount = Math.Max(0, existingReleases.Count - keep + 1); // +1 because the new one will displace
                var prevPath = File.Exists(Path.Combine(localTarget!, ".dep", "previous_release"))
                    ? File.ReadAllText(Path.Combine(localTarget!, ".dep", "previous_release")).Trim()
                    : null;
                // Resolve `current` symlink to the release ID it points at — lets the
                // operator see "this would replace release X" alongside the new ID.
                string? currentRelease = null;
                try
                {
                    var curDir = Path.Combine(localTarget!, "current");
                    if (Directory.Exists(curDir))
                    {
                        var info = new DirectoryInfo(curDir);
                        if (info.LinkTarget is not null)
                            currentRelease = Path.GetFileName(info.LinkTarget);
                    }
                }
                catch { /* best-effort */ }
                // Most-recent mtime in the source tree — operator can spot
                // re-deploys of unchanged source ("Source last changed: 12m ago").
                // Best-effort, top-level scan only to keep dry-run fast on large trees.
                DateTimeOffset? sourceLastModified = null;
                try
                {
                    if (!string.IsNullOrEmpty(localSource) && Directory.Exists(localSource))
                    {
                        var srcInfo = new DirectoryInfo(localSource);
                        var maxTicks = srcInfo.LastWriteTimeUtc.Ticks;
                        foreach (var entry in srcInfo.EnumerateFileSystemInfos())
                        {
                            if (entry.LastWriteTimeUtc.Ticks > maxTicks)
                                maxTicks = entry.LastWriteTimeUtc.Ticks;
                        }
                        sourceLastModified = new DateTimeOffset(maxTicks, TimeSpan.Zero);
                    }
                }
                catch { /* best-effort */ }

                // Compute "would this be a no-op re-deploy?" by comparing source mtime
                // vs the most recent successful deploy for this host. NULL when we
                // can't tell (no source mtime / no prior success). True when source
                // hasn't changed since the last green deploy — operator usually wants
                // to know before committing a redundant re-run.
                bool? sourceUnchangedSinceLastDeploy = null;
                DateTimeOffset? lastSuccessfulDeployAt = null;
                try
                {
                    var recent = await runs.ListForDomainAsync(domain, 50, ct);
                    var lastSuccess = recent
                        .Where(r => string.Equals(r.Host, host, StringComparison.OrdinalIgnoreCase)
                                 && r.Status == "completed")
                        .OrderByDescending(r => r.StartedAt)
                        .FirstOrDefault();
                    if (lastSuccess is not null)
                    {
                        lastSuccessfulDeployAt = lastSuccess.StartedAt;
                        if (sourceLastModified is not null && wantedBranch is null)
                            sourceUnchangedSinceLastDeploy = sourceLastModified <= lastSuccess.StartedAt;
                    }
                }
                catch { /* best-effort */ }
                return Results.Ok(new
                {
                    dryRun = true,
                    deployId = (string?)null,
                    wouldRelease = releaseId,
                    wouldExtractTo = Path.Combine(localTarget!, "releases", releaseId),
                    wouldCopyFrom = localSource,
                    wouldSwapCurrentFrom = prevPath,
                    currentRelease,
                    sourceLastModified,
                    lastSuccessfulDeployAt,
                    sourceUnchangedSinceLastDeploy,
                    branch = sourceBranch,
                    commit,
                    fromBranch = wantedBranch is not null,
                    sharedDirs = deployOptions.SharedDirs ?? ["log", "temp"],
                    sharedFiles = deployOptions.SharedFiles ?? [],
                    keepReleases = keep,
                    existingReleaseCount = existingReleases.Count,
                    wouldPruneCount = Math.Max(0, prunedCount),
                    hooksWillFire = settings.Hooks
                        .Where(h => h.Enabled)
                        .GroupBy(h => h.Event)
                        .ToDictionary(g => g.Key, g => g.Count()),
                    totalHooksEnabled = settings.Hooks.Count(h => h.Enabled),
                    healthCheckUrl = deployOptions.HealthCheckUrl,
                    soakSeconds = deployOptions.SoakSeconds,
                    autoRollback = deployOptions.AutoRollback,
                    willSnapshot = deployOptions.Snapshot,
                    composerInstall = deployOptions.ComposerInstall,
                    runMigrations = deployOptions.RunMigrations,
                    slackEnabled = !string.IsNullOrEmpty(settings.Notifications.SlackWebhook),
                    // Phase 7.5+++ — true when the operator has marked the deploy
                    // kind as always-confirm in settings. GUI preview can warn
                    // "even with a grant you'll see the banner first" before
                    // the operator commits.
                    alwaysConfirmKind = (drSettings.GetString("mcp", "always_confirm_kinds") ?? "")
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Any(k => string.Equals(k, "deploy", StringComparison.OrdinalIgnoreCase)),
                });
            }

            if (requestKey is not null && !StartedByKey.TryAdd(requestKey, (deployId, now)))
                return Results.Conflict(new { error = "already_started", detail = "The same deploy request is being processed." });
            await runs.InsertAsync(new NKS.WebDevConsole.Core.Interfaces.DeployRunRow(
                Id: deployId, Domain: domain, Host: host,
                ReleaseId: releaseId,
                Branch: sourceBranch, CommitSha: commit,
                Status: "queued", IsPastPonr: false,
                StartedAt: now, CompletedAt: null,
                ExitCode: null, ErrorMessage: null, DurationMs: null,
                TriggeredBy: triggeredBy,
                BackendId: "local",
                CreatedAt: now, UpdatedAt: now), ct);

            await eventsBus.BroadcastAsync("deploy:started",
                new { deployId, domain, host, triggeredBy, backend = "local" });

            // REAL local-loopback deploy. Background fire-and-forget — HTTP returns
            // 202 immediately, the backend writes status updates and SSE events as
            // it progresses through copy + symlink phases.
            _ = Task.Run(() => localBackend.RunAsync(deployId, releaseId, localSource!, localTarget!, deployOptions));
            return Results.Accepted($"/api/nks.wdc.deploy/sites/{domain}/deploys/{deployId}",
                new { deployId, status = "queued", note = "local backend — copying files" });
        });

        // GET .../hosts/{host}/changes — what a deploy of the host would bring since the live release.
        app.MapGet("/api/nks.wdc.deploy/sites/{domain}/hosts/{host}/changes", async (
            string domain, string host, HttpContext ctx, IDeployRunsRepository runs, CancellationToken ct) =>
        {
            if (!TryLoadSettings(ctx, domain, out var settings, out var problem)) return problem;
            if (settings.FindHost(host) is not { HasLocalPaths: true } h) return Results.NotFound(new { error = "host_without_paths", host });
            var deployed = await LiveCommitAsync(runs, domain, h.Name, h.LocalTargetPath!, ct);
            return Results.Ok(await DeployPreflight.ChangesAsync(h.LocalSourcePath!, h.Branch, deployed, ct));
        });

        // POST .../hosts/{host}/checks — pre-deploy checks. They start the project's console, so
        // only the user asks for them.
        app.MapPost("/api/nks.wdc.deploy/sites/{domain}/hosts/{host}/checks", async (
            string domain, string host, HttpContext ctx, IDeployRunsRepository runs, LocalDeployBackend localBackend, CancellationToken ct) =>
        {
            if (NKS.WebDevConsole.Daemon.Mcp.McpCallerContext.IsMcpToken)
                return Results.Json(new { error = "mcp_forbidden", detail = "Checks run project code, so only the user starts them." }, statusCode: 403);
            if (!TryLoadSettings(ctx, domain, out var settings, out var problem)) return problem;
            if (settings.FindHost(host) is not { HasLocalPaths: true } h) return Results.NotFound(new { error = "host_without_paths", host });
            var options = LocalDeployBackend.OptionsFor(settings, h, domain, h.Name);
            var deployed = await LiveCommitAsync(runs, domain, h.Name, h.LocalTargetPath!, ct);
            var checks = await DeployPreflight.RunAsync(h.LocalSourcePath!, localBackend.PhpFor(options), deployed, settings.EnvVars, ct);
            return Results.Ok(new { checks, branch = h.Branch });
        });

        // The host an intent for a whole group is bound to; services/mcp-server/src/tools/deploy.ts
        // builds the same string.
        static string GroupIntentHost(IEnumerable<string> hosts) =>
            string.Join(", ", hosts.Select(h => h.ToLowerInvariant()).Order(StringComparer.Ordinal));

        // `snapshot: true` or `snapshot: { include: true }` (the GUI's shape).
        static bool SnapshotRequested(System.Text.Json.JsonElement root) =>
            root.TryGetProperty("snapshot", out var el)
            && (el.ValueKind == System.Text.Json.JsonValueKind.True
                || (el.ValueKind == System.Text.Json.JsonValueKind.Object
                    && el.TryGetProperty("include", out var include)
                    && include.ValueKind == System.Text.Json.JsonValueKind.True));

        // Phase 7.5 — phase mapping moved to DeployRestHelpers for testability.
        static string MapStatusToPhase(string status) =>
            NKS.WebDevConsole.Daemon.Deploy.DeployRestHelpers.MapStatusToPhase(status);
    }

    private sealed record GroupRollbackHost(string Host, string? SwappedTo, string? Error);
}
