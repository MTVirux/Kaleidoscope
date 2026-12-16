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
}
