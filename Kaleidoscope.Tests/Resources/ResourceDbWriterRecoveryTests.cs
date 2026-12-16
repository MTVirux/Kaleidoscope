using Microsoft.Data.Sqlite;
using Kaleidoscope.Models.Resources;
using Kaleidoscope.Services.Resources;
using Xunit;

namespace Kaleidoscope.Tests.Resources;

/// <summary>
/// The writer used to remove a batch from its queue before writing it (a failed write lost it) and kept the
/// connection it was built with (after a database repair reopened the file, every later write failed).
/// </summary>
public sealed class ResourceDbWriterRecoveryTests
{
    private static SqliteConnection FreshConn()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        Exec(conn, ResourceDbWriterTests.SchemaSql);
        return conn;
    }

    private static void Exec(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static long Scalar(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return (long)cmd.ExecuteScalar()!;
    }

    private static ResourceWrite Write(short slot, long qty, int second = 0) => new()
    {
        Resource = new Resource
        {
            Key = new ResourceKey { OwnerId = 1001, OwnerKind = OwnerKind.Player, Container = Container.Inventory1, ItemId = 5057, Slot = slot },
            Quantity = qty,
            UpdatedAt = new DateTime(2026, 1, 1, 0, 0, second, DateTimeKind.Utc),
        },
        ChangeAmount = qty,
    };

    [Fact]
    public void FailedFlush_KeepsTheBatch_AndWritesItOnceTheConnectionIsBack()
    {
        SqliteConnection? current = null;
        var writer = new ResourceDbWriter(() => current);

        writer.Enqueue(Write(0, 10));
        writer.Enqueue(Write(1, 20));
        Assert.ThrowsAny<Exception>(() => writer.FlushOnce());
        Assert.Equal(2, writer.PendingCount);

        using var conn = FreshConn();
        current = conn;
        writer.FlushOnce();

        Assert.Equal(0, writer.PendingCount);
        Assert.Equal(30L, Scalar(conn, "SELECT SUM(quantity) FROM resources"));
        Assert.Equal(2L, Scalar(conn, "SELECT COUNT(*) FROM resource_history"));
    }

    [Fact]
    public void ReplacedConnection_IsPickedUp_WithoutRecreatingTheWriter()
    {
        using var before = FreshConn();
        using var after = FreshConn();
        var current = before;
        var writer = new ResourceDbWriter(() => current);

        writer.Enqueue(Write(0, 1));
        writer.FlushOnce();

        // A repair closes the old connection and opens a new one on the recovered file.
        before.Close();
        current = after;
        writer.Enqueue(Write(0, 2, second: 1));
        writer.FlushOnce();

        Assert.Equal(2L, Scalar(after, "SELECT quantity FROM resources"));
    }

    [Fact]
    public void RequeuedBatch_StaysAheadOfNewerWrites()
    {
        SqliteConnection? current = null;
        var writer = new ResourceDbWriter(() => current);

        writer.Enqueue(Write(0, 10, second: 0));
        Assert.ThrowsAny<Exception>(() => writer.FlushOnce());
        writer.Enqueue(Write(0, 99, second: 5)); // newer value for the same slot

        using var conn = FreshConn();
        current = conn;
        writer.FlushOnce();

        Assert.Equal(99L, Scalar(conn, "SELECT quantity FROM resources"));
    }

    [Fact]
    public void RepeatedlyFailingRow_IsIsolated_AndTheRestAreWritten()
    {
        using var conn = FreshConn();
        Exec(conn, @"CREATE TRIGGER reject_bad BEFORE INSERT ON resource_history
                     WHEN NEW.quantity = 666 BEGIN SELECT RAISE(ABORT, 'bad row'); END;");
        var writer = new ResourceDbWriter(conn);

        writer.Enqueue(Write(0, 10));
        writer.Enqueue(Write(1, 666));
        writer.Enqueue(Write(2, 30));

        for (var i = 0; i < ResourceDbWriter.IsolateAfterFailures; i++)
            Assert.ThrowsAny<SqliteException>(() => writer.FlushOnce());
        Assert.Equal(3, writer.PendingCount);

        writer.FlushOnce();

        Assert.Equal(0, writer.PendingCount);
        Assert.Equal(1, writer.DroppedCount);
        Assert.Equal(40L, Scalar(conn, "SELECT SUM(quantity) FROM resources"));
        Assert.Equal(2L, Scalar(conn, "SELECT COUNT(*) FROM resource_history"));
    }

    [Fact]
    public void FlushAll_DrainsMoreThanOneBatch()
    {
        using var conn = FreshConn();
        var writer = new ResourceDbWriter(conn);
        var total = ResourceDbWriter.MaxBatchSize * 2 + 7;
        for (var i = 0; i < total; i++)
            writer.Enqueue(Write((short)(i % 30000), 1, second: i % 60));

        Assert.Equal(0, writer.FlushAll(TimeSpan.FromSeconds(30)));
        Assert.Equal((long)total, Scalar(conn, "SELECT COUNT(*) FROM resource_history"));
    }

    [Fact]
    public void FlushAll_ReportsWhatCouldNotBeWritten()
    {
        var writer = new ResourceDbWriter(() => null);
        writer.Enqueue(Write(0, 1));

        var ex = Assert.Throws<InvalidOperationException>(() => writer.FlushAll(TimeSpan.FromMilliseconds(300)));
        Assert.Contains("1 write(s) still pending", ex.Message);
        Assert.Equal(1, writer.PendingCount);
    }

    [Fact]
    public void Enqueue_PastTheCap_IsCounted()
    {
        var writer = new ResourceDbWriter(() => null);
        for (var i = 0; i < ResourceDbWriter.BackpressureCap + 3; i++)
            writer.Enqueue(Write(0, 1));

        Assert.Equal(ResourceDbWriter.BackpressureCap, writer.PendingCount);
        Assert.Equal(3, writer.DroppedCount);
    }
}
