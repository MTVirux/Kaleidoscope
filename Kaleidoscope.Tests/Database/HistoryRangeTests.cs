using Microsoft.Data.Sqlite;
using Kaleidoscope.Services.Database;
using Xunit;

namespace Kaleidoscope.Tests.Database;

/// <summary>
/// The Storage tab's "delete data in range" passed local picker times straight to a query on UTC ticks, so it
/// deleted a range shifted by the user's UTC offset. These pin the conversion.
/// </summary>
public sealed class HistoryRangeTests
{
    private static readonly TimeZoneInfo PlusFive =
        TimeZoneInfo.CreateCustomTimeZone("Test+05", TimeSpan.FromHours(5), "Test+05", "Test+05");

    private static readonly TimeZoneInfo MinusSeven =
        TimeZoneInfo.CreateCustomTimeZone("Test-07", TimeSpan.FromHours(-7), "Test-07", "Test-07");

    private static long Utc(int hour, int minute = 0, int second = 0) =>
        new DateTime(2026, 12, 10, hour, minute, second, DateTimeKind.Utc).Ticks;

    private static DateTime Picked(int hour, int minute = 0) => new(2026, 12, 10, hour, minute, 0); // Unspecified, like the picker

    [Fact]
    public void PickedLocalTime_IsConvertedToUtc()
    {
        Assert.Equal(Utc(5), HistoryRange.ToUtcTicks(Picked(10), PlusFive));
        Assert.Equal(Utc(17), HistoryRange.ToUtcTicks(Picked(10), MinusSeven));
    }

    [Fact]
    public void UtcValues_PassThrough_AndOpenEndsStayOpen()
    {
        var utc = new DateTime(Utc(10), DateTimeKind.Utc);
        Assert.Equal(utc.Ticks, HistoryRange.ToUtcTicks(utc, PlusFive));
        Assert.Equal(DateTime.MinValue.Ticks, HistoryRange.ToUtcTicks(DateTime.MinValue, PlusFive));
        Assert.Equal(DateTime.MaxValue.Ticks, HistoryRange.ToUtcTicks(DateTime.MaxValue, MinusSeven));

        var (start, end) = HistoryRange.ToUtcBounds(DateTime.MinValue, DateTime.MaxValue, PlusFive);
        Assert.Equal(DateTime.MinValue.Ticks, start);
        Assert.Equal(DateTime.MaxValue.Ticks, end);
    }

    [Fact]
    public void End_CoversItsWholePickedMinute_ButNotTheNextOne()
    {
        var (_, end) = HistoryRange.ToUtcBounds(Picked(9), Picked(10, 30), PlusFive);
        Assert.True(end >= Utc(5, 30, 59));
        Assert.True(end < Utc(5, 31));
    }

    [Fact]
    public void Delete_RemovesExactlyThePickedLocalRange()
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        using (var create = conn.CreateCommand())
        {
            create.CommandText = "CREATE TABLE resource_history (id INTEGER PRIMARY KEY, timestamp INTEGER NOT NULL)";
            create.ExecuteNonQuery();
        }

        // One row every 30 minutes from 00:00 to 23:30 UTC.
        for (var half = 0; half < 48; half++)
        {
            using var insert = conn.CreateCommand();
            insert.CommandText = "INSERT INTO resource_history (timestamp) VALUES ($t)";
            insert.Parameters.AddWithValue("$t", Utc(half / 2, half % 2 * 30));
            insert.ExecuteNonQuery();
        }

        // The user, at UTC+5, picks 10:00 to 11:00 local = 05:00 to 06:00 UTC.
        var (start, end) = HistoryRange.ToUtcBounds(Picked(10), Picked(11), PlusFive);
        using (var delete = conn.CreateCommand())
        {
            delete.CommandText = "DELETE FROM resource_history WHERE timestamp >= $start AND timestamp <= $end";
            delete.Parameters.AddWithValue("$start", start);
            delete.Parameters.AddWithValue("$end", end);
            Assert.Equal(3, delete.ExecuteNonQuery()); // 05:00, 05:30, 06:00 UTC
        }

        using var check = conn.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM resource_history WHERE timestamp IN ($a, $b)";
        check.Parameters.AddWithValue("$a", Utc(10));  // what the old code deleted instead
        check.Parameters.AddWithValue("$b", Utc(10, 30));
        Assert.Equal(2L, (long)check.ExecuteScalar()!);
    }

    [Fact]
    public void StartAfterEnd_GivesEmptyRange()
    {
        var (start, end) = HistoryRange.ToUtcBounds(Picked(12), Picked(11), PlusFive);
        Assert.True(start > end);
    }
}
