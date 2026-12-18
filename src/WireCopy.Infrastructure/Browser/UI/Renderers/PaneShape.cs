// Licensed under the MIT License. See LICENSE in the repository root.

namespace WireCopy.Infrastructure.Browser.UI.Renderers;

/// <summary>
/// What shapes a page in the launcher's pane around its grid (workspace-knw9x.1): which
/// screen it is, whether it has the bar and the hint row, and how many lines of text a
/// tile carries. The pane echoes <see cref="Key"/> back with what it measured.
/// </summary>
/// <param name="Screen">The screen's name ("launcher", "routines", "mail" ...).</param>
/// <param name="Bar">Whether the page has the address bar.</param>
/// <param name="Hint">Whether the hint row under the bar is up.</param>
/// <param name="Lines">Lines of text in a tile: 1 on the launcher, 2 to 4 on tile screens.</param>
internal readonly record struct PaneShape(string Screen, bool Bar, bool Hint, int Lines)
{
    /// <summary>The shape as one word.</summary>
    internal string Key => $"{Screen}|{(Bar ? 'b' : '-')}{(Hint ? 'h' : '-')}|{Lines}";
}
