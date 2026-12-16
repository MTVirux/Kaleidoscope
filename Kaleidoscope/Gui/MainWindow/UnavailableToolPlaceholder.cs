using Kaleidoscope.Gui.Common;
using ImGui = Dalamud.Bindings.ImGui.ImGui;

namespace Kaleidoscope.Gui.MainWindow;

/// <summary>
/// Stands in for a layout tool that could not be created (unknown type, missing service,
/// or a constructor that threw). It keeps the tool's saved state, including its settings,
/// so saving the layout writes the tool back unchanged instead of dropping it.
/// The user can still move, resize or remove it.
/// </summary>
internal sealed class UnavailableToolPlaceholder : ToolComponent
{
    private readonly ToolLayoutState _savedState;
    private readonly string _typeLabel;

    public UnavailableToolPlaceholder(ToolLayoutState savedState)
    {
        _savedState = savedState.Clone();
        var type = _savedState.Type ?? string.Empty;
        var lastDot = type.LastIndexOf('.');
        _typeLabel = string.IsNullOrWhiteSpace(type) ? "unknown tool" : (lastDot >= 0 ? type[(lastDot + 1)..] : type);
        Title = string.IsNullOrWhiteSpace(_savedState.Title) ? _typeLabel : _savedState.Title;
    }

    public override string ToolName => "Unavailable Tool";

    public override void RenderToolContent()
    {
        ImGui.TextColored(UiColors.ErrorText, "This tool couldn't be loaded.");
        ImGui.TextWrapped($"Type: {_typeLabel}");
        ImGui.TextWrapped("Its settings are kept and saved with the layout. Remove it from the right-click menu if you no longer need it.");
    }

    /// <summary>
    /// Returns the saved state with the placeholder's current placement and appearance,
    /// so moving or resizing it is kept while the tool's own settings stay untouched.
    /// </summary>
    public ToolLayoutState ExportState()
    {
        var state = _savedState.Clone();
        state.Id = Id;
        state.Title = Title;
        state.CustomTitle = CustomTitle;
        state.Position = Position;
        state.Size = Size;
        state.Visible = Visible;
        state.BackgroundEnabled = BackgroundEnabled;
        state.BackgroundColor = BackgroundColor;
        state.HeaderVisible = HeaderVisible;
        state.OutlineEnabled = OutlineEnabled;
        state.GridCol = GridCol;
        state.GridRow = GridRow;
        state.GridColSpan = GridColSpan;
        state.GridRowSpan = GridRowSpan;
        state.HasGridCoords = HasGridCoords;
        return state;
    }

    public override Dictionary<string, object?>? ExportToolSettings()
        => _savedState.ToolSettings.Count > 0 ? new Dictionary<string, object?>(_savedState.ToolSettings) : null;
}
