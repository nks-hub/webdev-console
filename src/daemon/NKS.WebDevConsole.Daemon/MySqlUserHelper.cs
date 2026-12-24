using System.Text.RegularExpressions;

// No namespace - Program.cs uses top-level statements compiled into global scope.

internal static class MySqlUserHelper
{
    private static readonly Regex SafeUserRegex = new(@"^[A-Za-z0-9_.-]{1,64}$", RegexOptions.Compiled);
    private static readonly Regex SafeHostRegex = new(@"^[A-Za-z0-9_.:%-]{1,255}$", RegexOptions.Compiled);
    private static readonly Regex SafeDatabaseRegex = new(@"^[A-Za-z0-9_][A-Za-z0-9_$\-]{0,63}\z", RegexOptions.Compiled);

    /// <summary>
    /// Server schemas no account may be granted a preset on: privileges on
    /// <c>mysql</c> (the grant tables) amount to full server administration.
    /// </summary>
    public static readonly IReadOnlySet<string> SystemSchemas =
        new HashSet<string>(["mysql", "sys", "information_schema", "performance_schema"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Hosts that only reach the account from this machine.</summary>
    public static readonly IReadOnlySet<string> LocalHosts =
        new HashSet<string>(["localhost", "127.0.0.1", "::1"], StringComparer.OrdinalIgnoreCase);

    public static string? ValidateUserName(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
            return "userName is required";
        return SafeUserRegex.IsMatch(userName)
            ? null
            : "userName may contain only letters, digits, underscore, dot, dash";
    }

    public static string? ValidateHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return "host is required";
        return SafeHostRegex.IsMatch(host)
            ? null
            : "host may contain only letters, digits, dot, dash, underscore, percent and colon";
    }

    public static string? ValidateDatabaseName(string? database)
    {
        if (string.IsNullOrWhiteSpace(database))
            return "database is required";
        if (!SafeDatabaseRegex.IsMatch(database))
            return "database may contain only letters, digits, underscore, $ and hyphen, and must not start with $ or hyphen";
        return SystemSchemas.Contains(database)
            ? $"privileges on the system schema '{database}' cannot be granted from user management"
            : null;
    }

    /// <summary>
    /// True when creating or granting this account is database administration
    /// rather than everyday app setup: a host other than the local machine
    /// (a wildcard such as '%' included), or the admin preset (ALL PRIVILEGES).
    /// <paramref name="grantPreset"/> is the preset applied, or null for none.
    /// </summary>
    public static bool IsElevatedAccount(string host, string? grantPreset) =>
        !LocalHosts.Contains(host) || string.Equals(grantPreset, "admin", StringComparison.Ordinal);

    public static string BuildCreateUserSql(string userName, string host, string password)
    {
        ValidateUserAndHostOrThrow(userName, host);
        return
            $"CREATE USER {Account(userName, host)} IDENTIFIED BY {Literal(password)};\n" +
            "FLUSH PRIVILEGES;\n";
    }

    /// <summary>
    /// The server's reason in words. For an account that exists it only says that CREATE USER failed;
    /// IF NOT EXISTS would report success and leave the old password in place.
    /// </summary>
    public static string ExplainCreateUserError(string stderr, string userName, string host) =>
        stderr.Contains("ERROR 1396", StringComparison.Ordinal)
            ? $"The account {userName}@{host} already exists. Change its password or privileges instead."
            : stderr.Trim();

    public static string BuildAlterPasswordSql(string userName, string host, string password)
    {
        ValidateUserAndHostOrThrow(userName, host);
        return
            $"ALTER USER {Account(userName, host)} IDENTIFIED BY {Literal(password)};\n" +
            "FLUSH PRIVILEGES;\n";
    }

    public static string BuildDropUserSql(string userName, string host)
    {
        ValidateUserAndHostOrThrow(userName, host);
        return
            $"DROP USER IF EXISTS {Account(userName, host)};\n" +
            "FLUSH PRIVILEGES;\n";
    }

    public static string BuildGrantDatabaseSql(string userName, string host, string database, string preset)
    {
        ValidateUserAndHostOrThrow(userName, host);
        if (ValidateDatabaseName(database) is not null)
            throw new ArgumentException("Invalid database name", nameof(database));

        var privileges = preset switch
        {
            "none" => "",
            "read" => "SELECT",
            "readWrite" => "SELECT, INSERT, UPDATE, DELETE, CREATE TEMPORARY TABLES",
            "admin" => "ALL PRIVILEGES",
            _ => throw new ArgumentException("Invalid privilege preset", nameof(preset))
        };

        return string.IsNullOrEmpty(privileges)
            ? "FLUSH PRIVILEGES;\n"
            : $"GRANT {privileges} ON {GrantPattern(database)}.* TO {Account(userName, host)};\n" +
              "FLUSH PRIVILEGES;\n";
    }

    /// <summary>A database-level privilege row the account already holds.</summary>
    /// <param name="Pattern">Name as stored in the grant tables, wildcards and escapes included.</param>
    /// <param name="GrantOption">The row also carries GRANT OPTION, which REVOKE ALL leaves behind.</param>
    public sealed record DatabaseGrant(string Pattern, bool GrantOption);

    /// <summary>
    /// Lists the account's rows for one database. Matches the name both with
    /// and without escaped underscores: older grants were stored unescaped.
    /// </summary>
    public static string BuildListDatabaseGrantsSql(string userName, string host, string database)
    {
        ValidateUserAndHostOrThrow(userName, host);
        if (ValidateDatabaseName(database) is not null)
            throw new ArgumentException("Invalid database name", nameof(database));
        return
            "SELECT Db, Grant_priv FROM mysql.db " +
            $"WHERE User = {Literal(userName)} AND Host = {Literal(host)} " +
            $"AND REPLACE(Db, CHAR(92), '') = {Literal(database)};";
    }

    /// <summary>Parses the raw tab-separated output of <see cref="BuildListDatabaseGrantsSql"/>.</summary>
    public static IReadOnlyList<DatabaseGrant> ParseDatabaseGrants(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r').Split('\t'))
            .Where(cells => cells.Length == 2)
            .Select(cells => new DatabaseGrant(cells[0], cells[1].Equals("Y", StringComparison.OrdinalIgnoreCase)))
            .ToList();

    /// <summary>
    /// Sets the account's privileges on a database to exactly the preset:
    /// GRANT only ever adds, so the rows it already holds are revoked first.
    /// </summary>
    public static string BuildSetDatabasePrivilegesSql(
        string userName, string host, string database, string preset, IReadOnlyList<DatabaseGrant> existing)
    {
        var grant = BuildGrantDatabaseSql(userName, host, database, preset);
        var account = Account(userName, host);
        var revoke = string.Concat(existing.Select(row =>
            $"REVOKE ALL PRIVILEGES ON {Identifier(row.Pattern)}.* FROM {account};\n" +
            (row.GrantOption ? $"REVOKE GRANT OPTION ON {Identifier(row.Pattern)}.* FROM {account};\n" : "")));
        return revoke + grant;
    }

    public static string BuildListUsersSql() =>
        "SELECT User, Host, plugin, account_locked, password_expired " +
        "FROM mysql.user WHERE User <> '' ORDER BY User, Host;";

    private static void ValidateUserAndHostOrThrow(string userName, string host)
    {
        if (ValidateUserName(userName) is { } userError)
            throw new ArgumentException(userError, nameof(userName));
        if (ValidateHost(host) is { } hostError)
            throw new ArgumentException(hostError, nameof(host));
    }

    private static string Account(string userName, string host) => $"{Literal(userName)}@{Literal(host)}";

    private static string Literal(string value) => $"'{value.Replace("'", "''")}'";

    // In a database-level GRANT an unescaped underscore matches any character,
    // so `mysq_` would also cover the mysql schema.
    private static string GrantPattern(string database) => Identifier(database.Replace("_", "\\_"));

    private static string Identifier(string value) => $"`{value.Replace("`", "``")}`";
}
