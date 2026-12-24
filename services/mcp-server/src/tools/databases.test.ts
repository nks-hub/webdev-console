/**
 * Unit tests for the wdc_query read-only guard.
 *
 * The guard is the only thing keeping wdc_query (readOnlyHint, the one SQL
 * tool left in --readonly mode) from running writes through the daemon's
 * /query endpoint, so every bypass found so far is pinned here.
 */

import { describe, it, expect, vi } from 'vitest'

// databases.ts imports the daemon client; keep the test off the port file.
vi.mock('../daemonClient.js', () => ({ daemonClient: {} }))

import { isReadOnlySql } from './databases.js'

describe('isReadOnlySql', () => {
  it.each([
    'SELECT * FROM users',
    'select 1;',
    'SHOW CREATE TABLE users',
    'SHOW VARIABLES LIKE "character_set%"',
    "SELECT * FROM logs WHERE msg = 'delete me'",
    'SELECT `delete`, `update` FROM t',
    "SELECT REPLACE(name, 'a', 'b'), INSERT(name, 1, 2, 'x') FROM t",
    'WITH x AS (SELECT 1 AS n) SELECT n FROM x',
    'DESCRIBE users',
    'EXPLAIN SELECT * FROM users',
    "SELECT 'it''s' FROM t",
    'SELECT 1 -- delete\n',
    'SELECT into_count, sleep_ms FROM stats',
  ])('allows %s', (sql) => {
    expect(isReadOnlySql(sql)).toBe(true)
  })

  it.each([
    'WITH x AS (SELECT 1) DELETE FROM users',
    'with x as (select id from t) update t set a = 1',
    'WITH x AS (SELECT 1) INSERT INTO t SELECT * FROM x',
    "SELECT * FROM users INTO OUTFILE '/tmp/x'",
    "SELECT 'x' INTO DUMPFILE '/tmp/x'",
    'EXPLAIN ANALYZE DELETE FROM users',
    '/* x */ DROP TABLE users',
    'SELECT 1; DROP TABLE users',
    'UPDATE t SET a = 1',
    'WITH x AS (SELECT 1 AS `a\\`) DELETE FROM users -- `',
    'WITH c AS (SELECT 1--1) DELETE FROM users',
    "SELECT 1--1 INTO OUTFILE '/tmp/x'",
    'WITH c AS (SELECT 1) /*! DELETE FROM users */',
    'SELECT 1 /*M! INTO OUTFILE "/tmp/x" */',
    "SELECT LOAD_FILE('/etc/hosts')",
    "SELECT SLEEP(30)",
    "SELECT BENCHMARK(100000000, MD5('x'))",
    "SELECT GET_LOCK('wdc', 10)",
    "SELECT id INTO @x FROM users LIMIT 1",
    "SELECT * FROM users LOCK IN SHARE MODE",
    "SELECT NEXTVAL(seq)",
    "SELECT 'x' --\u0001'\n INTO OUTFILE '/tmp/x.php'",
    "SELECT 1 --\u00a0INTO OUTFILE '/tmp/x'",
  ])('rejects %s', (sql) => {
    expect(isReadOnlySql(sql)).toBe(false)
  })
})
