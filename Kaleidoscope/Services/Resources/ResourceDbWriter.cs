using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.Data.Sqlite;
using Kaleidoscope.Models.Resources;

namespace Kaleidoscope.Services.Resources;

/// <summary>One enqueued write. Carries the resource being persisted plus history metadata.</summary>
public readonly record struct ResourceWrite
{
    public Resource Resource { get; init; }
    public long ChangeAmount { get; init; }   // 0 means no history row appended
    public SourceKind SourceKind { get; init; }
    public string? SourceDetail { get; init; }
    public ulong ParentOwnerId { get; init; }   // 0 for player owners; owning character's ContentId for retainer/FC owners
}

/// <summary>
/// Drains a pending-writes queue into batched SQLite transactions. Caller is responsible
/// for invoking FlushOnce() periodically (e.g., on framework tick) — this class owns no timer.
/// </summary>
/// <remarks>
/// Writes are never thrown away on a failed flush: the batch goes back to the front of the queue and is retried.
/// The connection is looked up on every flush, so writes keep landing after a database repair reopens it. Flushes
/// are serialized, so batches commit in the order they were queued (an older value can't overwrite a newer one).
/// </remarks>
public sealed partial class ResourceDbWriter : IDisposable
{
    private readonly Func<SqliteConnection?> _connectionProvider;
    private readonly object _queueLock = new();
    private readonly object _flushLock = new();
    private readonly List<ResourceWrite> _pending = new();

    private SqliteConnection? _preparedFor;
    private SqliteCommand? _upsert;
    private SqliteCommand? _historyInsert;

    public const int MaxBatchSize = 5000;
    public const int BackpressureCap = 50_000;

    /// <summary>After this many failed attempts in a row, rows are written one by one so a single bad row can't block the rest.</summary>
    public const int IsolateAfterFailures = 3;

    private long _dbFlushedVersion;
    public long DbFlushedVersion => Volatile.Read(ref _dbFlushedVersion);

    private long _droppedCount;
    /// <summary>Writes discarded: refused at the backpressure cap, or rejected by SQLite on their own when isolated.</summary>
    public long DroppedCount => Interlocked.Read(ref _droppedCount);

    private int _consecutiveFailures;

    private readonly object? _writeLock;

    internal ResourceDbWriter(SqliteConnection openConnection, object? writeLock = null)
        : this(() => openConnection, writeLock)
    {
    }

    /// <param name="connectionProvider">Returns the current writer connection, or null while it is unavailable.</param>
    /// <param name="writeLock">Lock shared with every other writer on that connection.</param>
    internal ResourceDbWriter(Func<SqliteConnection?> connectionProvider, object? writeLock = null)
    {
        _connectionProvider = connectionProvider;
        _writeLock = writeLock;
    }

    public int PendingCount
    {
        get { lock (_queueLock) return _pending.Count; }
    }

    public void Enqueue(ResourceWrite write)
    {
        lock (_queueLock)
        {
            if (_pending.Count >= BackpressureCap)
            {
                Interlocked.Increment(ref _droppedCount);
                return;
            }
            _pending.Add(write);
        }
    }

    /// <summary>
    /// Drain up to <see cref="MaxBatchSize"/> pending writes into a single transaction. Safe to call repeatedly with
    /// no pending writes (no-op). On failure the batch is put back at the front of the queue and the exception
    /// propagates.
    /// </summary>
    public void FlushOnce()
    {
        lock (_flushLock)
        {
            List<ResourceWrite> batch;
            lock (_queueLock)
            {
                if (_pending.Count == 0) return;
                var take = Math.Min(_pending.Count, MaxBatchSize);
                batch = _pending.GetRange(0, take);
                _pending.RemoveRange(0, take);
            }

            try
            {
                if (_writeLock != null)
                {
                    lock (_writeLock)
                        FlushBatch(batch);
                }
                else
                {
                    FlushBatch(batch);
                }
                _consecutiveFailures = 0;
            }
            catch
            {
                _consecutiveFailures++;
                lock (_queueLock)
                    _pending.InsertRange(0, batch);
                throw;
            }
        }
    }

    /// <summary>
    /// Flushes until the queue is empty or <paramref name="timeout"/> passes. Returns how many writes are still
    /// pending (0 when everything was written).
    /// </summary>
    public int FlushAll(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        Exception? last = null;
        while (PendingCount > 0 && DateTime.UtcNow < deadline)
        {
            try
            {
                FlushOnce();
                last = null;
            }
            catch (Exception ex)
            {
                last = ex;
                Thread.Sleep(100);
            }
        }

        var remaining = PendingCount;
        if (remaining > 0 && last != null)
            throw new InvalidOperationException($"{remaining} write(s) still pending: {last.Message}", last);
        return remaining;
    }

    private void FlushBatch(List<ResourceWrite> batch)
    {
        var conn = _connectionProvider();
        if (conn == null || conn.State != System.Data.ConnectionState.Open)
            throw new InvalidOperationException("Database connection is not available; writes kept for retry");
        EnsurePrepared(conn);

        using var tx = conn.BeginTransaction();
        _upsert!.Transaction = tx;
        _historyInsert!.Transaction = tx;

        if (_consecutiveFailures < IsolateAfterFailures)
        {
            foreach (var w in batch)
                WriteOne(w);
        }
        else
        {
            // The whole batch keeps failing: write each row inside its own savepoint and drop only the rows that fail.
            foreach (var w in batch)
            {
                tx.Save("w");
                try
                {
                    WriteOne(w);
                    tx.Release("w");
                }
                catch (SqliteException)
                {
                    tx.Rollback("w");
                    tx.Release("w");
                    Interlocked.Increment(ref _droppedCount);
                }
            }
        }

        tx.Commit();
        Interlocked.Increment(ref _dbFlushedVersion);
    }

    private void WriteOne(ResourceWrite w)
    {
        BindUpsert(w);
        _upsert!.ExecuteNonQuery();

        if (w.ChangeAmount != 0)
        {
            BindHistory(w);
            _historyInsert!.ExecuteNonQuery();
        }
    }

    /// <summary>(Re)creates the prepared commands when the connection changed, e.g. after a repair reopened it.</summary>
    private void EnsurePrepared(SqliteConnection conn)
    {
        if (ReferenceEquals(conn, _preparedFor) && _upsert != null)
            return;
        _upsert?.Dispose();
        _historyInsert?.Dispose();
        _preparedFor = conn;
        PreparedStatements(conn);
    }

    private void PreparedStatements(SqliteConnection conn)
    {
        _upsert = conn.CreateCommand();
        _upsert.CommandText = @"
            INSERT INTO resources (owner_id, owner_kind, parent_owner_id, container, item_id, slot,
                                   quantity, flags, spiritbond, collectability, condition, glamour_id, updated_at)
            VALUES ($oid, $okind, $pid, $cont, $iid, $slot, $qty, $flags, $sb, $col, $cond, $glam, $ts)
            ON CONFLICT(owner_id, owner_kind, container, slot) DO UPDATE SET
                item_id        = excluded.item_id,
                quantity       = excluded.quantity,
                flags          = excluded.flags,
                spiritbond     = excluded.spiritbond,
                collectability = excluded.collectability,
                condition      = excluded.condition,
                glamour_id     = excluded.glamour_id,
                parent_owner_id= excluded.parent_owner_id,
                updated_at     = excluded.updated_at;";

        AddIntParam(_upsert, "$oid");
        AddIntParam(_upsert, "$okind");
        AddIntParam(_upsert, "$pid");
        AddIntParam(_upsert, "$cont");
        AddIntParam(_upsert, "$iid");
        AddIntParam(_upsert, "$slot");
        AddIntParam(_upsert, "$qty");
        AddIntParam(_upsert, "$flags");
        AddIntParam(_upsert, "$sb");
        AddIntParam(_upsert, "$col");
        AddIntParam(_upsert, "$cond");
        AddIntParam(_upsert, "$glam");
        AddIntParam(_upsert, "$ts");

        _historyInsert = conn.CreateCommand();
        _historyInsert.CommandText = @"
            INSERT INTO resource_history (owner_id, owner_kind, container, item_id, timestamp,
                                          quantity, change_amount, source_kind, source_detail)
            VALUES ($oid, $okind, $cont, $iid, $ts, $qty, $chg, $sk, $sd);";

        AddIntParam(_historyInsert, "$oid");
        AddIntParam(_historyInsert, "$okind");
        AddIntParam(_historyInsert, "$cont");
        AddIntParam(_historyInsert, "$iid");
        AddIntParam(_historyInsert, "$ts");
        AddIntParam(_historyInsert, "$qty");
        AddIntParam(_historyInsert, "$chg");
        AddIntParam(_historyInsert, "$sk");
        _historyInsert.Parameters.Add("$sd", SqliteType.Text);
    }

    private static void AddIntParam(SqliteCommand cmd, string name) =>
        cmd.Parameters.Add(name, SqliteType.Integer);

    private void BindUpsert(ResourceWrite w)
    {
        var r = w.Resource;
        var k = ResourceCatalog.NormalizeKey(r.Key);   // counters never share a primary-key slot
        _upsert!.Parameters["$oid"].Value   = (long)k.OwnerId;
        _upsert.Parameters["$okind"].Value  = (int)k.OwnerKind;
        _upsert.Parameters["$pid"].Value    = (long)w.ParentOwnerId;
        _upsert.Parameters["$cont"].Value   = (int)k.Container;
        _upsert.Parameters["$iid"].Value    = (long)k.ItemId;
        _upsert.Parameters["$slot"].Value   = (int)k.Slot;
        _upsert.Parameters["$qty"].Value    = r.Quantity;
        _upsert.Parameters["$flags"].Value  = (int)r.Flags;
        _upsert.Parameters["$sb"].Value     = r.Spiritbond;
        _upsert.Parameters["$col"].Value    = r.Collectability;
        _upsert.Parameters["$cond"].Value   = r.Condition;
        _upsert.Parameters["$glam"].Value   = (long)r.GlamourId;
        _upsert.Parameters["$ts"].Value     = r.UpdatedAt.Ticks;
    }

    private void BindHistory(ResourceWrite w)
    {
        var r = w.Resource;
        var k = r.Key;
        _historyInsert!.Parameters["$oid"].Value   = (long)k.OwnerId;
        _historyInsert.Parameters["$okind"].Value  = (int)k.OwnerKind;
        _historyInsert.Parameters["$cont"].Value   = (int)k.Container;
        _historyInsert.Parameters["$iid"].Value    = (long)k.ItemId;
        _historyInsert.Parameters["$ts"].Value     = r.UpdatedAt.Ticks;
        _historyInsert.Parameters["$qty"].Value    = r.Quantity;
        _historyInsert.Parameters["$chg"].Value    = w.ChangeAmount;
        _historyInsert.Parameters["$sk"].Value     = (int)w.SourceKind;
        _historyInsert.Parameters["$sd"].Value     = (object?)w.SourceDetail ?? DBNull.Value;
    }

    public void Dispose()
    {
        lock (_flushLock)
        {
            _upsert?.Dispose();
            _historyInsert?.Dispose();
            _upsert = null;
            _historyInsert = null;
            _preparedFor = null;
        }
    }
}
