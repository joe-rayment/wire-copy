// Licensed under the MIT License. See LICENSE in the repository root.

using WireCopy.Application.DTOs.Browser;
using WireCopy.Domain.Enums.Browser;

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>
/// "?" on any screen: that screen's keys as tiles, drawn in the pane (workspace-6ifpp.7,
/// workspace-knw9x.4). Movement keys page through them; any other key returns and the caller
/// repaints its own screen.
/// </summary>
internal static class TileHelp
{
    /// <summary>Shows the keys and waits until the person leaves.</summary>
    /// <param name="ctx">The command context.</param>
    /// <param name="eyebrow">Where the person is, e.g. "Routines › Morning brief".</param>
    /// <param name="keys">Each key and what it does. An entry without a key is a remark: it is shown as a line above the keys.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="title">The page's title.</param>
    /// <param name="tagline">The line under the title.</param>
    /// <returns>A task that completes when the page is left.</returns>
    internal static async Task ShowAsync(
        CommandContext ctx,
        string eyebrow,
        IReadOnlyList<(string Key, string What)> keys,
        CancellationToken ct,
        string title = "Keys",
        string tagline = "What works on this screen")
    {
        var cells = keys
            .Where(k => !string.IsNullOrEmpty(k.Key))
            .Select((k, i) => new TileCell { Tile = new Tile { Id = $"key:{i}", Title = k.Key, Hint = k.What } })
            .ToList();
        var remarks = Remarks(keys);
        var renderOptions = ctx.GetCurrentRenderOptions();
        var wide = renderOptions.ShellPane || renderOptions.TerminalWidth >= 100;
        var selected = 0;
        while (!ct.IsCancellationRequested)
        {
            var screen = new TileScreen
            {
                Screen = "help",
                Numbered = false,
                Eyebrow = $"{eyebrow} › {title}",
                Title = title,
                Tagline = tagline,
                BarPlaceholder = null,
                HintRow = remarks,

                // The key names take the routine colour on a routine's screens only.
                RoutineTiles = string.Equals(renderOptions.UiMode, "routine", StringComparison.Ordinal),
                Cells = cells,
                Columns = wide ? 3 : 2,
                Selected = selected,
                AppLabel = title,
                Hints = new List<LauncherHint> { new() { Key = "Esc", Label = "back" } },
            };
            ctx.Renderer.RenderTileScreen(screen, ctx.GetCurrentRenderOptions());

            var command = await ctx.InputHandler.WaitForInputAsync(ct).ConfigureAwait(false);
            if (command.Type is CommandType.MoveUp or CommandType.MoveDown or CommandType.MoveLeft
                or CommandType.MoveRight or CommandType.ExpandNode or CommandType.CollapseNode)
            {
                selected = TileGrid.Move(screen, command.Type);
            }
            else if (command.Type != CommandType.TerminalResized)
            {
                return;
            }
        }
    }

    /// <summary>
    /// The entries without a key, as the note above the keys: one remark to a line. A remark
    /// that ends in a comma runs on into the next (the terminal's box breaks a sentence to fit
    /// its width), and a heading written "-- Routines --" loses its dashes.
    /// </summary>
    private static string? Remarks(IReadOnlyList<(string Key, string What)> keys)
    {
        var text = new System.Text.StringBuilder();
        foreach (var remark in keys.Where(k => string.IsNullOrEmpty(k.Key)).Select(k => k.What.Trim(' ', '-')))
        {
            if (text.Length > 0)
            {
                text.Append(text[^1] == ',' ? ' ' : '\n');
            }

            text.Append(remark);
        }

        return text.Length > 0 ? text.ToString() : null;
    }
}
