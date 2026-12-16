using Kaleidoscope.Services;

namespace Kaleidoscope.Gui.Helpers;

/// <summary>
/// Helper methods for safely calling AutoRetainer IPC methods.
/// </summary>
public static class AutoRetainerIpcHelper
{
    /// <summary>
    /// Character world data from the AutoRetainer data shared by all tools (no IPC call).
    /// Returns an empty map if the service is unavailable.
    /// </summary>
    /// <param name="autoRetainerService">The AutoRetainer IPC service (may be null).</param>
    /// <returns>Map of character IDs to world names. Shared; must not be modified.</returns>
    public static IReadOnlyDictionary<ulong, string> GetCharacterWorlds(AutoRetainerService? autoRetainerService)
    {
        if (autoRetainerService == null || !autoRetainerService.IsAvailable)
            return AutoRetainerSnapshot.Empty.CharacterWorlds;

        return autoRetainerService.Snapshot.CharacterWorlds;
    }
}
