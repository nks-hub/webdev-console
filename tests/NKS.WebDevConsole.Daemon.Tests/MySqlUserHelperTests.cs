namespace NKS.WebDevConsole.Daemon.Tests;

public sealed class MySqlUserHelperTests
{
    [Theory]
    [InlineData("app")]
    [InlineData("shop_user")]
    [InlineData("user-name")]
    public void ValidateUserName_AcceptsSafeNames(string userName)
    {
        Assert.Null(MySqlUserHelper.ValidateUserName(userName));
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad'user")]
    [InlineData("bad\\user")]
    public void ValidateUserName_RejectsUnsafeNames(string userName)
    {
        Assert.NotNull(MySqlUserHelper.ValidateUserName(userName));
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("%")]
    [InlineData("10.254.0.%")]
    public void ValidateHost_AcceptsLocalAndPatternHosts(string host)
    {
        Assert.Null(MySqlUserHelper.ValidateHost(host));
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad'host")]
    [InlineData("bad host")]
    public void ValidateHost_RejectsUnsafeHosts(string host)
    {
        Assert.NotNull(MySqlUserHelper.ValidateHost(host));
    }

    [Fact]
    public void BuildCreateUserSql_CreatesAccountAndFlushes()
    {
        var sql = MySqlUserHelper.BuildCreateUserSql("app", "localhost", "secret123");

        Assert.Contains("CREATE USER 'app'@'localhost' IDENTIFIED BY 'secret123';", sql);
        Assert.Contains("FLUSH PRIVILEGES;", sql);
    }

    [Theory]
    [InlineData("secret123", true)]
    [InlineData("heslo-žluť", false)]
    public void Root_password_must_be_one_the_mysql_tools_can_send(string password, bool allowed)
    {
        var error = MySqlPasswordHelper.ValidateRequestedForRoot(new Dictionary<string, string>(), password);
        Assert.Equal(allowed, error is null);
    }

    [Fact]
    public void BuildAlterPasswordSql_AltersExactAccount()
    {
        var sql = MySqlUserHelper.BuildAlterPasswordSql("app", "127.0.0.1", "secret123");

        Assert.Contains("ALTER USER 'app'@'127.0.0.1' IDENTIFIED BY 'secret123';", sql);
    }

    [Fact]
    public void BuildDropUserSql_DropsExactAccount()
    {
        var sql = MySqlUserHelper.BuildDropUserSql("app", "%");

        Assert.Equal("DROP USER IF EXISTS 'app'@'%';\nFLUSH PRIVILEGES;\n", sql);
    }

    [Theory]
    [InlineData("none", "")]
    [InlineData("read", "GRANT SELECT ON `shop`.* TO 'app'@'localhost';")]
    [InlineData("readWrite", "GRANT SELECT, INSERT, UPDATE, DELETE, CREATE TEMPORARY TABLES ON `shop`.* TO 'app'@'localhost';")]
    [InlineData("admin", "GRANT ALL PRIVILEGES ON `shop`.* TO 'app'@'localhost';")]
    public void BuildGrantDatabaseSql_MapsPrivilegePreset(string preset, string expectedGrant)
    {
        var sql = MySqlUserHelper.BuildGrantDatabaseSql("app", "localhost", "shop", preset);

        if (expectedGrant.Length == 0)
            Assert.DoesNotContain("GRANT", sql);
        else
            Assert.Contains(expectedGrant, sql);
        Assert.EndsWith("FLUSH PRIVILEGES;\n", sql);
    }

    // In GRANT an unescaped "_" matches any character: `mysq_` covers mysql.
    [Theory]
    [InlineData("mysq_", "`mysq\\_`.*")]
    [InlineData("my_app", "`my\\_app`.*")]
    public void Grants_escape_the_underscore_wildcard(string database, string expectedTarget)
    {
        Assert.Contains($"ON {expectedTarget} TO", MySqlUserHelper.BuildGrantDatabaseSql("app", "localhost", database, "readWrite"));
    }

    [Fact]
    public void Setting_privileges_revokes_what_the_account_holds_first()
    {
        var existing = MySqlUserHelper.ParseDatabaseGrants("my_app\tY\r\nmy\\_app\tN\n");
        Assert.Equal([new("my_app", true), new("my\\_app", false)], existing);

        var lines = MySqlUserHelper.BuildSetDatabasePrivilegesSql("app", "localhost", "my_app", "read", existing)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(
        [
            "REVOKE ALL PRIVILEGES ON `my_app`.* FROM 'app'@'localhost';",
            "REVOKE GRANT OPTION ON `my_app`.* FROM 'app'@'localhost';",
            "REVOKE ALL PRIVILEGES ON `my\\_app`.* FROM 'app'@'localhost';",
            "GRANT SELECT ON `my\\_app`.* TO 'app'@'localhost';",
            "FLUSH PRIVILEGES;",
        ], lines);
    }

    [Fact]
    public void Preset_none_only_revokes()
    {
        var sql = MySqlUserHelper.BuildSetDatabasePrivilegesSql("app", "localhost", "shop", "none", [new("shop", false)]);
        Assert.Contains("REVOKE ALL PRIVILEGES ON `shop`.*", sql);
        Assert.DoesNotContain("GRANT ", sql.Replace("GRANT OPTION", ""));
    }

    [Fact]
    public void BuildGrantDatabaseSql_RejectsUnsafeDatabaseName()
    {
        Assert.Throws<ArgumentException>(() =>
            MySqlUserHelper.BuildGrantDatabaseSql("app", "localhost", "bad`name", "read"));
    }

    // H2: the grant tables and server schemas are never a grant target.
    [Theory]
    [InlineData("mysql")]
    [InlineData("MySQL")]
    [InlineData("sys")]
    [InlineData("information_schema")]
    [InlineData("PERFORMANCE_SCHEMA")]
    [InlineData("--user=root")]
    [InlineData("a`b")]
    [InlineData("shop\n")]
    public void System_schemas_are_refused_as_a_grant_target(string database)
    {
        Assert.NotNull(MySqlUserHelper.ValidateDatabaseName(database));
        Assert.Throws<ArgumentException>(() => MySqlUserHelper.BuildGrantDatabaseSql("app", "localhost", database, "read"));
    }

    [Theory]
    [InlineData("shop")]
    [InlineData("mysql_app")]
    [InlineData("sysdb")]
    [InlineData("my-shop$1")]
    public void Ordinary_databases_stay_valid_grant_targets(string database)
    {
        Assert.Null(MySqlUserHelper.ValidateDatabaseName(database));
    }

    [Theory]
    [InlineData("localhost", null, false)]
    [InlineData("localhost", "read", false)]
    [InlineData("127.0.0.1", "readWrite", false)]
    [InlineData("::1", "none", false)]
    [InlineData("LOCALHOST", "read", false)]
    [InlineData("localhost", "admin", true)]
    [InlineData("%", null, true)]
    [InlineData("%", "read", true)]
    [InlineData("10.0.0.%", "readWrite", true)]
    [InlineData("local_ost", "read", true)]
    [InlineData("db.example.com", "read", true)]
    public void Admin_preset_or_a_non_local_host_is_elevated(string host, string? preset, bool elevated)
    {
        Assert.Equal(elevated, MySqlUserHelper.IsElevatedAccount(host, preset));
    }
}
