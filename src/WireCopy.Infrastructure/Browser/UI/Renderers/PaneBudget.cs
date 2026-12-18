// Licensed under the MIT License. See LICENSE in the repository root.

namespace WireCopy.Infrastructure.Browser.UI.Renderers;

/// <summary>
/// The story pane's grid height and the bounds a story row is drawn between, in the pane's
/// own px (workspace-knw9x.1): measured by the pane, or estimated before it has reported.
/// </summary>
/// <param name="GridPx">Height of the grid the rows share.</param>
/// <param name="StridePx">The row height the count aims for.</param>
/// <param name="MinPx">The shortest a row may be drawn.</param>
/// <param name="MaxPx">The tallest a row may be drawn.</param>
/// <param name="MarkTopPx">What the "more above" mark takes from the grid when it shows.</param>
internal readonly record struct PaneBudget(double GridPx, double StridePx, double MinPx, double MaxPx, double MarkTopPx);
