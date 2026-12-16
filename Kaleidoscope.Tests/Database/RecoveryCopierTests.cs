using Microsoft.Data.Sqlite;
using Kaleidoscope.Services.Database;
using Xunit;

namespace Kaleidoscope.Tests.Database;

/// <summary>
/// Repair used to copy each table in one pass and one transaction, so the first unreadable page discarded every
/// row of that table, including those already copied. These damage a real file and check what survives.
/// </summary>
public sealed class RecoveryCopierTests : IDisposable
{
    private const int PageSize = 4096;
    private const int Rows = 20_000;

    private readonly TempDbDir _tmp = new();

    public void Dispose() => _tmp.Dispose();

    private string CreateSource()
    {
        var path = _tmp.File("source.sqlite");
        using (var conn = TempDbDir.Open(path, wal: false))
        {
            TempDbDir.Exec(conn, $"PRAGMA page_size = {PageSize}");
            TempDbDir.Exec(conn, @"CREATE TABLE history (id INTEGER PRIMARY KEY AUTOINCREMENT, owner INTEGER NOT NULL, note TEXT NOT NULL);
                                   CREATE INDEX idx_history_owner ON history(owner);
                                   CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT) WITHOUT ROWID;
                                   CREATE TABLE plain (name TEXT, amount REAL, payload BLOB);");
            using var tx = conn.BeginTransaction();
            for (var i = 1; i <= Rows; i++)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO history (owner, note) VALUES ($o, $n)";
                cmd.Parameters.AddWithValue("$o", i % 7);
                cmd.Parameters.AddWithValue("$n", new string((char)('a' + i % 26), 150));
                cmd.ExecuteNonQuery();
            }
            for (var i = 0; i < 50; i++)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO settings VALUES ($k, $v); INSERT INTO plain VALUES ($k, $a, $b);";
                cmd.Parameters.AddWithValue("$k", $"k{i}");
                cmd.Parameters.AddWithValue("$v", $"v{i}");
                cmd.Parameters.AddWithValue("$a", i * 1.5);
                cmd.Parameters.AddWithValue("$b", new byte[] { (byte)i, 1, 2 });
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        return path;
    }

    /// <summary>Overwrites the header of one table-leaf page about halfway through the file, so reading it fails.</summary>
    private static long DamageLeafPageInTheMiddle(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var pages = bytes.Length / PageSize;
        for (var page = pages / 2; page < pages; page++)
        {
            var offset = (long)page * PageSize;
            if (bytes[offset] != 0x0D) continue;   // 0x0D = table b-tree leaf page
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Write);
            fs.Seek(offset, SeekOrigin.Begin);
            fs.Write(Enumerable.Repeat((byte)0xFF, 12).ToArray());
            return page + 1;
        }
        throw new InvalidOperationException("no leaf page found to damage");
    }

    [Fact]
    public void Copy_UndamagedDatabase_CopiesEverything()
    {
        var source = CreateSource();
        var dest = _tmp.File("recovered.sqlite");

        var report = RecoveryCopier.Copy(source, dest);

        Assert.Equal(report.Tables.Count, report.TablesRecovered);
        using var conn = TempDbDir.Open(dest, wal: false);
        Assert.Equal(Rows, TempDbDir.Scalar(conn, "SELECT COUNT(*) FROM history"));
        Assert.Equal(50, TempDbDir.Scalar(conn, "SELECT COUNT(*) FROM settings"));
        Assert.Equal(50, TempDbDir.Scalar(conn, "SELECT COUNT(*) FROM plain WHERE typeof(amount) = 'real' AND typeof(payload) = 'blob'"));
        Assert.Equal(Rows, TempDbDir.Scalar(conn, "SELECT MAX(id) FROM history"));
        Assert.Equal(1, TempDbDir.Scalar(conn, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'idx_history_owner'"));
        Assert.Equal("ok", QuickCheck(conn));
    }

    [Fact]
    public void Copy_DamagedPage_KeepsRowsBeforeAndAfterIt()
    {
        var source = CreateSource();
        DamageLeafPageInTheMiddle(source);
        var dest = _tmp.File("recovered.sqlite");

        var report = RecoveryCopier.Copy(source, dest);

        var history = report.Tables.Single(t => t.Table == "history");
        Assert.True(history.DamagedRanges >= 1);
        Assert.Null(history.Error);

        using var conn = TempDbDir.Open(dest, wal: false);
        var copied = TempDbDir.Scalar(conn, "SELECT COUNT(*) FROM history");
        Assert.Equal(history.RowsCopied, copied);
        Assert.True(copied < Rows);
        Assert.True(copied > Rows * 0.95, $"only {copied} of {Rows} rows recovered");

        // The first rows (copied before the damage) and the last rows (after it) both survive.
        Assert.Equal(100, TempDbDir.Scalar(conn, "SELECT COUNT(*) FROM history WHERE id <= 100"));
        Assert.Equal(100, TempDbDir.Scalar(conn, $"SELECT COUNT(*) FROM history WHERE id > {Rows - 100}"));

        // Other tables are untouched by one table's damage.
        Assert.Equal(50, TempDbDir.Scalar(conn, "SELECT COUNT(*) FROM settings"));
        Assert.Equal(50, TempDbDir.Scalar(conn, "SELECT COUNT(*) FROM plain"));
        Assert.Equal("ok", QuickCheck(conn));
    }

    [Fact]
    public void Copy_LeavesNoWalBehind()
    {
        var source = CreateSource();
        var dest = _tmp.File("recovered.sqlite");

        RecoveryCopier.Copy(source, dest);

        Assert.True(!File.Exists(dest + "-wal") || new FileInfo(dest + "-wal").Length == 0);
    }

    private static string QuickCheck(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA quick_check";
        return (string)cmd.ExecuteScalar()!;
    }
}
