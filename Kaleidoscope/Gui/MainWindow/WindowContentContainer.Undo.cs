using System.Numerics;
using Dalamud.Bindings.ImGui;
using Kaleidoscope.Gui.Animation;
using Kaleidoscope.Gui.Common;
using Kaleidoscope.Services;
using ImGui = Dalamud.Bindings.ImGui.ImGui;

namespace Kaleidoscope.Gui.MainWindow;

/// <summary>
/// Undo for "Remove component": removed tools are kept as layout state and can be restored
/// (with their settings) via the undo toast, Ctrl+Z, or the right-click menus.
/// </summary>
public sealed partial class WindowContentContainer
{
    private const int MaxRemovedToolHistory = 10;
    private const float UndoToastSeconds = 8f;

    private readonly List<RemovedTool> _removedTools = new();
    private DateTime _lastRemovalUtc = DateTime.MinValue;

    private sealed record RemovedTool(ToolComponent Tool, ToolLayoutState State, int Index, string DisplayTitle);

    /// <summary>Whether a removed tool can be restored.</summary>
    internal bool CanUndoRemoveTool => _removedTools.Count > 0;

    /// <summary>Display title of the tool <see cref="UndoRemoveTool"/> would restore, or null.</summary>
    internal string? LastRemovedToolTitle => _removedTools.Count > 0 ? _removedTools[^1].DisplayTitle : null;

    private void RecordRemovedTool(ToolEntry te, int index)
    {
        try
        {
            _removedTools.Add(new RemovedTool(te.Tool, ExportToolState(te.Tool), index, te.Tool.DisplayTitle));
            if (_removedTools.Count > MaxRemovedToolHistory)
                _removedTools.RemoveAt(0);
            _lastRemovalUtc = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            LogService.Error(LogCategory.UI, "Failed to record removed tool for undo", ex);
        }
    }

    /// <summary>Restores the most recently removed tool. Returns false if there is nothing to undo.</summary>
    internal bool UndoRemoveTool()
    {
        if (_removedTools.Count == 0) return false;

        var removed = _removedTools[^1];
        _removedTools.RemoveAt(_removedTools.Count - 1);
        _lastRemovalUtc = DateTime.MinValue; // hide the toast after an undo

        try
        {
            // Still fading out: just cancel the removal.
            var fading = Tools.FindIndex(t => ReferenceEquals(t.Tool, removed.Tool) && t.PendingRemoval);
            if (fading >= 0)
            {
                var te = Tools[fading];
                te.PendingRemoval = false;
                Animator.Start(te.AnimKeyAlpha, Animator.Get(te.AnimKeyAlpha, 0f), 1f, 0.15f, Easing.QuadOut);
                LogService.Debug(LogCategory.UI, $"UndoRemoveTool: cancelled removal of '{removed.DisplayTitle}'");
                return true;
            }

            var tool = CreateToolFromState(removed.State);
            InsertToolInstance(Math.Clamp(removed.Index, 0, Tools.Count), tool);
            _lastContentSize = Vector2.Zero; // re-place the tool from its grid coordinates
            LogService.Debug(LogCategory.UI, $"UndoRemoveTool: restored '{removed.DisplayTitle}'");
            return true;
        }
        catch (Exception ex)
        {
            LogService.Error(LogCategory.UI, $"Failed to restore removed tool '{removed.DisplayTitle}'", ex);
            return false;
        }
    }

    /// <summary>Forgets removed tools (used when a different layout replaces the current one).</summary>
    private void ClearRemovedToolHistory()
    {
        _removedTools.Clear();
        _lastRemovalUtc = DateTime.MinValue;
    }

    /// <summary>Inserts a tool at a position in the tool list (draw order), marking the layout dirty.</summary>
    private void InsertToolInstance(int index, ToolComponent tool)
    {
        var entry = new ToolEntry(tool);
        Tools.Insert(index, entry);
        Animator.Start(entry.AnimKeyAlpha, 0f, 1f, 0.15f, Easing.QuadOut);
        tool.OnToolSettingsChanged += () => MarkLayoutDirty();
        MarkLayoutDirty();
    }

    /// <summary>Ctrl+Z restores the last removed tool while the main window is focused.</summary>
    private void HandleUndoShortcut()
    {
        if (_removedTools.Count == 0) return;

        var io = ImGui.GetIO();
        if (!io.KeyCtrl || io.KeyShift || io.KeyAlt || io.WantTextInput) return;
        if (!ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows)) return;
        if (ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel)) return;
        if (!ImGui.IsKeyPressed(ImGuiKey.Z, false)) return;

        UndoRemoveTool();
    }

    /// <summary>
    /// Shows a short-lived "Removed X — Undo" notice at the bottom of the content area after
    /// a tool is removed. Drawn as its own small window so it stays above the tools.
    /// </summary>
    private void DrawUndoToast(DrawContext ctx)
    {
        if (_removedTools.Count == 0) return;
        var age = (float)(DateTime.UtcNow - _lastRemovalUtc).TotalSeconds;
        if (age < 0f || age > UndoToastSeconds) return;

        var scale = UiScale.Factor;
        var title = _removedTools[^1].DisplayTitle;
        if (title.Length > 40) title = title[..37] + "...";

        // Fade out over the last second.
        var alpha = Math.Clamp(UndoToastSeconds - age, 0f, 1f);
        var bottomCenter = new Vector2((ctx.ContentMin.X + ctx.ContentMax.X) * 0.5f, ctx.ContentMax.Y - 12f * scale);
        ImGui.SetNextWindowPos(bottomCenter, ImGuiCond.Always, new Vector2(0.5f, 1f));
        ImGui.SetNextWindowBgAlpha(0.9f * alpha);

        const ImGuiWindowFlags flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.AlwaysAutoResize
            | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav
            | ImGuiWindowFlags.NoMove;

        ImGui.PushStyleVar(ImGuiStyleVar.Alpha, ImGui.GetStyle().Alpha * alpha);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10f, 6f) * scale);
        try
        {
            if (ImGui.Begin("##KaleidoscopeUndoRemoveToast", flags))
            {
                // Keep the notice above the main window (which brings itself to the front in fullscreen).
                if (!ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel))
                    ImGuiP.BringWindowToDisplayFront(ImGuiP.GetCurrentWindow());

                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted($"Removed \"{title}\"");
                ImGui.SameLine();
                if (ImGui.SmallButton("Undo"))
                    UndoRemoveTool();
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Restore the removed tool (Ctrl+Z)");
            }
            ImGui.End();
        }
        finally
        {
            ImGui.PopStyleVar(2);
        }
    }
}
