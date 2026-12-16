using System.Numerics;
using Dalamud.Bindings.ImGui;
using Kaleidoscope.Gui.Widgets.Table;
using ImGui =Dalamud.Bindings.ImGui.ImGui;

namespace Kaleidoscope.Gui.Widgets;

/// <summary>
/// Caches the sorted, filtered, grouped and merged rows the table draws, so that work runs only when
/// the data, the sort or a row-affecting setting changes instead of every frame.
/// </summary>
public sealed partial class ItemTableWidget
{
    /// <summary>Rows ready to draw, and the per-column totals for the total row.</summary>
    private sealed class RowPipeline
    {
        public required PreparedItemTableData Data { get; init; }
        public required ulong Signature { get; init; }
        public required List<DisplayRow> DisplayRows { get; init; }
        public required List<ulong> RowOrder { get; init; }
        public required HashSet<ulong> RevealedHiddenCids { get; init; }
        public required long[] Totals { get; init; }
    }

    /// <summary>One line of the table body: a display row, or one retainer line under it.</summary>
    private readonly record struct DrawEntry(int DisplayRowIndex, int RetainerIndex, int RetainerCount);

    private RowPipeline? _rowPipeline;
    private readonly List<DrawEntry> _drawEntries = new();

    // Widest character name for UseFullNameWidth, measured once per data set and font size.
    private IReadOnlyList<ItemTableCharacterRow>? _nameWidthRows;
    private float _nameWidthFontSize;
    private float _nameWidth;

    private float GetMaxNameWidth(IReadOnlyList<ItemTableCharacterRow> rows)
    {
        var fontSize = ImGui.GetFontSize();
        if (!ReferenceEquals(rows, _nameWidthRows) || fontSize != _nameWidthFontSize)
        {
            var maxNameWidth = 0f;
            foreach (var row in rows)
            {
                var nameWidth = ImGui.CalcTextSize(row.Name).X;
                if (nameWidth > maxNameWidth)
                    maxNameWidth = nameWidth;
            }
            _nameWidthRows = rows;
            _nameWidthFontSize = fontSize;
            _nameWidth = maxNameWidth;
        }
        return _nameWidth;
    }

    /// <summary>
    /// Reads the table's sort specs and stores a changed sort in the settings. Runs every frame
    /// inside the table; the rows are re-sorted only when the stored sort actually changed.
    /// </summary>
    private void SyncSortSpecs(IItemTableWidgetSettings settings)
    {
        if (!settings.Sortable)
            return;

        var sortSpecs = ImGui.TableGetSortSpecs();
        if (!sortSpecs.SpecsDirty)
            return;

        if (sortSpecs.SpecsCount > 0)
        {
            // Read all sort specs for multi-column sorting
            var newSortColumns = new List<SortColumnEntry>();
            for (int i = 0; i < sortSpecs.SpecsCount; i++)
            {
                var spec = sortSpecs.Specs[i];
                newSortColumns.Add(new SortColumnEntry
                {
                    ColumnIndex = spec.ColumnIndex,
                    Ascending = spec.SortDirection == ImGuiSortDirection.Ascending
                });
            }
            settings.SortColumns = newSortColumns;

            // Keep legacy fields in sync with primary sort
            settings.SortColumnIndex = newSortColumns[0].ColumnIndex;
            settings.SortAscending = newSortColumns[0].Ascending;
            _onSettingsChanged?.Invoke();
        }
        else
        {
            // User cleared all sort columns (third header click with SortTristate).
            // Clear the legacy primary sort too, or GetActiveSortColumns would fall back to it
            // and the table would stay sorted by the same column.
            settings.SortColumns = new List<SortColumnEntry>();
            settings.SortColumnIndex = -1;
            _onSettingsChanged?.Invoke();
        }
        sortSpecs.SpecsDirty = false;
    }

    /// <summary>
    /// Returns the rows to draw, rebuilding them only when the data or a setting that affects
    /// sorting, hiding, grouping, merging or totals changed since the last frame.
    /// </summary>
    private RowPipeline GetRowPipeline(
        PreparedItemTableData data,
        IReadOnlyList<ItemColumnConfig> columns,
        List<DisplayColumn> displayColumns,
        bool hideCharColumn,
        IItemTableWidgetSettings settings,
        bool revealHidden)
    {
        var signature = ComputePipelineSignature(columns, displayColumns, hideCharColumn, settings, revealHidden);
        var cached = _rowPipeline;
        if (cached != null && ReferenceEquals(cached.Data, data) && cached.Signature == signature)
            return cached;

        var rows = data.Rows;
        var sortedRows = GetSortedRows(rows, columns, displayColumns, hideCharColumn, settings);

        // Filter out hidden characters (show them dimmed when CTRL is held)
        var revealedHiddenCids = new HashSet<ulong>();
        List<ItemTableCharacterRow> visibleRows;
        if (revealHidden)
        {
            visibleRows = sortedRows;
            foreach (var cid in settings.HiddenCharacters)
                revealedHiddenCids.Add(cid);
        }
        else
        {
            visibleRows = sortedRows.Where(r => !settings.HiddenCharacters.Contains(r.CharacterId)).ToList();
        }

        // Apply grouping if not in Character mode, then sort the groups by the same columns
        var groupedRows = ApplyGrouping(visibleRows, columns, settings.GroupingMode);
        groupedRows = SortGroupedRows(groupedRows, columns, displayColumns, hideCharColumn, settings);

        // Build display rows (handles merged rows)
        var finalDisplayRows = BuildDisplayRows(groupedRows, settings, columns);

        // Filter out rows where all column values are zero if HideZeroRows is enabled
        if (settings.HideZeroRows)
        {
            finalDisplayRows = finalDisplayRows
                .Where(r => r.ItemCounts.Values.Any(v => v != 0))
                .ToList();
        }

        var rowOrder = finalDisplayRows
            .Where(r => !r.IsMerged)
            .SelectMany(r => r.SourceCharacterIds)
            .ToList();

        var totals = new long[displayColumns.Count];
        for (var i = 0; i < displayColumns.Count; i++)
        {
            long sum = 0;
            foreach (var row in finalDisplayRows)
                sum += GetDisplayValue(displayColumns[i], row, columns);
            totals[i] = sum;
        }

        var pipeline = new RowPipeline
        {
            Data = data,
            Signature = signature,
            DisplayRows = finalDisplayRows,
            RowOrder = rowOrder,
            RevealedHiddenCids = revealedHiddenCids,
            Totals = totals,
        };
        _rowPipeline = pipeline;
        return pipeline;
    }

    /// <summary>
    /// Flattens the display rows and their expanded retainer lines into one list, so the list
    /// clipper can draw only the lines in view.
    /// </summary>
    private List<DrawEntry> BuildDrawEntries(List<DisplayRow> displayRows, IItemTableWidgetSettings settings)
    {
        _drawEntries.Clear();
        var isCharacterMode = settings.GroupingMode == TableGroupingMode.Character;

        for (var i = 0; i < displayRows.Count; i++)
        {
            var row = displayRows[i];
            _drawEntries.Add(new DrawEntry(i, -1, 0));

            if (!settings.ShowRetainerBreakdown || row.IsMerged || !row.HasRetainerData)
                continue;

            var isExpanded = isCharacterMode
                ? _expandedCharacterIds.Contains(row.SourceCharacterIds.FirstOrDefault())
                : _expandedGroupNames.Contains(row.Name);
            if (!isExpanded)
                continue;

            var retainerCount = row.RetainerBreakdown!.Count;
            for (var r = 0; r < retainerCount; r++)
                _drawEntries.Add(new DrawEntry(i, r, retainerCount));
        }

        return _drawEntries;
    }

    private static ulong ComputePipelineSignature(
        IReadOnlyList<ItemColumnConfig> columns,
        List<DisplayColumn> displayColumns,
        bool hideCharColumn,
        IItemTableWidgetSettings settings,
        bool revealHidden)
    {
        var h = new SignatureHash();
        h.Add(columns.Count);
        foreach (var column in columns)
            h.Add((ulong)column.Id);
        h.Add(settings.Sortable);
        h.Add(hideCharColumn);
        h.Add(revealHidden);
        h.Add((int)settings.GroupingMode);
        h.Add(settings.HideZeroRows);

        h.Add(settings.SortColumns.Count);
        foreach (var sc in settings.SortColumns)
        {
            h.Add(sc.ColumnIndex);
            h.Add(sc.Ascending);
        }
        h.Add(settings.SortColumnIndex);
        h.Add(settings.SortAscending);

        h.Add(displayColumns.Count);
        foreach (var col in displayColumns)
        {
            h.Add(col.IsMerged);
            h.Add(col.SourceColumnIndices.Count);
            foreach (var idx in col.SourceColumnIndices)
                h.Add(idx);
        }

        // Order-independent over the hidden set
        ulong hiddenSum = 0, hiddenXor = 0;
        foreach (var cid in settings.HiddenCharacters)
        {
            var mixed = SignatureHash.Mix(cid);
            hiddenSum += mixed;
            hiddenXor ^= mixed;
        }
        h.Add(settings.HiddenCharacters.Count);
        h.Add(hiddenSum);
        h.Add(hiddenXor);

        h.Add(settings.MergedRowGroups.Count);
        foreach (var group in settings.MergedRowGroups)
        {
            h.Add(group.Name);
            h.Add((int)group.GroupingMode);
            h.Add(group.Color ?? new Vector4(-1f));
            h.Add(group.CharacterIds.Count);
            foreach (var cid in group.CharacterIds)
                h.Add(cid);
            h.Add(group.GroupKeys.Count);
            foreach (var key in group.GroupKeys)
                h.Add(key);
        }

        return h.Value;
    }

    /// <summary>64-bit FNV-1a style accumulator for the pipeline signature.</summary>
    private struct SignatureHash
    {
        private const ulong Prime = 1099511628211UL;
        private ulong _value;
        private bool _started;

        public ulong Value => _started ? _value : 14695981039346656037UL;

        public static ulong Mix(ulong x)
        {
            x ^= x >> 33;
            x *= 0xff51afd7ed558ccdUL;
            x ^= x >> 33;
            x *= 0xc4ceb9fe1a85ec53UL;
            x ^= x >> 33;
            return x;
        }

        public void Add(ulong v)
        {
            if (!_started)
            {
                _value = 14695981039346656037UL;
                _started = true;
            }
            _value = (_value ^ Mix(v)) * Prime;
        }

        public void Add(int v) => Add((ulong)(uint)v);
        public void Add(bool v) => Add(v ? 1UL : 2UL);
        public void Add(float v) => Add((ulong)BitConverter.SingleToUInt32Bits(v));
        public void Add(Vector4 v) { Add(v.X); Add(v.Y); Add(v.Z); Add(v.W); }
        public void Add(string? s)
        {
            if (s == null) { Add(0UL); return; }
            Add((ulong)s.Length);
            foreach (var c in s)
                Add((ulong)c);
        }
    }
}
