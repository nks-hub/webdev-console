using System.Text.Json;
using System.Net;
using System.Net.NetworkInformation;
using Dapper;
using NKS.WebDevConsole.Daemon.Plugin;
using NKS.WebDevConsole.Daemon.Services;
using NKS.WebDevConsole.Daemon.Sites;
using NKS.WebDevConsole.Daemon.Binaries;
using NKS.WebDevConsole.Daemon.Backup;
using NKS.WebDevConsole.Daemon.Config;
using NKS.WebDevConsole.Daemon.Data;
using NKS.WebDevConsole.Daemon.Mcp;
using NKS.WebDevConsole.Daemon.Cloudflare;
using NKS.WebDevConsole.Daemon.Ssl;
using NKS.WebDevConsole.Daemon.Hosts;
using NKS.WebDevConsole.Daemon.Deploy;
using CliWrap.Buffered;
using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Core.Models;
using NKS.WebDevConsole.Core.Services;

namespace NKS.WebDevConsole.Daemon.Backup;

/// <summary>
/// Backup list/create/delete/download and restore routes.
/// Moved verbatim out of Program.cs; registered from there at the same
/// point in the pipeline so route order is unchanged.
/// </summary>
internal static class BackupEndpoints
{
    public static void MapBackupEndpoints(this WebApplication app, System.Text.Json.JsonSerializerOptions caseInsensitiveJson)
    {
        // ── Backup helper functions ───────────────────────────────────────────────

        // A failed broadcast must never turn a finished backup into an error response.
        async Task BroadcastBackupEventAsync(SseService sse, string eventType, object payload)
        {
            try { await sse.BroadcastAsync(eventType, payload); }
            catch { /* SSE is best-effort */ }
        }

        // A backup_restore intent names only the archive, so an AI client could get
        // "restore the configuration" approved and then ask for databases too.
        // Dumps and site files are restored from the WDC app only.
        IResult? McpDataRestoreForbidden(BackupRestoreOptions options) =>
            McpCallerContext.IsMcpToken && (options.Databases || options.SiteFiles)
                ? Results.Json(
                    new { error = "mcp_forbidden", detail = "Databases and site files are restored in the WDC app" },
                    statusCode: 403)
                : null;

        BackupContentFlags ReadContentFlagsFromSettings(SettingsStore s)
        {
            var flags = BackupContentFlags.None;
            if (s.GetBool("backup", "content.vhosts",      defaultValue: true))  flags |= BackupContentFlags.Vhosts;
            if (s.GetBool("backup", "content.pluginConfigs",defaultValue: true))  flags |= BackupContentFlags.PluginConfigs;
            if (s.GetBool("backup", "content.ssl",          defaultValue: true))  flags |= BackupContentFlags.Ssl;
            if (s.GetBool("backup", "content.databases",    defaultValue: false)) flags |= BackupContentFlags.Databases;
            if (s.GetBool("backup", "content.docroots",     defaultValue: false)) flags |= BackupContentFlags.Docroots;
            return flags == BackupContentFlags.None ? BackupContentFlags.Default : flags;
        }

        BackupContentFlags ParseContentFlagsFromDict(Dictionary<string, bool> dict)
        {
            var flags = BackupContentFlags.None;
            if (dict.GetValueOrDefault("vhosts",       true))  flags |= BackupContentFlags.Vhosts;
            if (dict.GetValueOrDefault("pluginConfigs", true))  flags |= BackupContentFlags.PluginConfigs;
            if (dict.GetValueOrDefault("ssl",           true))  flags |= BackupContentFlags.Ssl;
            if (dict.GetValueOrDefault("databases",     false)) flags |= BackupContentFlags.Databases;
            if (dict.GetValueOrDefault("docroots",      false)) flags |= BackupContentFlags.Docroots;
            return flags == BackupContentFlags.None ? BackupContentFlags.Default : flags;
        }

        // Backup / restore — tasks 14/22/35.
        // Content-flag-aware backup: vhosts, SSL, plugin-configs default ON;
        // databases and docroots are opt-in.
        app.MapGet("/api/backup/list", (BackupManager bm) =>
        {
            // databases / sites: what a restore can bring back on request.
            var list = bm.ListBackups()
                .Select(b => new
                {
                    path = b.Path, size = b.Size, createdUtc = b.Created, contentFlags = b.ContentFlags.ToString(),
                    readable = b.Readable,
                    databases = b.Databases,
                    sites = b.Sites.Select(s => new { domain = s.Key, folder = s.Value }).ToList(),
                })
                .ToList();
            return Results.Ok(new { count = list.Count, backups = list });
        });

        app.MapGet("/api/backup/stats", (BackupManager bm) =>
        {
            var backups = bm.ListBackups();
            var totalSize = backups.Sum(b => b.Size);
            var lastCreated = backups.Count > 0 ? backups[0].Created : (DateTime?)null;
            // The schedule counts from its own backups only.
            var lastScheduled = backups.Where(b => b.Readable && BackupManager.IsScheduledBackup(b.Path))
                .Select(b => (DateTime?)b.Created).FirstOrDefault();
            return Results.Ok(new { count = backups.Count, totalSize, lastCreatedUtc = lastCreated, lastScheduledUtc = lastScheduled });
        });

        app.MapPost("/api/backup", async (BackupManager bm, SettingsStore settings, SseService sse, HttpContext ctx) =>
        {
            try
            {
                var outPath = ctx.Request.Query["out"].FirstOrDefault();
                BackupContentFlags flags = BackupContentFlags.Default;

                // Body may contain explicit contentFlags override
                if (ctx.Request.ContentLength > 0 && ctx.Request.ContentType?.Contains("json") == true)
                {
                    try
                    {
                        var body = await ctx.Request.ReadFromJsonAsync<BackupRequestBody>(caseInsensitiveJson);
                        if (body?.ContentFlags is not null)
                            flags = ParseContentFlagsFromDict(body.ContentFlags);
                        else
                            flags = ReadContentFlagsFromSettings(settings);
                    }
                    catch { flags = ReadContentFlagsFromSettings(settings); }
                }
                else
                {
                    flags = ReadContentFlagsFromSettings(settings);
                }

                // `out` may only name a new .zip in the backup folder: the
                // archive carries state.db and TLS private keys.
                var (path, files, size, resultFlags, skipped) = bm.CreateBackup(outPath, flags);
                // `skipped`: what was asked for but left out (MySQL stopped, a
                // site folder missing), so the UI can say so instead of "done".
                var skippedJson = skipped.Select(s => new { content = s.Content.ToString(), detail = s.Detail }).ToList();
                // backup:completed / backup:failed — the desktop app shows an OS
                // notification (backup channel); same payload as BackupScheduler.
                await BroadcastBackupEventAsync(sse, "backup:completed", new
                {
                    trigger = "manual", path, files, size, contentFlags = resultFlags.ToString(), skipped = skippedJson,
                });
                return Results.Ok(new { path, files, size, contentFlags = resultFlags.ToString(), skipped = skippedJson });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (BackupTargetExistsException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (Exception ex)
            {
                await BroadcastBackupEventAsync(sse, "backup:failed", new { trigger = "manual", error = ex.Message });
                return Results.Problem($"Backup failed: {ex.Message}");
            }
        });

        app.MapDelete("/api/backup/{id}", (BackupManager bm, string id) =>
        {
            var backupRoot = Path.GetFullPath(NKS.WebDevConsole.Core.Services.WdcPaths.BackupsRoot);
            var resolved = Path.GetFullPath(Path.Combine(backupRoot, id));
            if (!PathContainment.IsUnder(backupRoot, resolved))
                return Results.BadRequest(new { error = "Path escapes backup root" });
            if (!File.Exists(resolved)) return Results.NotFound(new { error = "Backup not found" });
            try { File.Delete(resolved); return Results.Ok(new { deleted = id }); }
            catch (Exception ex) { return Results.Problem($"Delete failed: {ex.Message}"); }
        });

        app.MapGet("/api/backup/download", (BackupManager bm, string? path) =>
        {
            string target;
            if (string.IsNullOrEmpty(path))
            {
                var backupsList = bm.ListBackups();
                if (backupsList.Count == 0) return Results.NotFound(new { error = "No backups available" });
                var latest = backupsList[0];
                target = latest.Path;
            }
            else
            {
                var backupRoot = Path.GetFullPath(NKS.WebDevConsole.Core.Services.WdcPaths.BackupsRoot);
                var resolved = Path.GetFullPath(path);
                if (!PathContainment.IsUnder(backupRoot, resolved))
                    return Results.BadRequest(new { error = "Path escapes backup root" });
                target = resolved;
            }
            if (!File.Exists(target)) return Results.NotFound(new { error = "Backup file not found" });
            return Results.File(target, "application/zip", Path.GetFileName(target));
        });

        app.MapPost("/api/restore", async (BackupManager bm, SiteManager sites, SiteOrchestrator orchestrator, HttpContext ctx,
            NKS.WebDevConsole.Core.Interfaces.IDeployIntentValidator intentValidator) =>
        {
            // An uploaded archive holds state.db and the sites' TLS private keys. It
            // used to stay in the shared temp dir with default permissions forever;
            // write it owner-only and delete it once the restore is done.
            string? uploadedTmp = null;
            try
            {
                // Read the request first: the MCP check below needs the options and
                // must run before the intent is consumed, as on /api/backup/{id}/restore.
                string? archivePath = null;
                var archiveName = "";
                IFormFile? upload = null;
                var options = new BackupRestoreOptions();
                if (ctx.Request.HasFormContentType)
                {
                    // An archive with databases or site files is far above Kestrel's 30 MB
                    // and the form reader's 128 MB; larger parts are buffered on disk.
                    if (!McpCallerContext.IsMcpToken
                        && ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
                        bodyLimit.MaxRequestBodySize = null;
                    var form = await ctx.Request.ReadFormAsync(
                        new Microsoft.AspNetCore.Http.Features.FormOptions { MultipartBodyLengthLimit = long.MaxValue }, ctx.RequestAborted);
                    upload = form.Files.FirstOrDefault();
                    if (upload is null) return Results.BadRequest(new { error = "No file uploaded" });
                    // The operator approves a backup by name; nobody has seen what is in an uploaded one.
                    if (McpCallerContext.IsMcpToken)
                        return Results.Json(
                            new { error = "mcp_forbidden", detail = "A backup file is uploaded in the WDC app; restore one from the backup folder instead" },
                            statusCode: 403);
                    options = new BackupRestoreOptions(
                        string.Equals(form["databases"], "true", StringComparison.OrdinalIgnoreCase),
                        string.Equals(form["siteFiles"], "true", StringComparison.OrdinalIgnoreCase));
                    archiveName = upload.FileName;
                }
                else
                {
                    var body = await ctx.Request.ReadFromJsonAsync<RestoreRequest>(caseInsensitiveJson);
                    var requested = body?.Path;
                    if (string.IsNullOrWhiteSpace(requested))
                        return Results.BadRequest(new { error = "path or multipart file required" });
                    var backupRoot = Path.GetFullPath(NKS.WebDevConsole.Core.Services.WdcPaths.BackupsRoot);
                    var resolved = Path.GetFullPath(requested);
                    if (!PathContainment.IsUnder(backupRoot, resolved))
                        return Results.BadRequest(new { error = "Path escapes backup root" });
                    archivePath = resolved;
                    archiveName = Path.GetRelativePath(backupRoot, resolved);
                    options = new BackupRestoreOptions(body!.Databases, body.SiteFiles, KeepMcpPolicy: McpCallerContext.IsMcpToken);
                }
                if (McpDataRestoreForbidden(options) is { } forbidden) return forbidden;

                // Restoring replaces state.db, sites and certificates. GUI callers keep the
                // existing confirm dialog; an MCP-token caller needs a confirmed intent.
                var brIntentToken = ctx.Request.Headers["X-Intent-Token"].FirstOrDefault();
                if (!string.IsNullOrEmpty(brIntentToken) || McpCallerContext.IsMcpToken)
                {
                    var brVerdict = await intentValidator.ValidateAndConsumeAsync(
                        brIntentToken ?? "", "backup_restore", domain: archiveName, host: "*backup*", allowUnconfirmed: false, ctx.RequestAborted);
                    if (!brVerdict.Ok)
                        return Results.Json(
                            new { error = "intent_rejected", reason = brVerdict.Reason, detail = brVerdict.Detail },
                            statusCode: brVerdict.Reason == "pending_confirmation" ? 425 : 403);
                }

                if (upload is not null)
                {
                    uploadedTmp = Path.Combine(Path.GetTempPath(), $"wdc-restore-{Guid.NewGuid():N}.zip");
                    var tmpOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                    if (!OperatingSystem.IsWindows())
                        tmpOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    using (var fs = new FileStream(uploadedTmp, tmpOptions))
                        await upload.CopyToAsync(fs);
                    archivePath = uploadedTmp;
                }

                return Results.Ok(await RestoreAsync(
                    bm, sites, orchestrator, archivePath!, options, uploadedTmp is null ? archivePath : null));
            }
            catch (System.Text.Json.JsonException ex)
            {
                return Results.BadRequest(new { error = $"Invalid JSON body: {ex.Message}" });
            }
            catch (FileNotFoundException ex) { return Results.NotFound(new { error = ex.Message }); }
            catch (Exception ex) { return Results.Problem($"Restore failed: {ex.Message}"); }
            finally
            {
                if (uploadedTmp is not null)
                {
                    try { File.Delete(uploadedTmp); } catch { /* best-effort; temp cleaner will catch it */ }
                }
            }
        });

        app.MapPost("/api/backup/{id}/restore", async (BackupManager bm, SiteManager sites, SiteOrchestrator orchestrator, string id, HttpContext ctx,
            NKS.WebDevConsole.Core.Interfaces.IDeployIntentValidator intentValidator) =>
        {
            // Optional body { databases, siteFiles }: both off (and no body at
            // all) restores only the configuration, as before.
            var options = new BackupRestoreOptions(KeepMcpPolicy: McpCallerContext.IsMcpToken);
            if (ctx.Request.ContentLength > 0 && ctx.Request.ContentType?.Contains("json") == true)
            {
                try
                {
                    var body = await ctx.Request.ReadFromJsonAsync<RestoreRequest>(caseInsensitiveJson);
                    options = options with { Databases = body?.Databases ?? false, SiteFiles = body?.SiteFiles ?? false };
                }
                catch (JsonException ex) { return Results.BadRequest(new { error = $"Invalid JSON body: {ex.Message}" }); }
            }
            // Checked before the intent is consumed.
            if (McpDataRestoreForbidden(options) is { } forbidden) return forbidden;

            // Restoring replaces state.db, sites and certificates. GUI callers keep the
            // existing confirm dialog; an MCP-token caller needs a confirmed intent.
            var brIntentToken = ctx.Request.Headers["X-Intent-Token"].FirstOrDefault();
            if (!string.IsNullOrEmpty(brIntentToken) || McpCallerContext.IsMcpToken)
            {
                var brVerdict = await intentValidator.ValidateAndConsumeAsync(
                    brIntentToken ?? "", "backup_restore", domain: id, host: "*backup*", allowUnconfirmed: false, ctx.RequestAborted);
                if (!brVerdict.Ok)
                    return Results.Json(
                        new { error = "intent_rejected", reason = brVerdict.Reason, detail = brVerdict.Detail },
                        statusCode: brVerdict.Reason == "pending_confirmation" ? 425 : 403);
            }
            var backupRoot = Path.GetFullPath(NKS.WebDevConsole.Core.Services.WdcPaths.BackupsRoot);
            var resolved = Path.GetFullPath(Path.Combine(backupRoot, id));
            if (!PathContainment.IsUnder(backupRoot, resolved))
                return Results.BadRequest(new { error = "Path escapes backup root" });
            if (!File.Exists(resolved)) return Results.NotFound(new { error = "Backup not found" });
            try
            {
                return Results.Ok(await RestoreAsync(bm, sites, orchestrator, resolved, options, id));
            }
            catch (Exception ex) { return Results.Problem($"Restore failed: {ex.Message}"); }
        });
    }

    /// <summary>Restore request body. Databases and SiteFiles are opt-in and default to off.</summary>
    internal sealed record RestoreRequest(string? Path = null, bool Databases = false, bool SiteFiles = false);

    /// <summary>
    /// Restores the archive, reads the site configs again and takes the sites the archive does not
    /// have out of the web server and the hosts file: a restart only sets up the sites that exist.
    /// </summary>
    /// <remarks>
    /// `restored` stays the restored config file count (older clients read it); `items` and
    /// `skipped` report the opt-in databases and site files. Ports and plugin switches from
    /// the restored state.db are read when the daemon starts, hence `restartRequired`.
    /// </remarks>
    private static async Task<object> RestoreAsync(BackupManager bm, SiteManager sites, SiteOrchestrator orchestrator,
        string path, BackupRestoreOptions options, string? archive)
    {
        var before = sites.Sites.Keys.ToList();
        (int RestoredFiles, string SafetyBackupPath, IReadOnlyList<BackupRestored> Items, IReadOnlyList<BackupSkip> Skipped) result;
        try
        {
            result = await Task.Run(() => bm.RestoreBackup(path, options));
        }
        finally
        {
            // A restore that failed half-way may have replaced the configs already.
            sites.LoadAll();
        }

        var removed = new List<SiteApplyResult>();
        foreach (var domain in before.Where(d => sites.Get(d) is null))
            removed.Add(await orchestrator.RemoveAsync(domain, reloadWebServer: false, updateHosts: false));
        var warnings = new List<string>();
        if (removed.Count > 0)
        {
            if (!await orchestrator.ReloadWebServerAsync())
                warnings.Add("The web server did not reload; removed sites may answer until it restarts.");
            removed = await orchestrator.UpdateHostsAfterBatchAsync(removed);
            warnings.AddRange(removed.SelectMany(r => r.Steps
                .Where(s => s.Status == SiteApplyStep.Failed).Select(s => $"{r.Domain}: {s.Name}: {s.Detail}")));
        }

        return new
        {
            restored = result.RestoredFiles,
            safetyBackup = result.SafetyBackupPath,
            archive,
            items = result.Items.Select(i => new { content = i.Content.ToString(), name = i.Name, files = i.Files }).ToList(),
            skipped = result.Skipped.Select(s => new { content = s.Content.ToString(), detail = s.Detail }).ToList(),
            removedSites = removed.Select(r => r.Domain).ToList(),
            warnings,
            restartRequired = true,
        };
    }
}
