using Dapper;
using NKS.WebDevConsole.Daemon.Data;
using NKS.WebDevConsole.Daemon.Services;

namespace NKS.WebDevConsole.Daemon.Tests;

internal static class TestSettings
{
    /// <summary>A settings store on its own database, with MCP on and the given capabilities allowed.</summary>
    public static SettingsStore WithMcp(string dbPath, params string[] capabilities)
    {
        var database = new Database(dbPath);
        using (var conn = database.CreateConnection())
        {
            conn.Execute("""
                CREATE TABLE IF NOT EXISTS settings (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    category TEXT NOT NULL, key TEXT NOT NULL, value TEXT NOT NULL,
                    value_type TEXT NOT NULL DEFAULT 'string', description TEXT,
                    is_readonly INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),
                    updated_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),
                    UNIQUE(category, key));
                """);
        }
        var settings = new SettingsStore(database);
        settings.Set("mcp", "enabled", "true");
        foreach (var capability in capabilities) settings.Set("mcp", $"capabilities.{capability}", "true");
        return settings;
    }
}
