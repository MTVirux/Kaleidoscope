using System;
using System.Collections.Generic;
using Kaleidoscope.Models.Resources;

namespace Kaleidoscope.Services.Resources.Capture;

/// <summary>
/// The decisions the capture sources make about what to record, kept free of Dalamud and
/// FFXIVClientStructs so they can be unit-tested. The capture classes read game memory and hand
/// the raw values to these rules; anything that decides ownership, flags or whether a read can be
/// trusted lives here.
/// </summary>
public static class CaptureRules
{
    /// <summary>Glamour Dresser item ids carry HQ as a +1,000,000 offset instead of a flag.</summary>
    public const uint PrismBoxHqOffset = 1_000_000;

    /// <summary>
    /// Which kind of owner a game container belongs to: retainer containers are 10000-12999,
    /// Free Company containers are 20000-22999, everything else is the player's own.
    /// </summary>
    public static OwnerKind ResolveOwnerKind(int gameInventoryType)
    {
        if (gameInventoryType >= 10000 && gameInventoryType < 13000) return OwnerKind.Retainer;
        if (gameInventoryType >= 20000 && gameInventoryType < 23000) return OwnerKind.FreeCompany;
        return OwnerKind.Player;
    }

    /// <summary>
    /// Whether per-slot inventory events for this container should be recorded. Free Company chest
    /// events are left to <see cref="FreeCompanyChestCapture"/>, which only reads the chest while
    /// its window is open: outside that window the FC containers can be unloaded or torn down, and
    /// recording the resulting "removed" events would wipe the stored chest.
    /// </summary>
    public static bool ShouldRecordInventoryEvent(int gameInventoryType)
        => ResolveOwnerKind(gameInventoryType) != OwnerKind.FreeCompany;

    /// <summary>Builds the stored flag set from the game's HQ and collectable bits.</summary>
    public static ResourceFlags BuildFlags(bool isHq, bool isCollectable)
    {
        var flags = ResourceFlags.None;
        if (isHq) flags |= ResourceFlags.HQ;
        if (isCollectable) flags |= ResourceFlags.Collectable;
        return flags;
    }

    /// <summary>
    /// The game stores spiritbond and collectability in one field; which one it holds depends on
    /// the collectable bit.
    /// </summary>
    public static (ushort Spiritbond, ushort Collectability) SplitSpiritbondOrCollectability(ushort raw, bool isCollectable)
        => isCollectable ? ((ushort)0, raw) : (raw, (ushort)0);

    /// <summary>
    /// Splits a Glamour Dresser item id into the base item id and its HQ flag.
    /// </summary>
    public static (uint ItemId, ResourceFlags Flags) DemuxPrismBoxItemId(uint rawItemId)
        => rawItemId >= PrismBoxHqOffset
            ? (rawItemId - PrismBoxHqOffset, ResourceFlags.HQ)
            : (rawItemId, ResourceFlags.None);

    /// <summary>
    /// A character never holds 0 gil, so a 0 read means the gil container isn't loaded yet
    /// (login/logout transition) and must not overwrite the stored value.
    /// </summary>
    public static bool ShouldRecordPlayerGil(long gil) => gil > 0;

    /// <summary>
    /// Free Company gil can only be trusted when the FC gil container is loaded. A 0 read is only
    /// believed while the FC chest window is open, because outside it 0 usually means "not sent by
    /// the server yet" rather than an empty FC purse. Matches AutoRetainer's rule.
    /// </summary>
    public static bool ShouldRecordFreeCompanyGil(bool containerLoaded, long gil, bool chestOpen)
        => containerLoaded && (gil > 0 || (gil == 0 && chestOpen));

    /// <summary>
    /// Appends a zero-quantity observation for every stored slot whose (slot, item) pair was not
    /// seen in a fresh full scan of the container: the item was moved, used, sold or replaced while
    /// no event recorded it. Live rows should be appended after these so the store's slot index
    /// ends up pointing at the current occupant.
    /// </summary>
    public static int AppendStaleSlotClears(
        IReadOnlyList<(short Slot, uint ItemId)> storedOccupied,
        IReadOnlySet<(short Slot, uint ItemId)> seen,
        ulong ownerId,
        OwnerKind ownerKind,
        Container container,
        ulong parentOwnerId,
        DateTime now,
        List<ResourceObservation> batch)
    {
        var added = 0;
        foreach (var (slot, itemId) in storedOccupied)
        {
            if (seen.Contains((slot, itemId))) continue;

            batch.Add(new ResourceObservation
            {
                Key = new ResourceKey
                {
                    OwnerId   = ownerId,
                    OwnerKind = ownerKind,
                    Container = container,
                    ItemId    = itemId,
                    Slot      = slot,
                },
                Quantity      = 0,
                Flags         = ResourceFlags.None,
                UpdatedAt     = now,
                ParentOwnerId = parentOwnerId,
            });
            added++;
        }
        return added;
    }
}

/// <summary>
/// Decides when a character's own containers get a full rescan after login. The game fills the
/// bags a moment after login, so the gate waits until they report loaded, then for a short settle
/// delay, and fires once per character per login. Pure state machine: the caller feeds it the
/// current time and game state on each poll.
/// </summary>
public sealed class LoginReconcileGate
{
    public static readonly TimeSpan DefaultSettleDelay = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan DefaultGiveUpAfter = TimeSpan.FromMinutes(2);

    private readonly TimeSpan _settleDelay;
    private readonly TimeSpan _giveUpAfter;

    private ulong _doneForPid;
    private ulong _pendingPid;
    private DateTime _pendingSince;
    private DateTime? _loadedSince;

    public LoginReconcileGate() : this(DefaultSettleDelay, DefaultGiveUpAfter) { }

    public LoginReconcileGate(TimeSpan settleDelay, TimeSpan giveUpAfter)
    {
        _settleDelay = settleDelay;
        _giveUpAfter = giveUpAfter;
    }

    /// <summary>The character the last completed (or abandoned) login scan was for; 0 if none.</summary>
    public ulong DoneForPid => _doneForPid;

    /// <summary>
    /// Returns true exactly once per login, when the caller should scan the character's containers.
    /// Logging out (or a character switch) re-arms the gate. If the bags never report loaded within
    /// the give-up window the gate stops waiting for that login.
    /// </summary>
    public bool ShouldScan(DateTime now, bool isLoggedIn, ulong playerContentId, bool bagsLoaded)
    {
        if (!isLoggedIn || playerContentId == 0)
        {
            if (!isLoggedIn)
                _doneForPid = 0;   // logged out: the next login rescans, even for the same character
            _pendingPid = 0;
            _loadedSince = null;
            return false;
        }

        if (playerContentId == _doneForPid) return false;

        if (playerContentId != _pendingPid)
        {
            _pendingPid = playerContentId;
            _pendingSince = now;
            _loadedSince = null;
        }

        if (!bagsLoaded)
        {
            _loadedSince = null;
            if (now - _pendingSince >= _giveUpAfter)
                _doneForPid = playerContentId;
            return false;
        }

        _loadedSince ??= now;
        if (now - _loadedSince.Value < _settleDelay) return false;

        _doneForPid = playerContentId;
        _pendingPid = 0;
        _loadedSince = null;
        return true;
    }
}
