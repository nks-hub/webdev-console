using System.Collections.Concurrent;
using NKS.WebDevConsole.Core.Interfaces;

namespace NKS.WebDevConsole.Daemon.Mcp;

/// <summary>
/// Phase 7.4b — in-memory <see cref="IDestructiveOperationKinds"/>.
/// Concurrent dict so plugin OnLoad hooks can register from background
/// threads without locking. Snapshot read for <see cref="List"/> avoids
/// returning a live reference to an IDictionary the caller could mutate.
///
/// The four legacy kinds (deploy/rollback/cancel/restore) are seeded at
/// construction so the existing intent flow keeps working even before any
/// plugin registers. They're owned by pseudo-plugin id "core" so
/// <see cref="UnregisterPlugin"/> can never accidentally drop them.
/// </summary>
public sealed class DestructiveOperationKindsRegistry : IDestructiveOperationKinds
{
    private static readonly System.Text.RegularExpressions.Regex IdPattern =
        new("^[a-z][a-z0-9_:]{0,63}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    private const string CorePluginId = "core";

    private readonly ConcurrentDictionary<string, DestructiveOperationKind> _kinds = new();

    public DestructiveOperationKindsRegistry()
    {
        // Seed legacy hardcoded kinds — these power deploy / rollback /
        // cancel / restore from before plugin extraction. Owner is "core"
        // (the daemon itself), not a real plugin, so UnregisterPlugin
        // never touches them. Labels stay English here; the GUI banner
        // does its own localisation via i18n keys when it recognises
        // these well-known ids.
        _kinds["deploy"] = new DestructiveOperationKind(
            "deploy", "Deploy a new release", CorePluginId, DangerLevel.Reversible);
        _kinds["rollback"] = new DestructiveOperationKind(
            "rollback", "Roll back to a previous release", CorePluginId, DangerLevel.Reversible);
        _kinds["cancel"] = new DestructiveOperationKind(
            "cancel", "Cancel an in-flight deploy", CorePluginId, DangerLevel.Reversible);
        _kinds["restore"] = new DestructiveOperationKind(
            "restore", "Restore a database snapshot", CorePluginId, DangerLevel.Destructive);
        // Phase 7.5+++ — test_hook runs arbitrary operator-supplied
        // shell/http/php commands. Ungated, an AI could call this with
        // its own "hook" payload to execute anything on the host. Tagged
        // Destructive so strict-kinds + always-confirm-by-default treat
        // it like a real destructive op.
        _kinds["test_hook"] = new DestructiveOperationKind(
            "test_hook", "Run a deploy hook command for testing", CorePluginId, DangerLevel.Destructive);
        // Phase 7.5+++ — settings_write rewrites the per-site deploy config
        // file (hooks, localPaths, notifications, retention). An AI with
        // settings_write but without deploy could plant a malicious hook
        // and wait for the next operator-triggered deploy to execute it.
        // Reversible (file overwrite is undoable) but practically destructive.
        _kinds["settings_write"] = new DestructiveOperationKind(
            "settings_write", "Overwrite per-site deploy settings", CorePluginId, DangerLevel.Destructive);
        // Phase 7.5+++ — snapshot_create runs a real ZIP of the current
        // release dir and writes to disk. Reversible (operator can delete
        // the file), but an AI loop spamming this is a disk-fill DoS.
        _kinds["snapshot_create"] = new DestructiveOperationKind(
            "snapshot_create", "Create a manual snapshot of the current release", CorePluginId, DangerLevel.Reversible);
        // Phase 7.5+++ — extend MCP gate beyond deploy. Non-deploy
        // destructive endpoints (DROP DATABASE, site delete, DNS record
        // delete, SSL cert removal, plugin uninstall) all share the same
        // attack surface as deploy ops: an AI agent with a wildcard
        // session grant could chain them to silently dismantle the
        // operator's environment. Registering them as Destructive kinds
        // unlocks the same intent + always-confirm + grant cooldown
        // protections that already cover the deploy surface.
        //
        // These are PERMANENTLY destructive — the live data being
        // dropped is unrecoverable from within WDC (operator must have
        // their own out-of-band backup). DangerLevel.Destructive surfaces
        // them in the McpKinds destructive filter and qualifies them for
        // the "Lock all destructive" preset (#208).
        _kinds["database_drop"] = new DestructiveOperationKind(
            "database_drop", "Drop a database", CorePluginId, DangerLevel.Destructive);
        _kinds["site_delete"] = new DestructiveOperationKind(
            "site_delete", "Delete a managed site", CorePluginId, DangerLevel.Destructive);
        _kinds["dns_record_delete"] = new DestructiveOperationKind(
            "dns_record_delete", "Delete a Cloudflare DNS record", CorePluginId, DangerLevel.Destructive);
        _kinds["ssl_cert_delete"] = new DestructiveOperationKind(
            "ssl_cert_delete", "Delete an SSL certificate", CorePluginId, DangerLevel.Destructive);
        _kinds["plugin_uninstall"] = new DestructiveOperationKind(
            "plugin_uninstall", "Uninstall a plugin", CorePluginId, DangerLevel.Destructive);
        // Phase 7.5+++ wave 2 — `database_query` covers arbitrary SQL
        // execution via `POST /api/databases/{name}/query`. The endpoint
        // accepts any SQL string in the body (SELECT, DROP, DELETE,
        // TRUNCATE, …); the daemon doesn't parse it. An AI with a
        // wildcard grant matching kindPattern="*" could chain DROP TABLE
        // + DELETE FROM as a single irreversible destructive action.
        // Tagged Destructive to qualify for the "Lock all destructive"
        // preset (#208) and always-confirm-by-default in strict mode.
        _kinds["database_query"] = new DestructiveOperationKind(
            "database_query", "Execute arbitrary SQL against a database", CorePluginId, DangerLevel.Destructive);
        // Phase 7.5+++ wave 2 — service lifecycle ops cause downtime
        // (stop) or service interruption (restart). Reversible (service
        // restarts cleanly), but spam from an AI loop = effective DoS.
        // One kind covers stop+restart since both share the same risk
        // profile; start is unguarded (no downtime to cause when starting
        // an already-stopped service).
        _kinds["service_restart"] = new DestructiveOperationKind(
            "service_restart", "Stop or restart a managed service", CorePluginId, DangerLevel.Reversible);
        // Writing a service config file (httpd.conf, php.ini, my.cnf, ...)
        // restarts the service with it; a crafted config can load modules or
        // handlers that run code. Destructive so strict mode treats it like
        // the other code-load vectors.
        _kinds["service_config_write"] = new DestructiveOperationKind(
            "service_config_write", "Rewrite a service config file (httpd.conf, php.ini, …)", CorePluginId, DangerLevel.Destructive);
        // `database_import` overwrites the target database with the SQL
        // dump in the request body. Strictly destructive — the existing
        // schema/data is gone. Operator-driven imports happen via the
        // GUI database tab; AI callers must clear the gate first.
        _kinds["database_import"] = new DestructiveOperationKind(
            "database_import", "Import a SQL dump into a database (overwrites)", CorePluginId, DangerLevel.Destructive);
        // Restoring a WDC backup replaces state.db, site configs and
        // certificates. The GUI keeps its own confirm dialog; MCP-token
        // callers must clear this gate.
        _kinds["backup_restore"] = new DestructiveOperationKind(
            "backup_restore", "Restore a WDC backup over the current state", CorePluginId, DangerLevel.Destructive);
        // Phase 7.5+++ wave 3 — code-load risk vectors. Installing a new
        // plugin or binary brings third-party code into the daemon's
        // process space (plugin DLL loaded via PluginLoadContext) or onto
        // the host's filesystem (binary executable). An AI with grants
        // matching plugin_install or binary_install but without operator
        // sign-off would be effectively privilege-escalating: it could
        // pull a malicious plugin/binary URL from a controlled source
        // and have the daemon load + execute the code on the operator's
        // box. Tagged Destructive — once installed, even uninstall
        // doesn't undo any side-effects (env vars set, files written
        // outside the plugin/binary tree, registry entries).
        _kinds["plugin_install"] = new DestructiveOperationKind(
            "plugin_install", "Install a new plugin DLL", CorePluginId, DangerLevel.Destructive);
        _kinds["binary_install"] = new DestructiveOperationKind(
            "binary_install", "Install a new binary (PHP, MySQL, …)", CorePluginId, DangerLevel.Destructive);
        // Removing an engine version takes it away from every site that uses it.
        _kinds["binary_uninstall"] = new DestructiveOperationKind(
            "binary_uninstall", "Uninstall a binary (PHP, MySQL, …)", CorePluginId, DangerLevel.Destructive);
        // A site publishes its folder over HTTP; see McpSiteFolderGuard.
        _kinds["site_root"] = new DestructiveOperationKind(
            "site_root", "Publish a folder as a website", CorePluginId, DangerLevel.Reversible);
        // One approval for the listed hosts together.
        _kinds["deploy_group"] = new DestructiveOperationKind(
            "deploy_group", "Deploy a new release to several hosts", CorePluginId, DangerLevel.Reversible);
        // MCP capabilities (McpCapabilities): once the operator enables one of
        // these groups, each call still needs an approved intent. The daemon's
        // MCP policy checks them (host "*mcp*", "*backup*", or the database
        // host markers); service_config_write above is one of them too.
        // Deleting a backup zip cannot be undone.
        _kinds["backup_delete"] = new DestructiveOperationKind(
            "backup_delete", "Delete a WDC backup", CorePluginId, DangerLevel.Destructive);
        _kinds["hosts_write"] = new DestructiveOperationKind(
            "hosts_write", "Rewrite or restore the system hosts file", CorePluginId, DangerLevel.Destructive);
        _kinds["node_process"] = new DestructiveOperationKind(
            "node_process", "Set or run a site's Node.js start command", CorePluginId, DangerLevel.Destructive);
        _kinds["cloudflare_credentials"] = new DestructiveOperationKind(
            "cloudflare_credentials", "Change Cloudflare credentials or tunnel routing", CorePluginId, DangerLevel.Destructive);
        _kinds["daemon_admin"] = new DestructiveOperationKind(
            "daemon_admin", "Restart, shut down, reset or uninstall the daemon", CorePluginId, DangerLevel.Destructive);
        _kinds["mysql_root_reset"] = new DestructiveOperationKind(
            "mysql_root_reset", "Reset the MySQL root password", CorePluginId, DangerLevel.Destructive);
        _kinds["mysql_user_drop"] = new DestructiveOperationKind(
            "mysql_user_drop", "Drop a MySQL user account", CorePluginId, DangerLevel.Destructive);
        // Account takeover / privilege escalation: resetting another account's
        // password, or creating an account with ALL PRIVILEGES or a non-local host.
        _kinds["mysql_user_password"] = new DestructiveOperationKind(
            "mysql_user_password", "Reset a MySQL user account's password", CorePluginId, DangerLevel.Destructive);
        _kinds["mysql_user_admin"] = new DestructiveOperationKind(
            "mysql_user_admin", "Create or grant a MySQL account with admin privileges or a non-local host", CorePluginId, DangerLevel.Destructive);
        _kinds["postgres_root_reset"] = new DestructiveOperationKind(
            "postgres_root_reset", "Reset the PostgreSQL superuser password", CorePluginId, DangerLevel.Destructive);
    }

    public void Register(DestructiveOperationKind kind)
    {
        if (kind is null) throw new ArgumentNullException(nameof(kind));
        if (string.IsNullOrEmpty(kind.Id) || !IdPattern.IsMatch(kind.Id))
            throw new ArgumentException(
                $"Kind id '{kind.Id}' does not match {IdPattern}", nameof(kind));
        if (string.IsNullOrEmpty(kind.PluginId))
            throw new ArgumentException("PluginId is required", nameof(kind));
        if (string.IsNullOrEmpty(kind.Label))
            throw new ArgumentException("Label is required", nameof(kind));

        if (!_kinds.TryAdd(kind.Id, kind))
        {
            throw new InvalidOperationException(
                $"Destructive op kind '{kind.Id}' is already registered (owned by " +
                $"plugin '{_kinds[kind.Id].PluginId}'). Two plugins fighting over " +
                $"the same id is a bug — pick a different namespace prefix.");
        }
    }

    public void Register(string id, string label, string pluginId) =>
        Register(new DestructiveOperationKind(id, label, pluginId));

    public void UnregisterPlugin(string pluginId)
    {
        if (string.IsNullOrEmpty(pluginId) || pluginId == CorePluginId) return;
        // ConcurrentDictionary doesn't have a "remove where" so we snapshot
        // the keys we want to drop, then TryRemove each. Concurrent
        // modifications to other keys are unaffected.
        var toDrop = _kinds
            .Where(kvp => kvp.Value.PluginId == pluginId)
            .Select(kvp => kvp.Key)
            .ToList();
        foreach (var key in toDrop)
        {
            _kinds.TryRemove(key, out _);
        }
    }

    public DestructiveOperationKind? Get(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        return _kinds.TryGetValue(id, out var k) ? k : null;
    }

    public IReadOnlyList<DestructiveOperationKind> List()
    {
        // Snapshot to detach from live state. Order by plugin then id so
        // the GUI's "what AI can do here" page renders deterministically.
        return _kinds.Values
            .OrderBy(k => k.PluginId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(k => k.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
