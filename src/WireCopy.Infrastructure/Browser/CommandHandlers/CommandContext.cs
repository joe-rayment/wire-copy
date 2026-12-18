// Licensed under the MIT License. See LICENSE in the repository root.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WireCopy.Application.DTOs.Browser;
using WireCopy.Application.Interfaces;
using WireCopy.Application.Interfaces.Browser;
using WireCopy.Domain.Entities.Browser;
using WireCopy.Domain.Entities.Collections;

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>
/// Shared context passed to all command handlers, providing access to
/// orchestrator state and services without coupling to BrowserOrchestrator.
/// </summary>
internal class CommandContext
{
    public required NavigationService NavigationService { get; init; }

    public required IPageRenderer Renderer { get; init; }

    public required IInputHandler InputHandler { get; init; }

    public required IServiceScopeFactory ScopeFactory { get; init; }

    public required ILogger Logger { get; init; }

    public required IPageCache PageCache { get; init; }

    public required LineCacheManager LineCacheManager { get; init; }

    public required IThemeProvider ThemeProvider { get; init; }

    public required IPreloadService PreloadService { get; init; }

    public required ILayoutVariantProvider LayoutVariantProvider { get; init; }

    /// <summary>
    /// When true, animation effects (decrypt-reveal, save flash, etc.) are skipped.
    /// Mirrors <see cref="Configuration.BrowserConfiguration.DisableAnimations"/>.
    /// </summary>
    public bool DisableAnimations { get; init; }

    // Mutable shared state
    public IReadOnlyList<Collection>? Collections { get; set; }

    public Guid? DefaultCollectionId { get; set; }

    public IReadOnlyList<Domain.Entities.Bookmarks.Bookmark>? Bookmarks { get; set; }

    // Content width override
    public int? ContentWidthOverride { get; set; }

    /// <summary>A key waiter a finished sub-page left pending; the next page loop adopts it so that key is not lost.</summary>
    public Task<NavigationCommand>? ParkedInput { get; set; }

    // Undo state for deferred destructive actions
    public UndoState? PendingUndo { get; set; }

    /// <summary>
    /// When true, the prefetch detail overlay (workspace-v75w renderer) is
    /// drawn on top of the active view. Toggled by the backslash keybind
    /// (workspace-c8v3); dismissed by toggling again or by Esc/GoBack while
    /// visible. Defaults to false — the panel is hidden until the user asks
    /// for it.
    /// </summary>
    public bool IsPreloadDetailVisible { get; set; }

    // Delegates for operations that remain in BrowserOrchestrator
    public required Func<string, RenderOptions, CancellationToken, Task> NavigateToAsync { get; init; }

    /// <summary>
    /// Opens files on this computer as private documents, held in memory only (workspace-80vp3).
    /// Null in hosts that cannot read documents.
    /// </summary>
    public Func<IReadOnlyList<string>, RenderOptions, CancellationToken, Task>? OpenDocumentsAsync { get; init; }

    /// <summary>
    /// workspace-ja1oc: opens the Mail page the way <c>g m</c> does, so a mail chosen there is
    /// shown in the reader whichever way the page was reached (<c>:mail</c>).
    /// </summary>
    public Func<CancellationToken, Task>? OpenMailAsync { get; init; }

    /// <summary>
    /// Applies a finished background page load (skeleton -> real page) when a handler owns the input
    /// loop and the main loop is therefore not running. Returns true while a load is still in flight.
    /// </summary>
    public Func<RenderOptions, CancellationToken, Task<bool>> PumpBackgroundLoadAsync { get; init; } = static (_, _) => Task.FromResult(false);

    public required Func<string, RenderOptions, CancellationToken, Task> ForceRefreshAsync { get; init; }

    public required Func<string, RenderOptions, CancellationToken, Task> InteractiveRefreshAsync { get; init; }

    /// <summary>
    /// workspace-kdda: opens the URL in the app's headed Chrome (the session
    /// the preloader shares) so the user can clear an active CAPTCHA / login
    /// gate without replacing the current TUI page. Used by the HITL open key (|) on the
    /// link list when the preload service is reporting an active
    /// <c>BlockedAction</c>.
    /// </summary>
    public required Func<string, RenderOptions, CancellationToken, Task> OpenInteractiveBrowserAsync { get; init; }

    /// <summary>
    /// Field bug 2026-07-12: under the single-window shell, "open in browser" must open
    /// INSIDE the app — reveal the pane, drive the lens, hand keys to the page — never
    /// an external OS browser. Returns the tri-state <see cref="PaneOpenResult"/> so the
    /// caller can distinguish "terminal mode, OS browser is fine" from "shell owned it".
    /// Optional: null (tests, minimal contexts) behaves as terminal mode.
    /// </summary>
    public Func<string, Task<PaneOpenResult>>? OpenInPaneAsync { get; init; }

    /// <summary>
    /// workspace-ujxu: installs (or clears with <c>null</c>) an anchored
    /// overlay painter invoked at the end of every page render. Used by
    /// long-lived command handlers — most notably the Ctrl+L strategy
    /// chooser — that want to keep a modal box visible alongside the page
    /// as the user navigates inside the modal's interaction loop.
    /// </summary>
    public required Action<Action<RenderOptions>?> SetOverlayPainter { get; init; }

    public required Func<RenderOptions, CancellationToken, Task> RenderCurrentPageAsync { get; init; }

    /// <summary>
    /// workspace-knw9x.5: hands the page to a screen that is not a view mode (Settings). While
    /// one is set, every <see cref="RenderCurrentPageAsync"/> paints that screen instead of the
    /// page underneath, so what a row's own prompt reports shows on the screen the person is
    /// on. Null hands the page back.
    /// </summary>
    public Action<Action<RenderOptions>?> SetScreenPainter { get; init; } = _ => { };

    /// <summary>
    /// workspace-knw9x.5: like <see cref="SetOverlayPainter"/>, for a box the story pane draws
    /// itself (<see cref="WizardCardHost"/>): it runs before every page render and the pane
    /// stays up. Null removes it.
    /// </summary>
    public Action<Action<RenderOptions>?> SetPaneOverlayPainter { get; init; } = _ => { };

    /// <summary>
    /// Tells the desktop shell a frame has been rendered at the given terminal
    /// dimensions (workspace-tj1z.3) — the transition overlay's deterministic
    /// settle signal. No-ops without a shell.
    /// </summary>
    public Func<int, int, Task<bool>>? NotifyResizeRendered { get; init; }

    /// <summary>
    /// Pushes the URL bar's in-progress typed buffer + cursor to the shell's HTML
    /// launcher pane on each keystroke (workspace-0jxo), so the pane can mirror
    /// what the user is typing while it covers the terminal. Null / no-op without
    /// a live shell. Arguments are (buffer, cursorPosition).
    /// </summary>
    public Func<string, int, Task>? ExportLauncherUrlTyping { get; init; }

    /// <summary>
    /// Set while a modal flow (the routine editor's site picker) paints the launcher with its own eyebrow
    /// and footer hint, so the per-keystroke URL mirror keeps them. Null otherwise.
    /// </summary>
    public Func<RenderOptions, RenderOptions>? LauncherOptionsOverride { get; set; }

    /// <summary>
    /// Mirrors the bottom-row ':' / '/' prompt (prefix + typed buffer + cursor)
    /// into the shell's HTML launcher / link-tree pane while it covers the
    /// terminal (workspace-up3zx); null clears it. Null / no-op without a live
    /// shell or an HTML pane up.
    /// </summary>
    public Func<PromptLineState?, Task>? ExportPromptLine { get; init; }

    public required Func<CancellationToken, Task> RefreshCollectionsAsync { get; init; }

    public required Func<CancellationToken, Task> RefreshBookmarksAsync { get; init; }

    public required Func<RenderOptions> GetCurrentRenderOptions { get; init; }

    public required Func<IServiceScope, ICollectionService> CreateCollectionService { get; init; }

    public required Func<RenderOptions, int> GetReaderViewportHeight { get; init; }

    public required Func<RenderOptions, int> GetHierarchicalViewportHeight { get; init; }

    public required Action<NavigationTree?, RenderOptions> AdjustScrollForSelection { get; init; }

    public required Action<int, RenderOptions> ScrollToSearchMatch { get; init; }
}
