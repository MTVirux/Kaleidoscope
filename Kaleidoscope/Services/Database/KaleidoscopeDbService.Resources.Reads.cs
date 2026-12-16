using System.Collections.Generic;
using Kaleidoscope.Models.Inventory;
using Kaleidoscope.Models.Resources;

namespace Kaleidoscope.Services.Database;

public sealed partial class KaleidoscopeDbService
{
    /// <summary>
    /// Insert or update the human-readable name for an owner (player character or retainer).
    /// Called from capture sources when they observe an owner whose name is known.
    /// </summary>
    public void UpsertOwnerName(ulong ownerId, Kaleidoscope.Models.Resources.OwnerKind ownerKind, string name, string? world = null)
    {
        if (ownerId == 0 || string.IsNullOrEmpty(name)) return;
        ExecuteWrite("UpsertOwnerName", conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                    INSERT INTO owner_names (owner_id, owner_kind, name, world, updated_at)
                    VALUES ($oid, $okind, $n, $w, $ts)
                    ON CONFLICT(owner_id, owner_kind) DO UPDATE SET
                        name       = excluded.name,
                        world      = COALESCE(excluded.world, owner_names.world),
                        updated_at = excluded.updated_at;";
            cmd.Parameters.AddWithValue("$oid", (long)ownerId);
            cmd.Parameters.AddWithValue("$okind", (int)ownerKind);
            cmd.Parameters.AddWithValue("$n", name);
            cmd.Parameters.AddWithValue("$w", (object?)world ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ts", DateTime.UtcNow.Ticks);
            cmd.ExecuteNonQuery();
        });
    }

    /// <summary>
    /// Read all inventory data from the new resources table, grouped into legacy
    /// InventoryCacheEntry shape. Used by InventoryCacheService when UseUnifiedResources
    /// is enabled. Excludes synthetic rows (Container ≥ 40000) — legacy entry shape
    /// doesn't carry them — except the SpecialPlayer/Gil row which becomes the Gil field and
    /// the Glamour Dresser / Armoire rows (40000/40001), which become the display-only
    /// GlamourStorageItems list. Free Company chest rows become FreeCompany entries.
    /// </summary>
    public List<InventoryCacheEntry> GetAllInventoryCachesFromResources()
    {
        return ExecuteRead("GetAllInventoryCachesFromResources", new List<InventoryCacheEntry>(), conn =>
        {
            var result = new Dictionary<(ulong OwnerId, OwnerKind Kind), InventoryCacheEntry>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                    SELECT r.owner_id, r.owner_kind, r.parent_owner_id, r.container, r.item_id, r.slot,
                           r.quantity, r.flags, r.spiritbond, r.collectability, r.condition, r.glamour_id, r.updated_at,
                           n.name, n.world
                    FROM resources r
                    LEFT JOIN owner_names n ON n.owner_id = r.owner_id AND n.owner_kind = r.owner_kind
                    WHERE (r.container <= 40001 OR (r.container = 90000 AND r.item_id = $gilId))
                      AND NOT (r.owner_kind = 1 AND r.owner_id = 0)
                    ORDER BY r.owner_kind, r.owner_id, r.container, r.slot";
            cmd.Parameters.AddWithValue("$gilId", (long)Kaleidoscope.Services.Resources.ResourceCatalog.GilItemId);
            ReadResourcesIntoEntries(cmd, result);
            return new List<InventoryCacheEntry>(result.Values);
        });
    }

    /// <summary>
    /// Same as GetAllInventoryCachesFromResources but filtered to the given character
    /// and their retainers (via parent_owner_id).
    /// </summary>
    public List<InventoryCacheEntry> GetAllInventoryCachesFromResources(ulong characterId)
    {
        return ExecuteRead("GetAllInventoryCachesFromResources(characterId)", new List<InventoryCacheEntry>(), conn =>
        {
            var result = new Dictionary<(ulong OwnerId, OwnerKind Kind), InventoryCacheEntry>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                    SELECT r.owner_id, r.owner_kind, r.parent_owner_id, r.container, r.item_id, r.slot,
                           r.quantity, r.flags, r.spiritbond, r.collectability, r.condition, r.glamour_id, r.updated_at,
                           n.name, n.world
                    FROM resources r
                    LEFT JOIN owner_names n ON n.owner_id = r.owner_id AND n.owner_kind = r.owner_kind
                    WHERE (r.container <= 40001 OR (r.container = 90000 AND r.item_id = $gilId))
                      AND (r.owner_id = $cid OR r.parent_owner_id = $cid)
                      AND NOT (r.owner_kind = 1 AND r.owner_id = 0)
                    ORDER BY r.owner_kind, r.owner_id, r.container, r.slot";
            cmd.Parameters.AddWithValue("$gilId", (long)Kaleidoscope.Services.Resources.ResourceCatalog.GilItemId);
            cmd.Parameters.AddWithValue("$cid", (long)characterId);
            ReadResourcesIntoEntries(cmd, result);
            return new List<InventoryCacheEntry>(result.Values);
        });
    }

    /// <summary>
    /// Shared row-reader for both GetAllInventoryCachesFromResources overloads. Mutates
    /// the provided dictionary in place: groups rows into entries by (OwnerId, OwnerKind),
    /// promotes gil rows into the entry's Gil field, puts Glamour Dresser / Armoire rows into
    /// GlamourStorageItems, and converts the remaining rows into InventoryItemSnapshot entries.
    /// Shaping rules are shared with ResourceToLegacyAdapter.
    /// </summary>
    private static void ReadResourcesIntoEntries(
        Microsoft.Data.Sqlite.SqliteCommand cmd,
        Dictionary<(ulong OwnerId, OwnerKind Kind), InventoryCacheEntry> result)
    {
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var ownerId = (ulong)r.GetInt64(0);
            var ownerKind = (OwnerKind)r.GetInt32(1);
            var parentId = (ulong)r.GetInt64(2);
            var container = r.GetInt32(3);
            var itemId = (uint)r.GetInt64(4);
            var slot = (short)r.GetInt32(5);
            var qty = r.GetInt64(6);
            var flags = (ResourceFlags)r.GetInt32(7);
            var sb = (ushort)r.GetInt32(8);
            var col = (ushort)r.GetInt32(9);
            var cond = (ushort)r.GetInt32(10);
            var glam = (uint)r.GetInt64(11);
            var ts = new DateTime(r.GetInt64(12), DateTimeKind.Utc);

            var key = (ownerId, ownerKind);
            if (!result.TryGetValue(key, out var entry))
            {
                entry = new InventoryCacheEntry
                {
                    CharacterId = ownerKind == OwnerKind.Player ? ownerId : parentId,
                    RetainerId = ownerKind == OwnerKind.Retainer ? ownerId : 0,
                    FreeCompanyId = ownerKind == OwnerKind.FreeCompany ? ownerId : 0,
                    SourceType = Resources.Adapters.ResourceToLegacyAdapter.SourceTypeFor(ownerKind),
                    UpdatedAt = ts,
                    Name = r.IsDBNull(13) ? null : r.GetString(13),
                    World = r.IsDBNull(14) ? null : r.GetString(14),
                };
                result[key] = entry;
            }

            // Gil rows: player gil lives in Container.SpecialPlayer (90000), retainer gil in
            // Container.RetainerGil (12000), FC gil in Container.FreeCompanyGil (22000). All populate
            // the entry's Gil field, not Items.
            if (Resources.Adapters.ResourceToLegacyAdapter.IsGilRow(container, itemId))
            {
                entry.Gil = qty;
                continue;
            }

            var items = Resources.Adapters.ResourceToLegacyAdapter.IsGlamourStorage(container)
                ? entry.GlamourStorageItems
                : entry.Items;
            items.Add(new InventoryItemSnapshot
            {
                ItemId = itemId,
                Quantity = (int)qty,
                IsHq = (flags & ResourceFlags.HQ) != 0,
                IsCollectable = (flags & ResourceFlags.Collectable) != 0,
                Slot = slot,
                ContainerType = (uint)container,
                SpiritbondOrCollectability = (flags & ResourceFlags.Collectable) != 0 ? col : sb,
                Condition = cond,
                GlamourId = glam,
            });
        }
    }

    /// <summary>
    /// Sum quantity for an item across all retainers belonging to a character.
    /// Mirrors legacy GetRetainerItemCount.
    /// </summary>
    public long GetTotalRetainerItemFromResources(ulong characterId, uint itemId)
    {
        return ExecuteRead("GetTotalRetainerItemFromResources", 0L, conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                    SELECT COALESCE(SUM(quantity), 0)
                    FROM resources
                    WHERE owner_kind = 1 AND parent_owner_id = $cid AND item_id = $iid";
            cmd.Parameters.AddWithValue("$cid", (long)characterId);
            cmd.Parameters.AddWithValue("$iid", (long)itemId);
            var v = cmd.ExecuteScalar();
            return v != null && v != DBNull.Value ? (long)v : 0;
        });
    }

    /// <summary>
    /// Per-item totals across all owners (or filtered to one character/item).
    /// Mirrors legacy GetItemCountSummary.
    /// </summary>
    public Dictionary<uint, long> GetItemCountSummaryFromResources(ulong? characterId = null, uint? itemId = null)
    {
        var result = new Dictionary<uint, long>();
        return ExecuteRead("GetItemCountSummaryFromResources", result, conn =>
        {
            using var cmd = conn.CreateCommand();
            var sql = "SELECT item_id, SUM(quantity) FROM resources WHERE container < 40000";
            if (characterId.HasValue)
            {
                sql += " AND (owner_id = $cid OR parent_owner_id = $cid)";
                cmd.Parameters.AddWithValue("$cid", (long)characterId.Value);
            }
            if (itemId.HasValue)
            {
                sql += " AND item_id = $iid";
                cmd.Parameters.AddWithValue("$iid", (long)itemId.Value);
            }
            sql += " GROUP BY item_id";
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                result[(uint)r.GetInt64(0)] = r.GetInt64(1);
            return result;
        });
    }

    /// <summary>
    /// Distinct retainer owner ids whose parent is the given character. Used by
    /// ItemCountHistoryService to attribute retainer-owned counts to the character's series.
    /// </summary>
    public List<ulong> GetRetainerIdsForCharacter(ulong characterId)
    {
        var result = new List<ulong>();
        return ExecuteRead("GetRetainerIdsForCharacter", result, conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                    SELECT DISTINCT owner_id FROM resources
                    WHERE owner_kind = 1 AND parent_owner_id = $cid AND owner_id != 0";
            cmd.Parameters.AddWithValue("$cid", (long)characterId);
            using var r = cmd.ExecuteReader();
            while (r.Read()) result.Add((ulong)r.GetInt64(0));
            return result;
        });
    }

    /// <summary>
    /// All historical points for a given (item, owner, container) tuple, optionally filtered
    /// to points after a timestamp. Returns (timestamp, quantity) tuples ordered by timestamp.
    /// Used by TimeSeriesCacheService when UseUnifiedResources is enabled.
    /// </summary>
    public List<(long Timestamp, long Value)> GetHistoryPoints(uint itemId, ulong ownerId, int container, DateTime? since = null)
    {
        var result = new List<(long, long)>();
        return ExecuteRead("GetHistoryPoints", result, conn =>
        {
            using var cmd = conn.CreateCommand();
            var sql = @"
                    SELECT timestamp, quantity FROM resource_history
                    WHERE item_id = $iid AND owner_id = $oid AND container = $cont";
            cmd.Parameters.AddWithValue("$iid", (long)itemId);
            cmd.Parameters.AddWithValue("$oid", (long)ownerId);
            cmd.Parameters.AddWithValue("$cont", container);
            if (since.HasValue)
            {
                sql += " AND timestamp >= $since";
                cmd.Parameters.AddWithValue("$since", since.Value.Ticks);
            }
            sql += " ORDER BY timestamp";
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            while (r.Read()) result.Add((r.GetInt64(0), r.GetInt64(1)));
            return result;
        });
    }

    /// <summary>
    /// All historical points for an (item, container) pair across every owner, ordered by owner
    /// then timestamp. One indexed query, unlike discovering owners first and reading each series.
    /// </summary>
    public List<(ulong OwnerId, long Timestamp, long Value)> GetHistoryPointsForAllOwners(uint itemId, int container, DateTime? since = null)
    {
        var result = new List<(ulong, long, long)>();
        return ExecuteRead("GetHistoryPointsForAllOwners", result, conn =>
        {
            using var cmd = conn.CreateCommand();
            var sql = @"
                    SELECT owner_id, timestamp, quantity FROM resource_history
                    WHERE item_id = $iid AND container = $cont AND owner_id != 0";
            cmd.Parameters.AddWithValue("$iid", (long)itemId);
            cmd.Parameters.AddWithValue("$cont", container);
            if (since.HasValue)
            {
                sql += " AND timestamp >= $since";
                cmd.Parameters.AddWithValue("$since", since.Value.Ticks);
            }
            sql += " ORDER BY owner_id, timestamp";
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            while (r.Read()) result.Add(((ulong)r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)));
            return result;
        });
    }

    /// <summary>
    /// Most recent quantity per owner for an (item, container) pair. Walks the distinct owners of the
    /// item through idx_history_item_time and seeks each owner's newest row, so the cost scales with
    /// the number of owners rather than the number of history rows.
    /// </summary>
    public Dictionary<ulong, long> GetLatestHistoryValuesForAllOwners(uint itemId, int container)
    {
        var result = new Dictionary<ulong, long>();
        return ExecuteRead("GetLatestHistoryValuesForAllOwners", result, conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                    WITH RECURSIVE owners(owner_id) AS (
                        SELECT MIN(owner_id) FROM resource_history WHERE item_id = $iid
                        UNION ALL
                        SELECT (SELECT MIN(owner_id) FROM resource_history
                                WHERE item_id = $iid AND owner_id > owners.owner_id)
                        FROM owners WHERE owners.owner_id IS NOT NULL
                    )
                    SELECT owner_id, quantity FROM (
                        SELECT owner_id,
                               (SELECT h.quantity FROM resource_history h
                                WHERE h.item_id = $iid AND h.owner_id = owners.owner_id AND h.container = $cont
                                ORDER BY h.timestamp DESC LIMIT 1) AS quantity
                        FROM owners WHERE owner_id IS NOT NULL AND owner_id != 0
                    )
                    WHERE quantity IS NOT NULL";
            cmd.Parameters.AddWithValue("$iid", (long)itemId);
            cmd.Parameters.AddWithValue("$cont", container);
            using var r = cmd.ExecuteReader();
            while (r.Read()) result[(ulong)r.GetInt64(0)] = r.GetInt64(1);
            return result;
        });
    }

    /// <summary>
    /// Most recent quantity for a (item, owner, container) tuple, or null if no data.
    /// Used by callers that only care about the current value.
    /// </summary>
    public long? GetLatestHistoryValue(uint itemId, ulong ownerId, int container)
    {
        return ExecuteRead<long?>("GetLatestHistoryValue", null, conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                    SELECT quantity FROM resource_history
                    WHERE item_id = $iid AND owner_id = $oid AND container = $cont
                    ORDER BY timestamp DESC LIMIT 1";
            cmd.Parameters.AddWithValue("$iid", (long)itemId);
            cmd.Parameters.AddWithValue("$oid", (long)ownerId);
            cmd.Parameters.AddWithValue("$cont", container);
            var v = cmd.ExecuteScalar();
            return v != null && v != DBNull.Value ? (long?)(long)v : null;
        });
    }

    /// <summary>
    /// One-shot cleanup: the Phase 1 migration backfilled retainer gil into Container.SpecialPlayer
    /// (synthetic = 90000) rows owned by retainers. The new live pipeline writes retainer gil under
    /// Container.RetainerGil (12000). Without this purge, both rows coexist and aggregate-by-owner-
    /// kind double-counts the retainer gil.
    /// </summary>
    public int PurgeStaleRetainerGilRows()
    {
        return ExecuteWrite("PurgeStaleRetainerGilRows", 0, conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"DELETE FROM resources WHERE owner_kind = 1 AND container = 90000 AND item_id = $gilId";
            cmd.Parameters.AddWithValue("$gilId", (long)Resources.ResourceCatalog.GilItemId);
            return cmd.ExecuteNonQuery();
        });
    }

    /// <summary>
    /// Removes legacy retainer rows with owner_id=0 left by the v5→v6 backfill. Returns rows removed
    /// across resources + resource_history.
    /// </summary>
    public int PurgeZeroOwnerRetainerRows()
    {
        return ExecuteWrite("PurgeZeroOwnerRetainerRows", 0, conn =>
        {
            int removed = 0;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"DELETE FROM resources WHERE owner_kind = 1 AND owner_id = 0";
                removed += cmd.ExecuteNonQuery();
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"DELETE FROM resource_history WHERE owner_kind = 1 AND owner_id = 0";
                removed += cmd.ExecuteNonQuery();
            }
            return removed;
        });
    }

    /// <summary>
    /// Read every row from the resources table and apply it to the given ResourceStore.
    /// Used at startup to pre-populate the in-memory store with offline character data
    /// (since the new capture pipeline only fires for the active character + open retainers).
    /// </summary>
    public int LoadAllResourcesInto(Kaleidoscope.Services.Resources.ResourceStore store)
    {
        var loaded = 0;
        return ExecuteRead("LoadAllResourcesInto", loaded, conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                    SELECT owner_id, owner_kind, container, item_id, slot,
                           quantity, flags, spiritbond, collectability, condition, glamour_id, updated_at
                    FROM resources
                    ORDER BY updated_at";   // oldest first, so the newest row wins if two map to one key
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                    var resource = new Kaleidoscope.Models.Resources.Resource
                    {
                        // Normalized so a counter row still on a shared slot (written before counters got
                        // their own slots) loads under the same key the live capture now uses.
                        Key = Resources.ResourceCatalog.NormalizeKey(new Kaleidoscope.Models.Resources.ResourceKey
                        {
                            OwnerId   = (ulong)r.GetInt64(0),
                            OwnerKind = (Kaleidoscope.Models.Resources.OwnerKind)r.GetInt32(1),
                            Container = (Kaleidoscope.Models.Resources.Container)r.GetInt32(2),
                            ItemId    = (uint)r.GetInt64(3),
                            Slot      = (short)r.GetInt32(4),
                        }),
                        Quantity = r.GetInt64(5),
                        Flags = (Kaleidoscope.Models.Resources.ResourceFlags)r.GetInt32(6),
                        Spiritbond = (ushort)r.GetInt32(7),
                        Collectability = (ushort)r.GetInt32(8),
                        Condition = (ushort)r.GetInt32(9),
                        GlamourId = (uint)r.GetInt64(10),
                        UpdatedAt = new DateTime(r.GetInt64(11), DateTimeKind.Utc),
                    };
                store.ApplyWithAggregate(resource);
                loaded++;
            }
            return loaded;
        });
    }

    /// <summary>
    /// Per-character sum of their retainers' gil. Used by the Retainer Gil currency column
    /// in the data table. Requires parent_owner_id to be correctly populated on retainer rows
    /// (Phase 3.5 fix ensures this for live captures; AR seed paths must also set it).
    /// </summary>
    public Dictionary<ulong, long> GetRetainerGilPerCharacter()
    {
        var result = new Dictionary<ulong, long>();
        return ExecuteRead("GetRetainerGilPerCharacter", result, conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                    SELECT parent_owner_id, COALESCE(SUM(quantity), 0)
                    FROM resources
                    WHERE owner_kind = 1
                      AND container = 12000
                      AND item_id = $gilId
                      AND parent_owner_id != 0
                    GROUP BY parent_owner_id";
            cmd.Parameters.AddWithValue("$gilId", (long)Resources.ResourceCatalog.GilItemId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                result[(ulong)r.GetInt64(0)] = r.GetInt64(1);
            }
            return result;
        });
    }

    /// <summary>
    /// Per-character Free Company gil for the FC gil column. FC gil is stored once per FC
    /// (owner_kind = FreeCompany, owner_id = FC id) with parent_owner_id set to the character who
    /// last saw it change — live from MemoryPoller / FreeCompanyChestCapture, or AutoRetainer's FC
    /// holder for imported values — so each FC's gil appears on exactly one character. If a
    /// character is the parent of several FCs (they changed FC), the most recently updated one wins.
    /// </summary>
    public Dictionary<ulong, long> GetFreeCompanyGilPerCharacter()
    {
        var result = new Dictionary<ulong, long>();
        return ExecuteRead("GetFreeCompanyGilPerCharacter", result, conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                    SELECT parent_owner_id, quantity
                    FROM resources
                    WHERE owner_kind = $okind
                      AND container = $cont
                      AND item_id = $gilId
                      AND parent_owner_id != 0
                    ORDER BY updated_at";
            cmd.Parameters.AddWithValue("$okind", (int)OwnerKind.FreeCompany);
            cmd.Parameters.AddWithValue("$cont", (int)Container.FreeCompanyGil);
            cmd.Parameters.AddWithValue("$gilId", (long)Resources.ResourceCatalog.GilItemId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                result[(ulong)r.GetInt64(0)] = r.GetInt64(1);
            return result;
        });
    }

    /// <summary>
    /// Per-character sum of an item across the player's containers AND their retainers'
    /// containers. Used for item-bearing TrackedDataTypes like Ventures and Crystals where
    /// the value spans multiple owners + multiple item IDs.
    /// </summary>
    public Dictionary<ulong, long> GetItemSumPerCharacterIncludingRetainers(IEnumerable<uint> itemIds)
    {
        var ids = itemIds.Select(id => (long)id).ToList();
        if (ids.Count == 0) return new Dictionary<ulong, long>();

        var result = new Dictionary<ulong, long>();
        return ExecuteRead("GetItemSumPerCharacterIncludingRetainers", result, conn =>
        {
            using var cmd = conn.CreateCommand();
            var inClause = AddParameterizedInClause(cmd, ids);
            cmd.CommandText = $@"
                    SELECT
                        CASE owner_kind WHEN 0 THEN owner_id ELSE parent_owner_id END AS character_id,
                        COALESCE(SUM(quantity), 0) AS total
                    FROM resources
                    WHERE item_id IN ({inClause})
                      AND (owner_kind = 0 OR (owner_kind = 1 AND parent_owner_id != 0))
                    GROUP BY character_id
                    HAVING character_id != 0";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                result[(ulong)r.GetInt64(0)] = r.GetInt64(1);
            }
            return result;
        });
    }

    /// <summary>
    /// Per-character latest value for a single (item, container) — scoped to OwnerKind.Player.
    /// Used for player-only currencies (Gil, MGP, Wolf Marks, Allied Seals, all Currency-container
    /// items like Tomestones/Scrips/GC Seals/etc.).
    /// </summary>
    /// <summary>
    /// Per-character FC credits from the resources table (current state, last-write-wins), scoped to
    /// OwnerKind.FreeCompany. FC credits are keyed by the holding character's content id, so owner_id
    /// is the character id. Used instead of the timestamp-ordered history path so a stale live point
    /// doesn't shadow an imported AutoRetainer value that carries an older timestamp.
    /// </summary>
    public Dictionary<ulong, long> GetFreeCompanyCreditsPerCharacter()
    {
        var result = new Dictionary<ulong, long>();

        return ExecuteRead("GetFreeCompanyCreditsPerCharacter", result, conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                    SELECT owner_id, COALESCE(SUM(quantity), 0)
                    FROM resources
                    WHERE owner_kind = $okind AND item_id = $iid AND container = $cont
                    GROUP BY owner_id";
            cmd.Parameters.AddWithValue("$okind", (int)Kaleidoscope.Models.Resources.OwnerKind.FreeCompany);
            cmd.Parameters.AddWithValue("$iid", (long)Resources.ResourceCatalog.FCCreditsItemId);
            cmd.Parameters.AddWithValue("$cont", (int)Kaleidoscope.Models.Resources.Container.SpecialFreeCompany);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                result[(ulong)r.GetInt64(0)] = r.GetInt64(1);
            return result;
        });
    }

    public Dictionary<ulong, long> GetItemSumPerCharacterPlayerOnly(uint itemId, int container)
    {
        var result = new Dictionary<ulong, long>();
        return ExecuteRead("GetItemSumPerCharacterPlayerOnly", result, conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                    SELECT owner_id, COALESCE(SUM(quantity), 0)
                    FROM resources
                    WHERE owner_kind = 0 AND item_id = $iid AND container = $cont
                    GROUP BY owner_id";
            cmd.Parameters.AddWithValue("$iid", (long)itemId);
            cmd.Parameters.AddWithValue("$cont", container);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                result[(ulong)r.GetInt64(0)] = r.GetInt64(1);
            }
            return result;
        });
    }

    /// <summary>
    /// Returns all (variable, owner_id) pairs from resource_history whose reverse-mapped legacy
    /// variable name starts with <paramref name="prefix"/> and, when <paramref name="suffix"/>
    /// is non-null/non-empty, also ends with that suffix.
    /// Used by <see cref="TimeSeriesCacheService"/> to discover which owners have history for a
    /// given variable pattern.  After Phase 3 the legacy <c>series</c> table no longer exists.
    /// </summary>
    public List<(string Variable, ulong CharacterId)> GetSeriesByVariablePrefixSuffix(string prefix, string? suffix)
    {
        var result = new List<(string, ulong)>();
        var seen   = new HashSet<(string, ulong)>();

        return ExecuteRead("GetSeriesByVariablePrefixSuffix", result, conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                    SELECT DISTINCT item_id, owner_id, container FROM resource_history
                    WHERE owner_id != 0";
            using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var itemId  = (uint)r.GetInt64(0);
                    var ownerId = (ulong)r.GetInt64(1);
                    var cont    = (Kaleidoscope.Models.Resources.Container)r.GetInt32(2);

                    if (ownerId == 0) continue;

                    string? varName = cont switch
                    {
                        Kaleidoscope.Models.Resources.Container.PlayerAggregate   => $"Item_{itemId}",
                        Kaleidoscope.Models.Resources.Container.RetainerAggregate => $"ItemRetainer_{itemId}",
                        Kaleidoscope.Models.Resources.Container.RetainerPage1 or
                        Kaleidoscope.Models.Resources.Container.RetainerPage2 or
                        Kaleidoscope.Models.Resources.Container.RetainerPage3 or
                        Kaleidoscope.Models.Resources.Container.RetainerPage4 or
                        Kaleidoscope.Models.Resources.Container.RetainerPage5 or
                        Kaleidoscope.Models.Resources.Container.RetainerPage6 or
                        Kaleidoscope.Models.Resources.Container.RetainerPage7     => $"ItemRetainerX_{ownerId}_{itemId}",
                        _ => itemId >= 1_000_000
                            ? Kaleidoscope.Services.Resources.ResourceCatalog.GetLegacyVariableName(itemId, cont)
                            : null,
                    };

                    if (varName == null) continue;
                    if (!varName.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    if (!string.IsNullOrEmpty(suffix) && !varName.EndsWith(suffix, StringComparison.Ordinal)) continue;

                    if (seen.Add((varName, ownerId)))
                        result.Add((varName, ownerId));
                }

            return result;
        });
    }

    /// <summary>Row count of the resources table, or null if it cannot be read.</summary>
    public long? CountResourceRows()
    {
        return ExecuteRead<long?>("CountResourceRows", null, conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM resources";
            return Convert.ToInt64(cmd.ExecuteScalar());
        }, debugLog: true);
    }
}
