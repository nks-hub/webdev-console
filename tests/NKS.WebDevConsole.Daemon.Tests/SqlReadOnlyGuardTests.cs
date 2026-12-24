using NKS.WebDevConsole.Daemon.Mcp;

namespace NKS.WebDevConsole.Daemon.Tests;

/// <summary>Same cases as services/mcp-server/src/tools/databases.test.ts.</summary>
public class SqlReadOnlyGuardTests
{
    [Theory]
    [InlineData(@"SELECT * FROM users")]
    [InlineData(@"select 1;")]
    [InlineData(@"SHOW CREATE TABLE users")]
    [InlineData(@"SHOW VARIABLES LIKE ""character_set%""")]
    [InlineData(@"SELECT * FROM logs WHERE msg = 'delete me'")]
    [InlineData(@"SELECT `delete`, `update` FROM t")]
    [InlineData(@"SELECT REPLACE(name, 'a', 'b'), INSERT(name, 1, 2, 'x') FROM t")]
    [InlineData(@"WITH x AS (SELECT 1 AS n) SELECT n FROM x")]
    [InlineData(@"DESCRIBE users")]
    [InlineData(@"EXPLAIN SELECT * FROM users")]
    [InlineData(@"SELECT 'it''s' FROM t")]
    [InlineData(@"SELECT into_count, sleep_ms FROM stats")]
    [InlineData(@"SELECT 1 -- delete
")]
    public void Allows_read_only_statements(string sql) => Assert.True(SqlReadOnlyGuard.IsReadOnly(sql));

    [Theory]
    [InlineData(@"WITH x AS (SELECT 1) DELETE FROM users")]
    [InlineData(@"with x as (select id from t) update t set a = 1")]
    [InlineData(@"WITH x AS (SELECT 1) INSERT INTO t SELECT * FROM x")]
    [InlineData(@"SELECT * FROM users INTO OUTFILE '/tmp/x'")]
    [InlineData(@"SELECT 'x' INTO DUMPFILE '/tmp/x'")]
    [InlineData(@"EXPLAIN ANALYZE DELETE FROM users")]
    [InlineData(@"/* x */ DROP TABLE users")]
    [InlineData(@"SELECT 1; DROP TABLE users")]
    [InlineData(@"UPDATE t SET a = 1")]
    [InlineData(@"WITH x AS (SELECT 1 AS `a\`) DELETE FROM users -- `")]
    [InlineData(@"WITH c AS (SELECT 1--1) DELETE FROM users")]
    [InlineData(@"SELECT 1--1 INTO OUTFILE '/tmp/x'")]
    [InlineData(@"WITH c AS (SELECT 1) /*! DELETE FROM users */")]
    [InlineData(@"SELECT 1 /*M! INTO OUTFILE ""/tmp/x"" */")]
    [InlineData(@"SELECT LOAD_FILE('/etc/hosts')")]
    [InlineData(@"SELECT SLEEP(30)")]
    [InlineData(@"SELECT BENCHMARK(100000000, MD5('x'))")]
    [InlineData(@"SELECT GET_LOCK('wdc', 10)")]
    [InlineData(@"SELECT id INTO @x FROM users LIMIT 1")]
    [InlineData(@"SELECT * FROM users LOCK IN SHARE MODE")]
    [InlineData(@"SELECT NEXTVAL(seq)")]
    [InlineData("SELECT 'x' --\u0001'\n INTO OUTFILE '/tmp/x.php'")]
    [InlineData("SELECT 1 --\u00a0INTO OUTFILE '/tmp/x'")]
    public void Rejects_statements_that_can_write(string sql) => Assert.False(SqlReadOnlyGuard.IsReadOnly(sql));
}
