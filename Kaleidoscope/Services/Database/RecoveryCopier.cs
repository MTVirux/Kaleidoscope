using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Kaleidoscope.Services.Database;

/// <summary>Outcome of copying one table during recovery.</summary>
public sealed record TableRecovery(string Table, long RowsCopied, long RowsRejected, int DamagedRanges, string? Error);

/// <summary>Outcome of a whole recovery copy.</summary>
public sealed record RecoveryReport(IReadOnlyList<TableRecovery> Tables)
{
    /// <summary>Tables that were copied completely, without a read error.</summary>
    public int TablesRecovered => Tables.Count(t => t.Error == null && t.DamagedRanges == 0);

    /// <summary>Tables with at least one unreadable part (their readable rows are still copied).</summary>
    public int TablesFailed => Tables.Count - TablesRecovered;

    public string Details
    {
        get
        {
            var sb = new StringBuilder();
            foreach (var t in Tables)
            {
                sb.Append($"  {t.Table}: {t.RowsCopied:N0} rows recovered");
                if (t.DamagedRanges > 0) sb.Append($", {t.DamagedRanges} unreadable range(s) skipped");
                if (t.RowsRejected > 0) sb.Append($", {t.RowsRejected:N0} row(s) rejected");
                if (t.Error != null) sb.Append($" — {t.Error}");
                sb.AppendLine();
            }
            return sb.ToString();
        }
    }
}

/// <summary>
/// Copies every readable row of a damaged SQLite database into a fresh file. Dalamud-free so the test project
/// can compile it.
/// </summary>
/// <remarks>
/// The previous copy read each table in one pass inside one transaction: the first unreadable page threw out of
/// the loop, the transaction was disposed uncommitted, and every row already copied from that table was lost,
/// along with all rows after the damage. This copy reads tables in rowid order in chunks, commits each chunk,
/// and when a read fails it probes forward for the next readable rowid and carries on from there.
/// </remarks>
public static class RecoveryCopier
{
    private const int ChunkSize = 5000;
    private const int MaxDamagedRanges = 10_000;
    private const string RowidAlias = "kaleidoscope_recovery_rowid";

    public static RecoveryReport Copy(string sourcePath, string destPath)
    {
        var tables = new List<TableRecovery>();

        // Pooling=false so closing releases the OS file handles at once; the caller moves these files next.
        using var src = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = sourcePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        using var dst = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = destPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        src.Open();
        dst.Open();

        Exec(dst, "PRAGMA journal_mode = WAL");
        Exec(dst, "PRAGMA foreign_keys = OFF");

        var schema = new List<(string Type, string Name, string Sql)>();
        using (var cmd = src.CreateCommand())
        {
            cmd.CommandText = "SELECT type, name, sql FROM sqlite_master WHERE sql IS NOT NULL AND name NOT LIKE 'sqlite_%' ORDER BY type DESC, name";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                schema.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
        }

        foreach (var (_, name, sql) in schema.Where(s => s.Type == "table"))
        {
            try
            {
                Exec(dst, sql);
            }
            catch (Exception ex)
            {
                tables.Add(new TableRecovery(name, 0, 0, 0, $"could not create table: {ex.Message}"));
                continue;
            }

            tables.Add(CopyTable(src, dst, name, sql));
        }

        // Indexes, views and triggers after the data, so inserts don't pay for them. Best effort: an index that
        // fails (e.g. UNIQUE over rows recovered twice) only costs speed.
        foreach (var (_, _, sql) in schema.Where(s => s.Type != "table"))
        {
            try { Exec(dst, sql); }
            catch { /* best effort */ }
        }

        Exec(dst, "PRAGMA foreign_keys = ON");
        // Fold the WAL into the file so the result is one self-contained database.
        Exec(dst, "PRAGMA wal_checkpoint(TRUNCATE)");

        dst.Close();
        src.Close();
        return new RecoveryReport(tables);
    }

    /// <summary>Copies one table's readable rows. Never throws for read errors; they are reported instead.</summary>
    public static TableRecovery CopyTable(SqliteConnection src, SqliteConnection dst, string table, string createSql)
    {
        if (createSql.Contains("WITHOUT ROWID", StringComparison.OrdinalIgnoreCase))
            return CopyWithoutRowid(src, dst, table);

        long copied = 0, rejected = 0;
        var damaged = 0;
        string? error = null;

        long? maxRowid = null;
        try { maxRowid = ScalarLong(src, $"SELECT MAX(rowid) FROM [{table}]"); }
        catch (SqliteException) { /* the last page is damaged: probe without an upper bound */ }

        var after = long.MinValue;   // copy rows with rowid > after
        while (true)
        {
            var (read, last, failure) = CopyChunk(src, dst, table, after, ref copied, ref rejected);
            if (read > 0)
                after = last;

            if (failure == null)
            {
                if (read < ChunkSize) break;   // end of table
                continue;
            }

            // Unreadable rows: find the next rowid that can be read and continue from there.
            if (++damaged > MaxDamagedRanges)
            {
                error = $"gave up after {MaxDamagedRanges} unreadable ranges: {failure.Message}";
                break;
            }
            var resume = FindReadableStart(src, table, after, maxRowid);
            if (resume == null)
            {
                error = $"stopped at an unreadable part after rowid {after}: {failure.Message}";
                break;
            }
            after = resume.Value - 1;
        }

        return new TableRecovery(table, copied, rejected, damaged, error);
    }

    /// <summary>Copies up to <see cref="ChunkSize"/> rows with rowid &gt; <paramref name="after"/> and commits them.</summary>
    private static (int Read, long LastRowid, SqliteException? Failure) CopyChunk(
        SqliteConnection src, SqliteConnection dst, string table, long after, ref long copied, ref long rejected)
    {
        var read = 0;
        var lastRowid = after;
        SqliteException? failure = null;

        using var tx = dst.BeginTransaction();
        try
        {
            using var select = src.CreateCommand();
            select.CommandText = $"SELECT rowid AS {RowidAlias}, * FROM [{table}] WHERE rowid > $after ORDER BY rowid LIMIT {ChunkSize}";
            select.Parameters.AddWithValue("$after", after);
            using var reader = select.ExecuteReader();

            using var insert = dst.CreateCommand();
            insert.Transaction = tx;
            var columns = Enumerable.Range(1, reader.FieldCount - 1).Select(reader.GetName).ToList();
            insert.CommandText = $"INSERT OR IGNORE INTO [{table}] ({string.Join(", ", columns.Select(c => $"[{c}]"))}) " +
                                 $"VALUES ({string.Join(", ", columns.Select((_, i) => $"$p{i}"))})";
            var parameters = columns.Select((_, i) => insert.Parameters.Add($"$p{i}", SqliteType.Blob)).ToArray();

            while (reader.Read())
            {
                // Read the whole row first: a read error here ends the chunk (handled below), an insert
                // error only rejects this row.
                var rowid = reader.GetInt64(0);
                for (var i = 0; i < parameters.Length; i++)
                {
                    parameters[i].SqliteType = TypeOf(reader, i + 1);
                    parameters[i].Value = reader.IsDBNull(i + 1) ? DBNull.Value : reader.GetValue(i + 1);
                }
                read++;
                lastRowid = rowid;

                try
                {
                    if (insert.ExecuteNonQuery() > 0) copied++;
                    else rejected++;
                }
                catch (SqliteException)
                {
                    rejected++;
                }
            }
        }
        catch (SqliteException ex)
        {
            failure = ex;   // keep the rows read before the damage: they are committed below
        }

        tx.Commit();
        return (read, lastRowid, failure);
    }

    /// <summary>
    /// Finds the smallest rowid after <paramref name="after"/> from which the table can be read again: probes
    /// forward with growing steps, then narrows back so as few readable rows as possible are skipped.
    /// </summary>
    private static long? FindReadableStart(SqliteConnection src, string table, long after, long? maxRowid)
    {
        long? Probe(long start)
        {
            try
            {
                using var cmd = src.CreateCommand();
                cmd.CommandText = $"SELECT rowid FROM [{table}] WHERE rowid >= $s ORDER BY rowid LIMIT 2";
                cmd.Parameters.AddWithValue("$s", start);
                using var r = cmd.ExecuteReader();
                if (!r.Read()) return long.MaxValue;   // readable, but nothing left
                var first = r.GetInt64(0);
                r.Read();                              // touch the next row too, so a damaged neighbour shows up here
                return first;
            }
            catch (SqliteException)
            {
                return null;
            }
        }

        long failedAt = after + 1;
        long step = 1;
        long okAt;
        while (true)
        {
            if (failedAt > long.MaxValue - step) return null;
            var candidate = failedAt + step;
            if (maxRowid.HasValue && candidate > maxRowid.Value) return null;
            if (step > (1L << 48)) return null;
            if (Probe(candidate) is { } found)
            {
                if (found == long.MaxValue) return null;
                okAt = candidate;
                break;
            }
            failedAt = candidate;
            step *= 2;
        }

        // Narrow (failedAt, okAt] to the smallest start that reads.
        while (okAt - failedAt > 1)
        {
            var mid = failedAt + (okAt - failedAt) / 2;
            if (Probe(mid) is { } found && found != long.MaxValue) okAt = mid;
            else failedAt = mid;
        }

        return Probe(okAt) is { } first && first != long.MaxValue ? first : okAt;
    }

    private static TableRecovery CopyWithoutRowid(SqliteConnection src, SqliteConnection dst, string table)
    {
        long copied = 0, rejected = 0;
        string? error = null;
        var tx = dst.BeginTransaction();
        try
        {
            using var select = src.CreateCommand();
            select.CommandText = $"SELECT * FROM [{table}]";
            using var reader = select.ExecuteReader();
            using var insert = dst.CreateCommand();
            var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
            insert.CommandText = $"INSERT OR IGNORE INTO [{table}] ({string.Join(", ", columns.Select(c => $"[{c}]"))}) " +
                                 $"VALUES ({string.Join(", ", columns.Select((_, i) => $"$p{i}"))})";
            var parameters = columns.Select((_, i) => insert.Parameters.Add($"$p{i}", SqliteType.Blob)).ToArray();

            var inChunk = 0;
            while (reader.Read())
            {
                for (var i = 0; i < parameters.Length; i++)
                {
                    parameters[i].SqliteType = TypeOf(reader, i);
                    parameters[i].Value = reader.IsDBNull(i) ? DBNull.Value : reader.GetValue(i);
                }
                insert.Transaction = tx;
                try
                {
                    if (insert.ExecuteNonQuery() > 0) copied++;
                    else rejected++;
                }
                catch (SqliteException)
                {
                    rejected++;
                }

                if (++inChunk == ChunkSize)
                {
                    tx.Commit();
                    tx.Dispose();
                    tx = dst.BeginTransaction();
                    inChunk = 0;
                }
            }
        }
        catch (SqliteException ex)
        {
            error = $"stopped at an unreadable part: {ex.Message}";
        }
        finally
        {
            tx.Commit();
            tx.Dispose();
        }

        return new TableRecovery(table, copied, rejected, error == null ? 0 : 1, error);
    }

    private static SqliteType TypeOf(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return SqliteType.Text;
        return reader.GetFieldType(ordinal) switch
        {
            var t when t == typeof(long) => SqliteType.Integer,
            var t when t == typeof(double) => SqliteType.Real,
            var t when t == typeof(byte[]) => SqliteType.Blob,
            _ => SqliteType.Text,
        };
    }

    private static long? ScalarLong(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var v = cmd.ExecuteScalar();
        return v is long l ? l : null;
    }

    private static void Exec(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
