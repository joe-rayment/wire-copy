// Licensed under the MIT License. See LICENSE in the repository root.

using System.Collections.Concurrent;
using WireCopy.Application.DTOs.Browser;

namespace WireCopy.Infrastructure.Browser.UI.Renderers;

/// <summary>
/// What the HTML panes last measured on themselves (workspace-knw9x.1): how tall the grid
/// is and how tall a row may be, per screen and per terminal size.
/// </summary>
/// <remarks>
/// The app decides how many rows a page holds; the stylesheet decides how tall a row is.
/// Until now the app learned the stylesheet's sizes from numbers copied into it by hand
/// and re-probed after every change of type or spacing. Now the pane reports them after it
/// paints, and a size changed in the stylesheet is followed by itself. A frame drawn before
/// the pane has reported for its screen and size uses the caller's estimate; when the report
/// then says otherwise, <see cref="Report"/> answers true and the frame is drawn again.
/// </remarks>
internal static class PaneGeometry
{
    /// <summary>The pane that shows the launcher and every tile screen.</summary>
    internal const string Launcher = "launcher";

    /// <summary>The pane that shows a list of stories.</summary>
    internal const string LinkTree = "linktree";

    /// <summary>How much two measurements may differ and still be the same, in px.</summary>
    private const double SamePx = 0.75;

    /// <summary>One terminal row in pane px, near enough to carry a measurement to a window a few rows taller or shorter.</summary>
    private const double TerminalRowPx = 21.0;

    /// <summary>Sizes remembered before the oldest are let go: a window being dragged passes through many.</summary>
    private const int Remembered = 400;

    private static readonly ConcurrentDictionary<(string Pane, string Key, int Cols, int Rows), PaneMetricsReport> Measured = new();

    /// <summary>
    /// What was last handed out for each screen and size (null: nothing, the caller estimated).
    /// Per size, not per pane: while a page is docked beside the live page its list is asked
    /// for at more than one width, and a report for one must not be judged against another.
    /// </summary>
    private static readonly ConcurrentDictionary<(string Pane, string Key, int Cols, int Rows), PaneMetricsReport?> HandedOut = new();

    /// <summary>
    /// What the pane measured for this screen at this terminal size; when it has not been seen
    /// at this size, its measurement at the nearest size carried over; null when it has never
    /// reported for this screen.
    /// </summary>
    /// <param name="pane"><see cref="Launcher"/> or <see cref="LinkTree"/>.</param>
    /// <param name="key">What shapes the page around the grid (see <see cref="PaneGeometryEcho.Key"/>).</param>
    /// <param name="cols">Terminal columns.</param>
    /// <param name="rows">Terminal rows.</param>
    /// <returns>The sizes to count rows with, or null.</returns>
    internal static PaneMetricsReport? For(string pane, string key, int cols, int rows)
    {
        if (!Measured.TryGetValue((pane, key, cols, rows), out var used))
        {
            used = Nearest(pane, key, cols, rows);
        }

        HandedOut[(pane, key, cols, rows)] = used;
        return used;
    }

    /// <summary>
    /// Takes what a pane measured. True when the frame on screen was drawn for the same screen
    /// and size from other numbers, so it should be drawn again.
    /// </summary>
    /// <param name="report">The pane's measurement.</param>
    /// <returns>Whether to draw again.</returns>
    internal static bool Report(PaneMetricsReport report)
    {
        if (report.GridPx <= 0 || report.RowMinPx <= 0 || report.RowMaxPx < report.RowMinPx || report.Cols <= 0 || report.Rows <= 0)
        {
            return false;
        }

        if (Measured.Count > Remembered)
        {
            Reset();
        }

        var at = (report.Pane, report.Key, report.Cols, report.Rows);
        Measured[at] = report;
        return HandedOut.TryGetValue(at, out var used) && (used is null || Differs(used, report));
    }

    /// <summary>Forgets every measurement.</summary>
    internal static void Reset()
    {
        Measured.Clear();
        HandedOut.Clear();
    }

    private static PaneMetricsReport? Nearest(string pane, string key, int cols, int rows)
    {
        PaneMetricsReport? best = null;
        var bestDistance = int.MaxValue;
        foreach (var (at, report) in Measured)
        {
            if (!string.Equals(at.Pane, pane, StringComparison.Ordinal) || !string.Equals(at.Key, key, StringComparison.Ordinal))
            {
                continue;
            }

            // A change of width moves the page's own spacing a little; a change of height moves the grid by whole rows.
            var distance = (Math.Abs(at.Cols - cols) * 4) + Math.Abs(at.Rows - rows);
            if (distance < bestDistance)
            {
                best = report;
                bestDistance = distance;
            }
        }

        return best is null
            ? null
            : best with { Cols = cols, Rows = rows, GridPx = Math.Max(best.RowMinPx, best.GridPx + ((rows - best.Rows) * TerminalRowPx)) };
    }

    private static bool Differs(PaneMetricsReport a, PaneMetricsReport b) =>
        Math.Abs(a.GridPx - b.GridPx) > SamePx
        || Math.Abs(a.RowMinPx - b.RowMinPx) > SamePx
        || Math.Abs(a.RowMaxPx - b.RowMaxPx) > SamePx
        || Math.Abs(a.MarkTopPx - b.MarkTopPx) > SamePx
        || Math.Abs(a.MarkBottomPx - b.MarkBottomPx) > SamePx
        || Math.Abs(a.SectionPx - b.SectionPx) > SamePx;
}
