using Microsoft.Data.Sqlite;
using System.Text;

namespace Kaleidoscope.Services.Database;

public sealed partial class KaleidoscopeDbService
{

    /// <summary>
    /// Saves multiple item prices in a single transaction for better performance.
    /// Reduces lock contention by batching writes together.
    /// </summary>
    public void SaveItemPricesBatch(IEnumerable<(int ItemId, int WorldId, int MinPriceNq, int MinPriceHq, int LastSaleNq, int LastSaleHq)> prices)
    {
        var priceList = prices.ToList();
        if (priceList.Count == 0) return;

        ExecuteWrite("SaveItemPricesBatch", conn =>
        {
            RunInTransaction(tx =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"
                        INSERT INTO item_prices (item_id, world_id, min_price_nq, min_price_hq, avg_price_nq, avg_price_hq, last_sale_nq, last_sale_hq, sale_velocity, last_updated)
                        VALUES ($iid, $wid, $mnq, $mhq, 0, 0, $lsnq, $lshq, 0, $time)
                        ON CONFLICT(item_id, world_id) DO UPDATE SET
                            min_price_nq = excluded.min_price_nq,
                            min_price_hq = excluded.min_price_hq,
                            last_sale_nq = CASE WHEN excluded.last_sale_nq > 0 THEN excluded.last_sale_nq ELSE item_prices.last_sale_nq END,
                            last_sale_hq = CASE WHEN excluded.last_sale_hq > 0 THEN excluded.last_sale_hq ELSE item_prices.last_sale_hq END,
                            last_updated = excluded.last_updated";

                var iidParam = cmd.Parameters.Add("$iid", Microsoft.Data.Sqlite.SqliteType.Integer);
                var widParam = cmd.Parameters.Add("$wid", Microsoft.Data.Sqlite.SqliteType.Integer);
                var mnqParam = cmd.Parameters.Add("$mnq", Microsoft.Data.Sqlite.SqliteType.Integer);
                var mhqParam = cmd.Parameters.Add("$mhq", Microsoft.Data.Sqlite.SqliteType.Integer);
                var lsnqParam = cmd.Parameters.Add("$lsnq", Microsoft.Data.Sqlite.SqliteType.Integer);
                var lshqParam = cmd.Parameters.Add("$lshq", Microsoft.Data.Sqlite.SqliteType.Integer);
                var timeParam = cmd.Parameters.Add("$time", Microsoft.Data.Sqlite.SqliteType.Integer);

                var now = DateTime.UtcNow.Ticks;

                foreach (var (itemId, worldId, minNq, minHq, lastNq, lastHq) in priceList)
                {
                    iidParam.Value = itemId;
                    widParam.Value = worldId;
                    mnqParam.Value = minNq;
                    mhqParam.Value = minHq;
                    lsnqParam.Value = lastNq;
                    lshqParam.Value = lastHq;
                    timeParam.Value = now;
                    cmd.ExecuteNonQuery();
                }
            });
        });
    }

    /// <summary>
    /// Gets the current price for an item on a world.
    /// Returns (minPriceNq, minPriceHq, lastUpdated) or null if not found.
    /// </summary>
    public (int MinPriceNq, int MinPriceHq, int AvgPriceNq, int AvgPriceHq, float SaleVelocity, DateTime LastUpdated)? GetItemPrice(int itemId, int worldId)
    {
        return ExecuteRead<(int, int, int, int, float, DateTime)?>("GetItemPrice", null, conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                    SELECT min_price_nq, min_price_hq, avg_price_nq, avg_price_hq, sale_velocity, last_updated
                    FROM item_prices
                    WHERE item_id = $iid AND world_id = $wid";
            cmd.Parameters.AddWithValue("$iid", itemId);
            cmd.Parameters.AddWithValue("$wid", worldId);

            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                return (
                    reader.GetInt32(0),
                    reader.GetInt32(1),
                    reader.GetInt32(2),
                    reader.GetInt32(3),
                    reader.GetFloat(4),
                    new DateTime(reader.GetInt64(5), DateTimeKind.Utc)
                );
            }

            return null;
        });
    }

    /// <summary>
    /// Gets detailed price information for multiple items, including which world has the best price.
    /// Returns item ID -> (MinPrice, WorldId with min price, LastUpdated)
    /// </summary>
    public Dictionary<int, (int MinPrice, int WorldId, DateTime LastUpdated)> GetItemPricesDetailedBatch(IEnumerable<int> itemIds)
    {
        var result = new Dictionary<int, (int MinPrice, int WorldId, DateTime LastUpdated)>();

        return ExecuteRead("GetItemPricesDetailedBatch", result, conn =>
        {
            var itemIdList = itemIds.ToList();
            if (itemIdList.Count == 0) return result;

            using var cmd = conn.CreateCommand();

            var inClause = AddParameterizedInClause(cmd, itemIdList);

            // For each item, find the world with the lowest non-zero NQ price (or HQ if no NQ)
            // Using a subquery to get the row with the minimum price per item
            cmd.CommandText = $@"
                    WITH min_prices AS (
                        SELECT item_id, 
                               CASE WHEN min_price_nq > 0 THEN min_price_nq ELSE min_price_hq END as effective_price,
                               world_id,
                               last_updated,
                               ROW_NUMBER() OVER (
                                   PARTITION BY item_id 
                                   ORDER BY CASE WHEN min_price_nq > 0 THEN min_price_nq ELSE min_price_hq END ASC
                               ) as rn
                        FROM item_prices
                        WHERE item_id IN ({inClause})
                          AND (min_price_nq > 0 OR min_price_hq > 0)
                    )
                    SELECT item_id, effective_price, world_id, last_updated
                    FROM min_prices
                    WHERE rn = 1";

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var iid = reader.GetInt32(0);
                var price = reader.GetInt32(1);
                var wid = reader.GetInt32(2);
                var lastUpdated = new DateTime(reader.GetInt64(3), DateTimeKind.Utc);
                result[iid] = (price, wid, lastUpdated);
            }

            return result;
        });
    }

    /// <summary>
    /// Gets the last updated time for items that have stale or missing price data.
    /// Returns item IDs where the last_updated is older than the specified threshold or no price exists.
    /// </summary>
    public HashSet<int> GetStaleItemIds(IEnumerable<int> itemIds, TimeSpan staleThreshold)
    {
        var staleItems = new HashSet<int>();
        var itemIdList = itemIds.ToList();
        if (itemIdList.Count == 0) return staleItems;

        foreach (var id in itemIdList)
            staleItems.Add(id);

        return ExecuteRead("GetStaleItemIds", staleItems, conn =>
        {
            var thresholdTicks = (DateTime.UtcNow - staleThreshold).Ticks;

            using var cmd = conn.CreateCommand();
            var inClause = AddParameterizedInClause(cmd, itemIdList);
            cmd.CommandText = $@"
                    SELECT item_id
                    FROM item_prices
                    WHERE item_id IN ({inClause})
                      AND last_updated > $threshold
                      AND (last_sale_nq > 0 OR last_sale_hq > 0)";
            cmd.Parameters.AddWithValue("$threshold", thresholdTicks);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var itemId = reader.GetInt32(0);
                staleItems.Remove(itemId);
            }

            return staleItems;
        });
    }

    /// <summary>Saves an inventory value snapshot (totals only) for a character.</summary>
    public void SaveInventoryValueHistory(ulong characterId, long totalValue, long gilValue, long itemValue)
    {
        ExecuteWrite("SaveInventoryValueHistory", conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                    INSERT INTO inventory_value_history (character_id, timestamp, total_value, gil_value, item_value)
                    VALUES ($cid, $time, $total, $gil, $item)";
            cmd.Parameters.AddWithValue("$cid", (long)characterId);
            cmd.Parameters.AddWithValue("$time", DateTime.UtcNow.Ticks);
            cmd.Parameters.AddWithValue("$total", totalValue);
            cmd.Parameters.AddWithValue("$gil", gilValue);
            cmd.Parameters.AddWithValue("$item", itemValue);
            cmd.ExecuteNonQuery();
        });
    }

    /// <summary>
    /// Clears all price tracking data (item_prices, inventory_value_history, sale_records).
    /// </summary>
    public bool ClearAllPriceData()
    {
        return ExecuteWrite("ClearAllPriceData", false, conn =>
        {
            return RunInTransaction(tx =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;

                cmd.CommandText = "DELETE FROM item_prices";
                cmd.ExecuteNonQuery();

                cmd.CommandText = "DELETE FROM inventory_value_history";
                cmd.ExecuteNonQuery();

                cmd.CommandText = "DELETE FROM sale_records";
                cmd.ExecuteNonQuery();

                LogService.Info(LogCategory.Database, "[KaleidoscopeDb] Cleared all price tracking data");
                return true;
            });
        });
    }

}
