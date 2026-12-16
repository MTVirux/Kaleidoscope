// Kaleidoscope.Tests/RawSqlClassifierTests.cs
using Kaleidoscope.Services.Database;
using Xunit;

namespace Kaleidoscope.Tests;

/// <summary>
/// The SQL console runs a query on a plain click only when <see cref="RawSqlClassifier"/> says it
/// cannot change data; anything else needs Ctrl+Click. A false "read-only" would let a stray click
/// delete data, so these cover the ways a write can hide.
/// </summary>
public sealed class RawSqlClassifierTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-- just a comment")]
    [InlineData("SELECT * FROM sqlite_master WHERE type='table' ORDER BY name;")]
    [InlineData("  select 1")]
    [InlineData("SELECT 1; SELECT 2;")]
    [InlineData("SELECT 'DELETE FROM sale_records' AS s;")]
    [InlineData("SELECT \"delete\", [update], `drop` FROM t")]
    [InlineData("SELECT 1 -- DELETE FROM t")]
    [InlineData("/* DROP TABLE t; */ SELECT 1;")]
    [InlineData("SELECT replace(name, 'a', 'b') FROM t;")]
    [InlineData("SELECT 'it''s; DELETE FROM t' FROM t")]
    [InlineData("WITH x AS (SELECT 1) SELECT * FROM x;")]
    [InlineData("WITH x AS (SELECT 'a' AS v) SELECT replace(v, 'a', 'b') FROM x;")]
    [InlineData("VALUES (1), (2)")]
    [InlineData("EXPLAIN QUERY PLAN SELECT * FROM t")]
    [InlineData("PRAGMA user_version")]
    [InlineData("PRAGMA table_info(resources);")]
    [InlineData("PRAGMA main.table_info(resources)")]
    [InlineData("SELECT page_count * page_size as size_bytes FROM pragma_page_count(), pragma_page_size();")]
    public void ReadOnlyQueries_DoNotChangeData(string sql)
    {
        Assert.False(RawSqlClassifier.MayChangeData(sql));
    }

    [Theory]
    [InlineData("DELETE FROM sale_records")]
    [InlineData("delete from sale_records where id = 1")]
    [InlineData("UPDATE t SET a = 1")]
    [InlineData("INSERT INTO t VALUES (1)")]
    [InlineData("INSERT OR REPLACE INTO t VALUES (1)")]
    [InlineData("REPLACE INTO t VALUES (1)")]
    [InlineData("DROP TABLE t")]
    [InlineData("CREATE TABLE t (a)")]
    [InlineData("ALTER TABLE t ADD COLUMN b")]
    [InlineData("VACUUM")]
    [InlineData("ATTACH 'x.db' AS x")]
    [InlineData("BEGIN; DELETE FROM t; COMMIT;")]
    [InlineData("SELECT 1; DELETE FROM t")]
    [InlineData("SELECT 'a;b'; UPDATE t SET a = 1")]
    [InlineData("/* tidy up */ DELETE FROM t")]
    [InlineData("-- tidy up\nDELETE FROM t")]
    [InlineData("WITH old AS (SELECT id FROM t) DELETE FROM t WHERE id IN old")]
    [InlineData("WITH x AS (SELECT 1) INSERT INTO t SELECT * FROM x")]
    [InlineData("WITH x AS (SELECT 1) REPLACE INTO t SELECT * FROM x")]
    [InlineData("PRAGMA user_version = 3")]
    [InlineData("PRAGMA journal_mode=DELETE")]
    [InlineData("PRAGMA foreign_keys(0)")]
    [InlineData("PRAGMA wal_checkpoint(TRUNCATE)")]
    [InlineData("PRAGMA optimize")]
    [InlineData("'not sql'")]
    public void WritingOrUnrecognisedQueries_MayChangeData(string sql)
    {
        Assert.True(RawSqlClassifier.MayChangeData(sql));
    }
}
