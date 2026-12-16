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
