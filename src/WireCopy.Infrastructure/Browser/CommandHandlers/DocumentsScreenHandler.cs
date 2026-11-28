// <copyright file="DocumentsScreenHandler.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using WireCopy.Application.DTOs.Browser;
using WireCopy.Domain.Entities.Browser;
using WireCopy.Domain.Enums.Browser;
using WireCopy.Infrastructure.Browser.UI;
using WireCopy.Infrastructure.Documents;

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>
/// The Documents screen (workspace-80vp3): the private documents open this session, one
/// tile each. Enter opens one in the reader; x forgets one now; Esc goes back. The list
/// is the shelf, and the shelf is memory — nothing here is read from or written to a disk.
/// </summary>
internal static class DocumentsScreenHandler
{
    private const int RowsPerPage = 4;

    /// <summary>How the screen was left.</summary>
    internal enum Outcome
    {
        /// <summary>The user went back.</summary>
        Left,

        /// <summary>The user chose a document: show it.</summary>
        Open,

        /// <summary>The last document was forgotten: there is nothing left to list.</summary>
        Empty,

        /// <summary>A file was dropped while the list was up: the main loop opens it.</summary>
        Arrived,
    }

    /// <summary>
    /// Runs the screen until the user leaves it. <paramref name="forget"/> drops a document
    /// everywhere it is held; <paramref name="arrived"/> completes when a new file is handed
    /// to the app.
    /// </summary>
    public static async Task<(Outcome Outcome, Page? Page)> OpenAsync(
        CommandContext ctx, DocumentShelf shelf, Action<Page> forget, Task arrived, CancellationToken ct)
    {
        var sel = 0;
        string? selId = null;
        string? note = null;
        Task<NavigationCommand>? inputTask = null;

        while (!ct.IsCancellationRequested)
        {
            var pages = shelf.Pages;
            if (pages.Count == 0)
            {
                return (Outcome.Empty, null);
            }

            var screen = Build(pages, note);
            sel = TileGrid.IndexOfId(screen, selId, Math.Clamp(sel, 0, pages.Count - 1));
            screen = screen with { Selected = sel };
            selId = TileGrid.ItemAt(screen, sel)?.Id;
            var current = pages.FirstOrDefault(p => p.Url == selId);
            ctx.Renderer.RenderTileScreen(screen, ctx.GetCurrentRenderOptions());

            inputTask ??= RoutineEditorHandler.TakeParked(ctx) ?? ctx.InputHandler.WaitForInputAsync(ct);
            await Task.WhenAny(inputTask, arrived).ConfigureAwait(false);
            if (!inputTask.IsCompleted)
            {
                ctx.ParkedInput = inputTask; // the key the user has not pressed yet belongs to the next screen
                return (Outcome.Arrived, null);
            }

            var command = await inputTask.ConfigureAwait(false);
            inputTask = null;
            note = null;

            if (command.Type == CommandType.ShowHelp)
            {
                await TileHelp.ShowAsync(
                    ctx,
                    "Documents",
                    [
                        ("ENTER", "Read it"),
                        ("X", "Forget it now: nothing of it is kept"),
                        ("1-9", "Jump to a document"),
                        ("↑ ↓", "Move"),
                        ("ESC", "Back"),
                    ],
                    ct).ConfigureAwait(false);
                continue;
            }

            if (command.RawKeyChar is 'x' or 'X' && current != null)
            {
                forget(current);
                note = "Forgotten — nothing of it is kept. Drop the file again to read it.";
                selId = null;
                continue;
            }

            switch (command.RawKeyChar)
            {
                case 'k':
                    sel = TileGrid.Move(screen, CommandType.MoveUp);
                    selId = null;
                    continue;
                case 'j':
                    sel = TileGrid.Move(screen, CommandType.MoveDown);
                    selId = null;
                    continue;
                default:
                    break;
            }

            switch (command.Type)
            {
                case CommandType.GoBack or CommandType.Quit or CommandType.OpenDocuments:
                    return (Outcome.Left, null);
                case CommandType.MoveUp or CommandType.MoveDown:
                    sel = TileGrid.Move(screen, command.Type);
                    selId = null;
                    break;
                case CommandType.JumpToIndex:
                    sel = TileGrid.Jump(screen, command.Count);
                    selId = null;
                    break;
                case CommandType.ActivateLink when current != null:
                    return (Outcome.Open, current);
                default:
                    break;
            }
        }

        return (Outcome.Left, null);
    }

    private static TileScreen Build(IReadOnlyList<Page> pages, string? note)
    {
        var count = pages.Count == 1 ? "1 document" : $"{pages.Count} documents";
        var cells = pages
            .Select(p => new TileCell
            {
                Tile = new Tile
                {
                    Id = p.Url,
                    Title = p.Metadata?.Title ?? p.Document?.FileName ?? "Document",
                    Hint = p.Document == null ? string.Empty : $"{p.Document.Describe()} · {p.Document.FileName}",
                },
            })
            .ToList();
        return new TileScreen
        {
            Screen = "documents",
            Eyebrow = "Documents",
            Title = "Documents",
            AppLabel = "Documents",
            Tagline = "In memory only — gone when you quit",
            CountLabel = count,
            FooterCount = count,
            BarPlaceholder = null,
            HintRow = note,
            Cells = cells,
            Columns = 1,
            RowsPerPage = RowsPerPage, // a list, not a wall of tiles: four slim rows to a page
            Selected = 0,
            RoutineTiles = false,
            Hints =
            [
                new LauncherHint { Key = "Enter", Label = "read" },
                new LauncherHint { Key = "x", Label = "forget" },
                new LauncherHint { Key = "1-9", Label = "jump" },
                new LauncherHint { Key = "Esc", Label = "back" },
                new LauncherHint { Key = "?", Label = "all keys" },
            ],
        };
    }
}
