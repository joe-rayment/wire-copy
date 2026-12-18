// Licensed under the MIT License. See LICENSE in the repository root.

using WireCopy.Application.DTOs.Browser;

namespace WireCopy.Infrastructure.Browser.UI.Renderers;

/// <summary>Builds the launcher-pane view state for a <see cref="TileScreen"/> (workspace-6ifpp.1).</summary>
internal static class TileScreenRenderer
{
    internal static LauncherViewState BuildViewState(TileScreen screen, RenderOptions options)
    {
        var columns = Math.Max(1, screen.Columns);
        var shape = ShapeOf(screen);
        var pageSize = Math.Max(1, columns * (screen.RowsPerPage ?? LauncherRenderer.PaneRows(options, shape, screen.Cells.Count, columns)));

        // Item number of the first item in each cell, and the cell holding the selection.
        var firstItem = new int[screen.Cells.Count];
        var running = 0;
        var selectedCell = -1;
        for (var c = 0; c < screen.Cells.Count; c++)
        {
            firstItem[c] = running;
            var cell = screen.Cells[c];
            var halves = (cell.Top != null ? 1 : 0) + (cell.Bottom != null ? 1 : 0);
            var count = cell.Tile != null ? 1 : halves;
            if (screen.Selected >= running && screen.Selected < running + count)
            {
                selectedCell = c;
            }

            running += count;
        }

        var total = running;
        var page = selectedCell >= 0 ? selectedCell / pageSize : 0;
        var start = page * pageSize;
        var end = Math.Min(screen.Cells.Count, start + pageSize);

        var slots = new List<LauncherSlot>();
        var selectedSlot = -1;
        var emitted = 0;
        for (var c = start; c < end; c++)
        {
            var cell = screen.Cells[c];
            var index = firstItem[c];
            if (cell.Tile != null)
            {
                if (index == screen.Selected)
                {
                    selectedSlot = slots.Count;
                }

                slots.Add(Slot(cell.Tile, index, screen.RoutineTiles ? "routine" : "tile", null, cell.Legend, screen.Numbered));
                emitted++;
            }
            else if (cell.Top != null || cell.Bottom != null)
            {
                if (cell.Top != null)
                {
                    if (index == screen.Selected)
                    {
                        selectedSlot = slots.Count;
                    }

                    slots.Add(Slot(cell.Top, index++, screen.RoutineTiles ? "routines" : "tile", "top", cell.Legend, screen.Numbered));
                    emitted++;
                }

                if (cell.Bottom != null)
                {
                    if (index == screen.Selected)
                    {
                        selectedSlot = slots.Count;
                    }

                    slots.Add(Slot(cell.Bottom, index, screen.RoutineTiles ? "routines" : "tile", "bottom", null, screen.Numbered));
                    emitted++;
                }
            }
            else
            {
                slots.Add(new LauncherSlot { Index = index, Kind = "empty" });
            }
        }

        var cellsShown = end - start;
        var pad = (((cellsShown + columns - 1) / columns) * columns) - cellsShown;
        for (var k = 0; k < pad; k++)
        {
            slots.Add(new LauncherSlot { Index = total, Kind = "empty" });
        }

        var offset = start < firstItem.Length ? firstItem[start] : total;
        return new LauncherViewState
        {
            Screen = screen.Screen,
            Geometry = LauncherRenderer.Echo(options, shape),
            RowLines = shape.Lines,
            Mode = options.UiMode,
            ModeVariant = options.UiModeVariant,
            Eyebrow = screen.Eyebrow,
            Title = screen.Title,
            Tagline = screen.Tagline,
            Version = string.Empty,
            CountLabel = screen.CountLabel,
            FooterCount = screen.FooterCount,
            Footer = new LauncherFooter { Badge = screen.Badge, Status = screen.Status },
            BarHidden = screen.BarPlaceholder == null,
            BarPlaceholder = screen.BarPlaceholder,
            UrlTyping = screen.BarTyping
                ?? (screen.Selected < 0 && screen.BarPlaceholder != null ? new LauncherUrlTyping { Buffer = string.Empty, Cursor = 0 } : null),
            SetupHint = screen.HintRow,
            AppLabel = screen.AppLabel,
            Hints = screen.Hints,
            PromptLine = screen.Confirm,
            Columns = columns,
            BookmarkCount = 0,
            Slots = slots,
            SelectedIndex = screen.Selected < 0 ? -1 : selectedSlot,
            Paging = new LauncherPaging { Offset = offset, Visible = emitted, Total = total },
        };
    }

    /// <summary>
    /// What shapes this screen's page around its grid: its bar, its hint row, and the most
    /// lines of text any of its cells carries (the rows share one height, so one tile with a
    /// third line makes every row taller).
    /// </summary>
    /// <param name="screen">The tile screen.</param>
    /// <returns>The page's shape.</returns>
    internal static PaneShape ShapeOf(TileScreen screen)
    {
        var lines = screen.OneLine ? 1 : screen.Cells.Select(LinesOf).DefaultIfEmpty(1).Max();
        return new PaneShape(screen.Screen, Bar: screen.BarPlaceholder != null, Hint: screen.HintRow != null, Lines: lines);
    }

    /// <summary>
    /// How many lines of text a cell is drawn with. A pair is its two halves, one line each;
    /// a half standing alone in its cell is drawn as a tile.
    /// </summary>
    private static int LinesOf(TileCell cell)
    {
        if (cell.Top is not null && cell.Bottom is not null)
        {
            return 2;
        }

        return (cell.Tile ?? cell.Top ?? cell.Bottom) is { } tile ? LinesOf(tile) : 1;
    }

    /// <summary>A tile's name, then a line each for its hint and its detail, and two for its alert.</summary>
    private static int LinesOf(Tile tile)
    {
        var lines = 1;
        lines += string.IsNullOrEmpty(tile.Hint) ? 0 : 1;
        lines += tile.Detail is null ? 0 : 1;
        lines += tile.Alert is null ? 0 : 2;
        return lines;
    }

    private static LauncherSlot Slot(Tile tile, int index, string kind, string? half, string? legend, bool numbered) => new()
    {
        Index = index,
        Kind = kind,
        Half = half,
        Legend = legend,
        Title = tile.Title,
        Hint = tile.Hint,
        Detail = tile.Detail,
        Alert = tile.Alert,
        Disabled = tile.Disabled,
        Warn = tile.Warn,
        Badge = numbered && index < 9 ? (index + 1).ToString() : null,
    };
}
