namespace NKS.WebDevConsole.Daemon.Data;

/// <summary>
/// The [client] section of a MySQL option file, passed as <c>--defaults-file</c> so the password
/// stays out of the process list and no <c>~/.my.cnf</c> overrides it.
/// </summary>
internal static class MySqlOptionFile
{
    public static string Client(string user, string? password, string host, int port) =>
        "[client]\n" +
        $"user={Quote(user)}\n" +
        (string.IsNullOrEmpty(password) ? "" : $"password={Quote(password)}\n") +
        $"host={Quote(host)}\n" +
        $"port={port}\n";

    /// <summary>
    /// Unquoted, a # starts a comment and a backslash an escape sequence, so such a password reached
    /// the server changed. A line break would start another option.
    /// </summary>
    internal static string Quote(string value)
    {
        if (value.Any(char.IsControl))
            throw new InvalidOperationException("The database user, password and host must not contain control characters.");
        return $"\"{value.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";
    }
}
