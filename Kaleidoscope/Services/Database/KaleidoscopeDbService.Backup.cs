using Microsoft.Data.Sqlite;

namespace Kaleidoscope.Services.Database;

/// <summary>
/// Verified backups and the small key/value store that remembers when maintenance last ran.
/// </summary>
public sealed partial class KaleidoscopeDbService
{
    /// <summary>
    /// Serializes backups with each other and with <see cref="RepairDatabase"/>, which moves the database file and
    /// must not run while a backup holds it open.
    /// </summary>
    private readonly SemaphoreSlim _backupGate = new(1, 1);

    private readonly object _newestBackupLock = new();
    private BackupFile? _newestBackup;
    private bool _newestBackupLoaded;

    /// <summary>Folder that holds the verified backups (next to the database).</summary>
    public string? BackupDirectory => string.IsNullOrEmpty(_dbPath)
        ? null
        : Path.Combine(Path.GetDirectoryName(_dbPath) ?? ".", "backups");

    /// <summary>Newest verified backup of any kind, cached so the UI can show it every frame.</summary>
    public BackupFile? NewestBackup
    {
        get
        {
            lock (_newestBackupLock)
            {
                if (!_newestBackupLoaded)
                {
                    _newestBackupLoaded = true;
                    _newestBackup = ListBackups().FirstOrDefault();
                }
                return _newestBackup;
            }
        }
    }

    /// <summary>Verified backups in <see cref="BackupDirectory"/>, newest first.</summary>
    public List<BackupFile> ListBackups()
    {
        var dir = BackupDirectory;
        try
        {
            return dir == null ? new List<BackupFile>() : BackupCatalog.List(dir);
        }
        catch (Exception ex)
        {
            LogService.Debug(LogCategory.Database, $"[KaleidoscopeDb] Listing backups failed: {ex.Message}");
            return new List<BackupFile>();
        }
    }

    /// <summary>
    /// Writes a consistent, verified copy of the database into <see cref="BackupDirectory"/> (or
    /// <paramref name="explicitPath"/>). Runs on its own connections, so readers and writers carry on meanwhile.
    /// Returns a failure result instead of throwing. Only one backup runs at a time.
    /// </summary>
    public BackupResult CreateBackup(string kind, CancellationToken ct = default, string? explicitPath = null)
    {
        if (string.IsNullOrEmpty(_dbPath) || !File.Exists(_dbPath))
            return BackupResult.Fail("No database file to back up");

        if (!_backupGate.Wait(0))
            return BackupResult.Fail("Another backup is already running");

        try
        {
            var dest = explicitPath ?? Path.Combine(BackupDirectory!, BackupCatalog.BuildFileName(DateTime.UtcNow, kind));
            var destDir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(destDir))
                Directory.CreateDirectory(destDir);

            var spaceProblem = InsufficientSpaceForBackup(destDir ?? ".");
            if (spaceProblem != null)
            {
                LogService.Warning(LogCategory.Database, $"[KaleidoscopeDb] Backup skipped: {spaceProblem}");
                return BackupResult.Fail(spaceProblem, dest);
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = DatabaseBackup.CreateVerifiedBackup(_dbPath, dest, ct);
            sw.Stop();

            if (result.Success)
            {
                // Verification ran quick_check on an exact page copy of this snapshot: that is an integrity check
                // of the live file, so the weekly check need not read the whole file again.
                RecordIntegrityCheck(new IntegrityCheckResult { IsHealthy = true }, $"verification of {kind} backup");
                LogService.Info(LogCategory.Database,
                    $"[KaleidoscopeDb] Backup ({kind}) written and verified in {sw.Elapsed.TotalSeconds:N1}s: {Path.GetFileName(dest)} — {result.Message}");
                lock (_newestBackupLock)
                {
                    _newestBackupLoaded = true;
                    _newestBackup = ListBackups().FirstOrDefault();
                }
            }
            else
            {
                LogService.Error(LogCategory.Database, $"[KaleidoscopeDb] Backup ({kind}) failed after {sw.Elapsed.TotalSeconds:N1}s: {result.Message}");
                if (result.IntegrityFailure)
                {
                    // The copy is page-for-page, so damaged pages in it most likely came from the live file.
                    RecordIntegrityCheck(QuickCheck(ct), "quick_check after a backup failed verification");
                }
            }

            return result;
        }
        catch (Exception ex)
        {
            LogService.Error(LogCategory.Database, $"[KaleidoscopeDb] Backup ({kind}) threw: {ex.Message}", ex);
            return BackupResult.Fail(ex.Message);
        }
        finally
        {
            _backupGate.Release();
        }
    }

    /// <summary>
    /// Deletes automatic backups that fall outside the retention schedule (see <see cref="BackupCatalog"/>).
    /// Returns how many were deleted.
    /// </summary>
    public int RotateBackups()
    {
        var deleted = 0;
        foreach (var old in BackupCatalog.SelectForDeletion(ListBackups()))
        {
            try
            {
                File.Delete(old.Path);
                deleted++;
                LogService.Debug(LogCategory.Database, $"[KaleidoscopeDb] Rotated out backup {Path.GetFileName(old.Path)}");
            }
            catch (Exception ex)
            {
                LogService.Warning(LogCategory.Database, $"[KaleidoscopeDb] Could not delete old backup {old.Path}: {ex.Message}");
            }
        }

        lock (_newestBackupLock)
            _newestBackupLoaded = false;
        return deleted;
    }

    /// <summary>Returns a reason when the backup folder's drive cannot hold another copy of the database, else null.</summary>
    private string? InsufficientSpaceForBackup(string dir)
    {
        try
        {
            long need = new FileInfo(_dbPath!).Length + 256L * 1024 * 1024;
            var wal = _dbPath + "-wal";
            if (File.Exists(wal))
                need += new FileInfo(wal).Length;

            var root = Path.GetPathRoot(Path.GetFullPath(dir));
            if (string.IsNullOrEmpty(root))
                return null;

            var free = new DriveInfo(root).AvailableFreeSpace;
            return free < need
                ? $"not enough free disk space ({free / 1048576:N0} MB free, {need / 1048576:N0} MB needed)"
                : null;
        }
        catch
        {
            return null; // Unknown drive layout: let the backup itself fail if space runs out.
        }
    }

    /// <summary>Flags the database as corrupt and raises <see cref="OnCorruptionDetected"/> once.</summary>
    private void MarkCorrupt(string reason)
    {
        if (_isCorrupt) return;
        _isCorrupt = true;
        LogService.Error(LogCategory.Database,
            $"[KaleidoscopeDb] DATABASE CORRUPTION DETECTED: {reason}. Use Settings > Storage > Database Health > Repair to attempt recovery.");
        try { OnCorruptionDetected?.Invoke(); }
        catch { /* Don't let subscriber exceptions propagate */ }
    }

    // ── maintenance_state: when maintenance last ran, which one-time repairs are done ─────────────

    /// <summary>maintenance_state values already read or written; the UI reads them every frame.</summary>
    private readonly ConcurrentDictionary<string, string?> _maintenanceValues = new();

    /// <summary>Reads one value from maintenance_state, or null. Cached after the first read.</summary>
    public string? GetMaintenanceValue(string key)
    {
        if (_maintenanceValues.TryGetValue(key, out var cached))
            return cached;

        var ok = false;
        var value = ExecuteRead<string?>("GetMaintenanceValue", null, conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM maintenance_state WHERE key = $k";
            cmd.Parameters.AddWithValue("$k", key);
            var v = cmd.ExecuteScalar() as string;
            ok = true;
            return v;
        }, debugLog: true);

        if (ok)
            _maintenanceValues[key] = value;   // a failed read is not cached, so it is retried
        return value;
    }

    /// <summary>Stores one value in maintenance_state.</summary>
    public void SetMaintenanceValue(string key, string value)
    {
        ExecuteWrite("SetMaintenanceValue", conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO maintenance_state (key, value, updated_at) VALUES ($k, $v, $t)
                                ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at";
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value);
            cmd.Parameters.AddWithValue("$t", DateTime.UtcNow.Ticks);
            cmd.ExecuteNonQuery();
            _maintenanceValues[key] = value;
        });
    }

    /// <summary>Reads a UTC timestamp stored with <see cref="SetMaintenanceTime"/>.</summary>
    public DateTime? GetMaintenanceTime(string key)
        => long.TryParse(GetMaintenanceValue(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks)
            ? new DateTime(ticks, DateTimeKind.Utc)
            : null;

    public void SetMaintenanceTime(string key, DateTime utc)
        => SetMaintenanceValue(key, utc.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));
}
