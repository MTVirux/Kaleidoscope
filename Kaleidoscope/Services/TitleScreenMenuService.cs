using Dalamud.Interface;
using Dalamud.Interface.Textures;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using OtterGui.Services;

namespace Kaleidoscope.Services;

/// <summary>
/// Adds a Kaleidoscope button to the FFXIV title screen menu,
/// allowing the main window to be opened before logging in.
/// </summary>
public sealed class TitleScreenMenuService : IDisposable, IRequiredService
{
    private readonly ITitleScreenMenu _titleScreenMenu;
    private readonly ITextureProvider _textureProvider;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IFramework _framework;
    private readonly object _entryLock = new();
    private bool _disposed;
    private readonly WindowService _windowService;

    private IReadOnlyTitleScreenMenuEntry? _menuEntry;

    public TitleScreenMenuService(
        ITitleScreenMenu titleScreenMenu,
        ITextureProvider textureProvider,
        IDalamudPluginInterface pluginInterface,
        IFramework framework,
        WindowService windowService)
    {
        _titleScreenMenu = titleScreenMenu;
        _textureProvider = textureProvider;
        _pluginInterface = pluginInterface;
        _framework = framework;
        _windowService = windowService;

        // Deferred startup builds this on a background thread; AddEntry mutates the title-screen
        // menu list that the game iterates on the framework thread, so marshal the registration.
        // Not awaited: plugin shutdown waits for deferred startup on the framework thread, so
        // blocking here could deadlock an early unload. CreateEntry skips itself after Dispose.
        _ = _framework.RunOnFrameworkThread(CreateEntry);

        LogService.Debug(LogCategory.UI, "TitleScreenMenuService initialized");
    }

    private void CreateEntry()
    {
        try
        {
            // Title screen menu requires a 64x64 texture (a downscale of the plugin's images/icon.png)
            var iconPath = Path.Combine(_pluginInterface.AssemblyLocation.DirectoryName!, "title_screen_icon.png");

            if (!File.Exists(iconPath))
            {
                LogService.Warning(LogCategory.UI, $"Title screen icon not found at {iconPath}, skipping title screen menu entry");
                return;
            }

            var icon = _textureProvider.GetFromFile(iconPath);
            lock (_entryLock)
            {
                if (_disposed)
                    return;
                _menuEntry = _titleScreenMenu.AddEntry("Kaleidoscope", icon, OnMenuEntryClicked);
            }
            LogService.Debug(LogCategory.UI, "Title screen menu entry added");
        }
        catch (Exception ex)
        {
            LogService.Error(LogCategory.UI, $"Failed to add title screen menu entry: {ex}");
        }
    }

    private void RemoveEntry()
    {
        lock (_entryLock)
        {
            _disposed = true;
            if (_menuEntry == null)
                return;

            try
            {
                _titleScreenMenu.RemoveEntry(_menuEntry);
                _menuEntry = null;
                LogService.Debug(LogCategory.UI, "Title screen menu entry removed");
            }
            catch (Exception ex)
            {
                LogService.Error(LogCategory.UI, $"Failed to remove title screen menu entry: {ex}");
            }
        }
    }

    private void OnMenuEntryClicked()
    {
        _windowService.OpenMainWindow();
    }

    public void Dispose()
    {
        RemoveEntry();
    }
}
