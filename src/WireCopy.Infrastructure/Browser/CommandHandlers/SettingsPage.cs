// Licensed under the MIT License. See LICENSE in the repository root.

using WireCopy.Application.DTOs.Browser;

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>
/// The Setup screen as a page of the shell's pane (workspace-knw9x.5): each setting is a row
/// like every other row of the app, with its value under its name and its group at the end of
/// the name's line.
/// </summary>
internal static class SettingsPage
{
    /// <summary>Builds the page.</summary>
    /// <param name="rows">The settings, in the order the selection moves through them.</param>
    /// <param name="selected">The selected row.</param>
    /// <param name="welcome">The first visit: the line under the title welcomes.</param>
    /// <param name="said">What the last action reported; shown in the footer.</param>
    /// <returns>The page.</returns>
    internal static TileScreen Build(IReadOnlyList<SettingsRow> rows, int selected, bool welcome, string? said)
    {
        var action = selected >= 0 && selected < rows.Count ? rows[selected].Action.ToLowerInvariant() : "edit";
        return new TileScreen
        {
            Screen = "settings",
            Numbered = false,
            RoutineTiles = false,
            Eyebrow = "Setup",
            Title = "Settings",
            Tagline = welcome
                ? "Welcome — set up as much or as little as you like. Esc skips for now."
                : "Keys, narration, podcast output and the browser button",
            BarPlaceholder = null,
            Status = string.IsNullOrWhiteSpace(said) ? null : said,
            Cells = rows.Select(Cell).ToList(),
            Selected = selected,
            AppLabel = "Settings",
            Hints =
            [
                new LauncherHint { Key = "Enter", Label = action },
                new LauncherHint { Key = "Esc", Label = "back" },
                new LauncherHint { Key = ":", Label = "run command" },
            ],
        };
    }

    private static TileCell Cell(SettingsRow row) => new()
    {
        Legend = row.Section,
        Tile = new Tile
        {
            Id = $"setting:{row.Id}",
            Title = row.Label,
            Hint = $"{row.DotGlyph} {row.Value}",
            Detail = row.Helper,
            Warn = row.Warning,
        },
    };
}
