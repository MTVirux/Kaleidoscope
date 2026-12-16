using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Kaleidoscope.Services.Inventory;
using OtterGui.Services;

namespace Kaleidoscope.Services;

/// <summary>
/// Unified wrapper for accessing game client state and character data.
/// Consolidates FFXIVClientStructs access and Dalamud service wrappers for testability.
/// </summary>
/// <remarks>
/// This singleton provides centralized access to:
/// - Player state (content ID, name)
/// - Inventory and retainer managers
/// - Character name lookups from loaded objects
/// - Currency and special currency queries
/// </remarks>
public sealed unsafe class GameStateService : IService
{
    private readonly IPlayerState _playerState;
    private readonly IObjectTable _objectTable;

    public GameStateService(IPlayerState playerState, IObjectTable objectTable)
    {
        _playerState = playerState;
        _objectTable = objectTable;
    }

    /// <summary>
    /// Validates that a character name follows FFXIV naming conventions.
    /// </summary>
    /// <param name="name">The name to validate.</param>
    /// <returns>True if the name is valid (exactly one space, no digits).</returns>
    public bool ValidateCharacterName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var trimmed = name.Trim();
        int spaceCount = 0;
        foreach (var ch in trimmed)
        {
            if (ch == ' ') spaceCount++;
            if (char.IsDigit(ch)) return false;
        }
        return spaceCount == 1;
    }

    /// <summary>
    /// Gets a character name by content ID from currently loaded game objects.
    /// </summary>
    /// <param name="contentId">The character's content ID.</param>
    /// <returns>The character name if found, null otherwise.</returns>
    public string? GetCharacterName(ulong contentId)
    {
        try
        {
            if (contentId == 0) return null;

            // Check if it's the local player first
            var localCid = _playerState.ContentId;
            if (contentId == localCid)
            {
                var name = _objectTable.LocalPlayer?.Name.ToString();
                if (!string.IsNullOrEmpty(name)) return name;
                return null;
            }

            // Search loaded player characters
            var pc = _objectTable.OfType<IPlayerCharacter>().FirstOrDefault(p =>
            {
                var charStruct = (Character*)p.Address;
                return charStruct != null && charStruct->ContentId == contentId;
            });
            if (pc != null)
            {
                var oname = pc.Name.ToString();
                if (!string.IsNullOrEmpty(oname)) return oname;
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    public InventoryManager* InventoryManagerInstance()
    {
        try { return InventoryManager.Instance(); }
        catch (Exception ex) { LogService.Debug(LogCategory.GameState, $"InventoryManager.Instance() failed: {ex.Message}"); return null; }
    }

    public RetainerManager* RetainerManagerInstance()
    {
        try { return RetainerManager.Instance(); }
        catch (Exception ex) { LogService.Debug(LogCategory.GameState, $"RetainerManager.Instance() failed: {ex.Message}"); return null; }
    }

    public ulong PlayerContentId => _playerState.ContentId;

    /// <summary>
    /// Gets the current player's name using IObjectTable.LocalPlayer (recommended Dalamud approach).
    /// </summary>
    public string? LocalPlayerName
    {
        get
        {
            try { return _objectTable.LocalPlayer?.Name.ToString(); }
            catch (Exception ex) { LogService.Debug(LogCategory.GameState, $"LocalPlayer name access failed: {ex.Message}"); return null; }
        }
    }

    /// <summary>
    /// Gets the total gil held by all retainers (from RetainerManager cached data).
    /// </summary>
    public long GetAllRetainersGil()
    {
        try
        {
            var rm = RetainerManagerInstance();
            if (rm == null || !rm->IsReady) return 0;

            long total = 0;
            var count = rm->GetRetainerCount();
            for (uint i = 0; i < count; i++)
            {
                var retainer = rm->GetRetainerBySortedIndex(i);
                if (retainer != null && retainer->Available)
                {
                    total += retainer->Gil;
                }
            }
            return total;
        }
        catch (Exception ex)
        {
            LogService.Debug(LogCategory.GameState, $"GetAllRetainersGil failed: {ex.Message}");
            return 0;
        }
    }

    /// <summary>
    /// Gets per-retainer gil from RetainerManager cached data.
    /// Returns (RetainerId, Gil) for each available retainer with a non-zero id.
    /// </summary>
    public IReadOnlyList<(ulong RetainerId, long Gil)> GetPerRetainerGil()
    {
        try
        {
            return GetPerRetainerGilUnsafe();
        }
        catch (Exception ex)
        {
            LogService.Debug(LogCategory.GameState, $"GetPerRetainerGil failed: {ex.Message}");
            return Array.Empty<(ulong, long)>();
        }
    }

    private List<(ulong RetainerId, long Gil)> GetPerRetainerGilUnsafe()
    {
        var result = new List<(ulong, long)>();
        var rm = RetainerManagerInstance();
        if (rm == null || !rm->IsReady) return result;
        var count = rm->GetRetainerCount();
        for (uint i = 0; i < count; i++)
        {
            var retainer = rm->GetRetainerBySortedIndex(i);
            if (retainer == null || !retainer->Available) continue;
            if (retainer->RetainerId == 0) continue;
            result.Add((retainer->RetainerId, retainer->Gil));
        }
        return result;
    }

    /// <summary>
    /// Gets the item count from the currently active retainer's inventory.
    /// Only works when a retainer is selected/open.
    /// </summary>
    public int GetActiveRetainerItemCount(InventoryManager* im, uint itemId, bool isHq = false)
    {
        if (im == null) return 0;

        try
        {
            int total = 0;

            // Check retainer storage pages (RetainerPage1-7)
            foreach (var page in InventoryConstants.RetainerStoragePages)
            {
                total += im->GetItemCountInContainer(itemId, page, isHq);
            }

            return total;
        }
        catch (Exception ex)
        {
            LogService.Debug(LogCategory.GameState, $"GetActiveRetainerItemCount failed: {ex.Message}");
            return 0;
        }
    }

    /// <summary>
    /// Returns true only when every retainer container in
    /// <see cref="InventoryConstants.RetainerScanContainers"/> reports IsLoaded. Used as the
    /// readiness gate before a reconcile scan so it can fire as soon as the client has populated all
    /// containers, rather than after a fixed blind delay. Any null manager/container reads as
    /// not-ready. (AllaganTools likewise requires all retainer containers loaded before scanning, so
    /// requiring the full set — including RetainerMarket/RetainerCrystals — is the safe gate.)
    /// </summary>
    public bool AreRetainerContainersLoaded()
    {
        try
        {
            var im = InventoryManagerInstance();
            if (im == null) return false;

            foreach (var type in InventoryConstants.RetainerScanContainers)
            {
                var c = im->GetInventoryContainer(type);
                if (c == null || !c->IsLoaded) return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            LogService.Debug(LogCategory.GameState, $"AreRetainerContainersLoaded failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Checks if a retainer is currently active (selected/open).
    /// </summary>
    public bool IsRetainerActive()
    {
        try
        {
            var rm = RetainerManagerInstance();
            if (rm == null || !rm->IsReady) return false;
            return rm->LastSelectedRetainerId != 0 && rm->GetActiveRetainer() != null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Gets the active retainer's ID, or 0 if no retainer is active.
    /// </summary>
    public ulong GetActiveRetainerId()
    {
        try
        {
            var rm = RetainerManagerInstance();
            if (rm == null || !rm->IsReady) return 0;
            return rm->LastSelectedRetainerId;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// Gets the active retainer's name, or null if no retainer is active.
    /// </summary>
    public string? GetActiveRetainerName()
    {
        try
        {
            var rm = RetainerManagerInstance();
            if (rm == null || !rm->IsReady) return null;
            var retainer = rm->GetActiveRetainer();
            if (retainer == null) return null;
            return retainer->NameString;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Gets all retainer crystal counts from the ItemFinderModule cache.
    /// This works without having a retainer window open, using the game's item finder cache.
    /// Returns an array of 18 values: [FireShard, IceShard, WindShard, EarthShard, LightningShard, WaterShard,
    ///                                  FireCrystal, IceCrystal, WindCrystal, EarthCrystal, LightningCrystal, WaterCrystal,
    ///                                  FireCluster, IceCluster, WindCluster, EarthCluster, LightningCluster, WaterCluster]
    /// </summary>
    public long[] GetAllRetainersCrystals()
    {
        // 18 entries: 6 elements × 3 tiers (Shard, Crystal, Cluster)
        var totals = new long[18];
        
        try
        {
            var rm = RetainerManagerInstance();
            if (rm == null || !rm->IsReady) return totals;
            
            var ifm = ItemFinderModule.Instance();
            if (ifm == null) return totals;
            
            var count = rm->GetRetainerCount();
            for (uint i = 0; i < count; i++)
            {
                var retainer = rm->GetRetainerBySortedIndex(i);
                if (retainer == null || !retainer->Available || retainer->RetainerId == 0)
                    continue;
                
                if (!ifm->RetainerInventories.TryGetValuePointer(retainer->RetainerId, out var invPtr) || invPtr == null)
                    continue;
                
                // TryGetValuePointer returns Pointer<ItemFinderRetainerInventory>*, need to dereference and get the raw pointer
                var inv = (ItemFinderRetainerInventory*)(*invPtr);
                if (inv == null) continue;
                
                // CrystalQuantities: 18 entries stored by tier first, then element
                // Indices 0-5: Shards (Fire, Ice, Wind, Earth, Lightning, Water)
                // Indices 6-11: Crystals (Fire, Ice, Wind, Earth, Lightning, Water)
                // Indices 12-17: Clusters (Fire, Ice, Wind, Earth, Lightning, Water)
                for (int idx = 0; idx < 18; idx++)
                {
                    totals[idx] += inv->CrystalQuantities[idx];
                }
            }
        }
        catch (Exception ex)
        {
            LogService.Debug(LogCategory.GameState, $"GetAllRetainersCrystals failed: {ex.Message}");
        }
        
        return totals;
    }

    /// <summary>
    /// Gets the current player's Free Company ID via InfoProxyFreeCompany.
    /// Returns 0 if the player is not in an FC or the proxy is unavailable.
    /// </summary>
    public ulong GetFreeCompanyId()
    {
        try
        {
            var infoModule = InfoModule.Instance();
            if (infoModule == null) return 0;
            var fcProxy = (InfoProxyFreeCompany*)infoModule->GetInfoProxyById(InfoProxyId.FreeCompany);
            if (fcProxy == null) return 0;
            return fcProxy->Id;
        }
        catch (Exception ex)
        {
            LogService.Debug(LogCategory.GameState, $"GetFreeCompanyId failed: {ex.Message}");
            return 0;
        }
    }

    /// <summary>
    /// Gets the current player's Free Company name via InfoProxyFreeCompany, or null if the player
    /// is not in an FC or the proxy hasn't been filled yet.
    /// </summary>
    public string? GetFreeCompanyName()
    {
        try
        {
            var infoModule = InfoModule.Instance();
            if (infoModule == null) return null;
            var fcProxy = (InfoProxyFreeCompany*)infoModule->GetInfoProxyById(InfoProxyId.FreeCompany);
            if (fcProxy == null || fcProxy->Id == 0) return null;
            var name = fcProxy->NameString;
            return string.IsNullOrEmpty(name) ? null : name;
        }
        catch (Exception ex)
        {
            LogService.Debug(LogCategory.GameState, $"GetFreeCompanyName failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Gets the Free Company Credits from the FreeCompanyCreditShop agent.
    /// Based on AutoRetainer implementation: offset 256 in the agent.
    /// </summary>
    /// <returns>The FC Credits value, or null if unavailable (e.g., not in FC, data not loaded).</returns>
    public long? GetFreeCompanyCredits()
    {
        try
        {
            var agentModule = AgentModule.Instance();
            if (agentModule == null) return null;

            var agent = agentModule->GetAgentByInternalId(AgentId.FreeCompanyCreditShop);
            if (agent == null) return null;

            // The agent only holds the current character's FC credits while the FC Credit Shop is
            // open. When it isn't active, offset 256 is either unset (0) or stale from a previously
            // opened shop — possibly a different character's FC — so reading it then yields wrong
            // data. Gate on IsAgentActive so we only trust a current, in-context value.
            if (!agent->IsAgentActive()) return null;

            // FC Credits are stored at offset 256 in the FreeCompanyCreditShop agent.
            var credits = *(int*)((nint)agent + 256);

            // Return null if credits is 0 or negative (likely means no FC or data not loaded)
            if (credits <= 0) return null;

            return credits;
        }
        catch (Exception ex)
        {
            LogService.Debug(LogCategory.GameState, $"GetFreeCompanyCredits failed: {ex.Message}");
            return null;
        }
    }
}
