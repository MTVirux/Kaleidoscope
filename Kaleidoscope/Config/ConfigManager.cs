using Newtonsoft.Json;
using Kaleidoscope.Services;

namespace Kaleidoscope.Config;

/// <summary>
/// Manages JSON configuration files in the plugin config directory.
/// </summary>
/// <remarks>
/// Every save keeps the previous file as <c>&lt;name&gt;.bak</c>. When a file can't be read,
/// it is moved aside as <c>&lt;name&gt;.corrupt-&lt;timestamp&gt;</c> (never overwritten) and the
/// backup is loaded instead; defaults are only used when there is no readable backup either.
/// </remarks>
public sealed class ConfigManager
{
    private readonly string _folder;

    public ConfigManager(string pluginConfigDirectory)
    {
        _folder = pluginConfigDirectory ?? throw new ArgumentNullException(nameof(pluginConfigDirectory));
        if (!Directory.Exists(_folder))
            Directory.CreateDirectory(_folder);
    }

    private string FilePath(string name) => Path.Combine(_folder, name);

    private static string BackupPath(string filePath) => filePath + ".bak";

    public T LoadOrCreate<T>(string fileName, Func<T> factory) where T : class
    {
        var filePath = FilePath(fileName);
        if (!File.Exists(filePath))
        {
            // A missing file can still have a backup (e.g. it was deleted or a move failed half-way).
            if (TryRead<T>(BackupPath(filePath), out var fromBackupOnly, out _))
            {
                LogService.Warning(LogCategory.Config, $"Config '{fileName}' was missing; restored it from its backup");
                Save(fileName, fromBackupOnly!);
                return fromBackupOnly!;
            }

            var created = factory();
            Save(fileName, created);
            return created;
        }

        if (TryRead<T>(filePath, out var loaded, out var error))
            return loaded!;

        // The file exists but is damaged. Keep it so nothing is lost, then recover from the backup.
        var preservedPath = PreserveDamagedFile(filePath);
        LogService.Error(LogCategory.Config,
            $"Config '{fileName}' could not be read ({error}). The damaged file was kept as '{Path.GetFileName(preservedPath ?? filePath)}'.");

        if (TryRead<T>(BackupPath(filePath), out var recovered, out var backupError))
        {
            LogService.Warning(LogCategory.Config, $"Recovered '{fileName}' from its backup");
            // Write the recovered content back as the main file. The backup is left untouched
            // because the main file was moved aside, so Save has nothing to rotate into it.
            Save(fileName, recovered!);
            return recovered!;
        }

        LogService.Error(LogCategory.Config,
            $"No usable backup for '{fileName}' ({backupError ?? "none found"}); starting with defaults. The damaged file is still on disk.");
        var defaultValue = factory();
        Save(fileName, defaultValue);
        return defaultValue;
    }

    public void Save<T>(string fileName, T obj) where T : class
    {
        try
        {
            var filePath = FilePath(fileName);
            var tempPath = filePath + ".tmp";
            var text = JsonConvert.SerializeObject(obj, Formatting.Indented);

            // Write to temp file first, then atomically replace the target.
            // This prevents corruption if the process crashes mid-write.
            File.WriteAllText(tempPath, text);

            // Keep the previous version as a backup so a damaged file can be recovered.
            if (File.Exists(filePath))
            {
                try { File.Copy(filePath, BackupPath(filePath), overwrite: true); }
                catch (Exception ex) { LogService.Warning(LogCategory.Config, $"Failed to back up config '{fileName}': {ex.Message}"); }
            }

            File.Move(tempPath, filePath, overwrite: true);
        }
        catch (Exception ex)
        {
            LogService.Error(LogCategory.Config, $"Failed to save config '{fileName}': {ex.Message}", ex);
        }
    }

    private static bool TryRead<T>(string path, out T? value, out string? error) where T : class
    {
        value = null;
        error = null;
        try
        {
            if (!File.Exists(path))
            {
                error = "file not found";
                return false;
            }

            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text))
            {
                error = "file is empty";
                return false;
            }

            value = JsonConvert.DeserializeObject<T>(text);
            if (value == null)
            {
                error = "file contains no data";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            value = null;
            return false;
        }
    }

    /// <summary>
    /// Moves a damaged file out of the way under a unique name so it is never overwritten.
    /// Returns the new path, or null if it could not be moved (it then stays where it is).
    /// </summary>
    private static string? PreserveDamagedFile(string filePath)
    {
        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var target = $"{filePath}.corrupt-{stamp}";
            for (var i = 1; File.Exists(target); i++)
                target = $"{filePath}.corrupt-{stamp}-{i}";
            File.Move(filePath, target);
            return target;
        }
        catch (Exception ex)
        {
            LogService.Warning(LogCategory.Config, $"Failed to move damaged config '{Path.GetFileName(filePath)}' aside: {ex.Message}");
            return null;
        }
    }
}
