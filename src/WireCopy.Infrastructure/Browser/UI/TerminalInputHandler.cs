// Licensed under the MIT License. See LICENSE in the repository root.

using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using WireCopy.Application.DTOs.Browser;
using WireCopy.Application.Interfaces.Browser;
using WireCopy.Infrastructure.Browser.Themes;

namespace WireCopy.Infrastructure.Browser.UI;

/// <summary>
/// Handles keyboard input with vim-like bindings for the terminal browser.
/// Owns stdin via a persistent background thread that feeds a key channel.
/// Races keyboard input against resize events from IResizeDetector.
/// </summary>
public class TerminalInputHandler : IInputHandler
{
    private readonly IThemeProvider _themeProvider;
    private readonly IResizeDetector _resizeDetector;
    private readonly INavigationService _navigationService;
    private readonly ILogger<TerminalInputHandler> _logger;
    private readonly Channel<ConsoleKeyInfo> _keyChannel = Channel.CreateUnbounded<ConsoleKeyInfo>();
    private readonly TerminalAnimationController _animationController;
    private bool _waitingForSecondKey; // For 'gg' command
    private int _numericPrefix; // For count-prefixed motions (e.g., 10j)
    private int _pendingCountPaintedWidth; // Visible width of the painted count indicator (0 = none)
    private bool _keyReaderStarted;
    private Task<ConsoleKeyInfo>? _pendingKeyTask;
    private Task<bool>? _pendingResizeTask;
    private Task? _pendingAnimationTick;
    private bool _resizeChannelCompleted;

    public TerminalInputHandler(IThemeProvider themeProvider, IResizeDetector resizeDetector, INavigationService navigationService, ILogger<TerminalInputHandler> logger)
    {
        _themeProvider = themeProvider;
        _resizeDetector = resizeDetector;
        _navigationService = navigationService;
        _logger = logger;
        _animationController = new TerminalAnimationController();
        IsInteractive = !Console.IsInputRedirected;
    }

    /// <inheritdoc />
    public bool IsInteractive { get; }

    /// <inheritdoc />
    /// <remarks>
    /// Reads the unbounded channel's own count — the queue the key-reader thread writes
    /// into — plus a key already pulled into the pending read. Both are thread-safe reads
    /// of state this class owns, and neither touches Console (workspace-ytdm3).
    /// </remarks>
    public bool HasPendingKey =>
        _keyChannel.Reader.Count > 0 || _pendingKeyTask is { IsCompletedSuccessfully: true };

    /// <inheritdoc />
    public IAnimationController AnimationController => _animationController;

    public async Task<NavigationCommand> WaitForInputAsync(CancellationToken cancellationToken = default)
    {
        EnsureKeyReaderStarted();

        try
        {
            return await WaitForInputCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            // Key channel closed (stdin unavailable) — treat as clean exit
            _logger.LogInformation("Input channel closed — exiting input loop");
            throw new OperationCanceledException("stdin unavailable");
        }
    }

    public NavigationCommand MapKeyToCommand(ConsoleKey key, ConsoleModifiers modifiers)
    {
        return MapKeyToCommandStatic(key, modifiers);
    }

    public async Task<string?> PromptForUrlAsync(string prompt = "Enter URL: ", CancellationToken cancellationToken = default)
    {
        // Called before main loop, before key reader starts - uses Console.ReadLine directly
        Console.WriteLine();
        var palette = BuiltInThemes.Get(_themeProvider.CurrentTheme);
        Console.Write(palette.PromptLabelFg.AnsiFg);
        Console.WriteLine("WireCopy - Browser Mode");
        Console.WriteLine("================================");
        Console.Write("\x1b[0m");
        Console.WriteLine();
        Console.Write(prompt);

        var url = await Task.Run(() => Console.ReadLine(), cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        // Add https:// if missing
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            url = "https://" + url;
        }

        return url;
    }

    public Task<string?> PromptForInputAsync(string prompt, CancellationToken cancellationToken = default, bool isSecret = false, int? row = null, int? col = null, string? initialInput = null, Func<char, bool>? interceptKey = null)
    {
        // Public 7-arg signature unchanged (workspace-cgnt: do NOT extend
        // this signature — an earlier branch tried that and broke
        // qi5p's NSubstitute mocks). Delegates to PromptForInputCoreAsync
        // with clearWidth=null, preserving the historical "clear to right
        // edge" behaviour for command-line / search-bar callers.
        return PromptForInputCoreAsync(prompt, cancellationToken, isSecret, row, col, initialInput, interceptKey, clearWidth: null);
    }

    /// <summary>
    /// Specialised entry point for FormField callers (workspace-cgnt).
    /// Narrows the row-clear to <paramref name="clearWidth"/> cells so the
    /// surrounding box border characters survive typing. Lives on the
    /// concrete class (not <see cref="IInputHandler"/>) so existing
    /// NSubstitute mocks of the interface remain unaffected. With
    /// <paramref name="emptyIsAnswer"/> (workspace-ja1oc) Enter on an empty box returns an
    /// empty string, so a field that may be left empty can tell it from Esc (null).
    /// </summary>
    public Task<string?> PromptForFieldInputAsync(string prompt, CancellationToken cancellationToken, bool isSecret, int row, int col, string? initialInput, Func<char, bool>? interceptKey, int clearWidth, bool emptyIsAnswer = false)
    {
        return PromptForInputCoreAsync(prompt, cancellationToken, isSecret, row, col, initialInput, interceptKey, clearWidth, emptyIsAnswer: emptyIsAnswer);
    }

    /// <summary>
    /// workspace-0mo7l.1 — in-row text edit at an exact cell: optional <paramref name="initialInput"/> to edit, or a
    /// faint <paramref name="ghostDefault"/> that the first keystroke replaces. Enter on an empty buffer and Esc both return null.
    /// </summary>
    public Task<string?> PromptForRowInputAsync(CancellationToken cancellationToken, int row, int col, string? initialInput, string? ghostDefault, int clearWidth)
    {
        return PromptForInputCoreAsync(string.Empty, cancellationToken, isSecret: false, row: row, col: col, initialInput: initialInput, interceptKey: null, clearWidth: clearWidth, ghostHint: ghostDefault);
    }

    /// <summary>
    /// workspace-syj1.3 — specialised entry point for the ':' command line: renders a
    /// faint ghost <paramref name="hint"/> (e.g. " (:help)") right after the prompt.
    /// The hint disappears on the first keystroke (the input redraw pads the full
    /// width). Lives on the concrete class, like <see cref="PromptForFieldInputAsync"/>,
    /// so the 7-arg <see cref="IInputHandler"/> signature — and its NSubstitute mocks —
    /// stay untouched.
    /// </summary>
    public Task<string?> PromptForInputWithHintAsync(string prompt, string hint, CancellationToken cancellationToken, int? col = null)
    {
        return PromptForInputCoreAsync(prompt, cancellationToken, isSecret: false, row: null, col: col, initialInput: null, interceptKey: null, clearWidth: null, ghostHint: hint);
    }

    /// <summary>
    /// workspace-0jxo — specialised entry point for the launcher's go-to-URL bar
    /// that fires <paramref name="onChange"/> with the (buffer, cursor) after every
    /// edit, so the desktop shell's HTML launcher pane can mirror what is being
    /// typed while it covers the terminal. Terminal echo/prompt behaviour is
    /// byte-identical to <see cref="PromptForInputAsync"/> — the callback only
    /// observes; it never writes. Lives on the concrete class (like the other
    /// specialised wrappers) so the 7-arg <see cref="IInputHandler"/> signature and
    /// its NSubstitute mocks stay untouched.
    /// </summary>
    public Task<string?> PromptForInputWithChangeAsync(
        string prompt, CancellationToken cancellationToken, int? row, int? col, string? initialInput, Action<string, int>? onChange)
    {
        return PromptForInputCoreAsync(prompt, cancellationToken, isSecret: false, row: row, col: col, initialInput: initialInput, interceptKey: null, clearWidth: null, ghostHint: null, onChange: onChange);
    }

    /// <summary>
    /// workspace-up3zx — the ':' / '/' prompt entry point that does BOTH of
    /// <see cref="PromptForInputWithHintAsync"/> (optional faint ghost
    /// <paramref name="hint"/>) and <see cref="PromptForInputWithChangeAsync"/>
    /// (<paramref name="onChange"/> fires with the buffer + cursor after every
    /// edit), so the prompt line can be mirrored into the shell's HTML pane while
    /// it covers the terminal. Terminal echo is unchanged — the callback only
    /// observes. Lives on the concrete class so the <see cref="IInputHandler"/>
    /// signature and its NSubstitute mocks stay untouched.
    /// </summary>
    public Task<string?> PromptForInputMirroredAsync(
        string prompt, string? hint, CancellationToken cancellationToken, int? col, Action<string, int>? onChange, bool isSecret = false, string? initialInput = null)
    {
        return PromptForInputCoreAsync(prompt, cancellationToken, isSecret, row: null, col: col, initialInput: initialInput, interceptKey: null, clearWidth: null, ghostHint: hint, onChange: onChange);
    }

#pragma warning disable SA1202 // private core kept adjacent to the two public wrappers that delegate to it
    private async Task<string?> PromptForInputCoreAsync(string prompt, CancellationToken cancellationToken, bool isSecret, int? row, int? col, string? initialInput, Func<char, bool>? interceptKey, int? clearWidth, string? ghostHint = null, Action<string, int>? onChange = null, bool emptyIsAnswer = false)
    {
        EnsureKeyReaderStarted();

        // Drain any pending key/resize tasks so they don't compete with
        // PromptForInputAsync's direct channel reads.
        DrainPendingTasks();

        try
        {
            // Position at specified row or default to bottom of terminal
            var targetRow = row ?? Console.WindowHeight - 1;
            var targetCol = col ?? 0;

            // Show cursor during input — it's hidden globally by BrowserOrchestrator
            Console.CursorVisible = true;

            // Clear the line and render prompt. workspace-cgnt: when caller
            // passes clearWidth (e.g. FormField), narrow the wipe to the
            // box's inner-content width so the surrounding │ … │ border
            // chars survive typing. Default behaviour (clear to the right
            // edge) is preserved for non-FormField callers.
            Console.SetCursorPosition(targetCol, targetRow);
            var clearCells = clearWidth.HasValue
                ? Math.Max(1, clearWidth.Value)
                : Math.Max(1, Console.WindowWidth - 1 - targetCol);
            Console.Write(new string(' ', clearCells));
            Console.SetCursorPosition(targetCol, targetRow);
            var palette = BuiltInThemes.Get(_themeProvider.CurrentTheme);
            Console.Write(palette.PromptFg.AnsiFg);
            Console.Write(prompt);
            Console.Write("\x1b[0m");

            var promptStart = targetCol + prompt.Length;

            // Read input with cursor position tracking
            var input = new System.Text.StringBuilder();
            var cursorPos = 0;

            // workspace-0jxo: onChange?.Invoke(buffer, cursor) after every edit
            // mirrors the buffer/cursor to the caller (the HTML launcher pane).
            // Observation only — it never touches the console — so terminal echo
            // stays byte-identical when onChange is null.

            // Cap the visible input width so we never write past the right
            // border of a FormField box. Falls back to "WindowWidth - prompt"
            // when no explicit clearWidth was supplied.
            var maxInputCells = clearWidth.HasValue
                ? Math.Max(1, clearWidth.Value - prompt.Length)
                : Math.Max(1, Console.WindowWidth - 1 - promptStart);

            // workspace-syj1.3: faint ghost hint after the prompt (e.g. ':' → ' (:help)').
            // The first keystroke's RedrawInput pads the full input width, wiping it.
            if (!string.IsNullOrEmpty(ghostHint) && string.IsNullOrEmpty(initialInput))
            {
                var visibleHint = ghostHint.Length <= maxInputCells ? ghostHint : ghostHint[..maxInputCells];
                Console.Write("\x1b[2m");
                Console.Write(palette.SecondaryText.AnsiFg);
                Console.Write(visibleHint);
                Console.Write("\x1b[0m");
                Console.SetCursorPosition(promptStart, targetRow);
            }

            if (!string.IsNullOrEmpty(initialInput))
            {
                input.Append(initialInput);
                cursorPos = initialInput.Length;
                RedrawInput(input, promptStart, targetRow, cursorPos, isSecret, maxInputCells);
                onChange?.Invoke(input.ToString(), cursorPos);
            }

            // workspace-khpe.5: repaints the prompt label and current input at the
            // (possibly recomputed) row/width, buffer and cursor intact. Used on a
            // mid-typing terminal resize so nothing is written past the new border.
            void RepaintPrompt()
            {
                Console.SetCursorPosition(targetCol, targetRow);
                var cells = clearWidth.HasValue
                    ? Math.Max(1, clearWidth.Value)
                    : Math.Max(1, Console.WindowWidth - 1 - targetCol);
                Console.Write(new string(' ', cells));
                Console.SetCursorPosition(targetCol, targetRow);
                Console.Write(palette.PromptFg.AnsiFg);
                Console.Write(prompt);
                Console.Write("\x1b[0m");
                RedrawInput(input, promptStart, targetRow, cursorPos, isSecret, maxInputCells);
            }

            Task<ConsoleKeyInfo>? pendingKey = null;
            Task<bool>? pendingResize = null;
            var resizeChannelCompleted = false;
            while (!cancellationToken.IsCancellationRequested)
            {
                // Race the next keystroke against a terminal-resize signal so the
                // prompt can reflow instead of ignoring resizes (it reads the key
                // channel directly, outside the main loop's resize handling). The
                // key read is persisted across iterations so a resize never drops a
                // keystroke. workspace-7htl: the resize race is a WAITER
                // (WaitToReadAsync), never a consuming ReadAsync — a consuming read
                // left pending when this prompt returns would stay registered on the
                // channel and eat a later resize event the main loop needs.
                pendingKey ??= _keyChannel.Reader.ReadAsync(cancellationToken).AsTask();
                if (!resizeChannelCompleted)
                {
                    pendingResize ??= _resizeDetector.Resizes.WaitToReadAsync(cancellationToken).AsTask();
                }

                var completed = pendingResize == null
                    ? (Task)pendingKey
                    : await Task.WhenAny(pendingKey, pendingResize).ConfigureAwait(false);

                if (pendingResize != null && completed == pendingResize)
                {
                    var channelAlive = pendingResize.Result;
                    pendingResize = null;
                    if (!channelAlive)
                    {
                        // Channel completed (shutdown) — stop racing it or this spins.
                        resizeChannelCompleted = true;
                        continue;
                    }

                    while (_resizeDetector.Resizes.TryRead(out _))
                    {
                        // Coalesce a burst of resize signals into one repaint.
                    }

                    // Re-anchor to the new bottom row when the prompt tracks it, and
                    // recompute the visible input width from the new dimensions.
                    if (row == null)
                    {
                        targetRow = Math.Max(0, Console.WindowHeight - 1);
                    }

                    maxInputCells = clearWidth.HasValue
                        ? Math.Max(1, clearWidth.Value - prompt.Length)
                        : Math.Max(1, Console.WindowWidth - 1 - promptStart);
                    RepaintPrompt();
                    continue;
                }

                var keyInfo = await pendingKey.ConfigureAwait(false);
                pendingKey = null;

                if (keyInfo.Key == ConsoleKey.Escape)
                {
                    return null;
                }

                if (keyInfo.Key == ConsoleKey.Enter)
                {
                    var result = input.ToString();
                    if (string.IsNullOrWhiteSpace(result))
                    {
                        // workspace-ja1oc: a field that may be left empty answers with nothing; everywhere else an empty Enter is a step back.
                        return emptyIsAnswer ? string.Empty : null;
                    }

                    return result;
                }

                if (keyInfo.Key == ConsoleKey.Backspace)
                {
                    if (cursorPos > 0)
                    {
                        input.Remove(cursorPos - 1, 1);
                        cursorPos--;
                        RedrawInput(input, promptStart, targetRow, cursorPos, isSecret, maxInputCells);
                        onChange?.Invoke(input.ToString(), cursorPos);
                    }

                    continue;
                }

                if (keyInfo.Key == ConsoleKey.Delete)
                {
                    if (cursorPos < input.Length)
                    {
                        input.Remove(cursorPos, 1);
                        RedrawInput(input, promptStart, targetRow, cursorPos, isSecret, maxInputCells);
                        onChange?.Invoke(input.ToString(), cursorPos);
                    }

                    continue;
                }

                // workspace-romy.6: cursor movement redraws via RedrawInput —
                // the visible window may need to slide, and a bare
                // SetCursorPosition could land past the box edge on long input.
                if (keyInfo.Key == ConsoleKey.LeftArrow)
                {
                    if (cursorPos > 0)
                    {
                        cursorPos--;
                        RedrawInput(input, promptStart, targetRow, cursorPos, isSecret, maxInputCells);
                        onChange?.Invoke(input.ToString(), cursorPos);
                    }

                    continue;
                }

                if (keyInfo.Key == ConsoleKey.RightArrow)
                {
                    if (cursorPos < input.Length)
                    {
                        cursorPos++;
                        RedrawInput(input, promptStart, targetRow, cursorPos, isSecret, maxInputCells);
                        onChange?.Invoke(input.ToString(), cursorPos);
                    }

                    continue;
                }

                if (keyInfo.Key == ConsoleKey.Home)
                {
                    cursorPos = 0;
                    RedrawInput(input, promptStart, targetRow, cursorPos, isSecret, maxInputCells);
                    onChange?.Invoke(input.ToString(), cursorPos);
                    continue;
                }

                if (keyInfo.Key == ConsoleKey.End)
                {
                    cursorPos = input.Length;
                    RedrawInput(input, promptStart, targetRow, cursorPos, isSecret, maxInputCells);
                    onChange?.Invoke(input.ToString(), cursorPos);
                    continue;
                }

                // Printable character — give the caller a chance to intercept
                // (e.g. ? for a help overlay) before inserting into the buffer.
                if (keyInfo.KeyChar >= 32)
                {
                    if (interceptKey != null && interceptKey(keyInfo.KeyChar))
                    {
                        // Caller consumed the key. The overlay may have moved the
                        // cursor or written into the prompt row, so redraw the
                        // prompt label, current input, and restore cursor before
                        // continuing the input loop. Honour the same narrow
                        // clearWidth as the initial draw so border chrome
                        // around the field is preserved (workspace-cgnt).
                        Console.SetCursorPosition(targetCol, targetRow);
                        var clearCells2 = clearWidth.HasValue
                            ? Math.Max(1, clearWidth.Value)
                            : Math.Max(1, Console.WindowWidth - 1 - targetCol);
                        Console.Write(new string(' ', clearCells2));
                        Console.SetCursorPosition(targetCol, targetRow);
                        Console.Write(palette.PromptFg.AnsiFg);
                        Console.Write(prompt);
                        Console.Write("\x1b[0m");
                        RedrawInput(input, promptStart, targetRow, cursorPos, isSecret, maxInputCells);
                        continue;
                    }

                    input.Insert(cursorPos, keyInfo.KeyChar);
                    cursorPos++;
                    RedrawInput(input, promptStart, targetRow, cursorPos, isSecret, maxInputCells);
                    onChange?.Invoke(input.ToString(), cursorPos);
                }
            }
        }
        catch (IOException)
        {
            // Fallback if cursor positioning fails
        }
        catch (InvalidOperationException)
        {
            // Fallback if console operations fail
        }
        finally
        {
            // Hide cursor again when leaving input mode
            try
            {
                Console.CursorVisible = false;
            }
            catch
            {
                // Ignore if console is unavailable
            }
        }

        return null;
    }

    /// <inheritdoc />
    public void DrainBufferedInput()
    {
        // Drop any in-flight pending reads first so we don't fight them.
        DrainPendingTasks();

        // Drain queued keys from the channel, then wait briefly for any in-flight
        // paste bytes the background reader hasn't enqueued yet, then drain again.
        // Two passes catch the common case where a partial paste is mid-flight.
        DrainChannel();
        Thread.Sleep(50);
        DrainChannel();
    }
#pragma warning restore SA1202

    /// <summary>
    /// Redraws the input text at the prompt position and sets cursor. The
    /// optional <paramref name="maxInputCells"/> cap is honoured so FormField
    /// callers (with a narrow box) don't paint over the right-hand border —
    /// see workspace-cgnt.
    /// workspace-romy.6: input longer than the visible box scrolls horizontally
    /// instead of freezing — the old code truncated the DISPLAY at the box
    /// width and pinned the cursor there, so typing past ~60 cells in a docked
    /// terminal looked dead even though the buffer kept growing. The visible
    /// window slides to keep the cursor in view, with '…' markers at a
    /// scrolled-off edge.
    /// </summary>
    private static void RedrawInput(System.Text.StringBuilder input, int promptStart, int targetRow, int cursorPos, bool isSecret, int? maxInputCells = null)
    {
        Console.SetCursorPosition(promptStart, targetRow);
        var display = isSecret ? new string('*', input.Length) : input.ToString();
        var maxWidth = maxInputCells.HasValue
            ? Math.Max(1, maxInputCells.Value)
            : Math.Max(1, Console.WindowWidth - 1 - promptStart);

        var (window, windowStart) = ScrollWindow(display, cursorPos, maxWidth);
        Console.Write(window.PadRight(maxWidth)); // full-width pad clears stale cells as the window slides
        Console.SetCursorPosition(promptStart + Math.Min(cursorPos - windowStart, maxWidth - 1), targetRow);
    }

    /// <summary>
    /// workspace-romy.6: computes the visible slice of <paramref name="display"/>
    /// for a box of <paramref name="maxWidth"/> cells so the cursor is always
    /// inside the window. Stateless: the window start derives from the cursor
    /// alone (cursor pinned to the right edge once it passes the width).
    /// Scrolled-off edges are marked with '…'. Returns the slice and its start
    /// index in the full string.
    /// </summary>
#pragma warning disable SA1202 // kept adjacent to RedrawInput, its only production caller
    internal static (string Window, int Start) ScrollWindow(string display, int cursorPos, int maxWidth)
    {
        ArgumentNullException.ThrowIfNull(display);
        maxWidth = Math.Max(1, maxWidth);
        cursorPos = Math.Clamp(cursorPos, 0, display.Length);

        // Reserve one cell at the right edge for the cursor to sit in when at
        // end-of-input, so it never overwrites the box border.
        var start = Math.Max(0, cursorPos - maxWidth + 1);
        var visible = Math.Min(maxWidth, display.Length - start);
        var window = display.Substring(start, visible);

        if (start > 0 && window.Length > 0)
        {
            window = '…' + window[1..];
        }

        if (start + visible < display.Length && window.Length > 1)
        {
            window = window[..^1] + '…';
        }

        return (window, start);
    }
#pragma warning restore SA1202

    private async Task<NavigationCommand> WaitForInputCoreAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (_pendingKeyTask is { IsFaulted: true } or { IsCanceled: true })
            {
                _pendingKeyTask = null;
            }

            if (_pendingResizeTask is { IsFaulted: true } or { IsCanceled: true })
            {
                _pendingResizeTask = null;
            }

            if (_pendingAnimationTick is { IsFaulted: true } or { IsCanceled: true })
            {
                _pendingAnimationTick = null;
            }

            _pendingKeyTask ??= _keyChannel.Reader.ReadAsync(cancellationToken).AsTask();

            // workspace-7htl: race a WAITER (WaitToReadAsync), never a consuming reader
            // (ReadAsync). A pending ReadAsync that DrainPendingTasks discarded stayed
            // registered on the channel and silently ATE the next resize event — for a
            // whole app session after any prompt, the first pty reflow (the one the
            // shell's collapse-overlay settle is anchored on) never dispatched, and the
            // shell fell back to its 600ms byte-quiet heuristic. An abandoned waiter
            // completes without consuming; the event stays for the TryRead drain below.
            if (!_resizeChannelCompleted)
            {
                _pendingResizeTask ??= _resizeDetector.Resizes.WaitToReadAsync(cancellationToken).AsTask();
            }

            // Build the task list: always key + resize, optionally animation tick
            var raceTasks = new List<Task>(3) { _pendingKeyTask };
            if (_pendingResizeTask != null)
            {
                raceTasks.Add(_pendingResizeTask);
            }

            if (_animationController.AnimationState.HasActiveAnimation)
            {
                _pendingAnimationTick ??= Task.Delay(_animationController.AnimationIntervalMs, cancellationToken);
                raceTasks.Add(_pendingAnimationTick);
            }
            else
            {
                _pendingAnimationTick = null;
            }

            var completed = await Task.WhenAny(raceTasks).ConfigureAwait(false);

            // Animation tick fired — return AnimationTick command without consuming key input
            if (_pendingAnimationTick != null && completed == _pendingAnimationTick)
            {
                _pendingAnimationTick = null;
                _animationController.AnimationState.AdvanceFrame();
                return new NavigationCommand { Type = CommandType.AnimationTick };
            }

            if (_pendingResizeTask != null && completed == _pendingResizeTask)
            {
                var channelAlive = _pendingResizeTask.Result;
                _pendingResizeTask = null;
                if (!channelAlive)
                {
                    // Channel completed (detector disposed at shutdown) — WaitToReadAsync
                    // would now complete false forever; stop racing it or this loop spins.
                    _resizeChannelCompleted = true;
                    continue;
                }

                while (_resizeDetector.Resizes.TryRead(out _))
                {
                    // Drain queued resize signals to coalesce into one event
                }

                return new NavigationCommand { Type = CommandType.TerminalResized };
            }

            if (_pendingKeyTask == null)
            {
                continue;
            }

            var keyInfo = await _pendingKeyTask.ConfigureAwait(false);
            _pendingKeyTask = null;

            if (_waitingForSecondKey)
            {
                // The goto-chord's second key is resolved by ResolveGotoChord so the
                // mapping is a single pure function the KeyRegistry enforcement tests
                // can drive directly (workspace-9k27.14).
                _waitingForSecondKey = false;
                var count = _numericPrefix;
                _numericPrefix = 0;
                ClearPendingCountIndicator();

                var chord = ResolveGotoChord(keyInfo);
                if (chord.Type == CommandType.GoToTop)
                {
                    // 'g g' — carries the count prefix (5gg jumps to item 5).
                    return chord with { Count = count };
                }

                if (chord.Type != CommandType.NoOp)
                {
                    // 'g l' — the AI layout wizard (workspace-1dmr).
                    return chord;
                }

                // workspace-9k27: a broken chord ABORTS — swallow the second key
                // instead of letting it fall through and execute an unrelated
                // (possibly destructive) command like 'g d' = delete. Matches
                // vim/Helix behavior for a mistyped goto chord.
                continue;
            }

            // In launcher view, digits 1-9 jump-select the corresponding bookmark
            // (workspace-wxht). The badges advertise this binding; honour it
            // without entering the count-prefix accumulator. The numeric-prefix
            // path below remains active for Hierarchical/Reader views, where
            // count-prefixed motions like 5j / 10G are useful.
            if (keyInfo.KeyChar >= '1' && keyInfo.KeyChar <= '9' && !_waitingForSecondKey
                && (_navigationService.InLauncherMode || _navigationService.TilePageUp) && _numericPrefix == 0)
            {
                return new NavigationCommand
                {
                    Type = CommandType.JumpToIndex,
                    Count = keyInfo.KeyChar - '0',
                    RawKeyChar = keyInfo.KeyChar,
                };
            }

            // Accumulate numeric prefix for count-prefixed motions (e.g., 10j, 5G)
            if (keyInfo.KeyChar >= '1' && keyInfo.KeyChar <= '9' && !_waitingForSecondKey)
            {
                _numericPrefix = (_numericPrefix * 10) + (keyInfo.KeyChar - '0');
                ShowPendingCountIndicator();
                continue;
            }

            if (keyInfo.KeyChar == '0' && _numericPrefix > 0)
            {
                _numericPrefix = _numericPrefix * 10;
                ShowPendingCountIndicator();
                continue;
            }

            if (keyInfo.Key == ConsoleKey.G
                && (keyInfo.Modifiers & (ConsoleModifiers.Shift | ConsoleModifiers.Control | ConsoleModifiers.Alt)) == 0)
            {
                _waitingForSecondKey = true;
                continue;
            }

            var count2 = _numericPrefix;
            _numericPrefix = 0;
            if (count2 > 0)
            {
                // The motion key resolved (or dropped) the pending count.
                ClearPendingCountIndicator();
            }

            var command = MapKeyInfoToCommand(keyInfo);
            if (keyInfo.KeyChar >= 32)
            {
                command = command with { RawKeyChar = keyInfo.KeyChar };
            }

            if (count2 > 0)
            {
                command = command with { Count = count2 };
            }

            if (command.Type != CommandType.NoOp)
            {
                _logger.LogDebug("Input: {Key} -> {CommandType} (count: {Count})", keyInfo.Key, command.Type, count2);
            }

            return command;
        }

        return new NavigationCommand { Type = CommandType.Quit };
    }

    /// <summary>
    /// workspace-1m3h.1: paints the pending count-prefix (e.g. "10×") at the
    /// bottom-right of the terminal, vim-style, so typing "10" before "j" gives
    /// visible feedback instead of appearing to swallow keys. Cleared when the
    /// motion key resolves or the prefix is dropped; any full re-render also
    /// paints over it, which is fine — the indicator is transient by design.
    /// </summary>
    private void ShowPendingCountIndicator()
    {
        if (!IsInteractive)
        {
            return;
        }

        try
        {
            var text = FormatPendingCount(_numericPrefix);
            var palette = BuiltInThemes.Get(_themeProvider.CurrentTheme);
            var row = Math.Max(0, Console.WindowHeight - 1);
            var col = Math.Max(0, Console.WindowWidth - text.Length - 1);
            Console.SetCursorPosition(col, row);
            Console.Write($"{palette.GetAccentFg().AnsiFg}{text}\x1b[0m");
            _pendingCountPaintedWidth = text.Length;
        }
        catch (Exception ex) when (ex is IOException or ArgumentOutOfRangeException or InvalidOperationException or PlatformNotSupportedException)
        {
            // No addressable console (redirected output, dumb terminal) —
            // the count still applies, it just isn't echoed.
        }
    }

    /// <summary>
    /// Erases the painted count indicator (spaces over the same cells).
    /// The next full render repaints the status bar over this region anyway.
    /// </summary>
    private void ClearPendingCountIndicator()
    {
        if (_pendingCountPaintedWidth == 0 || !IsInteractive)
        {
            return;
        }

        try
        {
            var row = Math.Max(0, Console.WindowHeight - 1);
            var col = Math.Max(0, Console.WindowWidth - _pendingCountPaintedWidth - 1);
            Console.SetCursorPosition(col, row);
            Console.Write(new string(' ', _pendingCountPaintedWidth));
        }
        catch (Exception ex) when (ex is IOException or ArgumentOutOfRangeException or InvalidOperationException or PlatformNotSupportedException)
        {
            // Console went away between paint and clear — nothing to erase.
        }
        finally
        {
            _pendingCountPaintedWidth = 0;
        }
    }

#pragma warning disable SA1204 // Static members grouped with related non-static key mapping methods
#pragma warning disable SA1202 // Internal test-visible helper placed near its private caller
    /// <summary>
    /// workspace-1m3h.1: display text for the pending count-prefix indicator
    /// ("10×" — the × marks it as a repeat count awaiting its motion key).
    /// </summary>
    internal static string FormatPendingCount(int count) => $"{count}×";
#pragma warning restore SA1202

    /// <summary>
    /// Resolves the SECOND key of a 'g' goto-chord to its command: 'g' then 'g'
    /// jumps to the top; 'g' then 'l' opens the AI layout wizard (workspace-1dmr);
    /// 'g' then 's' adds a section of the current page to a schedule
    /// (workspace-42q8.4). Any other second key returns NoOp, which the caller
    /// treats as an aborted chord (swallowed, vim/Helix-style). Pure and static so
    /// the KeyRegistry enforcement tests can drive the chord mapping directly
    /// (workspace-9k27.14).
    /// </summary>
    internal static NavigationCommand ResolveGotoChord(ConsoleKeyInfo secondKey)
    {
        if (secondKey.Key == ConsoleKey.G
            && (secondKey.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt)) == 0)
        {
            return new NavigationCommand { Type = CommandType.GoToTop };
        }

        if (secondKey.Key == ConsoleKey.L
            && (secondKey.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt | ConsoleModifiers.Shift)) == 0)
        {
            return new NavigationCommand { Type = CommandType.ChooseLayout };
        }

        if (secondKey.Key == ConsoleKey.S
            && (secondKey.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt | ConsoleModifiers.Shift)) == 0)
        {
            return new NavigationCommand { Type = CommandType.AddToSchedule };
        }

        // workspace-80vp3: g d = go to the documents open this session.
        if (secondKey.Key == ConsoleKey.D
            && (secondKey.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt | ConsoleModifiers.Shift)) == 0)
        {
            return new NavigationCommand { Type = CommandType.OpenDocuments };
        }

        // workspace-20vcl: g p = collect from the phone.
        if (secondKey.Key == ConsoleKey.P
            && (secondKey.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt | ConsoleModifiers.Shift)) == 0)
        {
            return new NavigationCommand { Type = CommandType.OpenPhoneTill };
        }

        // workspace-ja1oc: g m = go to the mail Wire Copy has taken.
        if (secondKey.Key == ConsoleKey.M
            && (secondKey.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt | ConsoleModifiers.Shift)) == 0)
        {
            return new NavigationCommand { Type = CommandType.OpenMail };
        }

        return new NavigationCommand { Type = CommandType.NoOp };
    }

    // workspace-9k27.14: the KeyChar switch below, and the Shift-modifier switch in
    // MapKeyToCommandStatic, are both internal so the KeyRegistry enforcement tests
    // can drive the real dispatch. The KeyChar switch runs first, so any capital
    // letter it claims silently shadows the matching Shift+letter binding in the
    // modifier switch — the trap that once killed Shift+L. A disjointness test now
    // turns that collision into a hard failure.
    internal static NavigationCommand MapKeyInfoToCommand(ConsoleKeyInfo keyInfo)
    {
        return keyInfo.KeyChar switch
        {
            ':' => new NavigationCommand { Type = CommandType.OpenCommandLine },
            '/' => new NavigationCommand { Type = CommandType.Search },
            'n' => new NavigationCommand { Type = CommandType.SearchNext },
            'N' => new NavigationCommand { Type = CommandType.SearchPrevious },
            's' => new NavigationCommand { Type = CommandType.SaveToCollection },
            'S' => new NavigationCommand { Type = CommandType.SaveToSpecific },
            'A' => new NavigationCommand { Type = CommandType.SaveAllToReadingList },

            // workspace-1dmr: article-layout fixes are an e/E pair — lowercase
            // 'e' re-extracts (regenerate), Shift+E opens the manual tuner.
            'e' => new NavigationCommand { Type = CommandType.RegenerateArticleLayout },
            'E' => new NavigationCommand { Type = CommandType.TuneArticleLayout },
            'd' => new NavigationCommand { Type = CommandType.DeleteItem },
            'p' => new NavigationCommand { Type = CommandType.GeneratePodcast },
            'a' => new NavigationCommand { Type = CommandType.AddBookmark },
            'c' => new NavigationCommand { Type = CommandType.OpenCollections },
            '+' or '=' or ']' => new NavigationCommand { Type = CommandType.IncreaseWidth },
            '-' or '_' or '[' => new NavigationCommand { Type = CommandType.DecreaseWidth },
            '0' => new NavigationCommand { Type = CommandType.ResetWidth },
            '{' => new NavigationCommand { Type = CommandType.ParagraphUp },
            '}' => new NavigationCommand { Type = CommandType.ParagraphDown },
            '?' => new NavigationCommand { Type = CommandType.ShowHelp },
            'o' => new NavigationCommand { Type = CommandType.OpenInBrowser },

            // workspace-1dmr: dock the live browser as a side pane on '|' (the
            // tmux/vim "vertical split" mnemonic). Frees the capital 'O', which
            // read as "open" and was a lone capital. Dump-HTML is debug-only and
            // now lives on the ':dump' command, not a prime key.
            '|' => new NavigationCommand { Type = CommandType.ToggleBrowserDock },
            'y' => new NavigationCommand { Type = CommandType.AdoptLensPage },
            'z' => new NavigationCommand { Type = CommandType.Undo },
            'x' => new NavigationCommand { Type = CommandType.CancelRun },
            'f' => new NavigationCommand { Type = CommandType.ToggleSpeedRead },

            // workspace-76pwr: Shift+F reads the article aloud from where the reader is. The
            // capital of f, speed read: both read on for you, and only one runs at a time.
            'F' => new NavigationCommand { Type = CommandType.ToggleReadAloud },
            '<' => new NavigationCommand { Type = CommandType.SpeedReadSlower },
            '>' => new NavigationCommand { Type = CommandType.SpeedReadFaster },
            '\\' => new NavigationCommand { Type = CommandType.TogglePreloadDetail },
            _ => MapKeyToCommandStatic(keyInfo.Key, keyInfo.Modifiers)
        };
    }

    internal static NavigationCommand MapKeyToCommandStatic(ConsoleKey key, ConsoleModifiers modifiers)
    {
        if ((modifiers & ConsoleModifiers.Shift) != 0)
        {
            return key switch
            {
                ConsoleKey.G => new NavigationCommand { Type = CommandType.GoToBottom },
                ConsoleKey.J => new NavigationCommand { Type = CommandType.ReorderDown },
                ConsoleKey.K => new NavigationCommand { Type = CommandType.ReorderUp },
                ConsoleKey.R => new NavigationCommand { Type = CommandType.ForceRefresh },
                ConsoleKey.I => new NavigationCommand { Type = CommandType.InteractiveRefresh },
                ConsoleKey.X => new NavigationCommand { Type = CommandType.ClearCollection },

                // workspace-1dmr: history forward pairs with 'b' = back (Shift+B).
                // The old Shift+L was dead — the KeyChar switch grabbed 'L' for the
                // article tuner before this branch ever ran.
                ConsoleKey.B => new NavigationCommand { Type = CommandType.GoForward },

                // workspace-vkhr: Shift+P restores the detached podcast-generation
                // modal. No-op when no active background job exists.
                ConsoleKey.P => new NavigationCommand { Type = CommandType.RestorePodcastModal },
                _ => new NavigationCommand { Type = CommandType.NoOp }
            };
        }

        if ((modifiers & ConsoleModifiers.Control) != 0)
        {
            return key switch
            {
                ConsoleKey.D => new NavigationCommand { Type = CommandType.PageDown },
                ConsoleKey.U => new NavigationCommand { Type = CommandType.PageUp },
                ConsoleKey.P => new NavigationCommand { Type = CommandType.CycleTheme },

                // workspace-1dmr: the AI layout wizard moved OFF Ctrl+L (universal
                // clear/redraw) to the 'g l' chord (and the ':layout' command).
                ConsoleKey.C => new NavigationCommand { Type = CommandType.Quit },
                _ => new NavigationCommand { Type = CommandType.NoOp }
            };
        }

        return key switch
        {
            ConsoleKey.J => new NavigationCommand { Type = CommandType.MoveDown },
            ConsoleKey.K => new NavigationCommand { Type = CommandType.MoveUp },
            ConsoleKey.DownArrow => new NavigationCommand { Type = CommandType.MoveDown },
            ConsoleKey.UpArrow => new NavigationCommand { Type = CommandType.MoveUp },
            ConsoleKey.H => new NavigationCommand { Type = CommandType.CollapseNode },
            ConsoleKey.L => new NavigationCommand { Type = CommandType.ExpandNode },
            ConsoleKey.LeftArrow => new NavigationCommand { Type = CommandType.CollapseNode },
            ConsoleKey.RightArrow => new NavigationCommand { Type = CommandType.ExpandNode },
            ConsoleKey.Spacebar => new NavigationCommand { Type = CommandType.ToggleSelection },
            ConsoleKey.Enter => new NavigationCommand { Type = CommandType.ActivateLink },
            ConsoleKey.B => new NavigationCommand { Type = CommandType.GoBack },
            ConsoleKey.Backspace => new NavigationCommand { Type = CommandType.GoBack },
            ConsoleKey.V => new NavigationCommand { Type = CommandType.SwitchView },
            ConsoleKey.Tab => new NavigationCommand { Type = CommandType.SwitchView },
            ConsoleKey.R => new NavigationCommand { Type = CommandType.SwitchToReadable },
            ConsoleKey.T => new NavigationCommand { Type = CommandType.SwitchToHierarchical },
            ConsoleKey.Q => new NavigationCommand { Type = CommandType.Quit },
            ConsoleKey.Escape => new NavigationCommand { Type = CommandType.GoBack },
            ConsoleKey.F5 => new NavigationCommand { Type = CommandType.Refresh },
            ConsoleKey.Oem2 => new NavigationCommand { Type = CommandType.ShowHelp },
            _ => new NavigationCommand { Type = CommandType.NoOp }
        };
    }

    /// <summary>
    /// Attempts to consume an SGR mouse sequence after Console.ReadKey returned Escape
    /// and KeyAvailable is true. SGR format: \x1b[&lt;button;x;yM (or m for release).
    /// .NET's ReadKey may fragment the sequence — read characters until we find 'M' or 'm'.
    /// Returns scroll keys for wheel events, empty list for other mouse events, or null
    /// if this wasn't a mouse sequence (the consumed keys are lost — acceptable trade-off).
    /// </summary>
    private static (List<ConsoleKeyInfo>? MouseKeys, ConsoleKeyInfo? LostKey) TryConsumeSgrMouseViaReadKey()
    {
        // After Escape, check if '[' follows (CSI start). Wait briefly for the next
        // byte — terminals deliver \x1b[... in pieces and a 0ms poll races the wire.
        if (!WaitForKeyAvailable(maxMs: 5))
        {
            return (null, null);
        }

        var k1 = Console.ReadKey(intercept: true);
        if (k1.KeyChar != '[' && k1.Key != ConsoleKey.Oem4)
        {
            return (null, k1); // Not a CSI — return the consumed key so it isn't lost
        }

        if (!WaitForKeyAvailable(maxMs: 5))
        {
            return (null, null); // Incomplete CSI — lost '[' is acceptable
        }

        var k2 = Console.ReadKey(intercept: true);

        // Bracketed paste mode: \x1b[200~ starts paste, \x1b[201~ ends it.
        // Pass through all characters between brackets as normal key presses.
        if (k2.KeyChar == '2')
        {
            var pasteKeys = TryConsumeBracketedPaste();
            if (pasteKeys != null)
            {
                return (pasteKeys, null);
            }

            // Not a paste sequence — the '2' and any consumed chars are lost
            return (null, null);
        }

        if (k2.KeyChar != '<')
        {
            return (null, null); // Not SGR mouse — some other CSI sequence (consumed)
        }

        // Read the SGR mouse payload: "button;x;y" terminated by 'M' or 'm'
        var payload = new System.Text.StringBuilder(16);
        var limit = 32;
        while (limit-- > 0)
        {
            if (!Console.KeyAvailable)
            {
                // Give the terminal a moment to deliver the rest of the sequence
                Thread.Sleep(5);
                if (!Console.KeyAvailable)
                {
                    break;
                }
            }

            var kn = Console.ReadKey(intercept: true);
            if (kn.KeyChar == 'M' || kn.KeyChar == 'm')
            {
                // Parse button number
                var parts = payload.ToString().Split(';');
                if (parts.Length >= 1 && int.TryParse(parts[0], out var button))
                {
                    const int scrollLines = 3;

                    // Scroll wheel up
                    if (button == 64)
                    {
                        var keys = new List<ConsoleKeyInfo>(scrollLines);
                        for (var i = 0; i < scrollLines; i++)
                        {
                            keys.Add(new ConsoleKeyInfo('k', ConsoleKey.K, false, false, false));
                        }

                        return (keys, null);
                    }

                    // Scroll wheel down
                    if (button == 65)
                    {
                        var keys = new List<ConsoleKeyInfo>(scrollLines);
                        for (var i = 0; i < scrollLines; i++)
                        {
                            keys.Add(new ConsoleKeyInfo('j', ConsoleKey.J, false, false, false));
                        }

                        return (keys, null);
                    }
                }

                return ([], null); // Other mouse event — consumed and discarded
            }

            payload.Append(kn.KeyChar);
        }

        return ([], null); // Runaway or incomplete — consumed and discarded
    }

    /// <summary>
    /// Handles bracketed paste mode sequences. Called after \x1b[2 has been consumed.
    /// Reads through 00~ to start paste, then collects all characters until \x1b[201~.
    /// Returns the paste content as a list of ConsoleKeyInfo, or null if not a paste sequence.
    /// </summary>
    private static List<ConsoleKeyInfo>? TryConsumeBracketedPaste()
    {
        return TryConsumeBracketedPasteFrom(
            tryRead: () =>
            {
                if (!WaitForKeyAvailable(maxMs: 20))
                {
                    return (false, '\0', ConsoleKey.NoName);
                }

                var k = Console.ReadKey(intercept: true);
                return (true, k.KeyChar, k.Key);
            },
            confirmTimeoutMs: 5,
            endTimeoutMs: 5);
    }

    /// <summary>
    /// Pure parser for bracketed-paste byte sequences. Takes a delegate that
    /// pulls one (KeyChar, Key) tuple at a time and returns success/timeout.
    /// Exposed internally so unit tests can synthesise the byte stream
    /// \x1b[200~&lt;content&gt;\x1b[201~ without involving Console.ReadKey.
    /// Returns null if the leading 00~ sequence does not arrive (i.e. we
    /// were called for some other CSI starting with '2'). Otherwise returns
    /// the accumulated paste content with \r and \n stripped — see
    /// PromptForInputAsync notes for why those bytes must not survive.
    /// </summary>
    /// <remarks>
    /// The two timeouts are passed through unchanged to the production path
    /// but are unused by tests, which always have a key ready.
    /// </remarks>
#pragma warning disable SA1202 // grouped with TryConsumeBracketedPaste, the only call site
    internal static List<ConsoleKeyInfo>? TryConsumeBracketedPasteFrom(
        Func<(bool Ok, char KeyChar, ConsoleKey Key)> tryRead,
        int confirmTimeoutMs = 5,
        int endTimeoutMs = 5)
    {
        _ = confirmTimeoutMs; // accepted for API parity; the delegate already encodes its own timeout
        _ = endTimeoutMs;

        // We've already consumed \x1b[2. Check for 00~ to confirm paste start.
        var confirmBuf = new char[3]; // expecting '0', '0', '~'
        for (int i = 0; i < 3; i++)
        {
            var (ok, ch, _) = tryRead();
            if (!ok)
            {
                return null;
            }

            confirmBuf[i] = ch;
        }

        if (confirmBuf[0] != '0' || confirmBuf[1] != '0' || confirmBuf[2] != '~')
        {
            return null; // Not a paste sequence
        }

        // Read paste content until we see \x1b[201~ (end bracket).
        // Pasted newlines (\r, \n) are dropped: they would otherwise terminate
        // PromptForInputAsync mid-paste and cascade through follow-up prompts.
        // The remaining content is concatenated, which is fine for JSON
        // (whitespace is not significant) and harmless for file paths.
        var pasteKeys = new List<ConsoleKeyInfo>(256);
        var limit = 16384; // safety limit for paste size

        while (limit-- > 0)
        {
            var (ok, ch, key) = tryRead();
            if (!ok)
            {
                break; // Paste ended without closing bracket — return what we have
            }

            // Check for end-of-paste: Escape starts \x1b[201~
            if (key == ConsoleKey.Escape)
            {
                // Try to consume [201~
                var endBuf = new char[5];
                var endRead = 0;
                for (int i = 0; i < 5; i++)
                {
                    var (ok2, ech, _) = tryRead();
                    if (!ok2)
                    {
                        break;
                    }

                    endBuf[i] = ech;
                    endRead++;
                }

                if (endRead == 5 && endBuf[0] == '[' && endBuf[1] == '2' &&
                    endBuf[2] == '0' && endBuf[3] == '1' && endBuf[4] == '~')
                {
                    break; // End of paste
                }

                // Not the end sequence — put the Escape back as regular char
                // (this is lossy for the consumed chars, but paste content is more important)
                continue;
            }

            // Drop newlines / carriage returns inside paste — see comment above.
            if (ch == '\r' || ch == '\n')
            {
                continue;
            }

            // Regular paste character — add to output
            if (ch >= 32 || ch == '\t')
            {
                var consoleKey = CharToConsoleKey(ch);
                pasteKeys.Add(new ConsoleKeyInfo(ch, consoleKey, false, false, false));
            }
        }

        return pasteKeys;
    }
#pragma warning restore SA1202

    /// <summary>
    /// Polls Console.KeyAvailable for up to <paramref name="maxMs"/> milliseconds.
    /// Returns true as soon as a key is ready, false if the timeout elapsed.
    /// Used to bridge the gap between bytes of a multi-byte escape sequence
    /// (mouse / bracketed-paste) so we don't decide it was a bare Escape too early.
    /// </summary>
    private static bool WaitForKeyAvailable(int maxMs)
    {
        if (Console.KeyAvailable)
        {
            return true;
        }

        var deadline = Environment.TickCount + maxMs;
        while (Environment.TickCount < deadline)
        {
            Thread.Sleep(1);
            if (Console.KeyAvailable)
            {
                return true;
            }
        }

        return Console.KeyAvailable;
    }

    /// <summary>
    /// Best-effort mapping of a char to ConsoleKey for synthetic key events.
    /// </summary>
    private static ConsoleKey CharToConsoleKey(char c)
    {
        return c switch
        {
            >= 'a' and <= 'z' => ConsoleKey.A + (c - 'a'),
            >= 'A' and <= 'Z' => ConsoleKey.A + (c - 'A'),
            >= '0' and <= '9' => ConsoleKey.D0 + (c - '0'),
            _ => ConsoleKey.NoName,
        };
    }

    private void EnsureKeyReaderStarted()
    {
        if (_keyReaderStarted)
        {
            return;
        }

        _keyReaderStarted = true;

        if (!IsInteractive)
        {
            _logger.LogWarning("stdin is not a terminal — keyboard input unavailable");
            _keyChannel.Writer.TryComplete();
            return;
        }

        var thread = new Thread(() =>
        {
            try
            {
                while (true)
                {
                    var key = Console.ReadKey(intercept: true);

                    // Console.ReadKey handles terminal raw mode and escape sequence parsing.
                    // Mouse SGR sequences (\x1b[<N;X;YM) and bracketed-paste markers
                    // (\x1b[200~ ... \x1b[201~) are not recognized by .NET — detect and
                    // consume them ourselves. After Escape, give the terminal up to ~10ms
                    // to deliver the rest of the sequence before deciding it was a bare Esc.
                    if (key.Key == ConsoleKey.Escape && WaitForKeyAvailable(maxMs: 10))
                    {
                        var (mouseKeys, lostKey) = TryConsumeSgrMouseViaReadKey();
                        if (mouseKeys != null)
                        {
                            foreach (var mk in mouseKeys)
                            {
                                _keyChannel.Writer.TryWrite(mk);
                            }

                            continue;
                        }

                        // Not a mouse sequence — write Escape + any consumed key back
                        _keyChannel.Writer.TryWrite(key);
                        if (lostKey.HasValue)
                        {
                            _keyChannel.Writer.TryWrite(lostKey.Value);
                        }

                        continue;
                    }

                    _keyChannel.Writer.TryWrite(key);
                }
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogWarning(ex, "Key reader: stdin unavailable");
                _keyChannel.Writer.TryComplete();
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Key reader: stdin closed");
                _keyChannel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Key reader thread crashed, will restart on next input request");

                // Allow restart by resetting the flag and recreating the channel
                _keyReaderStarted = false;
            }
        })
        {
            IsBackground = true,
            Name = "WireCopy-KeyReader"
        };
        thread.Start();
    }

    /// <summary>
    /// Clears any pending key/resize tasks so that other methods
    /// (e.g. PromptForInputAsync) can safely read from the channel directly.
    /// If the pending key task already completed, pushes the key back into the channel.
    /// If it's still awaiting, attaches a continuation to push the key back when it arrives.
    /// </summary>
    private void DrainPendingTasks()
    {
        if (_pendingKeyTask != null)
        {
            if (_pendingKeyTask.IsCompletedSuccessfully)
            {
                // Push the already-read key back into the channel
                _keyChannel.Writer.TryWrite(_pendingKeyTask.Result);
            }
            else if (!_pendingKeyTask.IsCompleted)
            {
                // Task is still awaiting a key from the channel reader.
                // Attach a continuation so the key isn't lost when it eventually arrives.
                var channel = _keyChannel;
                _pendingKeyTask.ContinueWith(
                    t =>
                    {
                        if (t.IsCompletedSuccessfully)
                        {
                            channel.Writer.TryWrite(t.Result);
                        }
                    },
                    TaskContinuationOptions.ExecuteSynchronously);
            }

            _pendingKeyTask = null;
        }

        // The resize race is a WaitToReadAsync WAITER (workspace-7htl): abandoning it
        // never consumes a resize event, so discarding here is genuinely safe. (When
        // this was a consuming ReadAsync, the discarded-but-still-registered reader ate
        // the next resize event — one lost pty reflow per prompt session.)
        _pendingResizeTask = null;

        // Animation ticks are fire-and-forget; safe to discard
        _pendingAnimationTick = null;
    }

    private void DrainChannel()
    {
        while (_keyChannel.Reader.TryRead(out _))
        {
            // Discard
        }
    }
}
