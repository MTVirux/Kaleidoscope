using Kaleidoscope.Models.Resources;
using Kaleidoscope.Services.Resources;
using OtterGui.Services;

namespace Kaleidoscope.Services.Database;

/// <summary>
/// Background database upkeep: the daily verified backup and its rotation, and every step that rewrites stored
/// data. Each rewrite runs only right after a verified backup, in the same cycle, so a copy of the data as it
/// was always exists.
/// </summary>
/// <remarks>
/// Schedule: the first cycle starts a couple of minutes after the plugin loads, then one runs every hour. A cycle
/// takes a backup when the newest automatic one is 24 hours old, or when a rewrite is due (a pending one-time repair,
/// or price-history thinning, which runs once a day); it then runs those rewrites and rotates old backups
/// (7 daily + 4 weekly). An integrity check is due weekly and after an unclean shutdown; the verification of the
/// backup taken in the cycle is that check (quick_check on an exact page copy). All work happens on a background
/// thread on the backup's own connections or in short write-lock batches, so the game and UI keep running.
/// </remarks>
public sealed class DatabaseMaintenanceService : IRequiredService, IDisposable
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CycleInterval = TimeSpan.FromHours(1);

    private readonly KaleidoscopeDbService _db;
    private readonly ResourceStore _store;
    private readonly IReadOnlyList<OneTimeRepair> _repairs;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _cycleGate = new(1, 1);
    private readonly Task _loop;

    /// <summary>Result of the last backup this service attempted, for the Storage tab.</summary>
    public BackupResult? LastBackupResult { get; private set; }

    /// <summary>One-line summary of the last maintenance cycle that did work, for the Storage tab.</summary>
    public string? LastCycleSummary { get; private set; }

    public bool IsRunning => _cycleGate.CurrentCount == 0;

    /// <summary>
    /// A correction of data that earlier versions stored wrongly. Runs once, right after a verified backup; it is
    /// recorded as done in maintenance_state only when it completes, so a failed or interrupted one runs again.
    /// </summary>
    private sealed record OneTimeRepair(string Key, string Name, Func<CancellationToken, string> Run);

    public DatabaseMaintenanceService(KaleidoscopeDbService db, ResourceStore store)
    {
        _db = db;
        _store = store;
        _repairs = new OneTimeRepair[]
        {
            new("counter-slots-v1", "Restore currencies that overwrote each other", _ => RestoreCounterSlots()),
            new("duplicate-currency-rows-v1", "Remove duplicate currency history rows", RemoveDuplicateCurrencyRows),
            new("offset-item-ids-v1", "Correct old HQ and collectable item ids", _ => CorrectOffsetItemIds()),
        };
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

    private static readonly TimeSpan IntegrityInterval = TimeSpan.FromDays(7);
    private bool _integrityCheckedThisSession;

    /// <summary>An integrity check is owed weekly, and once after a session that did not shut down cleanly.</summary>
    private bool IntegrityCheckDue()
    {
        if (_integrityCheckedThisSession)
            return false;
        if (_db.UncleanShutdownDetected)
            return true;
        var last = _db.GetMaintenanceTime(KaleidoscopeDbService.IntegrityLastCheckKey);
        return last == null || DateTime.UtcNow - last.Value >= IntegrityInterval;
    }

    private const string ThinningLastRunKey = "thinning:last-run";
    private const string ThinningSummaryKey = "thinning:summary";
    private static readonly TimeSpan ThinningInterval = TimeSpan.FromHours(24);

    /// <summary>
    /// Runs a cycle now that takes a fresh verified backup and thins price history whether or not either is due
    /// (the Storage tab's "Run Cleanup Now"). Returns the cycle summary, or why nothing ran.
    /// </summary>
    public string RunCleanupNow(CancellationToken ct = default)
    {
        if (!_cycleGate.Wait(0))
            return "Maintenance is already running";
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
            RunCycleCore(linked.Token, force: true);
            return LastCycleSummary ?? "Nothing to do";
        }
        finally
        {
            _cycleGate.Release();
        }
    }

    private void RunCycleCore(CancellationToken ct, bool force = false)
    {
        if (string.IsNullOrEmpty(_db.DbPath))
            return;
        if (_db.IsCorrupt)
        {
            LastCycleSummary = $"{DateTime.Now:g}: skipped, the database failed its integrity check";
            return;
        }

        var pendingRepairs = _repairs.Where(r => _db.GetMaintenanceValue(RepairStateKey(r)) == null).ToList();
        var lastThinning = _db.GetMaintenanceTime(ThinningLastRunKey);
        var thinningDue = force || lastThinning == null || DateTime.UtcNow - lastThinning.Value >= ThinningInterval;

        var newest = BackupCatalog.NewestAutomatic(_db.ListBackups());
        var backupDue = newest == null || DateTime.UtcNow - newest.TakenUtc >= BackupCatalog.DailyInterval;
        var integrityDue = IntegrityCheckDue();
        if (!backupDue && !thinningDue && !integrityDue && pendingRepairs.Count == 0)
            return;

        // Data is rewritten only straight after a backup that was verified in this same cycle. The backup's
        // verification runs quick_check on an exact page copy, so it doubles as the integrity check.
        // Routine daily thinning rides on the daily backup; a one-time repair gets its own labelled backup.
        var backup = TakeBackup(pendingRepairs.Count > 0 ? BackupCatalog.KindPreMaintenance : BackupCatalog.KindDaily, ct);
        if (backup.Success)
        {
            _integrityCheckedThisSession = true;
        }
        else
        {
            if (integrityDue && !backup.IntegrityFailure)
            {
                // No backup (e.g. not enough disk space), but the check is still owed: run it on its own.
                var check = _db.QuickCheck(ct);
                _db.RecordIntegrityCheck(check, "scheduled quick_check");
                if (!check.Inconclusive) _integrityCheckedThisSession = true;
            }
            LastCycleSummary = $"{DateTime.Now:g}: backup failed ({backup.Message}); no cleanup or repair ran";
            return;
        }

        var done = new List<string> { $"verified backup {Path.GetFileName(backup.Path)}" };

        var repairsOk = true;
        foreach (var repair in pendingRepairs)
        {
            ct.ThrowIfCancellationRequested();
            if (!RunRepair(repair, ct, done))
            {
                repairsOk = false;
                break; // Leave later repairs for the next cycle rather than stacking them on a failure.
            }
        }

        if (thinningDue && repairsOk)
            RunThinning(ct, done);

        var rotated = _db.RotateBackups();
        if (rotated > 0)
            done.Add($"{rotated} old backup(s) rotated out");
        LastCycleSummary = $"{DateTime.Now:g}: " + string.Join("; ", done);
    }

    private static string RepairStateKey(OneTimeRepair repair) => "repair:" + repair.Key;

    private bool RunRepair(OneTimeRepair repair, CancellationToken ct, List<string> done)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var summary = repair.Run(ct);
            _db.SetMaintenanceValue(RepairStateKey(repair), $"{DateTime.UtcNow:O} {summary}");
            LogService.Info(LogCategory.Database, $"[DbMaintenance] {repair.Name}: {summary} ({sw.Elapsed.TotalSeconds:N1}s)");
            done.Add($"{repair.Name.ToLowerInvariant()}: {summary}");
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogService.Error(LogCategory.Database, $"[DbMaintenance] {repair.Name} failed, will retry next cycle: {ex.Message}", ex);
            done.Add($"{repair.Name.ToLowerInvariant()} failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Thins price history by age and records when it ran and what it removed.</summary>
    private void RunThinning(CancellationToken ct, List<string> done)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var results = _db.ThinPriceHistory(ct);
            var summary = string.Join(", ", results.Select(r => $"{r.Table}: {r.RowsDeleted:N0} of {r.RowsExamined:N0} older rows removed"));
            _db.SetMaintenanceTime(ThinningLastRunKey, DateTime.UtcNow);
            _db.SetMaintenanceValue(ThinningSummaryKey, $"{DateTime.UtcNow:O} {summary}");
            LogService.Info(LogCategory.Database,
                $"[DbMaintenance] Price history thinned in {sw.Elapsed.TotalSeconds:N1}s (7 days full, hourly to 90 days, daily after): {summary}");
            done.Add("price history thinned: " + summary);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogService.Error(LogCategory.Database, $"[DbMaintenance] Price history thinning failed, will retry next cycle: {ex.Message}", ex);
            done.Add($"price history thinning failed: {ex.Message}");
        }
    }

    /// <summary>Rewrites raw HQ/collectable item ids to base ids and moves the affected stacks in the store.</summary>
    private string CorrectOffsetItemIds()
    {
        var (rows, history) = _db.CorrectOffsetItemIds();
        var applied = 0;
        foreach (var (oldKey, corrected) in rows)
        {
            if (_store.ReplaceKey(oldKey, corrected))
                applied++;
        }

        var hq = rows.Count(r => (r.Corrected.Flags & ResourceFlags.HQ) != 0 && r.OldKey.ItemId >= DataRepairs.HqOffset);
        return $"{rows.Count} item row(s) corrected ({hq} HQ, {rows.Count - hq} collectable; {applied} updated in memory), "
             + $"{history:N0} history row(s) corrected";
    }

    private string RemoveDuplicateCurrencyRows(CancellationToken ct)
    {
        var removed = _db.RemoveDuplicateCurrencySamples(ct);
        var total = removed.Values.Sum();
        if (total == 0)
            return "no duplicate rows found";
        var detail = string.Join(", ", removed.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} {kv.Value:N0}"));
        return $"{total:N0} duplicate row(s) removed ({detail})";
    }

    /// <summary>
    /// Writes every character's gil, MGP, Wolf Marks and Allied Seals back to their own rows from history, and
    /// shows them in the in-memory store unless a newer live value has arrived meanwhile.
    /// </summary>
    private string RestoreCounterSlots()
    {
        var result = _db.RestoreCounterSlotsFromHistory();
        foreach (var row in result.Restored)
        {
            _store.ApplyIfNewer(new Resource
            {
                Key = new ResourceKey
                {
                    OwnerId = row.OwnerId,
                    OwnerKind = OwnerKind.Player,
                    Container = Container.SpecialPlayer,
                    ItemId = row.ItemId,
                    Slot = row.Slot,
                },
                Quantity = row.Quantity,
                UpdatedAt = new DateTime(row.UpdatedAtTicks, DateTimeKind.Utc),
            });
        }

        var owners = result.Restored.Select(r => r.OwnerId).Distinct().Count();
        return $"{result.Restored.Count} currency value(s) restored for {owners} character(s), "
             + $"{result.MisplacedRowsRemoved} row(s) on another currency's slot removed";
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
