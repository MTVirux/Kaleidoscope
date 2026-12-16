using Kaleidoscope.Gui.MainWindow.Tools.Data;
using Kaleidoscope.Gui.Widgets;
using Xunit;

namespace Kaleidoscope.Tests.Graph;

public class GraphSeriesGroupingTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private static (ulong characterId, DateTime timestamp, long value) P(ulong charId, int minutes, long value)
        => (charId, T0.AddMinutes(minutes), value);

    private static readonly Dictionary<ulong, string> Worlds = new()
    {
        [1] = "Gilgamesh",
        [2] = "Adamantoise",
        [3] = "Gilgamesh",
    };

    [Fact]
    public void Group_Character_OneGroupPerCharacterInFirstSeenOrder()
    {
        var points = new[] { P(2, 0, 10), P(1, 0, 5), P(2, 1, 11), P(3, 0, 7) };

        var groups = GraphSeriesGrouping.Group(points, p => p.characterId, TableGroupingMode.Character, null);

        Assert.Equal(new ulong[] { 2, 1, 3 }, groups.Select(g => g.CharacterId));
        Assert.Equal(2, groups[0].Points.Count);
        Assert.All(groups[0].Points, p => Assert.Equal(2UL, p.characterId));
    }

    [Fact]
    public void Group_All_OneGroupWithEveryPoint()
    {
        var points = new[] { P(1, 0, 1), P(2, 0, 2), P(3, 0, 3) };

        var group = Assert.Single(GraphSeriesGrouping.Group(points, p => p.characterId, TableGroupingMode.All, Worlds));

        Assert.Equal(3, group.Points.Count);
        Assert.Equal(string.Empty, group.Key);
    }

    [Fact]
    public void Group_World_GroupsByLocationOrderedByName()
    {
        var points = new[] { P(1, 0, 10), P(2, 0, 20), P(3, 0, 30) };

        var groups = GraphSeriesGrouping.Group(points, p => p.characterId, TableGroupingMode.World, Worlds);

        Assert.Equal(new[] { "Adamantoise", "Gilgamesh" }, groups.Select(g => g.Key));
        Assert.Equal(new long[] { 10, 30 }, groups[1].Points.Select(p => p.value));
    }

    [Fact]
    public void Group_LocationMode_CharacterWithoutWorldFallsUnderUnknown()
    {
        var points = new[] { P(1, 0, 10), P(99, 0, 5) };

        var groups = GraphSeriesGrouping.Group(points, p => p.characterId, TableGroupingMode.DataCenter, Worlds);

        Assert.Contains(groups, g => g.Key == GraphSeriesGrouping.UnknownGroup && g.Points.Single().characterId == 99);
        Assert.Contains(groups, g => g.Key == "Gilgamesh");
    }

    [Fact]
    public void Group_LocationModeWithoutAnyLocations_PutsEverythingUnderUnknown()
    {
        var points = new[] { P(1, 0, 10), P(2, 0, 5) };

        var group = Assert.Single(GraphSeriesGrouping.Group(points, p => p.characterId, TableGroupingMode.Region, null));

        Assert.Equal(GraphSeriesGrouping.UnknownGroup, group.Key);
        Assert.Equal(2, group.Points.Count);
    }

    [Fact]
    public void Group_EmptyInput_CharacterAndLocationModesProduceNoGroups()
    {
        var none = Array.Empty<(ulong characterId, DateTime timestamp, long value)>();
        Assert.Empty(GraphSeriesGrouping.Group(none, p => p.characterId, TableGroupingMode.Character, null));
        Assert.Empty(GraphSeriesGrouping.Group(none, p => p.characterId, TableGroupingMode.World, Worlds));
        Assert.Empty(Assert.Single(GraphSeriesGrouping.Group(none, p => p.characterId, TableGroupingMode.All, null)).Points);
    }

    [Theory]
    [InlineData(TableGroupingMode.World, "Gilgamesh")]
    [InlineData(TableGroupingMode.DataCenter, "Aether")]
    [InlineData(TableGroupingMode.Region, "North-America")]
    [InlineData(TableGroupingMode.Character, "Unknown")]
    [InlineData(TableGroupingMode.All, "Unknown")]
    public void LocationFor_ResolvesPerMode(TableGroupingMode mode, string expected)
    {
        var location = GraphSeriesGrouping.LocationFor(mode, "Gilgamesh", _ => "Aether", _ => "North-America");
        Assert.Equal(expected, location);
    }

    [Fact]
    public void LocationFor_UnknownWorld_UsesModeSpecificFallback()
    {
        Assert.Equal("Unknown DC", GraphSeriesGrouping.LocationFor(TableGroupingMode.DataCenter, "Nowhere", _ => null, _ => null));
        Assert.Equal("Unknown Region", GraphSeriesGrouping.LocationFor(TableGroupingMode.Region, "Nowhere", _ => null, _ => null));
    }

    [Fact]
    public void ToOrderedSamples_SortsChronologically()
    {
        var samples = GraphSeriesGrouping.ToOrderedSamples(new[] { P(1, 5, 50), P(1, 1, 10), P(2, 3, 30) });

        Assert.Equal(new[] { 10f, 30f, 50f }, samples.Select(s => s.value));
        Assert.Equal(T0.AddMinutes(1), samples[0].ts);
    }

    [Fact]
    public void AggregateWithForwardFill_CarriesEachSourcesLastValue()
    {
        // Source A: 10 @0, 15 @2. Source B: 100 @1.
        var points = new (string source, DateTime ts, long value)[]
        {
            ("A", T0, 10),
            ("B", T0.AddMinutes(1), 100),
            ("A", T0.AddMinutes(2), 15),
        };

        var result = GraphSeriesGrouping.AggregateWithForwardFill(points);

        Assert.Equal(new[] { T0, T0.AddMinutes(1), T0.AddMinutes(2) }, result.Select(r => r.ts));
        // B contributes 0 before its first sample, then stays at 100.
        Assert.Equal(new[] { 10f, 110f, 115f }, result.Select(r => r.value));
    }

    [Fact]
    public void AggregateWithForwardFill_SameSourceSameTimestamp_KeepsOneValue()
    {
        var points = new (string source, DateTime ts, long value)[]
        {
            ("A", T0, 10),
            ("A", T0, 12),
            ("B", T0, 5),
        };

        var single = Assert.Single(GraphSeriesGrouping.AggregateWithForwardFill(points));

        // One value per (source, timestamp) — never the two A values summed.
        Assert.Contains(single.value, new[] { 15f, 17f });
    }

    [Fact]
    public void AggregateWithForwardFill_UnspecifiedAndUtcKinds_ShareATimestamp()
    {
        var unspecified = DateTime.SpecifyKind(T0, DateTimeKind.Unspecified);
        var points = new (string source, DateTime ts, long value)[]
        {
            ("A", unspecified, 1),
            ("B", T0, 2),
        };

        var single = Assert.Single(GraphSeriesGrouping.AggregateWithForwardFill(points));
        Assert.Equal(3f, single.value);
        Assert.Equal(DateTimeKind.Utc, single.ts.Kind);
    }

    [Fact]
    public void AggregateWithForwardFill_NoPoints_ReturnsEmpty()
        => Assert.Empty(GraphSeriesGrouping.AggregateWithForwardFill(Array.Empty<(string, DateTime, long)>()));

    [Fact]
    public void MergePlayerAndRetainerData_ForwardFillsBothSides()
    {
        var player = new List<(ulong characterId, DateTime timestamp, long value)> { P(1, 0, 10), P(1, 2, 12) };
        var retainers = new List<(ulong characterId, DateTime timestamp, long value)> { P(1, 1, 100) };

        var merged = GraphSeriesGrouping.MergePlayerAndRetainerData(player, retainers);

        Assert.Equal(new long[] { 10, 110, 112 }, merged.Select(p => p.value));
        Assert.All(merged, p => Assert.Equal(1UL, p.characterId));
    }

    [Fact]
    public void MergePlayerAndRetainerData_KeepsCharactersSeparate()
    {
        var player = new List<(ulong characterId, DateTime timestamp, long value)> { P(1, 0, 10), P(2, 0, 20) };
        var retainers = new List<(ulong characterId, DateTime timestamp, long value)> { P(2, 1, 5) };

        var merged = GraphSeriesGrouping.MergePlayerAndRetainerData(player, retainers);

        Assert.Equal(new long[] { 10 }, merged.Where(p => p.characterId == 1).Select(p => p.value));
        Assert.Equal(new long[] { 20, 25 }, merged.Where(p => p.characterId == 2).Select(p => p.value));
    }

    [Fact]
    public void MergePlayerAndRetainerData_RetainerOnlyCharacter_IsKept()
    {
        var merged = GraphSeriesGrouping.MergePlayerAndRetainerData(
            new List<(ulong characterId, DateTime timestamp, long value)>(),
            new List<(ulong characterId, DateTime timestamp, long value)> { P(5, 0, 42) });

        var only = Assert.Single(merged);
        Assert.Equal(5UL, only.characterId);
        Assert.Equal(42, only.value);
    }

    [Fact]
    public void MergePlayerAndRetainerData_ResultIsChronological()
    {
        var player = new List<(ulong characterId, DateTime timestamp, long value)> { P(2, 5, 1), P(1, 0, 1) };
        var retainers = new List<(ulong characterId, DateTime timestamp, long value)> { P(1, 3, 1) };

        var merged = GraphSeriesGrouping.MergePlayerAndRetainerData(player, retainers);

        Assert.Equal(merged.OrderBy(p => p.timestamp).Select(p => p.timestamp), merged.Select(p => p.timestamp));
    }

    [Fact]
    public void TryResolveRetainerName_LegacyCombinedSeries_IsRetainers()
    {
        Assert.True(GraphSeriesGrouping.TryResolveRetainerName("ItemRetainer_5057", new Dictionary<ulong, string>(), out var name));
        Assert.Equal("Retainers", name);
    }

    [Fact]
    public void TryResolveRetainerName_PerRetainerSeries_UsesKnownNameOrFallback()
    {
        var names = new Dictionary<ulong, string> { [123] = "Bob" };

        Assert.True(GraphSeriesGrouping.TryResolveRetainerName("ItemRetainerX_123_5057", names, out var known));
        Assert.Equal("Bob", known);

        Assert.True(GraphSeriesGrouping.TryResolveRetainerName("ItemRetainerX_456_5057", names, out var unknown));
        Assert.Equal("Retainer 456", unknown);
    }

    [Theory]
    [InlineData("ItemRetainerX_")]
    [InlineData("ItemRetainerX_123")]
    [InlineData("ItemRetainerX_notanumber_5057")]
    public void TryResolveRetainerName_MalformedPerRetainerSeries_IsSkipped(string variable)
        => Assert.False(GraphSeriesGrouping.TryResolveRetainerName(variable, new Dictionary<ulong, string>(), out _));
}
