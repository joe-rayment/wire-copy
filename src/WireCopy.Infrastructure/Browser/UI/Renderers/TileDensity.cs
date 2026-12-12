// <copyright file="TileDensity.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

namespace WireCopy.Infrastructure.Browser.UI.Renderers;

/// <summary>
/// How big the tiles of the launcher and of a story list are drawn in the shell's panes
/// (workspace-6rx3v). "standard" is the size the app has always had and is what runs
/// unless <c>WIRECOPY_TILE_DENSITY</c> names another: the smaller sizes exist so they can
/// be looked at side by side in the real app before one is chosen. A density is two
/// things that must agree — the row heights here, from which the app works out how many
/// tiles to send to a pane, and the matching rules in launcher.css / linktree.css
/// (<c>[data-density]</c>), which draw a tile inside those heights.
/// </summary>
internal static class TileDensity
{
    internal const string EnvironmentVariable = "WIRECOPY_TILE_DENSITY";

    internal const string Standard = "standard";

    /// <summary>Same tile, tightened: title, second line and rule, less air.</summary>
    internal const string Trim = "trim";

    /// <summary>Two lines and a hairline: about twice as many tiles as standard.</summary>
    internal const string Compact = "compact";

    /// <summary>The least a tile can be: one line for a site, a bare headline for a story.</summary>
    internal const string Row = "row";

    /// <summary>The density in force, as the panes are told it.</summary>
    internal static string Current => Normalise(Environment.GetEnvironmentVariable(EnvironmentVariable));

    internal static string Normalise(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        Trim => Trim,
        Compact => Compact,
        Row => Row,
        _ => Standard,
    };

    /// <summary>
    /// One launcher tile row in the pane, in design px: the height the count is first
    /// tried at, and the bounds a row may be drawn between once the rows share the grid.
    /// Mirrors <c>.card</c>'s min-height / max-height in launcher.css for each density.
    /// </summary>
    internal static (double Stride, double Min, double Max) LauncherRow(string density) => density switch
    {
        Trim => (90, 90, 116),
        Compact => (64, 64, 82),
        Row => (44, 44, 56),
        _ => (122, 122, 170),
    };

    /// <summary>
    /// One story row in the pane, in design px (card plus the rule or hairline under it),
    /// for a pane <paramref name="paneWidthPx"/> wide. Mirrors <c>.card</c> in linktree.css.
    /// The smaller densities are whole terminal lines tall (5, 4 and 3): the story list
    /// counts its rows in lines, and a height that is not a whole number of them rounds —
    /// a 120px row counted as 5 lines (109px) admitted a row more than the pane could draw.
    /// </summary>
    internal static (double Stride, double Min, double Max) StoryRow(string density, double paneWidthPx) => density switch
    {
        Trim => Lines(5),
        Compact => Lines(4),
        Row => Lines(3),
        _ => (Math.Clamp(0.162 * paneWidthPx, 165, 242) + 12, LinkTreeRenderer.ShellPaneMinRowPx, LinkTreeRenderer.ShellPaneMaxRowPx),
    };

    private static (double Stride, double Min, double Max) Lines(int lines) =>
        (lines * PanePxModel.LinePx, lines * PanePxModel.LinePx, lines * PanePxModel.LinePx * 1.25);
}
