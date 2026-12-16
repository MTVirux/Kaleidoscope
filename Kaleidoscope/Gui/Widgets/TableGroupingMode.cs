namespace Kaleidoscope.Gui.Widgets;

/// <summary>
/// Grouping mode for table rows.
/// </summary>
public enum TableGroupingMode
{
    /// <summary>No grouping - show each character as a separate row.</summary>
    Character = 0,
    /// <summary>Group by world - aggregate all characters on the same world.</summary>
    World = 1,
    /// <summary>Group by data center - aggregate all characters in the same DC.</summary>
    DataCenter = 2,
    /// <summary>Group by region - aggregate all characters in the same region.</summary>
    Region = 3,
    /// <summary>All combined - show a single row with all data aggregated.</summary>
    All = 4
}
