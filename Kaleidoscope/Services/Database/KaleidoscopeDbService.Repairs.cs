namespace Kaleidoscope.Services.Database;

/// <summary>
/// Entry points for the one-time data repairs in <see cref="DataRepairs"/>. Each runs in one transaction on the
/// writer connection and throws on failure, so the caller can tell a completed repair from a failed one.
/// Only <see cref="DatabaseMaintenanceService"/> calls these, right after a verified backup.
/// </summary>
public sealed partial class KaleidoscopeDbService
{
    /// <summary>Restores currency counters that overwrote each other on a shared slot. See <see cref="DataRepairs.RestoreCounterSlots"/>.</summary>
    public CounterRepairResult RestoreCounterSlotsFromHistory()
        => ExecuteWriteThrowing(conn => RunInTransaction(tx => DataRepairs.RestoreCounterSlots(conn, tx)));

    /// <summary>Rewrites item ids still carrying the game's HQ/collectable offset. See <see cref="DataRepairs.CorrectOffsetItemIds"/>.</summary>
    public (List<(Kaleidoscope.Models.Resources.ResourceKey OldKey, Kaleidoscope.Models.Resources.Resource Corrected)> Resources, int HistoryRows) CorrectOffsetItemIds()
        => ExecuteWriteThrowing(conn => RunInTransaction(tx => DataRepairs.CorrectOffsetItemIds(conn, tx)));

    /// <summary>
    /// Deletes the duplicate currency history rows the currency tracker wrote next to the resource writer's own
    /// rows (see <see cref="DataRepairs.FindDuplicateSamples"/>). Plans on a dedicated read-only connection, then
    /// deletes in batches of 5,000, each its own short write transaction. Returns rows deleted per series.
    /// </summary>
    public IReadOnlyDictionary<string, int> RemoveDuplicateCurrencySamples(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_dbPath))
            throw new InvalidOperationException("No database path configured");

        Dictionary<(int Container, uint ItemId), List<long>> found;
        using (var reader = DatabaseBackup.OpenReadOnly(_dbPath))
            found = DataRepairs.FindDuplicateSamples(reader, Resources.ResourceCatalog.WriterRecordedSampleSeries);

        var removed = new Dictionary<string, int>();
        foreach (var ((container, itemId), ids) in found)
        {
            var deleted = 0;
            for (var i = 0; i < ids.Count; i += HistoryThinning.DeleteBatchSize)
            {
                ct.ThrowIfCancellationRequested();
                var batch = ids.GetRange(i, Math.Min(HistoryThinning.DeleteBatchSize, ids.Count - i));
                deleted += ExecuteWriteThrowing(conn => RunInTransaction(tx => DataRepairs.DeleteHistoryRows(conn, tx, batch)));
                Thread.Sleep(5);
            }
            var name = Resources.ResourceCatalog.GetLegacyVariableName(itemId, (Kaleidoscope.Models.Resources.Container)container)
                       ?? $"item {itemId} in container {container}";
            removed[name] = deleted;
        }
        return removed;
    }

    /// <summary>
    /// Thins price history by age (see <see cref="HistoryThinning"/>). Reads on a dedicated read-only connection;
    /// deletes in batches of <see cref="HistoryThinning.DeleteBatchSize"/>, each its own short write transaction, so
    /// other writers get in between. Throws on failure; batches already committed stay committed and the next run
    /// carries on from there.
    /// </summary>
    public IReadOnlyList<ThinningResult> ThinPriceHistory(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_dbPath))
            throw new InvalidOperationException("No database path configured");

        using var reader = DatabaseBackup.OpenReadOnly(_dbPath);
        var batches = 0;
        var results = new List<ThinningResult>();
        foreach (var target in HistoryThinning.PriceHistoryTargets)
        {
            results.Add(HistoryThinning.Thin(reader, target, (t, ids) =>
            {
                ExecuteWriteThrowing(conn => RunInTransaction(tx => HistoryThinning.DeleteIds(conn, tx, t, ids)));
                if (++batches % 50 == 0)
                    CheckpointPassive();   // keep the WAL from growing through a long first run
                Thread.Sleep(5);
            }, DateTime.UtcNow, ct));
        }
        return results;
    }
}
