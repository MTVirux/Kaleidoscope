using System;

namespace Kaleidoscope.Services.Database;

/// <summary>
/// Converts the date range a user picks into the UTC tick bounds that history rows are stored with.
/// Dalamud-free so the test project can compile it.
/// </summary>
/// <remarks>
/// History timestamps are <c>DateTime.UtcNow.Ticks</c>. The Storage tab's date pickers hold local wall-clock time
/// (kind Unspecified). Comparing those ticks directly shifted the selected range by the user's UTC offset, so the
/// "delete between" cleanup removed rows outside the range shown and kept rows inside it.
/// </remarks>
public static class HistoryRange
{
    /// <summary>
    /// UTC ticks for a range bound. UTC values pass through; Local and Unspecified values are read as wall-clock
    /// time in <paramref name="localZone"/> (the machine's zone by default). <see cref="DateTime.MinValue"/> and
    /// <see cref="DateTime.MaxValue"/> stay open-ended.
    /// </summary>
    public static long ToUtcTicks(DateTime value, TimeZoneInfo? localZone = null)
    {
        if (value == DateTime.MinValue || value == DateTime.MaxValue || value.Kind == DateTimeKind.Utc)
            return value.Ticks;

        if (value.Kind == DateTimeKind.Local)
            return value.ToUniversalTime().Ticks;

        var zone = localZone ?? TimeZoneInfo.Local;
        try
        {
            // A wall-clock time skipped by a daylight-saving jump does not exist; use the first time after the gap.
            while (zone.IsInvalidTime(value))
                value = value.AddMinutes(1);
            return TimeZoneInfo.ConvertTimeToUtc(value, zone).Ticks;
        }
        catch (ArgumentException)
        {
            // Within a day of DateTime.MinValue/MaxValue the offset pushes the result out of range.
            return value < new DateTime(2000, 1, 1) ? DateTime.MinValue.Ticks : DateTime.MaxValue.Ticks;
        }
    }

    /// <summary>
    /// Inclusive UTC tick bounds for a range. An end on a whole minute (what the date pickers produce) covers that
    /// whole minute, so "to 12:30" includes a row stored at 12:30:41. A start after the end gives an empty range.
    /// </summary>
    public static (long StartTicks, long EndTicks) ToUtcBounds(DateTime start, DateTime end, TimeZoneInfo? localZone = null)
    {
        var startTicks = ToUtcTicks(start, localZone);
        var endTicks = ToUtcTicks(end, localZone);
        if (end != DateTime.MaxValue && end.Ticks % TimeSpan.TicksPerMinute == 0
            && endTicks <= DateTime.MaxValue.Ticks - TimeSpan.TicksPerMinute)
            endTicks += TimeSpan.TicksPerMinute - 1;
        return (startTicks, endTicks);
    }
}
