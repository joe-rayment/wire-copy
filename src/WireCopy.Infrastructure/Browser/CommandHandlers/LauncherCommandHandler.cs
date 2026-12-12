// Licensed under the MIT License. See LICENSE in the repository root.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WireCopy.Application.DTOs.Browser;
using WireCopy.Application.Interfaces;
using WireCopy.Domain.Enums.Browser;
using WireCopy.Infrastructure.Browser.Themes;
using WireCopy.Infrastructure.Browser.UI.Components;
using WireCopy.Infrastructure.Browser.UI.Renderers;

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>
/// Handles launcher-mode commands: grid navigation, bookmark management, search.
/// </summary>
internal static class LauncherCommandHandler
{
    public static async Task<bool> Handle(CommandContext ctx, NavigationCommand command, RenderOptions options, CancellationToken ct)
    {
        var slotBc = ctx.Bookmarks?.Count ?? 0;
        var totalItems = LauncherSlotMap.VirtualTotal(slotBc); // bookmarks + Reading List + Routines halves

        // Setup hotkey: lowercase 'c' opens the unified Setup screen from the
        // launcher (workspace-ayt8 + workspace-9qzh; rebound from 'S' to 'c'
        // in workspace-jby8 to avoid the save-letter overlap and the
        // capital-letter ergonomic hit). Intercepts BEFORE the OpenCollections
        // dispatch — at the launcher the Reading List tile already lives at
        // slot 1 (digit 2) so collection-opening via 'c' is redundant; the
        // letter is therefore safe to repurpose for Setup at this screen.
        // Intercepted before the URL-bar typing fall-through below so the
        // keystroke doesn't get typed into the URL field. The welcome banner
        // one-shot is gated on first-run inside the settings handler call.
        if (command.RawKeyChar == 'c')
        {
            // Welcome banner is for genuine first-run (no credential set yet).
            // Once the user has any credential configured, S still opens
            // Setup but without the orientation banner — they already know
            // what Setup is.
            bool firstRun;
            using (var scope = ctx.ScopeFactory.CreateScope())
            {
                var settingsStore = scope.ServiceProvider.GetRequiredService<IUserSettingsStore>();
                firstRun = SettingsCommandHandler.IsFirstRun(settingsStore);
            }

            await SettingsCommandHandler.HandleConfigScreen(
                ctx, options, ct, showWelcomeBanner: firstRun).ConfigureAwait(false);
            await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
            return true;
        }

        // When URL bar is selected, intercept printable keys to start typing immediately
        if (ctx.NavigationService.LauncherSelectedIndex == -1)
        {
            // Navigation keys: let them through to the switch below
            // Everything else: activate URL input (with the typed char pre-seeded)
            var isNavKey = command.Type is CommandType.MoveDown or CommandType.MoveUp
                or CommandType.CollapseNode or CommandType.ExpandNode
                or CommandType.Quit or CommandType.GoBack
                or CommandType.ActivateLink or CommandType.ShowHelp
                or CommandType.TerminalResized or CommandType.OpenCommandLine
                or CommandType.Undo
                or CommandType.TogglePreloadDetail;

            if (!isNavKey && command.RawKeyChar.HasValue && command.RawKeyChar.Value >= 32)
            {
                await HandleGoToUrl(ctx, options, ct, command.RawKeyChar.Value).ConfigureAwait(false);
                return true;
            }
        }

        // workspace-rzz8o.1 / workspace-vkog4: lowercase 'e' opens the step-by-step
        // "save from your browser" walkthrough — the footer hint advertises it — and Esc
        // lands back here. Deliberately AFTER the URL-bar capture above so an 'e' typed
        // into the URL field still types; it only fires while a tile is selected.
        if (command.RawKeyChar == 'e')
        {
            await ExtensionSetupFlow.RunAsync(ctx, "Launcher", null, ct).ConfigureAwait(false);
            await ctx.RenderCurrentPageAsync(ctx.GetCurrentRenderOptions(), ct).ConfigureAwait(false);
            return true;
        }

        switch (command.Type)
        {
            case CommandType.Quit:
                return false;

            case CommandType.GoBack:
                // workspace-c8v3: Esc dismisses the prefetch detail overlay
                // first when it's up; otherwise fall through to the legacy
                // launcher refresh.
                if (ctx.IsPreloadDetailVisible)
                {
                    ctx.IsPreloadDetailVisible = false;
                    var refreshedOptions = ctx.GetCurrentRenderOptions();
                    await ctx.RenderCurrentPageAsync(refreshedOptions, ct).ConfigureAwait(false);
                    break;
                }

                // Re-render launcher (recovers from error pages shown over launcher mode)
                await ctx.RefreshBookmarksAsync(ct).ConfigureAwait(false);
                await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
                break;

            case CommandType.TogglePreloadDetail:
                ctx.IsPreloadDetailVisible = !ctx.IsPreloadDetailVisible;
                var toggleOptions = ctx.GetCurrentRenderOptions();
                await ctx.RenderCurrentPageAsync(toggleOptions, ct).ConfigureAwait(false);
                break;

            case CommandType.MoveDown:
            case CommandType.MoveUp:
            {
                ctx.NavigationService.LauncherSelectedIndex = MoveSelection(
                    command.Type, 0, slotBc, ctx.NavigationService.LauncherSelectedIndex, GetLayoutColumns(options), LauncherRenderer.PairSideBySide(options));
                AdjustLauncherScroll(ctx, options);
                await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
                break;
            }

            case CommandType.CollapseNode: // h = left
            case CommandType.ExpandNode: // l = right
            {
                ctx.NavigationService.LauncherSelectedIndex = MoveSelection(
                    command.Type, 0, slotBc, ctx.NavigationService.LauncherSelectedIndex, GetLayoutColumns(options), LauncherRenderer.PairSideBySide(options));
                await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
                break;
            }

            case CommandType.ActivateLink:
            {
                var idx = ctx.NavigationService.LauncherSelectedIndex;
                var bookmarkCount = ctx.Bookmarks?.Count ?? 0;
                if (idx == -1)
                {
                    // URL bar selected — activate URL input
                    await HandleGoToUrl(ctx, options, ct).ConfigureAwait(false);
                }
                else if (IsReadingListSlot(idx, bookmarkCount))
                {
                    // Reading List sits at virtual index 1 (workspace-ul5z).
                    await CollectionCommandHandler.HandleOpenCollections(ctx, options, ct).ConfigureAwait(false);
                }
                else if (LauncherSlotMap.IsRoutines(bookmarkCount, idx))
                {
                    // Routines half (workspace-wyvga.3): open the Routines home,
                    // then repaint so its status line is visible.
                    await RoutinesHomeHandler.OpenAsync(ctx, options, ct).ConfigureAwait(false);
                    await ctx.RenderCurrentPageAsync(ctx.GetCurrentRenderOptions(), ct).ConfigureAwait(false);
                }
                else if (ctx.Bookmarks != null)
                {
                    var bookmarkIdx = BookmarkIndexFromVirtual(idx, bookmarkCount);
                    if (bookmarkIdx >= 0 && bookmarkIdx < ctx.Bookmarks.Count)
                    {
                        var bookmark = ctx.Bookmarks[bookmarkIdx];
                        await ctx.NavigateToAsync(bookmark.Url, options, ct).ConfigureAwait(false);
                    }
                }

                break;
            }

            case CommandType.AddBookmark:
                await HandleAddBookmark(ctx, options, ct).ConfigureAwait(false);
                break;

            case CommandType.DeleteItem:
            {
                // Commit any previous pending undo before starting a new delete
                await UndoCommandHandler.ClearOnAction(ctx, ct).ConfigureAwait(false);

                var idx = ctx.NavigationService.LauncherSelectedIndex;
                var bookmarkCount = ctx.Bookmarks?.Count ?? 0;

                // Reading List slot is protected (workspace-ul5z): the user cannot
                // delete it via `d` \u2014 they must clear it via the collection screen.
                // workspace-ej1i.1: say so instead of silently doing nothing.
                if (ctx.Bookmarks != null && idx >= 0 && IsReadingListSlot(idx, bookmarkCount))
                {
                    ctx.NavigationService.SetStatusMessage(
                        "Reading List can't be deleted \u2014 clear it from the collection view");
                }
                else if (ctx.Bookmarks != null && idx >= 0 && LauncherSlotMap.IsRoutines(bookmarkCount, idx))
                {
                    ctx.NavigationService.SetStatusMessage("Routines can't be deleted \u2014 manage them from the Routines home");
                }
                else if (ctx.Bookmarks != null && idx >= 0)
                {
                    var bookmarkIdx = BookmarkIndexFromVirtual(idx, bookmarkCount);
                    if (bookmarkIdx >= 0 && bookmarkIdx < ctx.Bookmarks.Count)
                    {
                        var bookmark = ctx.Bookmarks[bookmarkIdx];

                        // Store undo state before removing from in-memory list.
                        // OriginalIndex is the BOOKMARK index (not the virtual
                        // launcher index) so undo can restore the bookmark to
                        // the correct position regardless of slot ordering.
                        ctx.PendingUndo = new UndoState
                        {
                            Kind = UndoActionKind.BookmarkRemoved,
                            CreatedAtUtc = DateTime.UtcNow,
                            ItemTitle = bookmark.Name,
                            BookmarkId = bookmark.Id,
                            BookmarkUrl = bookmark.Url,
                            BookmarkName = bookmark.Name,
                            OriginalIndex = bookmarkIdx,
                        };

                        // Remove from in-memory list only (not persisted yet)
                        var mutableList = ctx.Bookmarks.ToList();
                        mutableList.RemoveAt(bookmarkIdx);
                        ctx.Bookmarks = mutableList;

                        var newTotal = LauncherSlotMap.VirtualTotal(mutableList.Count);
                        if (ctx.NavigationService.LauncherSelectedIndex >= newTotal)
                        {
                            ctx.NavigationService.LauncherSelectedIndex = Math.Max(0, newTotal - 1);
                        }

                        ctx.NavigationService.SetStatusMessage($"Removed \u00b7 z:undo", UndoState.UndoWindow);
                    }
                }

                await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
                break;
            }

            case CommandType.ReorderUp:
                await HandleReorderUp(ctx, options, ct).ConfigureAwait(false);
                break;

            case CommandType.ReorderDown:
                await HandleReorderDown(ctx, options, ct).ConfigureAwait(false);
                break;

            case CommandType.OpenCollections:
                await CollectionCommandHandler.HandleOpenCollections(ctx, options, ct).ConfigureAwait(false);
                break;

            case CommandType.AddToSchedule:
                // workspace-42q8.4: g s needs an open page — say so (the launcher
                // footer renders the status in the badge slot) instead of no-oping.
                ctx.NavigationService.SetStatusMessage(
                    "Open a site's link list first — g s adds the page you're on to a routine.",
                    TimeSpan.FromSeconds(6));
                await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
                break;

            case CommandType.GoToUrl:
            case CommandType.OpenInBrowser:
                // Select the URL bar, then activate it
                ctx.NavigationService.LauncherSelectedIndex = -1;
                await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
                await HandleGoToUrl(ctx, options, ct).ConfigureAwait(false);
                break;

            case CommandType.OpenCommandLine:
            {
                // workspace-up3zx: mirror the ':' prompt into the HTML launcher pane (invisible otherwise).
                var input = PromptLineMirror.CanMirror(ctx, out var cmdInput)
                    ? await PromptLineMirror.RunAsync(
                        ctx.ExportPromptLine, ":", onChange => cmdInput.PromptForInputMirroredAsync(":", null, ct, null, onChange)).ConfigureAwait(false)
                    : await ctx.InputHandler.PromptForInputAsync(":", ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(input))
                {
                    if (!await SearchCommandHandler.HandleCommandLineInput(ctx, input.Trim(), options, ct).ConfigureAwait(false))
                    {
                        return false;
                    }
                }
                else
                {
                    await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
                }

                break;
            }

            case CommandType.Search:
            {
                // workspace-up3zx: mirror the '/' prompt into the HTML launcher pane.
                var query = PromptLineMirror.CanMirror(ctx, out var searchInput)
                    ? await PromptLineMirror.RunAsync(
                        ctx.ExportPromptLine, "/", onChange => searchInput.PromptForInputMirroredAsync("/", null, ct, null, onChange)).ConfigureAwait(false)
                    : await ctx.InputHandler.PromptForInputAsync("/", ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(query) && ctx.Bookmarks != null)
                {
                    var matchIdx = ctx.Bookmarks
                        .Select((b, i) => (b, i))
                        .Where(x => x.b.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                        .Select(x => x.i)
                        .FirstOrDefault(-1);
                    if (matchIdx >= 0)
                    {
                        ctx.NavigationService.LauncherSelectedIndex = VirtualIndexFromBookmark(matchIdx);
                    }
                    else
                    {
                        ctx.NavigationService.SetStatusMessage($"No bookmarks matching '{query}'");
                    }
                }

                await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
                break;
            }

            case CommandType.ShowHelp:
                await ViewCommandHandler.HandleShowHelp(ctx, options, ct).ConfigureAwait(false);
                break;

            case CommandType.PageDown:
            {
                var layout = ComputeVariantLayout(options);
                var halfRows = Math.Max(1, layout.VisibleRows / 2);
                var step = halfRows * layout.Columns;
                ctx.NavigationService.LauncherSelectedIndex = PageInCells(slotBc, ctx.NavigationService.LauncherSelectedIndex, step);
                AdjustLauncherScroll(ctx, options);
                await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
                break;
            }

            case CommandType.PageUp:
            {
                var layout = ComputeVariantLayout(options);
                var halfRows = Math.Max(1, layout.VisibleRows / 2);
                var step = halfRows * layout.Columns;
                ctx.NavigationService.LauncherSelectedIndex = PageInCells(slotBc, ctx.NavigationService.LauncherSelectedIndex, -step);
                AdjustLauncherScroll(ctx, options);
                await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
                break;
            }

            case CommandType.GoToTop:
                ctx.NavigationService.LauncherSelectedIndex = 0;
                ctx.NavigationService.LauncherScrollOffset = 0;
                await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
                break;

            case CommandType.GoToBottom:
                ctx.NavigationService.LauncherSelectedIndex = Math.Max(0, totalItems - 1);
                AdjustLauncherScroll(ctx, options);
                await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
                break;

            case CommandType.Undo:
                await UndoCommandHandler.HandleUndo(ctx, options, ct).ConfigureAwait(false);
                break;

            case CommandType.TerminalResized:
                // Without this case the switch consumed the resize without
                // re-rendering, leaving the launcher grid — and the HTML pane's
                // exported Columns — at the PRE-resize width until the next
                // keypress. The shared handler re-reads fresh dimensions,
                // re-renders the current (launcher) view, and sends the shell
                // its resize-rendered ack.
                await ViewCommandHandler.HandleTerminalResized(ctx, options, ct).ConfigureAwait(false);
                break;

            case CommandType.JumpToIndex:
            {
                // Digit 1-9 jump. Count carries the digit (1-based). With the
                // Reading List slot reserved at virtual index 1 (workspace-ul5z),
                // the digit-to-virtual mapping is 1:1 with the slot's badge:
                //   digit 1 → virtual 0 (bookmark[0])
                //   digit 2 → virtual 1 (Reading List)
                //   digit 3 → virtual 2 (bookmark[1])
                //   digit N → virtual N-1
                // Out-of-range digits are no-ops so the badge advertisement
                // stays honest.
                var jumped = MoveSelection(command.Type, command.Count, slotBc, ctx.NavigationService.LauncherSelectedIndex, 0);
                if (jumped != ctx.NavigationService.LauncherSelectedIndex)
                {
                    ctx.NavigationService.LauncherSelectedIndex = jumped;
                    AdjustLauncherScroll(ctx, options);
                    await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
                }

                break;
            }
        }

        return true;
    }

    /// <summary>
    /// The launcher's movement keys as a pure function of the selection, shared by the real launcher and the
    /// routine editor's site picker. Down from the URL bar (-1) lands on the first tile; Up from the top row
    /// lands on the URL bar; digits jump (Count is the 1-based digit, out of range keeps the selection).
    /// </summary>
    internal static int MoveSelection(CommandType type, int count, int bookmarkCount, int selected, int cols, bool pairSideBySide = false)
    {
        switch (type)
        {
            case CommandType.MoveDown:
                return selected == -1 ? 0 : MoveInSlots(bookmarkCount, selected, 1, cols, pairSideBySide);
            case CommandType.MoveUp:
                return selected == -1 ? -1 : MoveInSlots(bookmarkCount, selected, 0, cols, pairSideBySide);
            case CommandType.CollapseNode:
                return MoveInSlots(bookmarkCount, selected, 2, cols, pairSideBySide);
            case CommandType.ExpandNode:
                return MoveInSlots(bookmarkCount, selected, 3, cols, pairSideBySide);
            case CommandType.JumpToIndex:
                var target = count - 1;
                return target >= 0 && target < LauncherSlotMap.VirtualTotal(bookmarkCount) ? target : selected;
            default:
                return selected;
        }
    }

    /// <summary>Layout columns the launcher is currently drawn with (HTML pane columns in the shell).</summary>
    internal static int LayoutColumns(RenderOptions options) => GetLayoutColumns(options);

    /// <summary>Scroll offset that keeps the selected cell in view (pure form of the launcher's scroll adjust).</summary>
    internal static int NextScrollOffset(int bookmarkCount, int selectedIndex, int currentOffset, RenderOptions options)
    {
        if (selectedIndex <= 0)
        {
            return 0;
        }

        var layout = ComputeVariantLayout(options);
        var headerPlusUrlBarLines = LauncherRenderer.ComputeHeaderPlusUrlBarLines(options.TerminalWidth, options.ShowSetupHint);
        var viewportHeight = LauncherRenderer.ComputeViewportHeight(options.TerminalHeight);
        var selectedRow = LauncherSlotMap.CellOf(bookmarkCount, selectedIndex) / layout.Columns;
        var cellTopLine = headerPlusUrlBarLines + (selectedRow * layout.CellHeight);
        var cellBottomLine = cellTopLine + layout.CellHeight - 1;
        if (cellTopLine < currentOffset)
        {
            return cellTopLine;
        }

        return cellBottomLine >= currentOffset + viewportHeight ? cellBottomLine - viewportHeight + 1 : currentOffset;
    }

    /// <summary>Virtual index points at the Reading List half (delegates to <see cref="LauncherSlotMap"/>).</summary>
    internal static bool IsReadingListSlot(int virtualIdx, int bookmarkCount) =>
        LauncherSlotMap.IsReadingList(bookmarkCount, virtualIdx);

    /// <summary>Virtual index points at the Routines half.</summary>
    internal static bool IsRoutinesSlot(int virtualIdx, int bookmarkCount) =>
        LauncherSlotMap.IsRoutines(bookmarkCount, virtualIdx);

    /// <summary>Virtual launcher index to bookmark index (-1 for the two halves / URL bar).</summary>
    internal static int BookmarkIndexFromVirtual(int virtualIdx, int bookmarkCount) =>
        LauncherSlotMap.BookmarkIndexFromVirtual(bookmarkCount, virtualIdx);

    /// <summary>One-argument form assuming at least one bookmark (Reading List at 1, Routines at 2).</summary>
    internal static int BookmarkIndexFromVirtual(int virtualIdx) =>
        LauncherSlotMap.BookmarkIndexFromVirtual(1, virtualIdx);

    /// <summary>Bookmark index to its virtual launcher index.</summary>
    internal static int VirtualIndexFromBookmark(int bookmarkIdx) =>
        LauncherSlotMap.VirtualIndexFromBookmark(bookmarkIdx);

    /// <summary>
    /// Arrow movement in cell space (the Reading List and Routines share one
    /// cell). Direction: 0=up 1=down 2=left 3=right. Returns the new virtual
    /// index, or -1 (URL bar) for Up out of the top row.
    /// </summary>
    /// <remarks>
    /// The two halves of the shared cell are stepped between along the axis they are
    /// drawn on: Left and Right when they sit side by side (one-line tiles,
    /// <see cref="LauncherRenderer.PairSideBySide"/>, workspace-6rx3v), Up and Down when
    /// one is drawn over the other.
    /// </remarks>
    internal static int MoveInSlots(int bc, int v, int direction, int cols, bool pairSideBySide = false)
    {
        if (v < 0)
        {
            return v;
        }

        var rl = LauncherSlotMap.ReadingListIndex(bc);
        var routines = rl + 1;
        var (toSecond, toFirst) = pairSideBySide ? (3, 2) : (1, 0);
        if (direction == toSecond && v == rl)
        {
            return routines;
        }

        if (direction == toFirst && v == routines)
        {
            return rl;
        }

        var cell = LauncherSlotMap.CellOf(bc, v);
        if (direction == 0 && cell < cols)
        {
            return -1;
        }

        var target = LauncherNavigationState.MoveInGrid(cell, LauncherSlotMap.CellTotal(bc), direction, cols);
        if (target == cell)
        {
            return v;
        }

        // Entering the split cell lands on the half next to where the selection came
        // from: the bottom one from below when they are stacked, the right-hand one
        // from the right when they are side by side.
        var entersAtSecond = pairSideBySide ? direction == 2 : direction == 0;
        return target == rl && entersAtSecond
            ? routines
            : LauncherSlotMap.FirstVirtual(bc, target);
    }

    /// <summary>
    /// Types a URL inside the launcher's URL bar and returns it normalised, or null when cancelled / empty /
    /// malformed (the reason is already on the status line and the launcher repainted). Shared by the real
    /// launcher and the routine editor's site picker; <paramref name="repaint"/> paints the launcher with
    /// the URL bar selected.
    /// </summary>
    internal static async Task<string?> PromptUrlAsync(
        CommandContext ctx, RenderOptions options, CancellationToken ct, Func<Task> repaint, char? initialChar = null)
    {
        await repaint().ConfigureAwait(false);

        // Calculate URL bar position for inline input. Both the row and the
        // column maths live in LauncherRenderer (ComputeUrlBarInputRow /
        // ComputeUrlBarInputCol) so the prompt can never drift from where
        // BuildUrlBarLines actually drew the bar — the old hand-copied
        // column formula did exactly that (workspace-pn5f).
        var urlBarRow = LauncherRenderer.ComputeUrlBarInputRow(options.TerminalWidth, options.ShowSetupHint);
        var inputCol = LauncherRenderer.ComputeUrlBarInputCol(options.TerminalWidth);

        // Pre-seed with the initial character if provided (user started typing on URL bar)
        var seed = initialChar.HasValue ? initialChar.Value.ToString() : null;

        // Prompt directly inside the URL bar. workspace-0jxo: when a live shell
        // is attached, mirror each keystroke to its HTML launcher pane via the
        // concrete input handler's per-change overload (the buffer is otherwise
        // invisible — the pane covers the terminal). Falls back to the plain
        // prompt when there's no shell or the handler is a test double, so
        // terminal-mode behaviour is unchanged.
        string? input;
        if (ctx.ExportLauncherUrlTyping is { } exportTyping
            && ctx.InputHandler is UI.TerminalInputHandler terminalInput)
        {
            input = await terminalInput.PromptForInputWithChangeAsync(
                string.Empty,
                ct,
                urlBarRow,
                inputCol,
                seed,
                (buffer, cursor) => _ = exportTyping(buffer, cursor)).ConfigureAwait(false);
        }
        else
        {
            input = await ctx.InputHandler.PromptForInputAsync(string.Empty, ct, row: urlBarRow, col: inputCol, initialInput: seed).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(input))
        {
            await repaint().ConfigureAwait(false);
            return null;
        }

        // workspace-80vp3: a file on this computer typed or pasted into the bar opens as a
        // private document; there is then no web address to go to.
        if (ctx.OpenDocumentsAsync != null && NavigationUrl.TryLocalFile(input, out var localFile))
        {
            await ctx.OpenDocumentsAsync([localFile], options, ct).ConfigureAwait(false);
            return null;
        }

        // workspace-khpe.3: validate the typed target before navigating so a
        // malformed entry (spaces, control characters, empty host) reports a
        // clear message on the launcher instead of an opaque load failure.
        if (!NavigationUrl.TryNormalize(input, out var url, out var urlError))
        {
            ctx.NavigationService.SetStatusMessage(urlError);
            await repaint().ConfigureAwait(false);
            return null;
        }

        return url;
    }

    private static int PageInCells(int bc, int v, int cellStep)
    {
        var cell = Math.Clamp(LauncherSlotMap.CellOf(bc, v) + cellStep, 0, LauncherSlotMap.CellTotal(bc) - 1);
        return LauncherSlotMap.FirstVirtual(bc, cell);
    }

    private static async Task HandleGoToUrl(CommandContext ctx, RenderOptions options, CancellationToken ct, char? initialChar = null)
    {
        // Select the URL bar visually. Force the page scroll back to the top
        // so the URL bar is in the viewport.
        ctx.NavigationService.LauncherSelectedIndex = -1;
        ctx.NavigationService.LauncherScrollOffset = 0;
        var url = await PromptUrlAsync(ctx, options, ct, () => ctx.RenderCurrentPageAsync(options, ct), initialChar).ConfigureAwait(false);
        if (url is not null)
        {
            await ctx.NavigateToAsync(url, options, ct).ConfigureAwait(false);
        }
    }

    private static async Task HandleAddBookmark(CommandContext ctx, RenderOptions options, CancellationToken ct)
    {
        var palette = BuiltInThemes.Get(ctx.ThemeProvider.CurrentTheme);

        var steps = new List<WizardStep>
        {
            new()
            {
                Title = "Add Bookmark",
                Fields =
                [
                    new FormFieldConfig
                    {
                        Label = "Name",
                        Placeholder = "My Favorite Site",
                        Validate = v => string.IsNullOrWhiteSpace(v) ? "Name cannot be empty" : null,
                    },
                    new FormFieldConfig
                    {
                        Label = "URL",
                        Placeholder = "https://example.com",
                        HelpText = "https:// is added automatically if omitted",
                        Validate = v => string.IsNullOrWhiteSpace(v) ? "URL cannot be empty" : null,
                    },
                ],
            },
        };

        var result = await WizardRunner.RunAsync(ctx.InputHandler, steps, palette, ct).ConfigureAwait(false);
        if (result == null)
        {
            await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
            return;
        }

        var name = result["Name"];
        var url = result["URL"];

        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            url = "https://" + url;
        }

        try
        {
            using var scope = ctx.ScopeFactory.CreateScope();
            var bookmarkService = scope.ServiceProvider.GetRequiredService<IBookmarkService>();
            await bookmarkService.AddBookmarkAsync(name, url, ct).ConfigureAwait(false);
            await ctx.RefreshBookmarksAsync(ct).ConfigureAwait(false);
            ctx.Logger.LogInformation("Added bookmark: {Name} ({Url})", name, url);
        }
        catch (Exception ex)
        {
            // workspace-xx61: never fail silently — the delete path sets a status,
            // so a failed save must too, or the user assumes the bookmark stuck.
            ctx.Logger.LogWarning(ex, "Failed to add bookmark");
            ctx.NavigationService.SetStatusMessage("Couldn't save bookmark", StatusSeverity.Error);
        }

        await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
    }

    private static Task HandleReorderUp(CommandContext ctx, RenderOptions options, CancellationToken ct)
    {
        return HandleReorder(ctx, options, ct, moveUp: true);
    }

    private static Task HandleReorderDown(CommandContext ctx, RenderOptions options, CancellationToken ct)
    {
        return HandleReorder(ctx, options, ct, moveUp: false);
    }

    /// <summary>
    /// Shift+K / Shift+J bookmark reordering. The selection is a VIRTUAL
    /// launcher index (Reading List occupies virtual slot 1, workspace-ul5z),
    /// so it is mapped through <see cref="BookmarkIndexFromVirtual"/> before
    /// touching the bookmark list — the pre-ej1i code indexed bookmarks with
    /// the raw virtual index and moved the wrong bookmark for any slot past
    /// the Reading List. Feedback (workspace-ej1i.2/.4): boundary no-ops say
    /// "Already at top/bottom", the protected slot says why it won't move,
    /// and persistence failures report "Couldn't move bookmark".
    /// </summary>
    private static async Task HandleReorder(CommandContext ctx, RenderOptions options, CancellationToken ct, bool moveUp)
    {
        var idx = ctx.NavigationService.LauncherSelectedIndex;
        var bookmarkCount = ctx.Bookmarks?.Count ?? 0;

        if (ctx.Bookmarks != null && idx >= 0)
        {
            if (IsReadingListSlot(idx, bookmarkCount))
            {
                ctx.NavigationService.SetStatusMessage("Reading List stays at slot 2 — it can't be reordered");
            }
            else if (IsRoutinesSlot(idx, bookmarkCount))
            {
                ctx.NavigationService.SetStatusMessage("Routines stays at slot 3 \u2014 it can't be reordered");
            }
            else
            {
                var bookmarkIdx = BookmarkIndexFromVirtual(idx, bookmarkCount);
                if (bookmarkIdx >= 0 && bookmarkIdx < ctx.Bookmarks.Count)
                {
                    if (moveUp && bookmarkIdx == 0)
                    {
                        ctx.NavigationService.SetStatusMessage("Already at top");
                    }
                    else if (!moveUp && bookmarkIdx == ctx.Bookmarks.Count - 1)
                    {
                        ctx.NavigationService.SetStatusMessage("Already at bottom");
                    }
                    else
                    {
                        var bookmark = ctx.Bookmarks[bookmarkIdx];
                        try
                        {
                            using var scope = ctx.ScopeFactory.CreateScope();
                            var bookmarkService = scope.ServiceProvider.GetRequiredService<IBookmarkService>();
                            if (moveUp)
                            {
                                await bookmarkService.MoveBookmarkUpAsync(bookmark.Id, ct).ConfigureAwait(false);
                            }
                            else
                            {
                                await bookmarkService.MoveBookmarkDownAsync(bookmark.Id, ct).ConfigureAwait(false);
                            }

                            await ctx.RefreshBookmarksAsync(ct).ConfigureAwait(false);

                            // Follow the bookmark to its new position (in virtual space).
                            if (ctx.Bookmarks != null)
                            {
                                var newBookmarkIdx = IndexOfBookmarkById(ctx.Bookmarks, bookmark.Id);
                                if (newBookmarkIdx < 0)
                                {
                                    newBookmarkIdx = moveUp
                                        ? Math.Max(0, bookmarkIdx - 1)
                                        : Math.Min(Math.Max(0, ctx.Bookmarks.Count - 1), bookmarkIdx + 1);
                                }

                                ctx.NavigationService.LauncherSelectedIndex = VirtualIndexFromBookmark(newBookmarkIdx);
                            }
                        }
                        catch (Exception ex)
                        {
                            ctx.Logger.LogWarning(ex, "Failed to move bookmark {Direction}", moveUp ? "up" : "down");
                            ctx.NavigationService.SetStatusMessage("Couldn't move bookmark", StatusSeverity.Error);
                        }
                    }
                }
            }
        }

        await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
    }

    private static int IndexOfBookmarkById(IReadOnlyList<Domain.Entities.Bookmarks.Bookmark> bookmarks, Guid id)
    {
        for (var i = 0; i < bookmarks.Count; i++)
        {
            if (bookmarks[i].Id == id)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Adjusts <see cref="NavigationService.LauncherScrollOffset"/> so that the
    /// currently selected bookmark cell is fully within the launcher viewport.
    /// </summary>
    /// <remarks>
    /// The launcher is rendered as a single virtual content stream:
    /// <c>[wordmark | URL bar | bookmark grid]</c>. The scroll offset is the
    /// number of *page lines* that have scrolled off the top, NOT a
    /// bookmark-row index. As the cursor moves down through the grid, the
    /// wordmark and URL bar collapse upward off the top of the screen.
    /// <para>
    /// When the URL bar is focused (<c>selectedIndex == -1</c>), the scroll
    /// offset is forced to <c>0</c> so the URL bar is always visible — the
    /// user can never type into a URL bar that has scrolled off-screen.
    /// </para>
    /// <para>
    /// When the cursor lands on the very first bookmark (index 0), the scroll
    /// offset is also reset to 0 so the wordmark reappears together with the
    /// URL bar — avoiding an awkward partial-header state.
    /// </para>
    /// </remarks>
    private static void AdjustLauncherScroll(CommandContext ctx, RenderOptions options)
    {
        ctx.NavigationService.LauncherScrollOffset = NextScrollOffset(
            ctx.Bookmarks?.Count ?? 0,
            ctx.NavigationService.LauncherSelectedIndex,
            ctx.NavigationService.LauncherScrollOffset,
            options);
    }

    private static LauncherLayout ComputeVariantLayout(RenderOptions options)
    {
        return LauncherRenderer.ComputeLayout(
            options.TerminalWidth,
            options.TerminalHeight,
            options.LayoutVariant ?? "Grid",
            options.ShowSetupHint);
    }

    private static int GetLayoutColumns(RenderOptions options)
    {
        // Shell mode: the user sees the HTML pane's responsive grid, so arrows
        // must move in ITS column geometry (the exported LauncherViewState.
        // Columns), not the fixed 2-column terminal grid hidden beneath.
        return options.ShellPane
            ? LauncherRenderer.ShellPaneColumns(options.TerminalWidth)
            : ComputeVariantLayout(options).Columns;
    }
}
