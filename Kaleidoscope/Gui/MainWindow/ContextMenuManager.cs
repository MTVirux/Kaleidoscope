using System.Numerics;
using Kaleidoscope.Gui.Common;
using Kaleidoscope.Gui.MainWindow.Tools.Data;
using Kaleidoscope.Services;
using ImGui = Dalamud.Bindings.ImGui.ImGui;
using Dalamud.Bindings.ImGui;

namespace Kaleidoscope.Gui.MainWindow;

/// <summary>
/// Manages right-click context menus for the content area and individual tools.
/// Extracted from WindowContentContainer.Drawing.cs for single-responsibility.
/// </summary>
internal sealed class ContextMenuManager
{
    // Popup state
    private int _contextToolIndex = -1;
    private string? _pendingPopup = null;
    private Vector2 _pendingPopupPos = Vector2.Zero;
    private Vector2 _lastContextClickRel;

    // Layout modal state
    private bool _saveLayoutPopupOpen = false;
    private string _layoutNameBuffer = string.Empty;
    private bool _newLayoutPopupOpen = false;
    private string _newLayoutNameBuffer = string.Empty;

    /// <summary>
    /// Detects right-clicks over tools or empty content area and queues appropriate popups.
    /// </summary>
    public void HandleRightClick(DrawContext ctx, IReadOnlyList<ToolEntry> tools)
    {
        var io = ImGui.GetIO();
        var mouse = io.MousePos;
        var isOverContent = mouse.X >= ctx.ContentMin.X && mouse.X <= ctx.ContentMax.X &&
                            mouse.Y >= ctx.ContentMin.Y && mouse.Y <= ctx.ContentMax.Y;

        // Fire on release (not press) so inner widgets like BeginPopupContextItem —
        // which also fire on release — get a chance to open their own popup first.
        // OpenPendingPopup then defers to whichever inner popup grabbed the click.
        if (!isOverContent || !ImGui.IsMouseReleased(ImGuiMouseButton.Right)) return;

        // Any right-click inside a tool's bounds queues its context menu. Inner widgets
        // (e.g. row-level BeginPopupContextItem in tables) can still grab the click for
        // their own popup — OpenPendingPopup defers to them by checking IsPopupOpen.
        var clickedTool = -1;
        try
        {
            for (var ti = 0; ti < tools.Count; ti++)
            {
                var tt = tools[ti].Tool;
                if (!tt.Visible) continue;
                var tmin = tt.Position + ctx.ContentOrigin;
                var tmax = tmin + tt.Size;

                if (mouse.X >= tmin.X && mouse.X <= tmax.X && mouse.Y >= tmin.Y && mouse.Y <= tmax.Y)
                {
                    clickedTool = ti;
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            LogService.Debug(LogCategory.UI, $"Tool click detection error: {ex.Message}");
        }

        if (clickedTool >= 0)
        {
            _contextToolIndex = clickedTool;
            _lastContextClickRel = mouse - ctx.ContentOrigin;
            _pendingPopup = "tool_context_menu";
            _pendingPopupPos = mouse;
        }
        else if (ctx.EditMode)
        {
            _lastContextClickRel = mouse - ctx.ContentOrigin;
            _pendingPopup = "content_context_menu";
            _pendingPopupPos = mouse;
        }
    }

    /// <summary>Opens any popup that was queued in the previous frame.</summary>
    public void OpenPendingPopup()
    {
        if (_pendingPopup == null) return;

        // If an inner widget already opened a popup for the same right-click
        // (e.g. a table row's BeginPopupContextItem), defer to it rather than
        // overriding it with the tool/content context menu.
        if (ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId))
        {
            _pendingPopup = null;
            return;
        }

        ImGui.SetNextWindowPos(_pendingPopupPos);
        ImGui.OpenPopup(_pendingPopup);
        _pendingPopup = null;
    }

    /// <summary>
    /// Draws the content area context menu (add tools, layout operations).
    /// </summary>
    public void DrawContentContextMenu(
        DrawContext ctx,
        ILayoutHost host,
        IReadOnlyList<ToolRegistration> toolRegistry,
        Action<ToolComponent> addToolInstance,
        LayoutGridSettings gridSettings,
        DialogManager dialogManager,
        Action<LayoutArrangement>? applyArrangement = null,
        string? lastRemovedToolTitle = null,
        Action? undoRemoveTool = null)
    {
        // Keep popup open even if temp edit mode keys are released
        if (!ctx.EditMode && !ImGui.IsPopupOpen("content_context_menu")) return;

        if (!ImGui.BeginPopup("content_context_menu")) return;

        try
        {
            if (DrawUndoRemoveMenuItem(lastRemovedToolTitle, undoRemoveTool))
                ImGui.Separator();

            if (ImGui.BeginMenu("Add tool"))
            {
                var rootNode = new MenuNode();

                foreach (var reg in toolRegistry)
                {
                    var path = (reg.CategoryPath ?? "").Split(new[] { '>' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(s => s.Trim()).Where(s => !string.IsNullOrEmpty(s)).ToArray();
                    var cur = rootNode;
                    foreach (var part in path)
                    {
                        if (!cur.Children.TryGetValue(part, out var child))
                        {
                            child = new MenuNode();
                            cur.Children[part] = child;
                        }
                        cur = child;
                    }
                    cur.Items.Add(reg);
                }

                DrawMenuNode(rootNode, ctx, gridSettings, addToolInstance);
                ImGui.EndMenu();
            }

            if (applyArrangement != null && ImGui.BeginMenu("Quick Layouts"))
            {
                if (ImGui.MenuItem("Single Column"))
                    applyArrangement(LayoutArrangement.SingleColumn);
                if (ImGui.MenuItem("Two Columns"))
                    applyArrangement(LayoutArrangement.TwoColumn);
                if (ImGui.MenuItem("Three Columns"))
                    applyArrangement(LayoutArrangement.ThreeColumn);
                if (ImGui.MenuItem("Split Horizontal"))
                    applyArrangement(LayoutArrangement.SplitHorizontal);
                if (ImGui.MenuItem("Split Vertical"))
                    applyArrangement(LayoutArrangement.SplitVertical);
                if (ImGui.MenuItem("Dashboard"))
                    applyArrangement(LayoutArrangement.Dashboard);

                ImGui.EndMenu();
            }

            ImGui.Separator();

            // Layout info line
            var layoutName = host.GetCurrentLayoutName();
            var isDirty = host.IsDirty;
            var displayName = isDirty ? $"{layoutName} *" : layoutName;
            ImGui.TextDisabled($"Layout: {displayName}");

            // Save Layout (enabled only when dirty)
            if (ImGui.MenuItem("Save Layout", isDirty))
            {
                try { host.SaveLayoutExplicit(); }
                catch (Exception ex) { LogService.Error(LogCategory.UI, "Failed to save layout", ex); }
            }

            // Discard Changes (only shown when dirty)
            if (isDirty)
            {
                if (ImGui.MenuItem("Discard Changes"))
                {
                    try { host.DiscardChanges(); }
                    catch (Exception ex) { LogService.Error(LogCategory.UI, "Failed to discard changes", ex); }
                }
            }

            ImGui.Separator();

            // New / Save As / Load layouts
            if (ImGui.MenuItem("New layout..."))
            {
                _newLayoutNameBuffer = "";
                _newLayoutPopupOpen = true;
            }

            if (ImGui.MenuItem("Save layout as..."))
            {
                _layoutNameBuffer = "";
                _saveLayoutPopupOpen = true;
            }

            if (ImGui.BeginMenu("Load layout"))
            {
                try
                {
                    var names = host.GetAvailableLayoutNames();
                    foreach (var n in names)
                    {
                        if (ImGui.MenuItem(n))
                        {
                            try { host.LoadLayout(n); }
                            catch (Exception ex) { LogService.Error(LogCategory.UI, $"Failed to load layout '{n}'", ex); }
                            ImGui.CloseCurrentPopup();
                        }
                    }
                }
                catch (Exception ex)
                {
                    LogService.Error(LogCategory.UI, "Failed to get layout names", ex);
                }
                ImGui.EndMenu();
            }

            ImGui.Separator();

            // Edit grid resolution
            if (ImGui.MenuItem("Edit grid resolution..."))
            {
                dialogManager.OpenGridResolution(gridSettings, ctx.EffectiveCols, ctx.EffectiveRows);
            }

            // Manage Layouts
            if (ImGui.MenuItem("Manage Layouts..."))
            {
                try { host.OpenLayoutsManager(); }
                catch (Exception ex) { LogService.Error(LogCategory.UI, "Failed to open layouts manager", ex); }
            }
        }
        catch (Exception ex)
        {
            LogService.Error(LogCategory.UI, "Error in context menu", ex);
        }

        ImGui.EndPopup();
    }

    /// <summary>
    /// Draws the layout save/new modals that can be opened from the content context menu.
    /// </summary>
    public void DrawLayoutModals(DrawContext ctx, bool editMode, ILayoutHost host, DialogManager dialogManager)
    {
        if (!editMode && !_saveLayoutPopupOpen && !_newLayoutPopupOpen && !dialogManager.IsGridResolutionOpen)
            return;

        // Save layout modal
        if (_saveLayoutPopupOpen && !ImGui.IsPopupOpen("save_layout_popup"))
        {
            ImGui.OpenPopup("save_layout_popup");
        }
        if (ImGui.BeginPopupModal("save_layout_popup", ref _saveLayoutPopupOpen, ImGuiWindowFlags.AlwaysAutoResize))
        {
            try
            {
                ImGui.TextUnformatted("Enter a name for this layout:");
                ImGui.InputText("##layoutname", ref _layoutNameBuffer, ConfigStatic.TextInputBufferSize);
                if (LayoutNameExists(host, _layoutNameBuffer))
                    ImGui.TextColored(UiColors.Warning, "A layout with this name exists and will be overwritten.");
                if (ImGui.Button("Save"))
                {
                    if (!string.IsNullOrWhiteSpace(_layoutNameBuffer))
                    {
                        // null = save what is currently shown, including unsaved edits
                        try { host.SaveLayout(_layoutNameBuffer, null); }
                        catch (Exception ex) { LogService.Error(LogCategory.UI, $"Failed to save layout '{_layoutNameBuffer}'", ex); }
                        ImGui.CloseCurrentPopup();
                        _saveLayoutPopupOpen = false;
                    }
                }
                ImGui.SameLine();
                if (ImGui.Button("Cancel"))
                {
                    ImGui.CloseCurrentPopup();
                    _saveLayoutPopupOpen = false;
                }
            }
            catch (Exception ex)
            {
                LogService.Error(LogCategory.UI, "Error in save layout popup", ex);
            }
            ImGui.EndPopup();
        }

        // New layout modal
        if (_newLayoutPopupOpen && !ImGui.IsPopupOpen("new_layout_popup"))
        {
            ImGui.OpenPopup("new_layout_popup");
        }
        if (ImGui.BeginPopupModal("new_layout_popup", ref _newLayoutPopupOpen, ImGuiWindowFlags.AlwaysAutoResize))
        {
            try
            {
                ImGui.TextUnformatted("Enter a name for the new layout:");
                ImGui.InputText("##newlayoutname", ref _newLayoutNameBuffer, ConfigStatic.TextInputBufferSize);
                var nameTaken = LayoutNameExists(host, _newLayoutNameBuffer);
                if (nameTaken)
                    ImGui.TextColored(UiColors.Warning, "A layout with this name already exists.");
                if (nameTaken) ImGui.BeginDisabled();
                if (ImGui.Button("Create"))
                {
                    if (!string.IsNullOrWhiteSpace(_newLayoutNameBuffer))
                    {
                        // Creates the empty layout and switches the window to it
                        // (asking about unsaved changes to the current layout first).
                        try { host.SaveLayout(_newLayoutNameBuffer, new List<ToolLayoutState>()); }
                        catch (Exception ex) { LogService.Error(LogCategory.UI, $"Failed to create layout '{_newLayoutNameBuffer}'", ex); }
                        ImGui.CloseCurrentPopup();
                        _newLayoutPopupOpen = false;
                    }
                }
                if (nameTaken) ImGui.EndDisabled();
                ImGui.SameLine();
                if (ImGui.Button("Cancel"))
                {
                    ImGui.CloseCurrentPopup();
                    _newLayoutPopupOpen = false;
                }
            }
            catch (Exception ex)
            {
                LogService.Error(LogCategory.UI, "Error in new layout popup", ex);
            }
            ImGui.EndPopup();
        }
    }

    /// <summary>
    /// Draws the tool-specific context menu (rename, duplicate, appearance, settings, remove).
    /// </summary>
    public void DrawToolContextMenu(
        DrawContext ctx,
        IReadOnlyList<ToolEntry> tools,
        ILayoutHost host,
        DialogManager dialogManager,
        Action<ToolComponent> duplicateTool,
        Action markDirty,
        Action<int> removeTool,
        string? lastRemovedToolTitle = null,
        Action? undoRemoveTool = null)
    {
        if (!ImGui.BeginPopup("tool_context_menu")) return;

        try
        {
            // If index became invalid, try to resolve by click position
            if (!(_contextToolIndex >= 0 && _contextToolIndex < tools.Count))
            {
                try
                {
                    var wp = ImGui.GetWindowPos();
                    var co = wp + ImGui.GetWindowContentRegionMin();
                    var absClick = co + _lastContextClickRel;
                    var found = -1;
                    for (var ti = 0; ti < tools.Count; ti++)
                    {
                        var tt = tools[ti].Tool;
                        if (!tt.Visible) continue;
                        var tmin = tt.Position + co;
                        var tmax = tmin + tt.Size;
                        if (absClick.X >= tmin.X && absClick.X <= tmax.X && absClick.Y >= tmin.Y && absClick.Y <= tmax.Y)
                        {
                            found = ti;
                            break;
                        }
                    }
                    if (found >= 0) _contextToolIndex = found;
                }
                catch (Exception ex)
                {
                    LogService.Debug(LogCategory.UI, $"Tool context find error: {ex.Message}");
                }
            }

            if (_contextToolIndex >= 0 && _contextToolIndex < tools.Count)
            {
                var t = tools[_contextToolIndex].Tool;
                ImGui.TextUnformatted(t.DisplayTitle ?? "Tool");
                ImGui.Separator();

                // Tool-specific context menu options (shown first)
                var customOptions = t.GetContextMenuOptions();
                if (customOptions != null && customOptions.Count > 0)
                {
                    foreach (var option in customOptions)
                    {
                        if (option.SeparatorBefore) ImGui.Separator();

                        var label = option.Icon != null ? $"{option.Icon} {option.Label}" : option.Label;

                        if (option.IsChecked.HasValue)
                        {
                            var isChecked = option.IsChecked.Value;
                            if (ImGui.MenuItem(label, option.Shortcut ?? "", isChecked, option.Enabled))
                            {
                                option.OnClick();
                                ImGui.CloseCurrentPopup();
                            }
                        }
                        else
                        {
                            if (ImGui.MenuItem(label, option.Shortcut ?? "", false, option.Enabled))
                            {
                                option.OnClick();
                                ImGui.CloseCurrentPopup();
                            }
                        }

                        if (option.Tooltip != null && ImGui.IsItemHovered())
                            ImGui.SetTooltip(option.Tooltip);

                        if (option.SeparatorAfter) ImGui.Separator();
                    }
                    ImGui.Separator();
                }

                // Rename option
                if (ImGui.MenuItem("Rename..."))
                {
                    ImGui.CloseCurrentPopup();
                    dialogManager.OpenRenameModal(t, t.CustomTitle ?? t.Title ?? "");
                }

                // Duplicate option
                if (ImGui.MenuItem("Duplicate"))
                {
                    try { duplicateTool(t); }
                    catch (Exception ex) { LogService.Error(LogCategory.UI, "Failed to duplicate tool", ex); }
                    ImGui.CloseCurrentPopup();
                }

                ImGui.Separator();

                if (ImGui.BeginMenu("Appearance"))
                {
                    var bg = t.BackgroundEnabled;
                    if (ImGui.Checkbox("Show background", ref bg)) { t.BackgroundEnabled = bg; markDirty(); }
                    var hdr = t.HeaderVisible;
                    if (ImGui.Checkbox("Show header", ref hdr)) { t.HeaderVisible = hdr; markDirty(); }
                    var outline = t.OutlineEnabled;
                    if (ImGui.Checkbox("Show outline", ref outline)) { t.OutlineEnabled = outline; markDirty(); }

                    ImGui.Separator();

                    var defaultBgColor = host.ConfigService?.Config.UIColors.ToolBackground
                        ?? new Vector4(211f / 255f, 58f / 255f, 58f / 255f, 0.5f);
                    var (colorChanged, newColor) = ImGuiHelpers.ColorPickerWithReset(
                        "Background color", t.BackgroundColor, defaultBgColor, "Background color");
                    if (colorChanged) { t.BackgroundColor = newColor; markDirty(); }

                    ImGui.EndMenu();
                }

                ImGui.Separator();

                // Tool settings
                if (t.HasSettings && ImGui.MenuItem("Settings..."))
                {
                    ImGui.CloseCurrentPopup();
                    dialogManager.OpenToolSettings(t);
                }

                // Save as Preset (for Data tools)
                if (t is DataTool && host.CanSavePresets)
                {
                    if (ImGui.MenuItem($"Save {t.ToolName} Preset"))
                    {
                        ImGui.CloseCurrentPopup();
                        dialogManager.OpenSavePreset(t);
                    }
                }

                ImGui.Separator();
                if (ImGui.MenuItem("Remove component"))
                {
                    try { removeTool(_contextToolIndex); }
                    catch (Exception ex) { LogService.Error(LogCategory.UI, "Failed to remove component", ex); }
                    ImGui.CloseCurrentPopup();
                }
                DrawUndoRemoveMenuItem(lastRemovedToolTitle, undoRemoveTool);
                ImGui.Separator();
                if (ImGui.Button("Close")) ImGui.CloseCurrentPopup();
            }
        }
        catch (Exception ex)
        {
            LogService.Error(LogCategory.UI, "Error in tool context menu", ex);
        }
        ImGui.EndPopup();
        _contextToolIndex = -1;
    }

    // ── Private Helpers ─────────────────────────────────────────────────

    /// <summary>Draws "Undo remove" when a removed tool can be restored. Returns true if drawn.</summary>
    private static bool DrawUndoRemoveMenuItem(string? lastRemovedToolTitle, Action? undoRemoveTool)
    {
        if (lastRemovedToolTitle == null || undoRemoveTool == null)
            return false;

        if (ImGui.MenuItem($"Undo remove \"{lastRemovedToolTitle}\"", "Ctrl+Z"))
        {
            try { undoRemoveTool(); }
            catch (Exception ex) { LogService.Error(LogCategory.UI, "Failed to undo tool removal", ex); }
            ImGui.CloseCurrentPopup();
        }
        return true;
    }

    /// <summary>Whether a layout of the current mode already uses this name.</summary>
    private static bool LayoutNameExists(ILayoutHost host, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        try
        {
            var trimmed = name.Trim();
            return host.GetAvailableLayoutNames().Any(n => string.Equals(n, trimmed, StringComparison.Ordinal));
        }
        catch
        {
            return false;
        }
    }

    private void DrawMenuNode(
        MenuNode node, DrawContext ctx, LayoutGridSettings gridSettings,
        Action<ToolComponent> addToolInstance)
    {
        foreach (var reg in node.Items)
        {
            if (ImGui.MenuItem(reg.Label))
            {
                try
                {
                    var tool = reg.Factory(_lastContextClickRel);
                    if (tool != null)
                    {
                        tool.Id = reg.Id;
                        try
                        {
                            var subW = GridMath.SubdivisionSize(ctx.CellW, gridSettings.Subdivisions);
                            var subH = GridMath.SubdivisionSize(ctx.CellH, gridSettings.Subdivisions);
                            tool.Position = new Vector2(
                                GridMath.Snap(tool.Position.X, subW),
                                GridMath.Snap(tool.Position.Y, subH));

                            if (ctx.CellW > 0 && ctx.CellH > 0)
                            {
                                tool.GridCol = GridMath.PixelToGrid(tool.Position.X, ctx.CellW);
                                tool.GridRow = GridMath.PixelToGrid(tool.Position.Y, ctx.CellH);
                                tool.GridColSpan = GridMath.PixelToGrid(tool.Size.X, ctx.CellW);
                                tool.GridRowSpan = GridMath.PixelToGrid(tool.Size.Y, ctx.CellH);
                                tool.HasGridCoords = true;
                            }
                        }
                        catch (Exception ex)
                        {
                            LogService.Debug(LogCategory.UI, $"Tool snap error: {ex.Message}");
                        }
                        addToolInstance(tool);
                    }
                }
                catch (Exception ex)
                {
                    LogService.Error(LogCategory.UI, $"Failed to create tool '{reg.Id}'", ex);
                }
            }
        }

        foreach (var kv in node.Children)
        {
            if (ImGui.BeginMenu(kv.Key))
            {
                DrawMenuNode(kv.Value, ctx, gridSettings, addToolInstance);
                ImGui.EndMenu();
            }
        }
    }

    /// <summary>Helper class for building hierarchical tool menus.</summary>
    private sealed class MenuNode
    {
        public readonly Dictionary<string, MenuNode> Children = new();
        public readonly List<ToolRegistration> Items = new();
    }
}
