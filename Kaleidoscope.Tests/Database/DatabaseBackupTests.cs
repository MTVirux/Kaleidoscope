using Microsoft.Data.Sqlite;
using Kaleidoscope.Services.Database;
using Xunit;

namespace Kaleidoscope.Tests.Database;

/// <summary>Shared helpers for tests that need a real database file (WAL, backups, repair).</summary>
internal sealed class TempDbDir : IDisposable
{
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "kaleidoscope-tests-" + Guid.NewGuid().ToString("N"));

    public TempDbDir() => Directory.CreateDirectory(Dir);

    public string File(string name) => Path.Combine(Dir, name);

    public static SqliteConnection Open(string path, bool wal = true)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        conn.Open();
        if (wal) Exec(conn, "PRAGMA journal_mode = WAL");
        return conn;
    }

    public static void Exec(SqliteConnection conn, string sql, params (string, object)[] args)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        cmd.ExecuteNonQuery();
    }

    public static long Scalar(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public void Dispose()
    {
        try { Directory.Delete(Dir, recursive: true); } catch { /* temp cleanup */ }
    }
}

public sealed class DatabaseBackupTests : IDisposable
{
    private readonly TempDbDir _tmp = new();

    public void Dispose() => _tmp.Dispose();

    private string SeedDb(int rows = 5000)
    {
        var path = _tmp.File("live.sqlite");
        using var conn = TempDbDir.Open(path);
        TempDbDir.Exec(conn, "CREATE TABLE history (id INTEGER PRIMARY KEY AUTOINCREMENT, owner INTEGER, qty INTEGER, note TEXT)");
        TempDbDir.Exec(conn, "CREATE INDEX idx_history_owner ON history(owner)");
        TempDbDir.Exec(conn, "CREATE TABLE names (id INTEGER PRIMARY KEY, name TEXT)");
        using (var tx = conn.BeginTransaction())
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO history (owner, qty, note) VALUES ($o, $q, $n)";
            var o = cmd.Parameters.Add("$o", SqliteType.Integer);
            var q = cmd.Parameters.Add("$q", SqliteType.Integer);
            var n = cmd.Parameters.Add("$n", SqliteType.Text);
            for (var i = 0; i < rows; i++)
            {
                o.Value = i % 7;
                q.Value = i;
                n.Value = new string('x', 100);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        TempDbDir.Exec(conn, "INSERT INTO names (id, name) VALUES (1, 'a'), (2, 'b')");
        return path;
    }

    [Fact]
    public void CreateVerifiedBackup_CopiesAllRows_AsStandaloneFile()
    {
        var live = SeedDb();
        // Keep a connection open with un-checkpointed WAL content, like the running plugin.
        using var writer = TempDbDir.Open(live);
        TempDbDir.Exec(writer, "INSERT INTO names (id, name) VALUES (3, 'in-wal')");

        var dest = _tmp.File("backups/" + BackupCatalog.BuildFileName(DateTime.UtcNow, BackupCatalog.KindManual));
        var result = DatabaseBackup.CreateVerifiedBackup(live, dest);

        Assert.True(result.Success, result.Message);
        Assert.Equal(5000, result.RowCounts["history"]);
        Assert.Equal(3, result.RowCounts["names"]);
        Assert.False(File.Exists(dest + ".partial"));
        Assert.False(File.Exists(dest + "-wal"));

        using var copy = TempDbDir.Open(dest, wal: false);
        Assert.Equal("delete", (string)new SqliteCommand("PRAGMA journal_mode", copy).ExecuteScalar()!);
        Assert.Equal(5000, TempDbDir.Scalar(copy, "SELECT COUNT(*) FROM history"));
        Assert.Equal(1, TempDbDir.Scalar(copy, "SELECT COUNT(*) FROM names WHERE name = 'in-wal'"));
    }

    [Fact]
    public void CreateVerifiedBackup_IsConsistentWhileAnotherConnectionWrites()
    {
        var live = SeedDb();
        using var stop = new CancellationTokenSource();
        var writes = 0;
        var writerTask = Task.Run(() =>
        {
            using var writer = TempDbDir.Open(live);
            TempDbDir.Exec(writer, "PRAGMA busy_timeout = 5000");
            while (!stop.IsCancellationRequested)
            {
                TempDbDir.Exec(writer, "INSERT INTO history (owner, qty, note) VALUES (1, 1, 'concurrent')");
                Interlocked.Increment(ref writes);
            }
        });

        try
        {
            SpinWait.SpinUntil(() => Volatile.Read(ref writes) > 50, TimeSpan.FromSeconds(10));
            var dest = _tmp.File("backups/" + BackupCatalog.BuildFileName(DateTime.UtcNow, BackupCatalog.KindDaily));
            var result = DatabaseBackup.CreateVerifiedBackup(live, dest);

            Assert.True(result.Success, result.Message);
            // The copy holds exactly the snapshot its counts were taken from.
            using var copy = TempDbDir.Open(dest, wal: false);
            Assert.Equal(result.RowCounts["history"], TempDbDir.Scalar(copy, "SELECT COUNT(*) FROM history"));
            Assert.Empty(DatabaseBackup.QuickCheck(copy));
        }
        finally
        {
            stop.Cancel();
            writerTask.Wait(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public void CreateVerifiedBackup_RefusesExistingTarget()
    {
        var live = SeedDb(10);
        var dest = _tmp.File("existing.sqlite");
        File.WriteAllText(dest, "keep me");

        var result = DatabaseBackup.CreateVerifiedBackup(live, dest);

        Assert.False(result.Success);
        Assert.Equal("keep me", File.ReadAllText(dest));
    }

    [Fact]
    public void CreateVerifiedBackup_Cancelled_LeavesNoFiles()
    {
        var live = SeedDb(10);
        var dest = _tmp.File("cancelled.sqlite");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = DatabaseBackup.CreateVerifiedBackup(live, dest, cts.Token);

        Assert.False(result.Success);
        Assert.False(File.Exists(dest));
        Assert.False(File.Exists(dest + ".partial"));
    }

    [Fact]
    public void Verify_RejectsMissingRows()
    {
        var live = SeedDb(100);
        var dest = _tmp.File("b.sqlite");
        var result = DatabaseBackup.CreateVerifiedBackup(live, dest);
        Assert.True(result.Success, result.Message);

        using (var copy = TempDbDir.Open(dest, wal: false))
            TempDbDir.Exec(copy, "DELETE FROM history WHERE id = 1");

        var verify = DatabaseBackup.Verify(dest, result.RowCounts);
        Assert.False(verify.Ok);
        Assert.Contains("history", verify.Message);
    }

    [Fact]
    public void Verify_RejectsDamagedPages()
    {
        var live = SeedDb(5000);
        var dest = _tmp.File("damaged.sqlite");
        var result = DatabaseBackup.CreateVerifiedBackup(live, dest);
        Assert.True(result.Success, result.Message);

        // Overwrite a run of b-tree pages in the middle of the file with garbage.
        using (var fs = new FileStream(dest, FileMode.Open, FileAccess.Write))
        {
            fs.Seek(4096 * 3, SeekOrigin.Begin);
            var junk = Enumerable.Repeat((byte)0xA5, 4096 * 8).ToArray();
            fs.Write(junk, 0, junk.Length);
        }

        var verify = DatabaseBackup.Verify(dest, result.RowCounts);
        Assert.False(verify.Ok);
    }

    [Fact]
    public void BackupFileName_RoundTrips()
    {
        var taken = new DateTime(2026, 12, 16, 10, 30, 5, DateTimeKind.Utc);
        var name = BackupCatalog.BuildFileName(taken, BackupCatalog.KindPreMaintenance);

        Assert.Equal("kaleidoscope-20261216T103005Z-pre-maintenance.sqlite", name);
        Assert.True(BackupCatalog.TryParse(name, out var parsed, out var kind));
        Assert.Equal(taken, parsed);
        Assert.Equal(BackupCatalog.KindPreMaintenance, kind);
        Assert.False(BackupCatalog.TryParse(name + ".partial", out _, out _));
        Assert.False(BackupCatalog.TryParse("kaleidoscope.sqlite", out _, out _));
    }

    [Fact]
    public void Rotation_KeepsSevenDailyAndFourWeekly_AndNeverManual()
    {
        var now = new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
        var backups = new List<BackupFile>();
        for (var d = 0; d < 60; d++)
        {
            var t = now.AddDays(-d);
            backups.Add(new BackupFile($"daily-{d}", t, BackupCatalog.KindDaily, 1));
            // A second backup the same day: only the newest of a day survives.
            backups.Add(new BackupFile($"pre-{d}", t.AddHours(-1), BackupCatalog.KindPreMaintenance, 1));
        }
        backups.Add(new BackupFile("manual-old", now.AddDays(-400), BackupCatalog.KindManual, 1));

        var delete = BackupCatalog.SelectForDeletion(backups).Select(b => b.Path).ToHashSet();
        var kept = backups.Where(b => !delete.Contains(b.Path)).ToList();

        Assert.DoesNotContain("manual-old", delete);
        for (var d = 0; d < 7; d++)
        {
            Assert.Contains($"daily-{d}", kept.Select(b => b.Path));
            Assert.Contains($"pre-{d}", delete);
        }
        var weekly = kept.Where(b => b.Kind != BackupCatalog.KindManual && b.TakenUtc.Date < now.AddDays(-6).Date).ToList();
        Assert.Equal(4, weekly.Count);
        Assert.Equal(4, weekly.Select(b => System.Globalization.ISOWeek.GetWeekOfYear(b.TakenUtc)).Distinct().Count());
        Assert.Equal(7 + 4 + 1, kept.Count);
    }

    [Fact]
    public void Rotation_KeepsNewestEvenWithGaps()
    {
        var now = new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
        var backups = new List<BackupFile>
        {
            new("a", now.AddDays(-30), BackupCatalog.KindDaily, 1),
            new("b", now.AddDays(-90), BackupCatalog.KindDaily, 1),
        };

        Assert.Empty(BackupCatalog.SelectForDeletion(backups));
        Assert.Equal("a", BackupCatalog.NewestAutomatic(backups)!.Path);
    }
}
