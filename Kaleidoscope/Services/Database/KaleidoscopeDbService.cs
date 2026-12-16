using Microsoft.Data.Sqlite;
using OtterGui.Services;
using System.Text;

namespace Kaleidoscope.Services.Database;

/// <summary>
/// Centralized database service for Kaleidoscope plugin data persistence.
/// Provides thread-safe access to the SQLite database for storing time-series data
/// such as gil tracking, inventory snapshots, currency tracking, and other plugin data.
/// </summary>
/// <remarks>
/// Uses WAL mode with a separate read-only connection for better concurrent read performance.
/// The write connection uses a lock to ensure single-writer semantics.
/// The read connection can operate concurrently with writes due to WAL mode.
/// </remarks>
public sealed partial class KaleidoscopeDbService : IDisposable, IRequiredService
{
    /// <summary>
    /// Lock for write operations on the write connection.
    /// LOCK ORDERING INVARIANT: When both locks are needed, always acquire _writeLock BEFORE _readLock.
    /// Never acquire _writeLock while already holding _readLock (would violate ordering and risk deadlock).
    /// </summary>
    private readonly object _writeLock = new();
    
    /// <summary>
    /// Lock for read operations on the read connection.
    /// When both locks are needed, _writeLock must be acquired first. See _writeLock for invariant.
    /// </summary>
    private readonly object _readLock = new();
    private readonly string? _dbPath;
    private SqliteConnection? _connection;
    private SqliteConnection? _readConnection;
    
    private readonly int _cacheSizeKb;
    
    /// <summary>
    /// Timer for periodic PASSIVE WAL checkpoints to keep the WAL file small.
    /// Runs every 5 minutes during normal operation so there's minimal work at dispose.
    /// </summary>
    private Timer? _checkpointTimer;
    
    private static readonly TimeSpan CheckpointInterval = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Indicates that database corruption has been detected (SQLite error 11/26 or malformed disk image).
    /// Set by the startup integrity check or by runtime corruption detection in catch blocks.
    /// Remains true until a successful <see cref="RepairDatabase"/> call resets it.
    /// </summary>
    private volatile bool _isCorrupt;

    /// <summary>
    /// Set to true during RepairDatabase() to prevent concurrent threads from
    /// reopening connections via EnsureConnection/EnsureReadConnection while file
    /// operations (move/delete) are in progress. Without this guard, background
    /// workers (price writes, currency samples) race to reopen the DB file the
    /// instant the locks are released after closing connections.
    /// </summary>
    private volatile bool _repairing;

    /// <summary>
    /// Set once Dispose starts. A call arriving afterwards (a background task finishing late during
    /// unload) must not reopen the database file.
    /// </summary>
    private volatile bool _disposed;

    /// <summary>
    /// Whether the database is currently in a corrupt state. Check this property to
    /// show persistent warnings in the UI or to gracefully degrade functionality.
    /// </summary>
    public bool IsCorrupt => _isCorrupt;

    /// <summary>
    /// Raised when database corruption is first detected. Fires at most once per corruption episode.
    /// Subscribers can use this to surface a persistent warning in the UI.
    /// </summary>
    public event Action? OnCorruptionDetected;

    public string? DbPath => _dbPath;

    /// <summary>Public accessor for the writer connection — used by services that need direct access (e.g., ResourceDbWriter).</summary>
    public Microsoft.Data.Sqlite.SqliteConnection? GetWriterConnection() => _connection;

    /// <summary>Public accessor for the write lock — used by ResourceDbWriter so FlushOnce() serializes with all other write operations on the same connection.</summary>
    public object WriteLock => _writeLock;

    /// <summary>
    /// Generates parameterized IN clause placeholders ($p0, $p1, ...) and adds corresponding parameters to the command.
    /// Returns the placeholder string for use in SQL (e.g., "$p0, $p1, $p2").
    /// This enables SQLite prepared statement caching and follows parameterization best practices.
    /// </summary>
    private static string AddParameterizedInClause<T>(SqliteCommand cmd, IList<T> values, string prefix = "$p")
    {
        var sb = new StringBuilder();
        for (int i = 0; i < values.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            var paramName = $"{prefix}{i}";
            sb.Append(paramName);
            cmd.Parameters.AddWithValue(paramName, values[i]);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Executes an action within a database transaction, automatically handling commit/rollback.
    /// Caller must already hold _writeLock and ensure _connection is not null.
    /// </summary>
    /// <param name="action">Action to execute within the transaction. Receives the transaction object.</param>
    /// <returns>True if the transaction committed successfully, false otherwise.</returns>
    private bool RunInTransaction(Action<SqliteTransaction> action)
    {
        if (_connection == null) return false;

        using var transaction = _connection.BeginTransaction();
        try
        {
            action(transaction);
            transaction.Commit();
            return true;
        }
        catch
        {
            try { transaction.Rollback(); }
            catch (Exception rollbackEx)
            {
                LogService.Debug(LogCategory.Database, $"[KaleidoscopeDb] Transaction rollback failed: {rollbackEx.Message}");
            }
            throw;
        }
    }

    /// <summary>
    /// Executes a function within a database transaction, returning a result.
    /// Caller must already hold _writeLock and ensure _connection is not null.
    /// </summary>
    /// <typeparam name="T">Return type.</typeparam>
    /// <param name="func">Function to execute within the transaction. Receives the transaction object.</param>
    /// <returns>The result of the function.</returns>
    private T RunInTransaction<T>(Func<SqliteTransaction, T> func)
    {
        if (_connection == null) throw new InvalidOperationException("Database connection is not available.");

        using var transaction = _connection.BeginTransaction();
        try
        {
            var result = func(transaction);
            transaction.Commit();
            return result;
        }
        catch
        {
            try { transaction.Rollback(); }
            catch (Exception rollbackEx)
            {
                LogService.Debug(LogCategory.Database, $"[KaleidoscopeDb] Transaction rollback failed: {rollbackEx.Message}");
            }
            throw;
        }
    }

    /// <summary>
    /// Checks if an exception indicates SQLite database corruption and, if so, sets the
    /// <see cref="IsCorrupt"/> flag and raises <see cref="OnCorruptionDetected"/>.
    /// Call from catch blocks in query/write methods to enable runtime corruption detection.
    /// </summary>
    private void NotifyIfCorruption(Exception ex)
    {
        if (_isCorrupt) return; // Already flagged, don't re-fire event

        bool isCorruption = ex is SqliteException sqliteEx &&
            sqliteEx.SqliteErrorCode is 11 or 26; // SQLITE_CORRUPT or SQLITE_NOTADB

        if (!isCorruption && ex.Message.Contains("database disk image is malformed", StringComparison.OrdinalIgnoreCase))
            isCorruption = true;

        if (isCorruption)
        {
            _isCorrupt = true;
            LogService.Error(LogCategory.Database,
                "[KaleidoscopeDb] DATABASE CORRUPTION DETECTED. " +
                "Use Settings > Storage > Database Health > Repair to attempt recovery.");
            try { OnCorruptionDetected?.Invoke(); }
            catch { /* Don't let subscriber exceptions propagate */ }
        }
    }

    /// <summary>
    /// Logs a database error at Error level and checks for corruption.
    /// Replaces direct LogService.Error calls in catch blocks for uniform corruption detection.
    /// </summary>
    private void LogDbError(string method, Exception ex)
    {
        NotifyIfCorruption(ex);
        LogService.Error(LogCategory.Database, $"[KaleidoscopeDb] {method} failed: {ex.Message}", ex);
    }

    /// <summary>
    /// Logs a database error at Debug level and checks for corruption.
    /// Replaces direct LogService.Debug calls in catch blocks for uniform corruption detection.
    /// </summary>
    private void LogDbDebug(string method, Exception ex)
    {
        NotifyIfCorruption(ex);
        LogService.Debug(LogCategory.Database, $"[KaleidoscopeDb] {method} failed: {ex.Message}");
    }

    /// <summary>
    /// Runs a read query against the dedicated read connection, encapsulating lock acquisition,
    /// connection resolution, and uniform error handling. On any failure the <paramref name="fallback"/>
    /// is returned; pass a mutable accumulator (e.g. the result list/dictionary) as the fallback to
    /// preserve any rows gathered before an exception.
    /// </summary>
    /// <remarks>
    /// Thread-safety: the read connection is only ever touched under <c>_readLock</c>. If the dedicated
    /// read connection is unavailable (a prior <see cref="EnsureReadConnection"/> failed), the query is
    /// retried and, as a last resort, run against the writer connection under <c>_writeLock</c> — never
    /// against <c>_connection</c> while only holding <c>_readLock</c>, which would race with writers.
    /// </remarks>
    private T ExecuteRead<T>(string caller, T fallback, Func<SqliteConnection, T> body, bool debugLog = false)
    {
        lock (_readLock)
        {
            var conn = _readConnection;
            if (conn != null)
            {
                try
                {
                    return body(conn);
                }
                catch (Exception ex)
                {
                    if (debugLog) LogDbDebug(caller, ex); else LogDbError(caller, ex);
                    return fallback;
                }
            }
        }

        // Dedicated read connection unavailable — retry opening it, then run this call against the
        // writer connection under _writeLock. Acquiring _writeLock only after releasing _readLock keeps
        // the lock-ordering invariant (write before read) intact.
        lock (_writeLock)
        {
            EnsureConnection();
            if (_readConnection == null)
                EnsureReadConnection();
            if (_connection == null) return fallback;

            try
            {
                return body(_connection);
            }
            catch (Exception ex)
            {
                if (debugLog) LogDbDebug(caller, ex); else LogDbError(caller, ex);
                return fallback;
            }
        }
    }

    /// <summary>
    /// Lock-correct read execution that PROPAGATES body exceptions to the caller, unlike
    /// <see cref="ExecuteRead{T}"/> which swallows them and returns a fallback. Shares the same
    /// connection-resolution and lock discipline: the dedicated read connection is used under
    /// <c>_readLock</c>, and if it is unavailable the query runs against the writer connection under
    /// <c>_writeLock</c> — never against <c>_connection</c> while only holding <c>_readLock</c>, which
    /// would race with writers. Intended for diagnostic/dev readers that build custom result objects or
    /// need exceptions to surface to their own handlers.
    /// </summary>
    private T ExecuteReadThrowing<T>(Func<SqliteConnection, T> body)
    {
        lock (_readLock)
        {
            var conn = _readConnection;
            if (conn != null)
                return body(conn);
        }

        // Dedicated read connection unavailable — retry opening it, then run this call against the
        // writer connection under _writeLock. Acquiring _writeLock only after releasing _readLock keeps
        // the lock-ordering invariant (write before read) intact.
        lock (_writeLock)
        {
            EnsureConnection();
            if (_readConnection == null)
                EnsureReadConnection();
            if (_connection == null)
                throw new InvalidOperationException("Database connection is not available.");

            return body(_connection);
        }
    }

    /// <summary>
    /// Runs a write operation against the writer connection, encapsulating <c>_writeLock</c> acquisition,
    /// <see cref="EnsureConnection"/>, and uniform error handling. Returns <paramref name="fallback"/> on failure.
    /// </summary>
    private T ExecuteWrite<T>(string caller, T fallback, Func<SqliteConnection, T> body, bool debugLog = false)
    {
        lock (_writeLock)
        {
            EnsureConnection();
            if (_connection == null) return fallback;

            try
            {
                return body(_connection);
            }
            catch (Exception ex)
            {
                if (debugLog) LogDbDebug(caller, ex); else LogDbError(caller, ex);
                return fallback;
            }
        }
    }

    /// <summary>
    /// Runs a write operation with the same lock discipline as <see cref="ExecuteWrite{T}"/> but lets
    /// exceptions propagate to the caller instead of swallowing them — the writer-side counterpart of
    /// <see cref="ExecuteReadThrowing{T}"/>. Intended for diagnostic/dev writers that surface errors
    /// through their own result objects.
    /// </summary>
    private T ExecuteWriteThrowing<T>(Func<SqliteConnection, T> body)
    {
        lock (_writeLock)
        {
            EnsureConnection();
            if (_connection == null)
                throw new InvalidOperationException("Database connection is not available.");

            return body(_connection);
        }
    }

    /// <summary>
    /// Void overload of <see cref="ExecuteWrite{T}"/> for write operations that don't return a value.
    /// </summary>
    private void ExecuteWrite(string caller, Action<SqliteConnection> body, bool debugLog = false)
    {
        lock (_writeLock)
        {
            EnsureConnection();
            if (_connection == null) return;

            try
            {
                body(_connection);
            }
            catch (Exception ex)
            {
                if (debugLog) LogDbDebug(caller, ex); else LogDbError(caller, ex);
            }
        }
    }

    public KaleidoscopeDbService(FilenameService filenames, ConfigurationService configService)
    {
        _dbPath = filenames.DatabasePath;
        var cacheSizeMb = configService.Config.DatabaseCacheSizeMb;
        cacheSizeMb = Math.Clamp(cacheSizeMb, 1, 64);
        _cacheSizeKb = cacheSizeMb * 1024;
        EnsureConnection();

        // A failed schema upgrade stops the plugin from starting rather than letting it run against a database it
        // could not upgrade. The step was rolled back, and the next start retries it.
        if (_schemaFailure != null)
            throw new InvalidOperationException(_schemaFailure);

        // No integrity check here: it took 30-70 s on a large file, ran again in the startup tests, and blocked
        // every read while it ran. DatabaseMaintenanceService runs it in the background on its own connection,
        // weekly or after an unclean shutdown, which this marker detects (it is removed on a clean Dispose).
        _sessionMarkerPath = string.IsNullOrEmpty(_dbPath) ? null : _dbPath + ".session";
        try
        {
            if (_sessionMarkerPath == null) return;
            UncleanShutdownDetected = File.Exists(_sessionMarkerPath);
            File.WriteAllText(_sessionMarkerPath, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            if (UncleanShutdownDetected)
                LogService.Warning(LogCategory.Database, "[KaleidoscopeDb] The last session did not shut down cleanly; an integrity check will run in the background");
        }
        catch (Exception ex)
        {
            LogService.Debug(LogCategory.Database, $"[KaleidoscopeDb] Session marker unavailable: {ex.Message}");
        }
    }

    private readonly string? _sessionMarkerPath;

    /// <summary>True when the previous session ended without a clean Dispose (game crash, forced unload).</summary>
    public bool UncleanShutdownDetected { get; }

    private void EnsureConnection()
    {
        if (string.IsNullOrEmpty(_dbPath)) return;
        if (_repairing) return; // Don't reopen while RepairDatabase is doing file operations
        if (_disposed) return; // Never reopen after shutdown
        if (_schemaFailure != null) return; // Schema setup or an upgrade failed: stay closed this session

        lock (_writeLock)
        {
            if (_connection != null) return;
            if (_schemaFailure != null) return;
            if (_repairing) return; // Re-check after acquiring lock
            if (_disposed) return;

            try
            {
                var dir = Path.GetDirectoryName(_dbPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                var csb = new SqliteConnectionStringBuilder
                {
                    DataSource = _dbPath,
                    Mode = SqliteOpenMode.ReadWriteCreate
                };

                _connection = new SqliteConnection(csb.ToString());
                _connection.Open();

                // Enable WAL mode for better concurrent read performance
                // WAL allows readers to continue while a write is in progress
                using (var walCmd = _connection.CreateCommand())
                {
                    walCmd.CommandText = "PRAGMA journal_mode = WAL";
                    walCmd.ExecuteNonQuery();
                }

                // Cap the WAL file: after each successful checkpoint/reset SQLite truncates
                // it back to this size instead of leaving the high-water mark on disk.
                using (var walLimitCmd = _connection.CreateCommand())
                {
                    walLimitCmd.CommandText = "PRAGMA journal_size_limit = 33554432";
                    walLimitCmd.ExecuteNonQuery();
                }

                // Enable foreign key constraints for CASCADE deletes
                using (var pragmaCmd = _connection.CreateCommand())
                {
                    pragmaCmd.CommandText = "PRAGMA foreign_keys = ON";
                    pragmaCmd.ExecuteNonQuery();
                }

                // Optimize synchronous mode for WAL - NORMAL is safe and faster than FULL
                using (var syncCmd = _connection.CreateCommand())
                {
                    syncCmd.CommandText = "PRAGMA synchronous = NORMAL";
                    syncCmd.ExecuteNonQuery();
                }

                // Set cache size for better read performance (negative = KB)
                using (var cacheCmd = _connection.CreateCommand())
                {
                    cacheCmd.CommandText = $"PRAGMA cache_size = -{_cacheSizeKb}";
                    cacheCmd.ExecuteNonQuery();
                }

                // Keep temp tables/indexes in memory — benefits CTE/window-function-heavy queries
                using (var tempCmd = _connection.CreateCommand())
                {
                    tempCmd.CommandText = "PRAGMA temp_store = MEMORY";
                    tempCmd.ExecuteNonQuery();
                }

                // Safety net: if SQLite-level lock contention occurs despite C# locks, wait instead of failing
                using (var busyCmd = _connection.CreateCommand())
                {
                    busyCmd.CommandText = "PRAGMA busy_timeout = 5000";
                    busyCmd.ExecuteNonQuery();
                }

                try
                {
                    EnsureSchema();
                }
                catch (Exception ex)
                {
                    _schemaFailure = ex.Message;
                    LogService.Error(LogCategory.Database, $"[KaleidoscopeDb] Database left closed: {ex.Message}", ex);
                    var failed = _connection;
                    _connection = null;
                    try
                    {
                        failed.Dispose();
                        SqliteConnection.ClearPool(failed);   // release the file handle, not just return it to the pool
                    }
                    catch { /* closing is best effort */ }
                    return;
                }

                StartupStorageMaintenance();

                EnsureReadConnection();

                // Start periodic checkpoints to keep WAL small
                _checkpointTimer = new Timer(
                    _ => CheckpointWithTruncateFallback(),
                    null,
                    CheckpointInterval,
                    CheckpointInterval);
            }
            catch (Exception ex)
            {
                LogService.Error(LogCategory.Database, $"[KaleidoscopeDb] Failed to initialize database: {ex.Message}", ex);
                _connection = null;
            }
        }
    }

    /// <summary>
    /// Ensures the read-only connection is initialized.
    /// Uses a separate connection for reads to allow concurrent access with WAL mode.
    /// </summary>
    private void EnsureReadConnection()
    {
        if (string.IsNullOrEmpty(_dbPath)) return;
        if (_repairing) return; // Don't reopen while RepairDatabase is doing file operations
        if (_disposed) return; // Never reopen after shutdown
        if (_readConnection != null) return;

        try
        {
            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = _dbPath,
                Mode = SqliteOpenMode.ReadOnly
            };

            _readConnection = new SqliteConnection(csb.ToString());
            _readConnection.Open();

            using (var cacheCmd = _readConnection.CreateCommand())
            {
                cacheCmd.CommandText = $"PRAGMA cache_size = -{_cacheSizeKb}";
                cacheCmd.ExecuteNonQuery();
            }

            // Keep temp tables/indexes in memory for CTE/window-function queries
            using (var tempCmd = _readConnection.CreateCommand())
            {
                tempCmd.CommandText = "PRAGMA temp_store = MEMORY";
                tempCmd.ExecuteNonQuery();
            }

            // Safety net for SQLite-level lock contention
            using (var busyCmd = _readConnection.CreateCommand())
            {
                busyCmd.CommandText = "PRAGMA busy_timeout = 5000";
                busyCmd.ExecuteNonQuery();
            }
        }
        catch (Exception ex)
        {
            LogService.Debug(LogCategory.Database, $"[KaleidoscopeDb] Failed to initialize read connection: {ex.Message}");
            _readConnection = null;
        }
    }

    private void EnsureSchema()
    {
        if (_connection == null) return;

        // TIMESTAMP CONVENTION: every `timestamp`/`updated_at`/`last_updated` column below stores
        // DateTime.UtcNow.Ticks (.NET ticks, 100ns since 0001-01-01 UTC) — NOT unix epoch seconds.
        // Read back via `new DateTime(ticks, DateTimeKind.Utc)`.
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS character_names (
    character_id INTEGER PRIMARY KEY,
    name TEXT,
    display_name TEXT,
    time_series_color INTEGER
);

-- Price tracking tables
CREATE TABLE IF NOT EXISTS item_prices (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    item_id INTEGER NOT NULL,
    world_id INTEGER NOT NULL,
    min_price_nq INTEGER NOT NULL DEFAULT 0,
    min_price_hq INTEGER NOT NULL DEFAULT 0,
    avg_price_nq INTEGER NOT NULL DEFAULT 0,
    avg_price_hq INTEGER NOT NULL DEFAULT 0,
    last_sale_nq INTEGER NOT NULL DEFAULT 0,
    last_sale_hq INTEGER NOT NULL DEFAULT 0,
    sale_velocity REAL NOT NULL DEFAULT 0,
    last_updated INTEGER NOT NULL,
    UNIQUE (item_id, world_id)
);

CREATE TABLE IF NOT EXISTS inventory_value_history (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    character_id INTEGER NOT NULL,
    timestamp INTEGER NOT NULL,
    total_value INTEGER NOT NULL DEFAULT 0,
    gil_value INTEGER NOT NULL DEFAULT 0,
    item_value INTEGER NOT NULL DEFAULT 0
);

-- Individual sale records table for per-world sale tracking
CREATE TABLE IF NOT EXISTS sale_records (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    item_id INTEGER NOT NULL,
    world_id INTEGER NOT NULL,
    price_per_unit INTEGER NOT NULL,
    quantity INTEGER NOT NULL DEFAULT 1,
    is_hq INTEGER NOT NULL DEFAULT 0,
    total INTEGER NOT NULL,
    timestamp INTEGER NOT NULL,
    buyer_name TEXT
);

CREATE INDEX IF NOT EXISTS idx_item_prices_item ON item_prices(item_id);
CREATE INDEX IF NOT EXISTS idx_item_prices_world ON item_prices(world_id);
CREATE INDEX IF NOT EXISTS idx_item_prices_lookup ON item_prices(item_id, world_id);
CREATE INDEX IF NOT EXISTS idx_inventory_value_char ON inventory_value_history(character_id);
CREATE INDEX IF NOT EXISTS idx_inventory_value_timestamp ON inventory_value_history(timestamp);
CREATE INDEX IF NOT EXISTS idx_sale_records_ring ON sale_records(item_id, world_id, is_hq, timestamp DESC);

-- When background maintenance last ran and which one-time repairs are done.
CREATE TABLE IF NOT EXISTS maintenance_state (
    key TEXT PRIMARY KEY,
    value TEXT NOT NULL,
    updated_at INTEGER NOT NULL
);
";
        cmd.ExecuteNonQuery();

        ApplyResourcesSchema();

        RunMigrations();
    }

    /// <summary>
    /// Brings the schema up to <see cref="SchemaMigrator.CurrentVersion"/>. Each step commits together with its version
    /// bump, so a failed step is rolled back completely and the next start retries it. On a database that holds data,
    /// a verified pre-migration backup is taken first, and nothing is changed if it fails. Any failure throws, and
    /// EnsureConnection then keeps the database closed for this session instead of carrying on half-upgraded.
    /// </summary>
    private void RunMigrations()
    {
        var conn = _connection!;
        var version = SchemaMigrator.ReadVersion(conn);
        var pending = SchemaMigrator.Pending(version);
        if (pending.Count == 0)
        {
            LogService.Debug(LogCategory.Database, $"[KaleidoscopeDb] Schema is up to date (version {version})");
            return;
        }

        if (_reopeningAfterRepair)
        {
            // RepairDatabase holds the backup gate and has kept the damaged original next to the recovered file.
            LogService.Info(LogCategory.Database, "[KaleidoscopeDb] Upgrading the recovered database; the original is kept by the repair");
        }
        else if (SchemaMigrator.HasUserData(conn))
        {
            var backup = CreateBackup(BackupCatalog.KindPreMigration);
            if (!backup.Success)
            {
                throw new InvalidOperationException(
                    $"The database needs an upgrade (version {version} to {SchemaMigrator.CurrentVersion}) and the verified backup "
                  + $"taken before it failed: {backup.Message}. Nothing was changed. Free some disk space or check the log, then reload the plugin.");
            }
            RotateBackups();
        }

        LogService.Info(LogCategory.Database,
            $"[KaleidoscopeDb] Upgrading database schema from version {version} to {SchemaMigrator.CurrentVersion} ({pending.Count} step(s))");
        SchemaMigrator.Run(conn, onApplied: (step, summary) =>
            LogService.Info(LogCategory.Database,
                $"[KaleidoscopeDb] Migration v{step.Version} ({step.Description}) committed{(summary == null ? "" : ": " + summary)}"));
    }

    /// <summary>Set while RepairDatabase reopens the recovered file (see <see cref="RunMigrations"/>).</summary>
    private bool _reopeningAfterRepair;

    /// <summary>
    /// Why the database was not opened this session: the schema could not be created or upgraded. Once set, the
    /// connection stays closed, so nothing runs against a half-upgraded schema; the plugin's start fails with it.
    /// </summary>
    public string? SchemaFailure => _schemaFailure;
    private volatile string? _schemaFailure;


    public void Dispose()
    {
        _disposed = true;
        _checkpointTimer?.Dispose();
        _checkpointTimer = null;

        // Use PASSIVE checkpoint on dispose — non-blocking, only checkpoints pages not in use.
        // Any remaining WAL is harmless and will be recovered automatically on next startup.
        // Previously used TRUNCATE which forced writing the entire WAL to disk synchronously,
        // causing 30MB/s+ disk I/O spikes and UI freezes during plugin reload.
        try
        {
            CheckpointPassive();
        }
        catch (Exception ex)
        {
            LogService.Debug(LogCategory.Database, $"[KaleidoscopeDb] Passive checkpoint on dispose failed: {ex.Message}");
        }

        lock (_writeLock)
        {
            _connection?.Close();
            _connection?.Dispose();
            _connection = null;
        }
        
        lock (_readLock)
        {
            _readConnection?.Close();
            _readConnection?.Dispose();
            _readConnection = null;
        }

        try
        {
            if (_sessionMarkerPath != null)
                File.Delete(_sessionMarkerPath);
        }
        catch (Exception ex)
        {
            LogService.Debug(LogCategory.Database, $"[KaleidoscopeDb] Could not remove session marker: {ex.Message}");
        }
    }
}
