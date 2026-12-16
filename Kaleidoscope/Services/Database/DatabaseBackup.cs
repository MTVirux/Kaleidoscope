using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Kaleidoscope.Services.Database;

/// <summary>Outcome of one backup attempt. <see cref="RowCounts"/> holds the per-table counts the copy was verified against.</summary>
public sealed record BackupResult(bool Success, string? Path, long SizeBytes, string Message)
{
    public IReadOnlyDictionary<string, long> RowCounts { get; init; } = new Dictionary<string, long>();

    /// <summary>True when verification failed because quick_check found damaged pages, which points at the live file.</summary>
    public bool IntegrityFailure { get; init; }

    public static BackupResult Fail(string message, string? path = null, bool integrityFailure = false)
        => new(false, path, 0, message) { IntegrityFailure = integrityFailure };
}

/// <summary>
/// Consistent, verified copies of the live database. Dalamud-free so the test project can compile it.
/// </summary>
/// <remarks>
/// The copy uses SQLite's online backup API from a dedicated read-only connection inside one read
/// transaction, so it is a single consistent snapshot even while the plugin keeps writing through WAL
/// (the old File.Copy after a checkpoint could tear: writers and the periodic checkpoint kept changing
/// the file during the copy, and a partial TRUNCATE checkpoint left the main file without its WAL).
/// The per-table row counts are taken in the same snapshot, and the copy is only kept after
/// <c>PRAGMA quick_check</c> passes on it and its counts match. Nothing takes the service's C# locks.
/// </remarks>
public static class DatabaseBackup
{
    /// <summary>Pages copied per backup step (16 MB at the default 4 KB page size); cancellation is checked between steps.</summary>
    public const int PagesPerStep = 4096;

    private const int MaxBusyRetries = 100;

    /// <summary>
    /// Copies <paramref name="sourcePath"/> to <paramref name="destPath"/> and verifies the copy. The copy is written to
    /// <c>destPath + ".partial"</c> and renamed only after it verifies, so a file at <paramref name="destPath"/> is always a
    /// complete, checked backup. Never modifies the source.
    /// </summary>
    public static BackupResult CreateVerifiedBackup(string sourcePath, string destPath, CancellationToken ct = default)
    {
        if (!File.Exists(sourcePath))
            return BackupResult.Fail("Source database does not exist");
        if (File.Exists(destPath))
            return BackupResult.Fail("Backup target already exists", destPath);

        var dir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var partial = destPath + ".partial";
        DeleteWithSidecars(partial);

        try
        {
            Dictionary<string, long> expected;
            using (var src = OpenReadOnly(sourcePath))
            using (var dst = OpenReadWrite(partial))
            {
                // One read transaction pins the snapshot: the counts and every backup step read the same state.
                using (InterruptOn(src, ct))
                using (var snapshot = src.BeginTransaction(deferred: true))
                {
                    expected = CountRows(src, snapshot);
                    CopyPages(src, dst, ct);
                    snapshot.Rollback();
                }

                // A backup of a WAL database is flagged as WAL. Read once so the destination opens its WAL,
                // then switch it to a rollback journal so the backup is one self-contained file.
                ExecScalar(dst, "SELECT COUNT(*) FROM sqlite_master");
                ExecScalar(dst, "PRAGMA journal_mode = DELETE");
            }

            ct.ThrowIfCancellationRequested();

            var verify = Verify(partial, expected, ct);
            ct.ThrowIfCancellationRequested();
            if (!verify.Ok)
            {
                DeleteWithSidecars(partial);
                return BackupResult.Fail($"Verification failed: {verify.Message}", destPath, verify.IntegrityFailure);
            }

            File.Move(partial, destPath);
            var size = new FileInfo(destPath).Length;
            return new BackupResult(true, destPath, size,
                $"Verified backup: {expected.Count} tables, {expected.Values.Sum():N0} rows, {size:N0} bytes")
            {
                RowCounts = expected,
            };
        }
        catch (OperationCanceledException)
        {
            DeleteWithSidecars(partial);
            return BackupResult.Fail("Backup cancelled", destPath);
        }
        catch (Exception ex)
        {
            DeleteWithSidecars(partial);
            return BackupResult.Fail(ct.IsCancellationRequested ? "Backup cancelled" : ex.Message, destPath);
        }
    }

    /// <summary>
    /// Checks a backup file: <c>PRAGMA quick_check</c> must report ok and, when <paramref name="expectedCounts"/> is given,
    /// every table must exist with exactly that many rows.
    /// </summary>
    public static (bool Ok, string Message, bool IntegrityFailure) Verify(string path, IReadOnlyDictionary<string, long>? expectedCounts, CancellationToken ct = default)
    {
        if (!File.Exists(path))
            return (false, "Backup file is missing", false);

        try
        {
            using var conn = OpenReadOnly(path);
            using var interrupt = InterruptOn(conn, ct);

            var problems = QuickCheck(conn);
            if (problems.Count > 0)
                return (false, "quick_check: " + string.Join("; ", problems.Take(5)), true);

            if (expectedCounts != null)
            {
                var actual = CountRows(conn, null);
                foreach (var (table, count) in expectedCounts)
                {
                    if (!actual.TryGetValue(table, out var got))
                        return (false, $"table {table} is missing", false);
                    if (got != count)
                        return (false, $"table {table} has {got:N0} rows, expected {count:N0}", false);
                }
            }

            return (true, "ok", false);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26)
        {
            // SQLITE_CORRUPT / SQLITE_NOTADB: the pages themselves are damaged.
            return (false, ex.Message, true);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, false);
        }
    }

    /// <summary>Runs <c>PRAGMA quick_check</c> and returns every line that is not "ok".</summary>
    public static List<string> QuickCheck(SqliteConnection conn)
    {
        var problems = new List<string>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA quick_check";
        cmd.CommandTimeout = 0;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var line = reader.IsDBNull(0) ? "" : reader.GetString(0);
            if (!string.Equals(line, "ok", StringComparison.OrdinalIgnoreCase))
                problems.Add(line);
        }
        return problems;
    }

    /// <summary>Row count of every user table, read through <paramref name="tx"/> when given.</summary>
    public static Dictionary<string, long> CountRows(SqliteConnection conn, SqliteTransaction? tx)
    {
        var tables = new List<string>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                tables.Add(reader.GetString(0));
        }

        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in tables)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandTimeout = 0;
            cmd.CommandText = $"SELECT COUNT(*) FROM \"{table.Replace("\"", "\"\"")}\"";
            counts[table] = Convert.ToInt64(cmd.ExecuteScalar());
        }
        return counts;
    }

    /// <summary>Opens a pool-free read-only connection, so closing it releases the file at once.</summary>
    public static SqliteConnection OpenReadOnly(string path)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        conn.Open();
        ExecScalar(conn, "PRAGMA busy_timeout = 5000");
        return conn;
    }

    private static SqliteConnection OpenReadWrite(string path)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        conn.Open();
        return conn;
    }

    private static void CopyPages(SqliteConnection src, SqliteConnection dst, CancellationToken ct)
    {
        var backup = raw.sqlite3_backup_init(dst.Handle!, "main", src.Handle!, "main");
        if (backup == null || backup.IsInvalid)
            throw new SqliteException($"sqlite3_backup_init failed: {raw.sqlite3_errmsg(dst.Handle!).utf8_to_string()}", raw.sqlite3_errcode(dst.Handle!));

        try
        {
            var busyRetries = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                var rc = raw.sqlite3_backup_step(backup, PagesPerStep);
                if (rc == raw.SQLITE_DONE)
                    return;
                if (rc == raw.SQLITE_OK)
                {
                    busyRetries = 0;
                    continue;
                }
                if ((rc == raw.SQLITE_BUSY || rc == raw.SQLITE_LOCKED) && busyRetries++ < MaxBusyRetries)
                {
                    Thread.Sleep(100);
                    continue;
                }

                throw new SqliteException($"sqlite3_backup_step failed ({rc}): {raw.sqlite3_errstr(rc).utf8_to_string()}", rc);
            }
        }
        finally
        {
            raw.sqlite3_backup_finish(backup);
        }
    }

    /// <summary>Aborts the connection's running statement (SQLITE_INTERRUPT) when <paramref name="ct"/> is cancelled.</summary>
    public static CancellationTokenRegistration InterruptOn(SqliteConnection conn, CancellationToken ct)
    {
        var handle = conn.Handle;
        return handle == null ? default : ct.Register(() => raw.sqlite3_interrupt(handle));
    }

    private static object? ExecScalar(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    /// <summary>Deletes a database file and its journal/WAL/SHM siblings, ignoring errors.</summary>
    public static void DeleteWithSidecars(string path)
    {
        foreach (var p in new[] { path, path + "-journal", path + "-wal", path + "-shm" })
        {
            try { if (File.Exists(p)) File.Delete(p); }
            catch { /* best effort */ }
        }
    }
}

/// <summary>One backup file in the backups folder.</summary>
public sealed record BackupFile(string Path, DateTime TakenUtc, string Kind, long SizeBytes);

/// <summary>
/// Naming and retention of the backups folder. Backups are named
/// <c>kaleidoscope-yyyyMMddTHHmmssZ-kind.sqlite</c>; only files with that name are listed or rotated, and only
/// verified copies are ever renamed to it.
/// </summary>
/// <remarks>
/// Schedule: one automatic backup a day (and one right before any step that rewrites data), keeping the newest
/// backup of each of the last <see cref="KeepDaily"/> days that have one plus the newest of each of the
/// <see cref="KeepWeekly"/> ISO weeks before that. Manual backups are never rotated.
/// </remarks>
public static class BackupCatalog
{
    public const string FilePrefix = "kaleidoscope-";
    public const string FileExtension = ".sqlite";

    public const string KindDaily = "daily";
    public const string KindPreMaintenance = "pre-maintenance";
    public const string KindPreMigration = "pre-migration";
    public const string KindManual = "manual";

    public const int KeepDaily = 7;
    public const int KeepWeekly = 4;

    /// <summary>An automatic backup is due once the newest one is this old.</summary>
    public static readonly TimeSpan DailyInterval = TimeSpan.FromHours(24);

    private const string StampFormat = "yyyyMMdd'T'HHmmss'Z'";

    public static string BuildFileName(DateTime takenUtc, string kind)
        => FilePrefix + takenUtc.ToUniversalTime().ToString(StampFormat, CultureInfo.InvariantCulture) + "-" + kind + FileExtension;

    public static bool TryParse(string fileName, out DateTime takenUtc, out string kind)
    {
        takenUtc = default;
        kind = "";
        if (!fileName.StartsWith(FilePrefix, StringComparison.Ordinal) || !fileName.EndsWith(FileExtension, StringComparison.Ordinal))
            return false;

        var body = fileName.Substring(FilePrefix.Length, fileName.Length - FilePrefix.Length - FileExtension.Length);
        var dash = body.IndexOf('-');
        if (dash <= 0 || dash == body.Length - 1)
            return false;

        if (!DateTime.TryParseExact(body[..dash], StampFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out takenUtc))
            return false;

        kind = body[(dash + 1)..];
        return true;
    }

    /// <summary>Verified backups in <paramref name="dir"/>, newest first. Partial files and other names are ignored.</summary>
    public static List<BackupFile> List(string dir)
    {
        var result = new List<BackupFile>();
        if (!Directory.Exists(dir))
            return result;

        foreach (var path in Directory.EnumerateFiles(dir, FilePrefix + "*" + FileExtension))
        {
            if (!TryParse(System.IO.Path.GetFileName(path), out var taken, out var kind))
                continue;
            long size = 0;
            try { size = new FileInfo(path).Length; } catch { /* listed anyway */ }
            result.Add(new BackupFile(path, taken, kind, size));
        }

        result.Sort((a, b) => b.TakenUtc.CompareTo(a.TakenUtc));
        return result;
    }

    /// <summary>Newest automatic (non-manual) backup, or null.</summary>
    public static BackupFile? NewestAutomatic(IEnumerable<BackupFile> backups)
        => backups.Where(b => b.Kind != KindManual).OrderByDescending(b => b.TakenUtc).FirstOrDefault();

    /// <summary>
    /// Automatic backups to delete so that the newest backup of each of the last <paramref name="keepDaily"/> days with a
    /// backup remains, plus the newest of each of the <paramref name="keepWeekly"/> ISO weeks older than those days.
    /// Manual backups are never returned. The newest backup is always kept.
    /// </summary>
    public static List<BackupFile> SelectForDeletion(IEnumerable<BackupFile> backups, int keepDaily = KeepDaily, int keepWeekly = KeepWeekly)
    {
        var auto = backups.Where(b => b.Kind != KindManual).OrderByDescending(b => b.TakenUtc).ToList();
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var days = auto.GroupBy(b => b.TakenUtc.Date).OrderByDescending(g => g.Key).ToList();
        foreach (var day in days.Take(Math.Max(1, keepDaily)))
            keep.Add(day.First().Path);

        var oldestKeptDay = days.Take(Math.Max(1, keepDaily)).LastOrDefault()?.Key;
        if (oldestKeptDay != null && keepWeekly > 0)
        {
            var weeks = auto
                .Where(b => b.TakenUtc.Date < oldestKeptDay.Value)
                .GroupBy(b => (ISOWeek.GetYear(b.TakenUtc), ISOWeek.GetWeekOfYear(b.TakenUtc)))
                .OrderByDescending(g => g.First().TakenUtc)
                .Take(keepWeekly);
            foreach (var week in weeks)
                keep.Add(week.First().Path);
        }

        return auto.Where(b => !keep.Contains(b.Path)).ToList();
    }
}
