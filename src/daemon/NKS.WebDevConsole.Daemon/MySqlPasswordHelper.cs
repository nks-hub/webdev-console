using System.Text.RegularExpressions;

// No namespace — Program.cs uses top-level statements compiled into global scope.

/// <summary>
/// Shared helpers for the MySQL change-password and reset-password endpoints.
/// All logic is static so endpoints in Program.cs can call it without DI ceremony.
/// </summary>
internal static class MySqlPasswordHelper
{
    /// <summary>
    /// Validates a candidate root password.
    /// Empty string is valid and means passwordless local root auth.
    /// Returns null on success, or an error string describing the problem.
    /// </summary>
    public static string? ValidatePassword(string? password)
    {
        if (password is null)
            return "newPwd is required";
        if (password.Length == 0)
            return null;
        if (password.Length < 8)
            return "newPwd must be at least 8 characters";
        if (password.Contains('\0'))
            return "newPwd must not contain null bytes";
        if (password.Contains('"') || password.Contains('\'') || password.Contains('\\'))
            return "newPwd must not contain quote or backslash characters";
        if (password.Length > 128)
            return "newPwd must not exceed 128 characters";
        return null;
    }

    /// <summary>
    /// Same for root, whose password WDC hands to the MySQL tools in an environment variable. On
    /// Windows they read it in the ANSI code page, so WDC could not sign in with letters outside ASCII.
    /// </summary>
    public static string? ValidateRequestedForRoot(IReadOnlyDictionary<string, string>? body, string password) =>
        ValidateRequested(body, password)
        ?? (password.All(char.IsAscii) ? null : "The root password may contain only letters without accents, digits and symbols (ASCII).");

    /// <summary>
    /// Validates the password of a request body. No password at all needs <c>"passwordless": "true"</c>
    /// next to it, so a field left empty by mistake never opens the account.
    /// </summary>
    public static string? ValidateRequested(IReadOnlyDictionary<string, string>? body, string password) =>
        password.Length == 0 && !bool.TrueString.Equals(GetPayloadValue(body, "passwordless"), StringComparison.OrdinalIgnoreCase)
            ? "Enter a password, or ask for an account without one with passwordless: \"true\"."
            : ValidatePassword(password);

    public static string GetPayloadValue(
        IReadOnlyDictionary<string, string>? body,
        params string[] names)
    {
        if (body is null) return "";

        foreach (var name in names)
        {
            if (body.TryGetValue(name, out var value))
                return value ?? "";
        }

        foreach (var pair in body)
        {
            if (names.Any(name => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)))
                return pair.Value ?? "";
        }

        return "";
    }

    /// <summary>
    /// Builds the SQL init-file content that sets the root password on the
    /// local root accounts (root@localhost, root@127.0.0.1). It never creates
    /// root@'%': WDC connects over 127.0.0.1 only, and a network-wide root
    /// account is not something a password reset should add. One left by an
    /// older WDC version gets the new password, so the old one stops working
    /// there too, but is never opened without a password.
    /// Uses single-quote escaping as a secondary safety layer even though we
    /// already reject quotes and backslashes in ValidatePassword.
    /// </summary>
    public static string BuildAlterUserSql(string password)
    {
        var escaped = password.Replace("'", "''");
        return
            "FLUSH PRIVILEGES;\n" +
            $"CREATE USER IF NOT EXISTS 'root'@'localhost' IDENTIFIED BY '{escaped}';\n" +
            $"CREATE USER IF NOT EXISTS 'root'@'127.0.0.1' IDENTIFIED BY '{escaped}';\n" +
            $"ALTER USER 'root'@'localhost' IDENTIFIED BY '{escaped}';\n" +
            $"ALTER USER 'root'@'127.0.0.1' IDENTIFIED BY '{escaped}';\n" +
            (password.Length == 0 ? "" : $"ALTER USER IF EXISTS 'root'@'%' IDENTIFIED BY '{escaped}';\n") +
            // WDC connects over 127.0.0.1, which matches this account before
            // root@localhost; one just created would have no privileges.
            "GRANT ALL PRIVILEGES ON *.* TO 'root'@'127.0.0.1' WITH GRANT OPTION;\n" +
            "FLUSH PRIVILEGES;\n";
    }

    /// <summary>
    /// Resolves the mysql CLI binary path from a mysqld executable path.
    /// Returns null if not found.
    /// </summary>
    public static string? ResolveMysqlCli(string mysqldPath)
    {
        var dir = Path.GetDirectoryName(mysqldPath);
        if (string.IsNullOrEmpty(dir)) return null;
        var ext = OperatingSystem.IsWindows() ? ".exe" : "";
        var cli = Path.Combine(dir, "mysql" + ext);
        return File.Exists(cli) ? cli : null;
    }

    /// <summary>
    /// Resolves the mysqladmin binary path from a mysqld executable path.
    /// Returns null if not found.
    /// </summary>
    public static string? ResolveMysqladmin(string mysqldPath)
    {
        var dir = Path.GetDirectoryName(mysqldPath);
        if (string.IsNullOrEmpty(dir)) return null;
        var ext = OperatingSystem.IsWindows() ? ".exe" : "";
        var admin = Path.Combine(dir, "mysqladmin" + ext);
        return File.Exists(admin) ? admin : null;
    }

    /// <summary>
    /// Writes SQL to a temp file and returns the path. The caller MUST delete
    /// it in a finally block — the file contains a plaintext password.
    /// </summary>
    public static string WriteTempInitFile(string sql)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"wdc-mysql-init-{Guid.NewGuid():N}.sql");
        NKS.WebDevConsole.Daemon.Config.SecretFile.WriteAllText(tmp, sql);
        return tmp;
    }

    /// <summary>
    /// Polls a TCP port until it responds or the timeout elapses.
    /// </summary>
    public static async Task<bool> WaitForTcpPortAsync(int port, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            while (!cts.Token.IsCancellationRequested)
            {
                try
                {
                    using var tcp = new System.Net.Sockets.TcpClient();
                    await tcp.ConnectAsync("127.0.0.1", port, cts.Token);
                    return true;
                }
                catch when (!cts.Token.IsCancellationRequested)
                {
                    await Task.Delay(500, cts.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        return false;
    }

    /// <summary>
    /// Polls for a PID file to appear and contain a valid integer, up to timeout.
    /// Returns the PID or -1.
    /// </summary>
    public static async Task<int> WaitForPidFileAsync(string pidFilePath, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (File.Exists(pidFilePath) &&
                    int.TryParse(File.ReadAllText(pidFilePath).Trim(), out var pid) &&
                    pid > 0)
                    return pid;
            }
            catch { /* file not fully written yet */ }
            await Task.Delay(300).ConfigureAwait(false);
        }
        return -1;
    }
}
