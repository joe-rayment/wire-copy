// Licensed under the MIT License. See LICENSE in the repository root.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WireCopy.Application.DTOs.Browser;
using WireCopy.Application.Interfaces.Browser;
using WireCopy.Domain.Enums.Browser;
using WireCopy.Domain.ValueObjects.Browser;
using static WireCopy.Infrastructure.Browser.UI.KeyRegistry;

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>
/// Handles view switching and width adjustment commands.
/// </summary>
internal static class ViewCommandHandler
{
    private const int DefaultContentWidth = 60;
    private const int WidthStep = 10;
    private const int MinContentWidth = 40;
    private const int MaxContentWidth = 120;

    public static async Task HandleSwitchView(CommandContext ctx, RenderOptions options, CancellationToken ct)
    {
        var viewMode = ctx.NavigationService.CurrentContext.ViewMode;
        if (viewMode is ViewMode.CollectionList or ViewMode.CollectionItems or ViewMode.Launcher)
        {
            return;
        }

        ctx.NavigationService.ToggleViewMode();
        ctx.LineCacheManager.InvalidateLineCache();
        await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
    }

    public static async Task HandleSwitchToHierarchical(CommandContext ctx, RenderOptions options, CancellationToken ct)
    {
        var viewMode = ctx.NavigationService.CurrentContext.ViewMode;
        if (viewMode is ViewMode.CollectionList or ViewMode.CollectionItems or ViewMode.Launcher)
        {
            return;
        }

        ctx.NavigationService.SetViewMode(ViewMode.Hierarchical);
        ctx.LineCacheManager.InvalidateLineCache();
        await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
    }

    public static async Task HandleSwitchToReadable(CommandContext ctx, RenderOptions options, CancellationToken ct)
    {
        var viewMode = ctx.NavigationService.CurrentContext.ViewMode;
        if (viewMode is ViewMode.CollectionList or ViewMode.CollectionItems or ViewMode.Launcher)
        {
            return;
        }

        ctx.NavigationService.SetViewMode(ViewMode.Readable);
        ctx.LineCacheManager.InvalidateLineCache();
        await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
    }

    public static async Task HandleIncreaseWidth(CommandContext ctx, RenderOptions options, CancellationToken ct)
    {
        var current = ctx.ContentWidthOverride ?? DefaultContentWidth;
        var newWidth = Math.Clamp(current + WidthStep, MinContentWidth, MaxContentWidth);
        ctx.ContentWidthOverride = newWidth;
        AnnounceWidthChange(ctx, current, newWidth, boundLabel: "maximum");
        var newOptions = ctx.GetCurrentRenderOptions();
        ctx.LineCacheManager.PreserveScrollPositionAfterRewrap(newOptions);
        await ctx.RenderCurrentPageAsync(newOptions, ct).ConfigureAwait(false);
    }

    public static async Task HandleDecreaseWidth(CommandContext ctx, RenderOptions options, CancellationToken ct)
    {
        var current = ctx.ContentWidthOverride ?? DefaultContentWidth;
        var newWidth = Math.Clamp(current - WidthStep, MinContentWidth, MaxContentWidth);
        ctx.ContentWidthOverride = newWidth;
        AnnounceWidthChange(ctx, current, newWidth, boundLabel: "minimum");
        var newOptions = ctx.GetCurrentRenderOptions();
        ctx.LineCacheManager.PreserveScrollPositionAfterRewrap(newOptions);
        await ctx.RenderCurrentPageAsync(newOptions, ct).ConfigureAwait(false);
    }

    public static async Task HandleResetWidth(CommandContext ctx, RenderOptions options, CancellationToken ct)
    {
        ctx.ContentWidthOverride = null;
        ctx.NavigationService.Announce(
            glyph: null,
            $"Width {DefaultContentWidth} (default)",
            new[]
            {
                new StatusKeyHint(KeyFor(CommandType.DecreaseWidth), "narrow"),
                new StatusKeyHint(KeyFor(CommandType.IncreaseWidth), "widen"),
                new StatusKeyHint(KeyFor(CommandType.ResetWidth), "reset"),
            });
        var newOptions = ctx.GetCurrentRenderOptions();
        ctx.LineCacheManager.PreserveScrollPositionAfterRewrap(newOptions);
        await ctx.RenderCurrentPageAsync(newOptions, ct).ConfigureAwait(false);
    }

    public static async Task HandleOpenLauncher(CommandContext ctx, RenderOptions options, CancellationToken ct)
    {
        ctx.NavigationService.EnterLauncher();
        await ctx.RefreshBookmarksAsync(ct).ConfigureAwait(false);
        await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
    }

    public static async Task HandleCycleTheme(CommandContext ctx, RenderOptions options, CancellationToken ct)
    {
        ctx.ThemeProvider.CycleTheme();
        var routineShowing = ctx.ThemeProvider.CurrentTheme is Domain.Enums.Browser.ThemeName.RoutineAmber
            or Domain.Enums.Browser.ThemeName.RoutineCyan;
        ctx.NavigationService.Announce(
            glyph: null,
            routineShowing
                ? WireCopy.Infrastructure.Scheduling.RoutineText.ThemeDeferred(ctx.ThemeProvider.BaseTheme.ToString())
                : $"Theme: {ctx.ThemeProvider.CurrentTheme}",
            new[] { new StatusKeyHint(KeyFor(CommandType.CycleTheme), "next") });
        ctx.LineCacheManager.InvalidateLineCache();
        using var scope = ctx.ScopeFactory.CreateScope();
        if (scope.ServiceProvider.GetService<IShellChannel>() is { } shell)
        {
            if (routineShowing)
            {
                // The routine variant follows the saved base (cyan when the base is Amber), so a
                // Ctrl+P in routine mode can flip it: tell the shell (xterm, overlay, handle) too.
                var variant = ctx.ThemeProvider.CurrentTheme == Domain.Enums.Browser.ThemeName.RoutineCyan ? "cyan" : "amber";
                await shell.SendUiModeAsync("routine", variant, ct).ConfigureAwait(false);
            }

            // The panes, the rail and the terminal's ground take the theme's colours as well.
            await shell.SendThemeAsync(Themes.PanePalette.For(ctx.ThemeProvider.CurrentTheme), ct).ConfigureAwait(false);
        }

        await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
    }

    public static async Task HandleTerminalResized(CommandContext ctx, RenderOptions options, CancellationToken ct)
    {
        // workspace-7htl: stage timings for the resize→wire latency. Correlate with the
        // detector's "[resize-timing] detected" line to see queue/dispatch delay too.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var newOptions = ctx.GetCurrentRenderOptions();
        var optionsMs = sw.ElapsedMilliseconds;

        if (ctx.LineCacheManager.CachedWidth > 0 && newOptions.MaxContentWidth != ctx.LineCacheManager.CachedWidth)
        {
            ctx.LineCacheManager.PreserveScrollPositionAfterRewrap(newOptions);
        }

        var rewrapMs = sw.ElapsedMilliseconds - optionsMs;
        ctx.LineCacheManager.ClampScrollOffset();
        await ctx.RenderCurrentPageAsync(newOptions, ct).ConfigureAwait(false);
        ctx.Logger.LogInformation(
            "[resize-timing] handled {Width}x{Height}: options={OptionsMs}ms rewrap={RewrapMs}ms render={RenderMs}ms total={TotalMs}ms",
            newOptions.TerminalWidth,
            newOptions.TerminalHeight,
            optionsMs,
            rewrapMs,
            sw.ElapsedMilliseconds - optionsMs - rewrapMs,
            sw.ElapsedMilliseconds);

        // workspace-tj1z.3: the rewrap frame is on the wire — tell the shell so its
        // transition overlay can take the settle capture deterministically (pty byte
        // heuristics cannot tell this frame from an unrelated repaint). Fire-and-forget:
        // the ack must never stall the render loop.
        if (ctx.NotifyResizeRendered is { } notify)
        {
            _ = notify(newOptions.TerminalWidth, newOptions.TerminalHeight);
        }
    }

    public static Task HandleShowHelp(CommandContext ctx, RenderOptions options, CancellationToken ct)
    {
        var mode = ctx.NavigationService.CurrentContext.ViewMode;

        // workspace-80vp3: a private document lists only the keys that work on it.
        var document = mode == ViewMode.Readable && ctx.NavigationService.CurrentPage?.IsPrivateDocument == true;

        // workspace-ja1oc: a kept mail lists only the keys that work on it, too.
        var mail = mode == ViewMode.Readable && Mail.MailItem.IdOf(ctx.NavigationService.CurrentPage?.Url) is not null;

        // workspace-knw9x.4: in the shell the keys are a page of the pane, in the app's own
        // look, instead of a box drawn over terminal text with the pane taken away.
        if (options.ShellPane)
        {
            if (document)
            {
                return ShowHelpPageAsync(ctx, options, "Document", UI.Components.KeybindingPopup.GetDocumentBindings(), ct);
            }

            return mail
                ? ShowHelpPageAsync(ctx, options, "Mail", UI.Components.KeybindingPopup.GetMailBindings(), ct)
                : ShowHelpPageAsync(ctx, options, ScreenName(mode), UI.Components.KeybindingPopup.GetBindings(mode), ct);
        }

        return ShowHelpPopupAsync(
            ctx,
            options,
            (palette, opts) =>
            {
                if (document)
                {
                    UI.Components.KeybindingPopup.RenderDocument(palette, opts.TerminalWidth, opts.TerminalHeight);
                }
                else if (mail)
                {
                    UI.Components.KeybindingPopup.RenderMail(palette, opts.TerminalWidth, opts.TerminalHeight);
                }
                else
                {
                    UI.Components.KeybindingPopup.Render(mode, palette, opts.TerminalWidth, opts.TerminalHeight);
                }
            },
            ct);
    }

    /// <summary>
    /// workspace-syj1.4 — ':help' documents the ':' commands themselves (verb, args,
    /// one-liner) rather than the '?' keybinding popup, which describes keys.
    /// </summary>
    public static Task HandleShowCommandLineHelp(CommandContext ctx, RenderOptions options, CancellationToken ct)
        => options.ShellPane
            ? ShowHelpPageAsync(ctx, options, "Command line", UI.Components.KeybindingPopup.GetCommandLineBindings(), ct, "Commands", "Press : and type one of these")
            : ShowHelpPopupAsync(
                ctx,
                options,
                (palette, opts) => UI.Components.KeybindingPopup.RenderCommandReference(palette, opts.TerminalWidth, opts.TerminalHeight),
                ct);

    public static async Task HandleDumpHtml(CommandContext ctx, RenderOptions options, CancellationToken ct)
    {
        var page = ctx.NavigationService.CurrentPage;
        if (page?.IsPrivateDocument == true)
        {
            // workspace-80vp3: a private document is never written to a file.
            ctx.NavigationService.SetStatusMessage("Not dumped \u2014 " + Documents.PrivateDocuments.NotSaved, TimeSpan.FromSeconds(6));
            await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
            return;
        }

        if (page == null || string.IsNullOrEmpty(page.RawHtml))
        {
            ctx.NavigationService.SetStatusMessage("No page loaded to dump");
            await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
            return;
        }

        try
        {
            var fixturesDir = Path.Combine(Directory.GetCurrentDirectory(), "fixtures");
            Directory.CreateDirectory(fixturesDir);

            var uri = new Uri(page.Url);
            var domain = uri.Host.Replace(".", "_");
            var pathSegment = uri.AbsolutePath.Trim('/').Replace("/", "_");
            if (string.IsNullOrEmpty(pathSegment))
            {
                pathSegment = "index";
            }

            // Sanitize: keep only alphanumeric, underscore, hyphen
            var safePath = new string(pathSegment.Where(c => char.IsLetterOrDigit(c) || c == '_' || c == '-').ToArray());
            if (safePath.Length > 80)
            {
                safePath = safePath[..80];
            }

            var timestamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
            var fileName = $"{domain}_{safePath}_{timestamp}.html";
            var filePath = Path.Combine(fixturesDir, fileName);

            await File.WriteAllTextAsync(filePath, page.RawHtml, ct).ConfigureAwait(false);

            ctx.NavigationService.SetStatusMessage($"HTML dumped to fixtures/{fileName}");
            ctx.Logger.LogInformation("Dumped page HTML to {FilePath} ({Bytes} bytes)", filePath, page.RawHtml.Length);
        }
        catch (Exception ex)
        {
            ctx.NavigationService.SetStatusMessage($"Dump failed: {ex.Message}", StatusSeverity.Error);
            ctx.Logger.LogWarning(ex, "Failed to dump page HTML");
        }

        await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
    }

    public static async Task HandleOpenInBrowser(CommandContext ctx, RenderOptions options, CancellationToken ct)
    {
        var viewMode = ctx.NavigationService.CurrentContext.ViewMode;
        string? url;

        if (viewMode == ViewMode.Hierarchical)
        {
            // In link tree view, open the selected link's URL (what the user is looking at)
            var selectedNode = ctx.NavigationService.CurrentPage?.LinkTree?.GetSelectedNode();
            url = selectedNode?.Link.Url ?? ctx.NavigationService.CurrentPage?.Url;
        }
        else
        {
            // In reader view, collection items, etc. — open the current page URL
            url = ctx.NavigationService.CurrentPage?.Url;
        }

        if (string.IsNullOrEmpty(url))
        {
            ctx.NavigationService.SetStatusMessage("No URL to open");
            await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
            return;
        }

        // Single-window shell (field bug 2026-07-12): the app IS the browser — open the
        // story in the app's OWN pane (same partition/session, spotlight suspends via the
        // mctt divergence path), never an external browser. A shell-side failure still
        // ends here: bouncing to the OS browser is exactly what the user rejected.
        if (ctx.OpenInPaneAsync != null)
        {
            var paneResult = await ctx.OpenInPaneAsync(url).ConfigureAwait(false);
            if (paneResult == PaneOpenResult.Opened)
            {
                ctx.NavigationService.SetStatusMessage("Opened in the live pane — Esc returns to the reader");
                await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
                return;
            }

            if (paneResult == PaneOpenResult.Failed)
            {
                ctx.NavigationService.SetStatusMessage(
                    "Couldn't open the page in the pane (details in logs/wirecopy-*.log)",
                    StatusSeverity.Error);
                await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
                return;
            }
        }

        // workspace-kdda: when the preloader is sitting on a CAPTCHA / login
        // gate, the system browser (Process.Start) lands in a separate
        // context with no shared session — solving the gate there has no
        // effect on the in-app preloader (the user previously saw a blank
        // page on switching to Chrome). Route through the orchestrator's
        // headed-Chrome flow so the user is solving in the SAME browser
        // session the preloader uses.
        var blocked = ctx.PreloadService.GetProgress().BlockedAction;
        if (blocked != null && UrlMatchesDomain(url, blocked.Domain))
        {
            await ctx.OpenInteractiveBrowserAsync(url, options, ct).ConfigureAwait(false);
            return;
        }

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true };
            System.Diagnostics.Process.Start(psi);
            ctx.NavigationService.SetStatusMessage("Opened in browser");
        }
        catch (Exception ex)
        {
            ctx.NavigationService.SetStatusMessage($"Failed to open browser: {ex.Message}", StatusSeverity.Error);
            ctx.Logger.LogWarning(ex, "Failed to open URL in browser: {Url}", url);
        }

        await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// workspace-1m3h.2/.5: announces a width adjustment as a transition
    /// ("Width 60 → 70") so the old value is visible; when the clamp left the
    /// width unchanged we're at a bound and say that instead
    /// ("Width 120 (maximum)" / "Width 40 (minimum)").
    /// </summary>
    private static void AnnounceWidthChange(CommandContext ctx, int oldWidth, int newWidth, string boundLabel)
    {
        var text = newWidth == oldWidth
            ? $"Width {newWidth} ({boundLabel})"
            : $"Width {oldWidth} → {newWidth}";
        ctx.NavigationService.Announce(
            glyph: null,
            text,
            new[]
            {
                new StatusKeyHint(KeyFor(CommandType.DecreaseWidth), "narrow"),
                new StatusKeyHint(KeyFor(CommandType.IncreaseWidth), "widen"),
                new StatusKeyHint(KeyFor(CommandType.ResetWidth), "reset"),
            });
    }

    private static bool UrlMatchesDomain(string url, string domain)
    {
        if (string.IsNullOrWhiteSpace(domain) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return string.Equals(uri.Host, domain, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What a screen is called at the head of its keys page.</summary>
    private static string ScreenName(ViewMode mode) => mode switch
    {
        ViewMode.Hierarchical => "Link Tree",
        ViewMode.Readable => "Reader",
        ViewMode.CollectionList => "Collections",
        ViewMode.CollectionItems => "Reading List",
        _ => "Launcher",
    };

    /// <summary>
    /// The keys (or the ':' commands) as a page of the pane; any key that does not move through
    /// them leaves, and the screen underneath is drawn again.
    /// </summary>
    private static async Task ShowHelpPageAsync(
        CommandContext ctx,
        RenderOptions options,
        string screen,
        IReadOnlyList<(string Key, string Description)> bindings,
        CancellationToken ct,
        string title = "Keys",
        string tagline = "What works on this screen")
    {
        await TileHelp.ShowAsync(ctx, screen, bindings, ct, title, tagline).ConfigureAwait(false);

        // The key that left is consumed; anything typed after it must not reach the page as commands.
        ctx.InputHandler.DrainBufferedInput();
        await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
    }

    private static async Task ShowHelpPopupAsync(
        CommandContext ctx,
        RenderOptions options,
        Action<Themes.ThemePalette, RenderOptions> renderPopup,
        CancellationToken ct)
    {
        var palette = Themes.BuiltInThemes.Get(ctx.ThemeProvider.CurrentTheme);

        // Render the popup overlay (paints over current content)
        renderPopup(palette, options);
        ctx.Renderer.LeaveHtmlPanes(); // workspace-wyvga.8: the HTML launcher / link-tree pane would cover the popup

        // Wait for any keypress to dismiss (re-render on resize)
        while (!ct.IsCancellationRequested)
        {
            var command = await ctx.InputHandler.WaitForInputAsync(ct).ConfigureAwait(false);
            if (command.Type == CommandType.TerminalResized)
            {
                // Re-render page + popup on resize
                await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
                options = ctx.GetCurrentRenderOptions();
                renderPopup(palette, options);
                ctx.Renderer.LeaveHtmlPanes();
                continue;
            }

            break;
        }

        // workspace-khpe.7: the dismiss keypress is consumed here; drop any extra
        // keys the user mashed while the popup was up so they don't ghost into the
        // page as commands once control returns to the main loop.
        ctx.InputHandler.DrainBufferedInput();

        // Restore the original page render
        await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
    }
}
