using System.IO;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Kaleidoscope.Models.Resources;
using Kaleidoscope.Services.Database;
using Kaleidoscope.Services.Resources;
using Newtonsoft.Json.Linq;
using OtterGui.Services;

namespace Kaleidoscope.Services;

/// <summary>One free company's points as read from AutoRetainer's config.</summary>
public readonly record struct FcPointsEntry(ulong OwnerId, string FcName, long Points, DateTime UpdatedAt);

/// <summary>One free company's gil as read from AutoRetainer's config, with the character AutoRetainer credits it to.</summary>
public readonly record struct FcGilEntry(ulong FcId, ulong HolderId, string FcName, long Gil, DateTime UpdatedAt);

/// <summary>
/// Syncs Free Company points (FC Credits) from AutoRetainer's config file. AutoRetainer stores
/// per-FC points in DefaultConfig.json under "FCData" (keyed by FCID) but does not expose them
/// over IPC, unlike character/retainer gil. We read the file on load and once a minute and record
/// the values as FC-credit observations so FCs the player isn't currently in still report points
/// alongside live-captured data from <see cref="Resources.Capture.MemoryPoller"/>. The same read/apply
/// path also backs the manual "FC points" import on the Integrations config page.
/// FC gil is synced the same way from FCData's Gil / LastGilUpdate, credited to AutoRetainer's holder
/// character, so the FC gil column is filled for FCs the player hasn't opened the chest of yet.
/// </summary>
public sealed class AutoRetainerFcPointsSyncService : IDisposable, IRequiredService
{
    private readonly IFramework _framework;
    private readonly ResourceObservationService _obs;
    private readonly KaleidoscopeDbService _db;
    private readonly string _arConfigPath;
    private readonly HashSet<ulong> _namedFcIds = new();
    private readonly Timer _timer;

    private static readonly TimeSpan SyncInterval = TimeSpan.FromMinutes(1);

    public AutoRetainerFcPointsSyncService(IDalamudPluginInterface pi, IFramework framework, ResourceObservationService obs, KaleidoscopeDbService db)
    {
        _framework = framework;
        _obs = obs;
        _db = db;

        // AutoRetainer's config lives next to ours under the shared pluginConfigs root.
        var pluginConfigsRoot = pi.ConfigFile.Directory?.FullName;
        _arConfigPath = pluginConfigsRoot != null
            ? Path.Combine(pluginConfigsRoot, "AutoRetainer", "DefaultConfig.json")
            : string.Empty;

        // On load, then every minute. The file read/parse runs on the timer's threadpool thread;
        // the store mutation is marshalled onto the framework thread in Apply.
        _timer = new Timer(_ => SyncSafe(), null, TimeSpan.Zero, SyncInterval);
    }

    private void SyncSafe()
    {
        try
        {
            var json = ReadConfigJson();
            if (json == null) return;
            var entries = ParseFcPoints(json);
            var gilEntries = ParseFcGil(json);
            if (entries.Count == 0 && gilEntries.Count == 0) return;
            StampFcNames(gilEntries);
            _framework.RunOnFrameworkThread(() =>
            {
                Apply(entries);
                ApplyGil(gilEntries);
            });
        }
        catch (Exception ex)
        {
            LogService.Debug(LogCategory.AutoRetainer, $"[AutoRetainerFcPointsSync] Sync failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Reads and parses AutoRetainer's FCData block, returning one entry per eligible FC.
    /// Pure file read + parse — safe to call off the framework thread. Returns an empty list
    /// if the file is missing or holds no usable FC data.
    /// </summary>
    public List<FcPointsEntry> ReadFcPoints()
    {
        var json = ReadConfigJson();
        return json == null ? new List<FcPointsEntry>() : ParseFcPoints(json);
    }

    /// <summary>Reads AutoRetainer's config file, or null if it doesn't exist.</summary>
    private string? ReadConfigJson()
    {
        if (string.IsNullOrEmpty(_arConfigPath) || !File.Exists(_arConfigPath)) return null;

        // FileShare.ReadWrite so we don't fail when AutoRetainer has the file open for writing.
        using var stream = new FileStream(_arConfigPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static List<FcPointsEntry> ParseFcPoints(string json)
    {
        var result = new List<FcPointsEntry>();
        if (JObject.Parse(json)["FCData"] is not JObject fcData) return result;

        foreach (var (fcidStr, token) in fcData)
        {
            if (token is not JObject fc) continue;
            if (!ulong.TryParse(fcidStr, out var fcid) || fcid == 0) continue;

            var name = fc["Name"]?.Value<string>();
            if (string.IsNullOrEmpty(name)) continue;

            var holder = fc["HolderChara"]?.Value<ulong>() ?? 0UL;
            if (holder == 0) continue;

            var points = fc["FCPoints"]?.Value<long>() ?? 0L;
            if (points <= 0) continue;

            var lastUpdateMs = fc["FCPointsLastUpdate"]?.Value<long>() ?? 0L;
            var updatedAt = lastUpdateMs > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(lastUpdateMs).UtcDateTime
                : DateTime.UtcNow;

            result.Add(new FcPointsEntry(holder, name, points, updatedAt));
        }

        return result;
    }

    /// <summary>
    /// Parses each FC's gil from AutoRetainer's FCData block. AutoRetainer only stores the gil once
    /// it has actually read it (LastGilUpdate &gt; 0; -1 means the user reset it), and an FC with no
    /// holder character can't be put on anyone's row, so both are skipped.
    /// </summary>
    private static List<FcGilEntry> ParseFcGil(string json)
    {
        var result = new List<FcGilEntry>();
        if (JObject.Parse(json)["FCData"] is not JObject fcData) return result;

        foreach (var (fcidStr, token) in fcData)
        {
            if (token is not JObject fc) continue;
            if (!ulong.TryParse(fcidStr, out var fcid) || fcid == 0) continue;

            var holder = fc["HolderChara"]?.Value<ulong>() ?? 0UL;
            if (holder == 0) continue;

            var lastGilUpdateMs = fc["LastGilUpdate"]?.Value<long>() ?? 0L;
            if (lastGilUpdateMs <= 0) continue;

            var gil = fc["Gil"]?.Value<long>() ?? 0L;
            if (gil < 0) continue;

            var name = fc["Name"]?.Value<string>() ?? string.Empty;
            result.Add(new FcGilEntry(fcid, holder, name, gil, DateTimeOffset.FromUnixTimeMilliseconds(lastGilUpdateMs).UtcDateTime));
        }

        return result;
    }

    /// <summary>
    /// Records parsed FC gil as observations owned by the FC and credited to the holder character.
    /// MUST run on the framework thread. Skips entries older than what is stored, so a live read
    /// from MemoryPoller / FreeCompanyChestCapture is never overwritten by AutoRetainer's copy.
    /// </summary>
    public int ApplyGil(IReadOnlyList<FcGilEntry> entries)
    {
        var recorded = 0;
        foreach (var entry in entries)
        {
            var key = new ResourceKey
            {
                OwnerId   = entry.FcId,
                OwnerKind = OwnerKind.FreeCompany,
                Container = Container.FreeCompanyGil,
                ItemId    = ResourceCatalog.GilItemId,
                Slot      = -1,
            };

            if (!AutoRetainerFcPointsSyncPolicy.ShouldRecord(_obs.Store.Get(key), entry.UpdatedAt, force: false)) continue;

            _obs.RecordObservation(new ResourceObservation
            {
                Key           = key,
                Quantity      = entry.Gil,
                UpdatedAt     = entry.UpdatedAt,
                ParentOwnerId = entry.HolderId,
            });
            recorded++;
        }

        return recorded;
    }

    /// <summary>Stores each FC's name once per session so inventory views can label its chest.</summary>
    private void StampFcNames(IReadOnlyList<FcGilEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (string.IsNullOrEmpty(entry.FcName)) continue;
            lock (_namedFcIds)
            {
                if (!_namedFcIds.Add(entry.FcId)) continue;
            }
            _db.UpsertOwnerName(entry.FcId, OwnerKind.FreeCompany, entry.FcName);
        }
    }

    /// <summary>
    /// Records parsed FC points as observations. MUST run on the framework thread (mutates the
    /// single-threaded resource store). Returns the number of FCs whose value was recorded.
    /// </summary>
    /// <param name="force">
    /// When false (the background sync), an entry is skipped if the stored value is already as fresh
    /// or fresher, so genuine live captures aren't clobbered and the 1-minute re-read is a no-op when
    /// nothing changed. When true (the manual import), config values are applied unconditionally.
    /// </param>
    public int Apply(IReadOnlyList<FcPointsEntry> entries, bool force = false)
    {
        var recorded = 0;
        foreach (var entry in entries)
        {
            var key = new ResourceKey
            {
                OwnerId   = entry.OwnerId,
                OwnerKind = OwnerKind.FreeCompany,
                Container = Container.SpecialFreeCompany,
                ItemId    = ResourceCatalog.FCCreditsItemId,
                Slot      = -1,
            };

            if (!AutoRetainerFcPointsSyncPolicy.ShouldRecord(_obs.Store.Get(key), entry.UpdatedAt, force)) continue;

            _obs.RecordObservation(new ResourceObservation
            {
                Key           = key,
                Quantity      = entry.Points,
                UpdatedAt     = entry.UpdatedAt,
                ParentOwnerId = 0,
            });
            recorded++;
        }

        return recorded;
    }

    /// <summary>
    /// Reads and applies FC points immediately on the calling thread. Intended for the manual
    /// Integrations import, which already runs on the framework thread. Returns the number recorded.
    /// The manual import is authoritative: it overwrites stored values even if they look fresher,
    /// because the live FC-credit read is only reliable while the FC Credit Shop is open.
    /// </summary>
    public int ImportNow() => Apply(ReadFcPoints(), force: true);

    public void Dispose() => _timer.Dispose();
}
