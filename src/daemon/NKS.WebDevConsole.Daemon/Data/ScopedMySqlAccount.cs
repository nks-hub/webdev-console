using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace NKS.WebDevConsole.Daemon.Data;

/// <summary>
/// Runs SQL that no human has read (approved by a standing rule, or a dump
/// from an AI client) under an account with rights to one database, so the
/// server itself keeps it away from every other database, from accounts and
/// from server files. The account stays in the server, locked between runs:
/// views, triggers and routines the SQL created name it as their definer and
/// would stop working if it were dropped.
/// </summary>
public static class ScopedMySqlAccount
{
    // Each run sets a new password, so runs on one database take turns.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Turns = new(StringComparer.Ordinal);

    // The server may resolve 127.0.0.1 to localhost.
    private static readonly string[] Hosts = ["localhost", "127.0.0.1"];

    public static string NameFor(string database) =>
        "wdc_ai_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(database)))[..20];

    public static async Task<T> RunAsync<T>(
        MySqlDriver root, string database, Func<string, string, Task<T>> run, CancellationToken ct)
    {
        if (MySqlUserHelper.ValidateDatabaseName(database) is { } problem)
            throw new InvalidOperationException(problem);

        var user = NameFor(database);
        // Letters, digits and a symbol, for servers that enforce a password policy.
        var password = "Aa1!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var turn = Turns.GetOrAdd($"{root.Address}/{database}", _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct);
        try
        {
            await root.ExecuteQueryAsync("", string.Concat(Hosts.Select(host =>
                $"CREATE USER IF NOT EXISTS '{user}'@'{host}' IDENTIFIED BY '{password}' ACCOUNT LOCK;\n" +
                MySqlUserHelper.BuildGrantDatabaseSql(user, host, database, "admin") +
                $"ALTER USER '{user}'@'{host}' IDENTIFIED BY '{password}' ACCOUNT UNLOCK;\n")), ct);
            return await run(user, password);
        }
        finally
        {
            try
            {
                await root.ExecuteQueryAsync("", string.Concat(Hosts.Select(host =>
                    $"ALTER USER IF EXISTS '{user}'@'{host}' ACCOUNT LOCK;\n")), CancellationToken.None);
            }
            finally
            {
                turn.Release();
            }
        }
    }
}
