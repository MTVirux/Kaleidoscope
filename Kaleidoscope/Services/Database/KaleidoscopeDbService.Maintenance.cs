using Microsoft.Data.Sqlite;
using System.Text;

namespace Kaleidoscope.Services.Database;

public sealed partial class KaleidoscopeDbService
{
    /// <summary>
    /// Result of a database integrity check.
    /// </summary>
    public sealed class IntegrityCheckResult
    {
        public bool IsHealthy { get; init; }
        public List<string> Errors { get; init; } = new();

        /// <summary>
        /// The check could not run to the end for a reason other than damage (file locked, cancelled, no file), so
        /// it says nothing either way. Never treated as corruption.
        /// </summary>
        public bool Inconclusive { get; init; }

        public TimeSpan Elapsed { get; init; }

        public string Summary => IsHealthy ? "ok" : Inconclusive ? "could not complete" : $"{Errors.Count} error(s) found";
    }

    /// <summary>
    /// Runs PRAGMA quick_check on the database to detect corruption.
    /// quick_check is faster than integrity_check — it skips verifying that table content
    /// matches indexes, but still catches most forms of corruption.
    /// </summary>
    /// <remarks>
    /// Runs on its own read-only connection. It takes tens of seconds on a large database; it used to run on the
    /// shared read connection under its lock, which stalled every read in the plugin for the whole check.
    /// </remarks>
    public IntegrityCheckResult QuickCheck(CancellationToken ct = default)
        => RunIntegrityPragma("PRAGMA quick_check", "Quick", ct);

    /// <summary>
    /// Runs PRAGMA integrity_check on the database. This is thorough but can be slow
    /// on large databases as it verifies every page, B-tree, index, and constraint.
    /// Prefer QuickCheck() for periodic checks. Runs on its own read-only connection.
    /// </summary>
    /// <param name="maxErrors">Maximum number of errors to report (default 100).</param>
    public IntegrityCheckResult FullIntegrityCheck(int maxErrors = 100, CancellationToken ct = default)
        => RunIntegrityPragma($"PRAGMA integrity_check({maxErrors})", "Full", ct);

    private IntegrityCheckResult RunIntegrityPragma(string pragma, string label, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_dbPath) || !File.Exists(_dbPath))
            return new IntegrityCheckResult { IsHealthy = false, Inconclusive = true, Errors = { "No database file" } };

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var conn = DatabaseBackup.OpenReadOnly(_dbPath);
            using var interrupt = DatabaseBackup.InterruptOn(conn, ct);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = pragma;
            cmd.CommandTimeout = 0;

            var errors = new List<string>();
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    var result = reader.GetString(0);
                    if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                        errors.Add(result);
                }
            }

            sw.Stop();
            var isHealthy = errors.Count == 0;
            if (isHealthy)
                LogService.Info(LogCategory.Database, $"[KaleidoscopeDb] {label} integrity check passed in {sw.Elapsed.TotalSeconds:N1}s");
            else
            {
                LogService.Error(LogCategory.Database, $"[KaleidoscopeDb] {label} integrity check FAILED with {errors.Count} error(s) in {sw.Elapsed.TotalSeconds:N1}s");
                MarkCorrupt($"{label} integrity check found {errors.Count} error(s)");
            }

            return new IntegrityCheckResult { IsHealthy = isHealthy, Errors = errors, Elapsed = sw.Elapsed };
        }
        catch (Exception ex) when (ct.IsCancellationRequested)
        {
            return new IntegrityCheckResult { IsHealthy = false, Inconclusive = true, Errors = { $"Cancelled: {ex.Message}" }, Elapsed = sw.Elapsed };
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26) // SQLITE_CORRUPT, SQLITE_NOTADB
        {
            LogService.Error(LogCategory.Database, $"[KaleidoscopeDb] {label} integrity check hit damage: {ex.Message}", ex);
            MarkCorrupt($"{label} integrity check hit damage: {ex.Message}");
            return new IntegrityCheckResult { IsHealthy = false, Errors = { ex.Message }, Elapsed = sw.Elapsed };
        }
        catch (Exception ex)
        {
            LogService.Warning(LogCategory.Database, $"[KaleidoscopeDb] {label} integrity check could not run: {ex.Message}");
            return new IntegrityCheckResult { IsHealthy = false, Inconclusive = true, Errors = { $"Exception: {ex.Message}" }, Elapsed = sw.Elapsed };
        }
    }

    /// <summary>Records the outcome of an integrity check and flags the database as corrupt when it found damage.</summary>
    public void RecordIntegrityCheck(IntegrityCheckResult result, string how)
    {
        if (result.Inconclusive)
            return;
        SetMaintenanceTime(IntegrityLastCheckKey, DateTime.UtcNow);
        SetMaintenanceValue(IntegritySummaryKey, $"{DateTime.UtcNow:O} {how}: {result.Summary}");
        if (!result.IsHealthy)
            MarkCorrupt($"{how} found {result.Errors.Count} error(s)");
    }

    public const string IntegrityLastCheckKey = "integrity:last-check";
    public const string IntegritySummaryKey = "integrity:summary";

    /// <summary>
    /// Creates a manual backup: a consistent copy made with SQLite's online backup API and verified
    /// (quick_check plus per-table row counts) before it is kept. Manual backups are never rotated.
    /// </summary>
    /// <param name="backupPath">Destination path. If null, a timestamped file in <see cref="BackupDirectory"/>.</param>
    /// <returns>A tuple of (success, backupPath, sizeBytes).</returns>
    public (bool Success, string? Path, long SizeBytes) BackupDatabase(string? backupPath = null)
    {
        var result = CreateBackup(BackupCatalog.KindManual, default, backupPath);
        return (result.Success, result.Path, result.SizeBytes);
    }

    /// <summary>
    /// Attempts to recover a corrupt database by dumping salvageable data into a new database file.
    /// Uses ".recover" command semantics: opens a new DB, copies all readable rows from the old DB.
    /// The old database is renamed to ".corrupt.bak" and the recovered database takes its place.
    /// Both connections are closed and reopened against the recovered database.
    /// </summary>
    /// <returns>A tuple of (success, message) describing the outcome.</returns>
    public (bool Success, string Message) RepairDatabase()
    {
        if (string.IsNullOrEmpty(_dbPath))
            return (false, "No database path configured");

        if (!File.Exists(_dbPath))
            return (false, "Database file does not exist");

        var corruptBackupPath = $"{_dbPath}.{DateTime.Now:yyyyMMdd_HHmmss}.corrupt.bak";
        var recoveredPath = _dbPath + ".recovery";

        // A running backup holds the file open; moving it underneath would fail (or worse, on some systems succeed).
        if (!_backupGate.Wait(TimeSpan.FromMinutes(10)))
            return (false, "A backup is still running; try the repair again once it finishes");

        try
        {
            // 1. Stop connections + timer and clear pools so the file is unlocked for moves.
            CloseConnectionsForRepair();

            // 2. Dump salvageable rows into a fresh recovery database.
            var (tablesRecovered, tablesFailed, details) = CopyRecoveredDatabase(_dbPath, recoveredPath);

            // 3. Swap the corrupt file out and the recovered file in.
            SwapRecoveredFiles(recoveredPath, corruptBackupPath);

            // 4. Reopen connections, migrate, and clear the corruption flag.
            ReopenAfterRepair();

            var message = $"Recovery complete: {tablesRecovered} tables recovered, {tablesFailed} failed. Corrupt DB saved to {Path.GetFileName(corruptBackupPath)}\n{details}";
            LogService.Warning(message);
            return (true, message);
        }
        catch (Exception ex)
        {
            LogService.Error(LogCategory.Database, $"[KaleidoscopeDb] Database repair failed: {ex.Message}", ex);

            // Try to reopen the original file if still available
            try
            {
                // Clean up partial recovery file and its WAL/SHM siblings.
                // With Pooling=false on repair connections, handles are already released.
                DeleteFileQuiet(recoveredPath);
                DeleteFileQuiet(recoveredPath + "-wal");
                DeleteFileQuiet(recoveredPath + "-shm");

                // If the original was moved aside, move it back together with its WAL: the WAL holds committed
                // transactions, and reopening the file without it would silently drop them.
                if (!File.Exists(_dbPath) && File.Exists(corruptBackupPath))
                {
                    File.Move(corruptBackupPath, _dbPath);
                    foreach (var suffix in new[] { "-wal", "-shm" })
                    {
                        if (File.Exists(corruptBackupPath + suffix) && !File.Exists(_dbPath + suffix))
                            File.Move(corruptBackupPath + suffix, _dbPath + suffix);
                    }
                }

                _repairing = false;
                EnsureConnection();
            }
            catch (Exception reopenEx)
            {
                LogService.Error(LogCategory.Database, $"[KaleidoscopeDb] Failed to restore connection after repair failure: {reopenEx.Message}", reopenEx);
            }
            finally
            {
                // Ensure _repairing is always cleared so the DB isn't permanently locked out
                _repairing = false;
            }

            return (false, $"Repair failed: {ex.Message}");
        }
        finally
        {
            _backupGate.Release();
        }
    }

    /// <summary>
    /// Stops the checkpoint timer, sets the _repairing guard, and closes + pool-clears both
    /// connections so the database file is fully unlocked for the subsequent File.Move operations.
    /// </summary>
    private void CloseConnectionsForRepair()
    {
        // 1. Stop checkpoint timer
        _checkpointTimer?.Dispose();
        _checkpointTimer = null;

        // 2. Prevent concurrent threads from reopening connections during repair.
        //    Background workers (UniversalisService, CurrencyTrackerService) will
        //    acquire _writeLock and call EnsureConnection the instant we release it.
        //    The _repairing flag makes EnsureConnection/EnsureReadConnection return
        //    immediately, keeping the file unlocked for File.Move operations.
        _repairing = true;

        // 3. Close both connections, THEN clear their pool entries.
        //    Order matters: Close() returns the handle to the pool, then ClearPool()
        //    evicts it. If ClearPool is called first, Close() just puts it back.
        lock (_writeLock)
        {
            lock (_readLock)
            {
                if (_readConnection != null)
                {
                    _readConnection.Close();
                    _readConnection.Dispose();
                    SqliteConnection.ClearPool(_readConnection);
                    _readConnection = null;
                }

                if (_connection != null)
                {
                    _connection.Close();
                    _connection.Dispose();
                    SqliteConnection.ClearPool(_connection);
                    _connection = null;
                }
            }
        }

        // Force GC to finalize any leaked native sqlite3 handles that might
        // keep the file locked even after pool clearing (especially on large DBs).
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    /// <summary>
    /// Copies every readable row of the (corrupt) source database into a fresh recovery database at
    /// <paramref name="destPath"/>. Unreadable rows are skipped; rows read before and after them are kept.
    /// </summary>
    private static (int TablesRecovered, int TablesFailed, string Details) CopyRecoveredDatabase(string sourcePath, string destPath)
    {
        var report = RecoveryCopier.Copy(sourcePath, destPath);
        return (report.TablesRecovered, report.TablesFailed, report.Details);
    }

    /// <summary>
    /// Moves the corrupt database (and any WAL/SHM siblings) aside to the .corrupt.bak name, then
    /// moves the recovered database into the original path. Uses retry loops for transient Windows
    /// file locks that can briefly persist after SQLite handles are released.
    /// </summary>
    private void SwapRecoveredFiles(string recoveredPath, string corruptBackupPath)
    {
        // Swap files: rename corrupt → .corrupt.bak, rename recovery → original.
        MoveFileWithRetry(_dbPath!, corruptBackupPath);

        // Also move WAL/SHM files if they exist
        var walPath = _dbPath + "-wal";
        var shmPath = _dbPath + "-shm";
        if (File.Exists(walPath))
            MoveFileWithRetry(walPath, corruptBackupPath + "-wal");
        if (File.Exists(shmPath))
            MoveFileWithRetry(shmPath, corruptBackupPath + "-shm");

        // Delete leftover recovery WAL/SHM (should be empty after TRUNCATE checkpoint above)
        DeleteFileQuiet(recoveredPath + "-wal");
        DeleteFileQuiet(recoveredPath + "-shm");

        MoveFileWithRetry(recoveredPath, _dbPath!);
    }

    /// <summary>
    /// Clears the _repairing guard, reopens the connections against the recovered database,
    /// runs migrations, and resets the corruption flag.
    /// </summary>
    private void ReopenAfterRepair()
    {
        // Allow connections to be reopened again, then reopen (which also brings the schema up to date).
        _repairing = false;
        _reopeningAfterRepair = true;
        try
        {
            EnsureConnection();
        }
        finally
        {
            _reopeningAfterRepair = false;
        }

        if (_schemaFailure != null)
            throw new InvalidOperationException(_schemaFailure);

        // Reset corruption flag after successful repair
        _isCorrupt = false;
    }

    /// <summary>
    /// Moves a file with retry logic. Windows may briefly hold file handles after
    /// SQLite connections are closed, even with Pooling=false. Retries up to 5 times
    /// with increasing delays (100ms, 200ms, 400ms, 800ms, 1600ms) before giving up.
    /// </summary>
    private static void MoveFileWithRetry(string source, string destination, int maxRetries = 5)
    {
        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            try
            {
                File.Move(source, destination);
                return;
            }
            catch (IOException) when (attempt < maxRetries)
            {
                Thread.Sleep(100 * (1 << attempt)); // 100, 200, 400, 800, 1600ms
            }
        }
    }

    /// <summary>
    /// Deletes a file if it exists, silently ignoring any errors.
    /// </summary>
    private static void DeleteFileQuiet(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* best effort */ }
    }

    private const long AutoVacuumMinFreeBytes = 50L * 1024 * 1024;
    private const double AutoVacuumMinFreeRatio = 0.25;

    /// <summary>
    /// Runs once during EnsureConnection, after migrations and before the read connection and
    /// background writers exist — the only moment with guaranteed exclusive access. Collapses
    /// an inherited oversized WAL, then VACUUMs when the freelist says the file is mostly air.
    /// </summary>
    private void StartupStorageMaintenance()
    {
        if (_connection == null) return;

        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();

            using (var cpCmd = _connection.CreateCommand())
            {
                cpCmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
                cpCmd.ExecuteNonQuery();
            }

            long pageSize, pageCount, freeCount;
            using (var cmd = _connection.CreateCommand())
            {
                cmd.CommandText = "PRAGMA page_size";
                pageSize = Convert.ToInt64(cmd.ExecuteScalar());
                cmd.CommandText = "PRAGMA page_count";
                pageCount = Convert.ToInt64(cmd.ExecuteScalar());
                cmd.CommandText = "PRAGMA freelist_count";
                freeCount = Convert.ToInt64(cmd.ExecuteScalar());
            }

            var freeBytes = freeCount * pageSize;
            var freeRatio = pageCount > 0 ? (double)freeCount / pageCount : 0;

            if (freeBytes > AutoVacuumMinFreeBytes && freeRatio > AutoVacuumMinFreeRatio)
            {
                LogService.Info(LogCategory.Database,
                    $"[KaleidoscopeDb] Auto-VACUUM: {freeBytes / 1048576:N0} MB free ({freeRatio:P0} of file), reclaiming...");
                using var vacCmd = _connection.CreateCommand();
                vacCmd.CommandText = "VACUUM";
                vacCmd.ExecuteNonQuery();
                sw.Stop();
                LogService.Info(LogCategory.Database,
                    $"[KaleidoscopeDb] Auto-VACUUM complete in {sw.ElapsedMilliseconds:N0} ms, file now {new FileInfo(_dbPath!).Length / 1048576:N0} MB");
            }
            else
            {
                LogService.Debug(LogCategory.Database,
                    $"[KaleidoscopeDb] Startup maintenance: {freeBytes / 1048576:N0} MB free ({freeRatio:P0}), no VACUUM needed ({sw.ElapsedMilliseconds} ms)");
            }
        }
        catch (Exception ex)
        {
            LogService.Error(LogCategory.Database, $"[KaleidoscopeDb] Startup storage maintenance failed: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Performs a non-blocking WAL checkpoint using PASSIVE mode.
    /// Does not block readers or writers - only checkpoints pages that are not in use.
    /// Suitable for periodic maintenance during normal operation.
    /// Checkpoint() (TRUNCATE mode) runs at startup/Dispose and when the periodic path
    /// escalates past the WAL size threshold in CheckpointWithTruncateFallback.
    /// </summary>
    /// <returns>True if the checkpoint was executed successfully.</returns>
    public bool CheckpointPassive()
    {
        if (_connection == null || string.IsNullOrEmpty(_dbPath))
            return false;

        try
        {
            lock (_writeLock)
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = "PRAGMA wal_checkpoint(PASSIVE)";
                cmd.ExecuteNonQuery();
            }

            LogService.Debug(LogCategory.Database, "[KaleidoscopeDb] Passive WAL checkpoint complete");
            return true;
        }
        catch (Exception ex)
        {
            LogService.Debug(LogCategory.Database, $"[KaleidoscopeDb] Passive WAL checkpoint failed: {ex.Message}");
            return false;
        }
    }

    private const long WalTruncateThresholdBytes = 64L * 1024 * 1024;

    /// <summary>
    /// Periodic checkpoint: PASSIVE drains WAL pages without excluding readers or closing the
    /// read connection, so concurrent DB callers (including the framework thread) never queue
    /// behind it. The full TRUNCATE dance in <see cref="Checkpoint"/> holds both locks for its
    /// entire duration - reserve it for a WAL that outgrew the passive path; startup handles
    /// the routine shrink.
    /// </summary>
    private void CheckpointWithTruncateFallback()
    {
        CheckpointPassive();

        try
        {
            var walPath = _dbPath + "-wal";
            if (File.Exists(walPath) && new FileInfo(walPath).Length > WalTruncateThresholdBytes)
                Checkpoint();
        }
        catch (IOException)
        {
            // WAL size probe is best-effort; skip escalation this cycle.
        }
    }

    /// <summary>
    /// Performs a WAL checkpoint to merge the WAL file back into the main database.
    /// This temporarily closes the read connection to allow a full checkpoint.
    /// Acquires both locks (write → read) and holds them for the entire operation
    /// to prevent concurrent readers from falling back to _connection during the checkpoint.
    /// </summary>
    /// <returns>A tuple containing (success, bytesReclaimed) where bytesReclaimed is the approximate WAL size before checkpoint.</returns>
    public (bool Success, long BytesReclaimed) Checkpoint()
    {
        if (_connection == null || string.IsNullOrEmpty(_dbPath))
            return (false, 0);

        long walSizeBefore = 0;
        var walPath = _dbPath + "-wal";

        try
        {
            if (File.Exists(walPath))
                walSizeBefore = new FileInfo(walPath).Length;

            // Lock ordering: always acquire _writeLock before _readLock to prevent deadlocks.
            // Hold both locks for the entire duration to prevent concurrent readers from seeing
            // _readConnection == null and falling back to _connection during the checkpoint.
            lock (_writeLock)
            {
                lock (_readLock)
                {
                    _readConnection?.Close();
                    _readConnection?.Dispose();
                    _readConnection = null;

                    using var cmd = _connection.CreateCommand();
                    cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
                    cmd.ExecuteNonQuery();

                    EnsureReadConnection();
                }
            }

            long walSizeAfter = 0;
            if (File.Exists(walPath))
                walSizeAfter = new FileInfo(walPath).Length;

            var bytesReclaimed = walSizeBefore - walSizeAfter;
            LogService.Debug(LogCategory.Database, $"[KaleidoscopeDb] Checkpoint complete: reclaimed {bytesReclaimed:N0} bytes from WAL");
            
            return (true, bytesReclaimed);
        }
        catch (Exception ex)
        {
            LogService.Error(LogCategory.Database, $"[KaleidoscopeDb] Checkpoint failed: {ex.Message}", ex);
            
            // Try to reopen read connection even on failure
            try
            {
                lock (_readLock)
                {
                    EnsureReadConnection();
                }
            }
            catch (Exception) { /* ignore read connection recovery failure */ }
            
            return (false, 0);
        }
    }

    /// <summary>
    /// Performs a full database optimization: checkpoint followed by VACUUM.
    /// VACUUM rebuilds the database file, reclaiming space from deleted records.
    /// This operation can take several seconds for large databases.
    /// </summary>
    /// <returns>A tuple containing (success, bytesReclaimed) where bytesReclaimed is the approximate space saved.</returns>
    public (bool Success, long BytesReclaimed) VacuumWithStats()
    {
        if (_connection == null || string.IsNullOrEmpty(_dbPath))
            return (false, 0);

        try
        {
            var (checkpointSuccess, walReclaimed) = Checkpoint();
            if (!checkpointSuccess)
                return (false, 0);

            long sizeBefore = 0;
            if (File.Exists(_dbPath))
                sizeBefore = new FileInfo(_dbPath).Length;

            lock (_writeLock)
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = "VACUUM";
                cmd.ExecuteNonQuery();
            }

            long sizeAfter = 0;
            if (File.Exists(_dbPath))
                sizeAfter = new FileInfo(_dbPath).Length;

            var dbReclaimed = sizeBefore - sizeAfter;
            var totalReclaimed = walReclaimed + dbReclaimed;
            
            LogService.Debug(LogCategory.Database, $"[KaleidoscopeDb] VacuumWithStats complete: reclaimed {dbReclaimed:N0} bytes from DB, {walReclaimed:N0} bytes from WAL");
            
            return (true, totalReclaimed);
        }
        catch (Exception ex)
        {
            LogService.Error(LogCategory.Database, $"[KaleidoscopeDb] VacuumWithStats failed: {ex.Message}", ex);
            return (false, 0);
        }
    }

}
