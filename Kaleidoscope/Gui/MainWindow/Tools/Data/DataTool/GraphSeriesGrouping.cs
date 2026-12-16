using Kaleidoscope.Gui.Widgets;

namespace Kaleidoscope.Gui.MainWindow.Tools.Data;

/// <summary>One group of graph points: a character, a world/DC/region, or everything.</summary>
/// <param name="Key">Location name for World/DataCenter/Region, the character id for Character, empty for All.</param>
/// <param name="CharacterId">The character for Character grouping; 0 otherwise.</param>
public readonly record struct GraphPointGroup<TPoint>(string Key, ulong CharacterId, IReadOnlyList<TPoint> Points);

/// <summary>
/// Pure grouping and aggregation behind the Data tool's graph view: how points are split into
/// series per grouping mode, how per-source series are summed with forward-fill, and how player and
/// retainer histories are merged. Kept free of ImGui and services so it can be unit-tested;
/// DataToolGraphView adds names and colors on top.
/// </summary>
public static class GraphSeriesGrouping
{
    /// <summary>Group name for characters whose world isn't known.</summary>
    public const string UnknownGroup = "Unknown";

    /// <summary>
    /// Splits points by grouping mode. Character: one group per character in first-seen order.
    /// All: one group with every point. World/DataCenter/Region: one group per location name from
    /// <paramref name="characterLocations"/> (characters missing from it fall under
    /// <see cref="UnknownGroup"/>), ordered by name.
    /// </summary>
    public static List<GraphPointGroup<TPoint>> Group<TPoint>(
        IReadOnlyList<TPoint> points,
        Func<TPoint, ulong> characterSelector,
        TableGroupingMode groupingMode,
        IReadOnlyDictionary<ulong, string>? characterLocations)
    {
        switch (groupingMode)
        {
            case TableGroupingMode.Character:
                return points
                    .GroupBy(characterSelector)
                    .Select(g => new GraphPointGroup<TPoint>(g.Key.ToString(), g.Key, g.ToList()))
                    .ToList();

            case TableGroupingMode.All:
                return new List<GraphPointGroup<TPoint>> { new(string.Empty, 0, points) };

            default:
                return points
                    .GroupBy(p => characterLocations != null && characterLocations.TryGetValue(characterSelector(p), out var g) ? g : UnknownGroup)
                    .OrderBy(g => g.Key)
                    .Select(g => new GraphPointGroup<TPoint>(g.Key, 0, g.ToList()))
                    .ToList();
        }
    }

    /// <summary>
    /// The location a character falls under for World/DataCenter/Region grouping, given its world
    /// name and lookups for the world's data center and region.
    /// </summary>
    public static string LocationFor(
        TableGroupingMode groupingMode,
        string worldName,
        Func<string, string?> dataCenterOf,
        Func<string, string?> regionOf)
        => groupingMode switch
        {
            TableGroupingMode.World      => worldName,
            TableGroupingMode.DataCenter => dataCenterOf(worldName) ?? "Unknown DC",
            TableGroupingMode.Region     => regionOf(worldName) ?? "Unknown Region",
            _                            => UnknownGroup,
        };

    /// <summary>Normalizes a DateTime to UTC kind without rounding.</summary>
    public static DateTime NormalizeTimestamp(DateTime dt)
        => DateTime.SpecifyKind(dt, DateTimeKind.Utc);

    /// <summary>
    /// Orders points chronologically and projects them to float samples (simple aggregation, no forward-fill).
    /// </summary>
    public static List<(DateTime ts, float value)> ToOrderedSamples(
        IEnumerable<(ulong characterId, DateTime timestamp, long value)> points)
        => points
            .OrderBy(p => p.timestamp)
            .Select(p => (ts: p.timestamp, value: (float)p.value))
            .ToList();

    /// <summary>
    /// Aggregates multiple data sources using forward-fill logic.
    /// At each timestamp, the sum includes the last known value from each source,
    /// ensuring proper aggregation even when sources are sampled at different times.
    /// A source contributes 0 before its first sample.
    /// </summary>
    /// <param name="points">Points tagged with a source identifier (e.g., column index or variable name).</param>
    /// <returns>Aggregated samples with forward-filled sums at each unique timestamp.</returns>
    public static List<(DateTime ts, float value)> AggregateWithForwardFill(
        IEnumerable<(string source, DateTime ts, long value)> points)
    {
        // Group by source, keeping the latest value at each timestamp
        var bySource = points
            .GroupBy(p => p.source)
            .ToDictionary(
                g => g.Key,
                g => g
                    .GroupBy(p => NormalizeTimestamp(p.ts))
                    .ToDictionary(tg => tg.Key, tg => tg.OrderByDescending(p => p.ts).First().value));

        if (bySource.Count == 0)
            return new List<(DateTime ts, float value)>();

        // Collect all unique timestamps across all sources
        var allTimestamps = bySource.Values
            .SelectMany(d => d.Keys)
            .Distinct()
            .OrderBy(t => t)
            .ToList();

        // Forward-fill: track last known value per source
        var lastValues = bySource.Keys.ToDictionary(k => k, _ => 0L);
        var result = new List<(DateTime ts, float value)>(allTimestamps.Count);

        foreach (var ts in allTimestamps)
        {
            foreach (var source in bySource.Keys)
            {
                if (bySource[source].TryGetValue(ts, out var val))
                    lastValues[source] = val;
            }

            var sum = lastValues.Values.Sum();
            result.Add((ts, sum));
        }

        return result;
    }

    /// <summary>
    /// Merges player and retainer data using forward-fill logic.
    /// This ensures that at any timestamp, we combine the latest known player value
    /// with the latest known retainer value, even if they weren't sampled at the same time.
    /// </summary>
    public static List<(ulong characterId, DateTime timestamp, long value)> MergePlayerAndRetainerData(
        IReadOnlyList<(ulong characterId, DateTime timestamp, long value)> playerPoints,
        IReadOnlyList<(ulong characterId, DateTime timestamp, long value)> retainerPoints)
    {
        // Group points by character ID first
        var playerByChar = playerPoints
            .GroupBy(p => p.characterId)
            .ToDictionary(g => g.Key, g => g.OrderBy(p => p.timestamp).ToList());

        var retainerByChar = retainerPoints
            .GroupBy(p => p.characterId)
            .ToDictionary(g => g.Key, g => g.OrderBy(p => p.timestamp).ToList());

        // Get all unique character IDs
        var allCharIds = playerByChar.Keys.Union(retainerByChar.Keys).ToList();

        var mergedPoints = new List<(ulong characterId, DateTime timestamp, long value)>();

        foreach (var charId in allCharIds)
        {
            var playerPts = playerByChar.GetValueOrDefault(charId) ?? new List<(ulong, DateTime, long)>();
            var retPts = retainerByChar.GetValueOrDefault(charId) ?? new List<(ulong, DateTime, long)>();

            // Collect all unique timestamps
            var allTimestamps = playerPts
                .Select(p => p.timestamp)
                .Union(retPts.Select(p => p.timestamp))
                .OrderBy(t => t)
                .Distinct()
                .ToList();

            // Build lookup for player and retainer values by timestamp
            var playerLookup = playerPts
                .GroupBy(p => p.timestamp)
                .ToDictionary(g => g.Key, g => g.Sum(p => p.value));

            var retainerLookup = retPts
                .GroupBy(p => p.timestamp)
                .ToDictionary(g => g.Key, g => g.Sum(p => p.value));

            // Forward-fill: carry forward the last known value for each series
            long lastPlayerValue = 0;
            long lastRetainerValue = 0;

            foreach (var ts in allTimestamps)
            {
                // Update with new value if available, otherwise keep last known
                if (playerLookup.TryGetValue(ts, out var pVal))
                    lastPlayerValue = pVal;
                if (retainerLookup.TryGetValue(ts, out var rVal))
                    lastRetainerValue = rVal;

                mergedPoints.Add((charId, ts, lastPlayerValue + lastRetainerValue));
            }
        }

        return mergedPoints.OrderBy(p => p.timestamp).ToList();
    }

    /// <summary>
    /// Resolves the display name for a per-retainer variable. Handles both the new
    /// format (ItemRetainerX_{retainerId}_{itemId}) and the old combined format (ItemRetainer_{itemId}).
    /// Returns false when the variable name is malformed and should be skipped.
    /// </summary>
    public static bool TryResolveRetainerName(
        string variableName,
        IReadOnlyDictionary<ulong, string> retainerNames,
        out string retainerName)
    {
        retainerName = "Retainers";

        // Old format: ItemRetainer_{itemId} - show as combined "Retainers"
        if (!variableName.StartsWith("ItemRetainerX_", StringComparison.Ordinal))
            return true;

        // New format: ItemRetainerX_{retainerId}_{itemId}, e.g. ItemRetainerX_12345678_1234
        var parts = variableName.Split('_');
        if (parts.Length < 3) return false;
        if (!ulong.TryParse(parts[1], out var retainerId)) return false;

        retainerName = retainerNames.TryGetValue(retainerId, out var name) ? name : $"Retainer {retainerId}";
        return true;
    }
}
