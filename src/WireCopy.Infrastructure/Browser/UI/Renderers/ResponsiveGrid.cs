// Licensed under the MIT License. See LICENSE in the repository root.

namespace WireCopy.Infrastructure.Browser.UI.Renderers;

/// <summary>
/// Single source of truth for the launcher / story-list card grid shape
/// (workspace-ehon, workspace-21uy). The grid is ALWAYS exactly
/// <see cref="FixedColumns"/> columns wide. workspace-ehon briefly made the
/// column count responsive to window width (1–5 columns from a ~52-char target
/// tile), but the user rejected both extremes it produced: 3–5 skinny columns
/// on a wide desktop window, and a collapse to 1 column when the docked
/// browser sidecar narrows the terminal. How TALL a tile is belongs to each
/// screen: a site on the launcher is one line, a story four (workspace-6rx3v, the
/// sizes the user chose; before that every tile was a quarter of the screen tall,
/// workspace-21uy). The column count never changes with either.
/// </summary>
internal static class ResponsiveGrid
{
    /// <summary>
    /// The column count of every tile grid, at every window width. Each column
    /// takes half the inner width; on a narrow docked terminal the cells get
    /// narrower, never fewer.
    /// </summary>
    internal const int FixedColumns = 2;

    /// <summary>
    /// Number of columns for the given inner content width (terminal width minus
    /// borders). Always <see cref="FixedColumns"/> — see the class remarks.
    /// </summary>
    internal static int ColumnsFor(int innerWidth)
    {
        return FixedColumns;
    }

    /// <summary>
    /// Width (in cells) of one card cell given the inner width and column count.
    /// Reserves one cell per inter-column divider. The LAST column takes the
    /// remainder (<see cref="LastCellWidthFor"/>) so rounding never leaves a
    /// ragged right edge.
    /// </summary>
    internal static int CellWidthFor(int innerWidth, int columns)
    {
        if (columns <= 1)
        {
            return System.Math.Max(1, innerWidth);
        }

        return System.Math.Max(1, (innerWidth - (columns - 1)) / columns);
    }

    /// <summary>
    /// Width (in cells) of the final column: the inner width minus every preceding
    /// cell and the inter-column dividers. Absorbs the integer-division remainder
    /// so the grid's right edge is always flush.
    /// </summary>
    internal static int LastCellWidthFor(int innerWidth, int columns)
    {
        if (columns <= 1)
        {
            return System.Math.Max(1, innerWidth);
        }

        var cell = CellWidthFor(innerWidth, columns);
        var used = (cell * (columns - 1)) + (columns - 1); // preceding cells + dividers
        return System.Math.Max(1, innerWidth - used);
    }
}
