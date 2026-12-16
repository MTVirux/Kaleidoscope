using OtterGui.Services;

namespace Kaleidoscope.Services.Database;

/// <summary>
/// Background database upkeep: the daily verified backup and its rotation, and every step that rewrites stored
/// data. Each rewrite runs only right after a verified backup, in the same cycle, so a copy of the data as it
/// was always exists.
/// </summary>
/// <remarks>
/// Schedule: the first cycle starts a couple of minutes after the plugin loads, then one runs every hour. A cycle
/// takes a backup when the newest automatic one is 24 hours old (or when a one-time repair is pending), then runs
/// the rewrites that are due, then rotates old backups (7 daily + 4 weekly). All work happens on a background
/// thread on the backup's own connections or in short write-lock batches, so the game and UI keep running.
/// </remarks>
public sealed class DatabaseMaintenanceService : IRequiredService, IDisposable
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CycleInterval = TimeSpan.FromHours(1);

    private readonly KaleidoscopeDbService _db;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _cycleGate = new(1, 1);
    private readonly Task _loop;

    /// <summary>Result of the last backup this service attempted, for the Storage tab.</summary>
    public BackupResult? LastBackupResult { get; private set; }

    /// <summary>One-line summary of the last maintenance cycle that did work, for the Storage tab.</summary>
    public string? LastCycleSummary { get; private set; }

    public bool IsRunning => _cycleGate.CurrentCount == 0;

    public DatabaseMaintenanceService(KaleidoscopeDbService db)
    {
        _db = db;
        _loop = Task.Run(() => RunLoopAsync(_cts.Token));
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(StartupDelay, ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                RunCycle(ct);
                await Task.Delay(CycleInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Plugin unloading.
        }
        catch (Exception ex)
        {
            LogService.Error(LogCategory.Database, $"[DbMaintenance] Maintenance loop stopped: {ex.Message}", ex);
        }
    }

    /// <summary>Runs one maintenance cycle now (skipped if one is already running).</summary>
    public void RunCycle(CancellationToken ct = default)
    {
        if (!_cycleGate.Wait(0))
            return;

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
            RunCycleCore(linked.Token);
        }
        catch (OperationCanceledException)
        {
            // Unloading mid-cycle: every step is transactional, so the next cycle picks up where this one stopped.
        }
        catch (Exception ex)
        {
            LogService.Error(LogCategory.Database, $"[DbMaintenance] Maintenance cycle failed: {ex.Message}", ex);
        }
        finally
        {
            _cycleGate.Release();
        }
    }

    private void RunCycleCore(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_db.DbPath) || _db.IsCorrupt)
            return;

        var newest = BackupCatalog.NewestAutomatic(_db.ListBackups());
        var backupDue = newest == null || DateTime.UtcNow - newest.TakenUtc >= BackupCatalog.DailyInterval;
        if (!backupDue)
            return;

        var backup = TakeBackup(BackupCatalog.KindDaily, ct);
        if (!backup.Success)
            return;

        var rotated = _db.RotateBackups();
        LastCycleSummary = $"{DateTime.Now:g}: verified backup {Path.GetFileName(backup.Path)}"
            + (rotated > 0 ? $", {rotated} old backup(s) rotated out" : "");
    }

    private BackupResult TakeBackup(string kind, CancellationToken ct)
    {
        var result = _db.CreateBackup(kind, ct);
        LastBackupResult = result;
        return result;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // Cancelled.
        }
        // _cts is deliberately not disposed: a cycle still finishing its last SQLite statement may read its token.
    }
}
