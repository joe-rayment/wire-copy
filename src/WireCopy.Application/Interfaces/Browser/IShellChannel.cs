// Licensed under the MIT License. See LICENSE in the repository root.

using WireCopy.Application.DTOs.Browser;

namespace WireCopy.Application.Interfaces.Browser;

/// <summary>
/// Control channel to the desktop shell (the single-window Electron host). The app keeps
/// all logic and INSTRUCTS the shell's display surface: reveal/hide the live-page pane,
/// switch reader/browser input mode, create hidden tagged pages for the CDP driver to
/// adopt. In plain-terminal mode a null implementation is used and every call no-ops.
/// </summary>
public interface IShellChannel
{
    /// <summary>Raised when the shell switches input mode ("reader" or "browser").</summary>
    event Action<string>? ModeChanged;

    /// <summary>
    /// Raised when the shell hands over files to read as documents (workspace-80vp3): a file
    /// dropped on the window or the app icon, or passed on the command line. The paths wait
    /// in the channel until <see cref="TryTakeDocument"/> takes them, so one that arrives
    /// before anyone is listening is not lost.
    /// </summary>
    event Action? DocumentsWaiting
    {
        add { }
        remove { }
    }

    /// <summary>Takes the next waiting document path, oldest first. False when none waits.</summary>
    bool TryTakeDocument(out string path)
    {
        path = string.Empty;
        return false;
    }

    /// <summary>
    /// Raised when the shell hands over a web page to read aloud: an address dragged onto
    /// the window from a browser, or a saved address (.webloc) dropped on the window or the
    /// app icon. The address waits in the channel until <see cref="TryTakePageToRead"/>
    /// takes it; only the newest waits.
    /// </summary>
    event Action? PageToReadWaiting
    {
        add { }
        remove { }
    }

    /// <summary>
    /// Raised when a pane reports what it measured on itself (workspace-knw9x.1): how tall its
    /// grid and its rows are. The app counts rows from the report.
    /// </summary>
    event Action<PaneMetricsReport>? PaneMetricsReported
    {
        add { }
        remove { }
    }

    /// <summary>Takes the address of the page waiting to be read aloud. False when none waits.</summary>
    bool TryTakePageToRead(out string url)
    {
        url = string.Empty;
        return false;
    }

    /// <summary>True when a live shell connection exists (running under the desktop shell).</summary>
    bool IsConnected { get; }

    /// <summary>The shell's CDP endpoint (e.g. http://127.0.0.1:9223), or null when not connected.</summary>
    Task<string?> GetCdpEndpointAsync(CancellationToken cancellationToken = default);

    /// <summary>Shows or hides the live-page pane. Returns false when not connected or on failure.</summary>
    Task<bool> SetPaneVisibleAsync(bool visible, CancellationToken cancellationToken = default);

    /// <summary>Switches shell input mode ("reader" or "browser"). Returns false on failure.</summary>
    Task<bool> SetModeAsync(string mode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Asks the shell to create a hidden page tagged <paramref name="tag"/> (adoptable over CDP
    /// at about:blank#wc-&lt;tag&gt;). Returns false when not connected or on failure.
    /// </summary>
    Task<bool> CreatePageAsync(string tag, CancellationToken cancellationToken = default);

    /// <summary>
    /// Tells the shell a frame has been RENDERED at the given terminal dimensions
    /// (workspace-tj1z.3): the shell's transition overlay uses this as the deterministic
    /// "resize rewrap done" signal for its settle capture — pty byte heuristics cannot
    /// distinguish the rewrap frame from an unrelated repaint. Returns false when not
    /// connected or on failure.
    /// </summary>
    Task<bool> NotifyResizeRenderedAsync(int cols, int rows, CancellationToken cancellationToken = default);

    /// <summary>
    /// Tells the shell the app colour mode changed (workspace-wyvga.2): <paramref name="mode"/>
    /// "normal"|"routine", <paramref name="modeVariant"/> "amber"|"cyan". Fire-and-forget; never throws.
    /// </summary>
    Task SendUiModeAsync(string mode, string modeVariant, CancellationToken cancellationToken = default);

    /// <summary>
    /// Tells the shell which theme's colours to draw everything in (workspace-knw9x.6): each
    /// colour by its name in the shell's stylesheet, or null for the stylesheet's own.
    /// Fire-and-forget; never throws. A channel without a shell does nothing, the default.
    /// </summary>
    /// <param name="palette">The colours, or null.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A task that completes once the shell has been told.</returns>
    Task SendThemeAsync(IReadOnlyDictionary<string, string>? palette, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    /// <summary>
    /// Pushes the launcher's view-model to the shell so it can render the launcher as an HTML
    /// pane (workspace-0jxo). <paramref name="visible"/> is true on every launcher render/state
    /// change (carrying <paramref name="state"/>), and false — with a null <paramref name="state"/> —
    /// when a non-launcher screen replaces the launcher. Fire-and-forget from the render path:
    /// callers do not await this, and it never throws (a lost channel fails soft).
    /// </summary>
    Task SendLauncherStateAsync(bool visible, LauncherViewState? state, CancellationToken cancellationToken = default);
    /// <summary>
    /// Pushes the link-tree (story list) view-model to the shell so it can render the
    /// link list as an HTML pane ("Link Tree.dc.html", workspace-vingi).
    /// <paramref name="visible"/> is true on every link-tree render (carrying
    /// <paramref name="state"/>), and false — with a null <paramref name="state"/> — when a
    /// non-link-tree screen replaces it. Fire-and-forget from the render path: callers do
    /// not await this, and it never throws (a lost channel fails soft).
    /// </summary>
    Task SendLinkTreeStateAsync(bool visible, LinkTreeViewState? state, CancellationToken cancellationToken = default);

    /// <summary>
    /// Tells the shell about its live-page rail (method <c>railState</c>): whether the dock key
    /// can bring a page out even though the pane has never held one (so the rail shows from the
    /// first list on, not only after the first reveal), and the key cue to draw on it — null for
    /// none. Display-only: the shell never flips the pane from this.
    /// </summary>
    Task SendRailStateAsync(bool summonable, KeyCue? cue, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>
    /// Opens the shell's native file/folder picker and waits for the person to answer (no
    /// timeout; only <paramref name="cancellationToken"/> ends the wait). Returns null when no
    /// shell is connected, the shell does not know the request (older shell), or on any failure.
    /// </summary>
    Task<ShellPickResult?> PickPathAsync(ShellPickRequest request, CancellationToken cancellationToken)
        => Task.FromResult<ShellPickResult?>(null);

    /// <summary>
    /// Asks the browser the pages load in to look a website name up (workspace-5i3dy), never from its cache.
    /// </summary>
    /// <param name="host">The name.</param>
    /// <param name="ownLookupOnly">True to ask this computer's lookup even while the other one is in use.</param>
    /// <param name="cancellationToken">Stops the wait; the lookup itself ends by itself.</param>
    /// <returns>The addresses (none when the name was not found or not answered); null without a shell.</returns>
    Task<IReadOnlyList<System.Net.IPAddress>?> LookUpAsync(string host, bool ownLookupOnly, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<System.Net.IPAddress>?>(null);

    /// <summary>
    /// Switches the browser the pages load in between this computer's lookup and a public one over HTTPS (workspace-39bia).
    /// </summary>
    /// <param name="on">True for the public lookup, false for this computer's.</param>
    /// <param name="cancellationToken">Stops the wait.</param>
    /// <returns>True when the browser is now in the state asked for; false without a shell or when it is switched off.</returns>
    Task<bool> UseOtherLookupAsync(bool on, CancellationToken cancellationToken) => Task.FromResult(false);
}

/// <summary>What the native picker should ask for.</summary>
/// <param name="Title">Dialog title.</param>
/// <param name="Message">Explanatory message shown in the dialog.</param>
/// <param name="ButtonLabel">Label of the accept button.</param>
/// <param name="DefaultPath">Folder the dialog opens in, or null.</param>
/// <param name="Kind">"folder", "file" or "either".</param>
public sealed record ShellPickRequest(string Title, string Message, string ButtonLabel, string? DefaultPath, string Kind);

/// <summary>The picker's answer.</summary>
/// <param name="Canceled">True when nothing was chosen (cancelled, busy or shell error).</param>
/// <param name="Path">The chosen absolute path, or null.</param>
public sealed record ShellPickResult(bool Canceled, string? Path);
