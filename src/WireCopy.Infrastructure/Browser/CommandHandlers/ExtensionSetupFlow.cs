// Licensed under the MIT License. See LICENSE in the repository root.

using WireCopy.Application.DTOs.Browser;
using WireCopy.Infrastructure.BrowserExtension;

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>
/// The walkthrough that adds the Wire Copy button to the user's browser, one step per screen, drawn with the
/// launcher's tiles (workspace-vkog4). Opened from the Reading List's set-up row, the launcher's <c>e</c> and
/// the Settings card. Each step names the one thing to do and does the part the app can: step 1 opens the
/// browser on the local guide page and copies the Extensions address, step 3 copies the folder path or shows
/// the folder. Every second it re-reads connections.json and jumps to "done" the moment the browser says hello.
/// </summary>
internal static class ExtensionSetupFlow
{
    private const int TickMilliseconds = 1000;
    private const string ExtensionsPath = "://extensions";
    private static readonly string[] SpinnerFrames = ["◐", "◓", "◑", "◒"];

    /// <summary>Where the user is in the walkthrough.</summary>
    internal enum Step
    {
        Looking,
        Choose,
        NoBrowser,
        Open,
        DevMode,
        Load,
        Waiting,
        Done,
    }

    /// <summary>Which platform's keys the screens spell out.</summary>
    internal enum Keys
    {
        Mac,
        Windows,
        Linux,
    }

    /// <summary>Runs the walkthrough until the user leaves it; the caller repaints its own screen afterwards.</summary>
    /// <param name="ctx">Command context.</param>
    /// <param name="origin">The screen it was opened from, for the breadcrumb ("Reading List").</param>
    /// <param name="browserId">Start on this browser (the Settings card's selection); null picks.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task RunAsync(CommandContext ctx, string origin, string? browserId, CancellationToken ct)
    {
        var keys = PlatformKeys();
        var folder = BrowserExtensionPaths.ExtensionDir();
        var registrations = BrowserExtensionCard.CachedRegistrations ?? Array.Empty<BrowserRegistration>();
        var registerTask = BrowserExtensionCard.StartRegister();
        var step = Step.Looking;
        BrowserRegistration? browser = null;
        string? selectedId = null;
        string? hint = null;
        var ticks = 0;
        var lastKey = string.Empty;
        using var keyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<NavigationCommand>? pendingKey = null;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (registerTask is { IsCompleted: true })
                {
                    registrations = (registerTask.IsCompletedSuccessfully ? registerTask.Result : null) ?? registrations;
                    registerTask = null;
                }

                var detected = registrations.Where(r => r.Detected).ToList();
                var resolved = BrowserExtensionCard.ResolveConnections(
                    registrations, BrowserConnections.Read(BrowserExtensionPaths.ConnectionsPath()));

                if (step == Step.Looking && registerTask is null)
                {
                    browser = detected.FirstOrDefault(r => r.Id == browserId) ?? (detected.Count == 1 ? detected[0] : null);
                    step = FirstStep(browser, detected.Count, resolved);
                    selectedId = null;
                }

                // The browser said hello: whatever step the user is on, they are done.
                if (browser is not null && resolved.ContainsKey(browser.Id) && step is Step.Open or Step.DevMode or Step.Load or Step.Waiting)
                {
                    step = Step.Done;
                    selectedId = null;
                    hint = null;
                }

                var options = ctx.GetCurrentRenderOptions();
                var columns = options.ShellPane || options.TerminalWidth >= 100 ? 3 : 2;
                var spinner = SpinnerFrames[ticks % SpinnerFrames.Length];
                var screen = Build(step, origin, detected, browser, resolved, hint, columns, keys, folder, spinner, detected.Count > 1);
                var selected = TileGrid.IndexOfId(screen, selectedId ?? DefaultTile(step), 0);
                screen = screen with { Selected = selected };
                selectedId = TileGrid.ItemAt(screen, selected)?.Id;

                var stateKey = $"{step}|{selectedId}|{hint}|{(step is Step.Waiting or Step.Looking ? spinner : string.Empty)}|{options.TerminalWidth}x{options.TerminalHeight}|{string.Join(',', resolved.Keys)}|{detected.Count}";
                if (stateKey != lastKey)
                {
                    ctx.Renderer.RenderTileScreen(screen, options);
                    lastKey = stateKey;
                }

                pendingKey ??= ctx.InputHandler.WaitForInputAsync(keyCts.Token);
                using var tickCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var tick = Task.Delay(TickMilliseconds, tickCts.Token);
                var completed = registerTask is null
                    ? await Task.WhenAny(pendingKey, tick).ConfigureAwait(false)
                    : await Task.WhenAny(pendingKey, tick, registerTask).ConfigureAwait(false);
                await tickCts.CancelAsync().ConfigureAwait(false);
                if (completed == tick)
                {
                    ticks++;
                }

                if (completed != pendingKey)
                {
                    continue;
                }

                var command = await pendingKey.ConfigureAwait(false);
                pendingKey = null;
                var tile = TileGrid.ItemAt(screen, selected);

                if (command.Type == CommandType.TerminalResized)
                {
                    lastKey = string.Empty;
                    continue;
                }

                if (command.Type == CommandType.ShowHelp)
                {
                    await TileHelp.ShowAsync(ctx, screen.Eyebrow, HelpKeys(), ct).ConfigureAwait(false);
                    lastKey = string.Empty;
                    continue;
                }

                if (command.Type == CommandType.GoBack && command.RawKeyChar == 'b')
                {
                    var previous = Previous(step, detected.Count > 1);
                    if (previous is null)
                    {
                        return;
                    }

                    step = previous.Value;
                    selectedId = null;
                    hint = null;
                    continue;
                }

                if (command.Type is CommandType.GoBack or CommandType.Quit)
                {
                    return;
                }

                if (command.Type is CommandType.MoveUp or CommandType.MoveDown or CommandType.MoveLeft
                    or CommandType.MoveRight or CommandType.ExpandNode or CommandType.CollapseNode)
                {
                    selectedId = TileGrid.ItemAt(screen, TileGrid.Move(screen, command.Type))?.Id;
                    continue;
                }

                if (command.Type == CommandType.JumpToIndex || command.RawKeyChar is >= '1' and <= '9')
                {
                    var digit = command.Type == CommandType.JumpToIndex ? command.Count : command.RawKeyChar!.Value - '0';
                    selectedId = TileGrid.ItemAt(screen, TileGrid.Jump(screen, digit))?.Id;
                    continue;
                }

                if (command.Type != CommandType.ActivateLink || tile is null)
                {
                    continue;
                }

                hint = null;
                selectedId = null;
                switch (tile.Id)
                {
                    case var id when id.StartsWith("browser:", StringComparison.Ordinal):
                        browser = detected.FirstOrDefault(r => "browser:" + r.Id == id);
                        step = browser is not null && resolved.ContainsKey(browser.Id) ? Step.Done : Step.Open;
                        break;
                    case "open" when browser is not null:
                        var copied = SystemClipboard.Copy(ExtensionsUrl(browser.Id));
                        var opened = await Task.Run(() => OpenGuide(browser, folder), ct).ConfigureAwait(false);
                        hint = OpenedHint(Name(browser), ExtensionsUrl(browser.Id), keys, copied, opened);
                        selectedId = opened ? "next" : "open";
                        break;
                    case "next":
                        step = step switch { Step.Open => Step.DevMode, Step.DevMode => Step.Load, _ => step };
                        break;
                    case "copyFolder":
                        hint = SystemClipboard.Copy(folder)
                            ? $"Copied the folder — in the file window: {FolderKeys(keys)}"
                            : $"Couldn't copy — the folder is {folder}";
                        selectedId = "loaded";
                        break;
                    case "reveal":
                        hint = Directory.Exists(folder) && BrowserExtensionLauncher.RevealFolder(folder)
                            ? "Opened the folder — in the file window, go to it and choose WireCopy-Extension"
                            : $"Couldn't open the folder: {folder}";
                        selectedId = "reveal";
                        break;
                    case "loaded":
                        step = Step.Waiting;
                        break;
                    case "back3":
                        step = Step.Load;
                        break;
                    case "another":
                        step = Step.Choose;
                        browser = null;
                        break;
                    case "finish":
                        return;
                }
            }
        }
        finally
        {
            // Cancel and await the orphaned key read so it cannot steal the next screen's first key.
            await PodcastSetupHelpers.DrainPendingKeyAsync(pendingKey, keyCts).ConfigureAwait(false);
        }
    }

    /// <summary>The step's screen. Pure: everything it shows comes in through its arguments.</summary>
    internal static TileScreen Build(
        Step step,
        string origin,
        IReadOnlyList<BrowserRegistration> detected,
        BrowserRegistration? browser,
        IReadOnlyDictionary<string, BrowserConnection> resolved,
        string? hint,
        int columns,
        Keys keys,
        string folder,
        string spinner,
        bool canChoose)
    {
        var name = browser is null ? "your browser" : Name(browser);
        var crumb = $"{origin} › Save from {(browser is null ? "your browser" : name)}";
        var url = ExtensionsUrl(browser?.Id ?? "chrome");
        var back = new LauncherHint { Key = "b", Label = "previous step" };
        var leave = new LauncherHint { Key = "Esc", Label = "leave" };

        TileScreen Screen(string title, string tagline, string? eyebrowStep, List<TileCell> cells, List<LauncherHint> hints, string count = "") => new()
        {
            Screen = "extension",
            Eyebrow = eyebrowStep is null ? crumb : $"{crumb} › {eyebrowStep}",
            Title = title,
            Tagline = tagline,
            CountLabel = count,
            FooterCount = count,
            BarPlaceholder = null,
            HintRow = hint,
            Cells = cells,
            Columns = columns,
            RowsPerPage = Math.Max(1, (cells.Count + columns - 1) / columns),
            AppLabel = "Set up",
            Hints = hints,
            RoutineTiles = false,
        };

        static TileCell Cell(string id, string title, string hint, string? detail = null) =>
            new() { Tile = new Tile { Id = id, Title = title, Hint = hint, Detail = detail } };

        switch (step)
        {
            case Step.Looking:
                return Screen("Save from your browser", $"{spinner} Looking for the browsers on this computer…", null, [], [leave]);

            case Step.NoBrowser:
                return Screen(
                    "No browser found",
                    "Works in Chrome, Brave, Edge, Vivaldi, Arc and Chromium — install one, then come back.",
                    null,
                    [Cell("reveal", "SHOW THE FOLDER", "for another Chromium browser: load it unpacked")],
                    [new() { Key = "Enter", Label = "show the folder" }, leave]);

            case Step.Choose:
                return Screen(
                    "Pick your browser",
                    "Wire Copy adds a Save button to the browser you read in.",
                    null,
                    detected.Select(r => Cell(
                        "browser:" + r.Id,
                        Name(r).ToUpperInvariant(),
                        resolved.ContainsKey(r.Id) ? "✓ already added" : "not added yet")).ToList(),
                    [new() { Key = "Enter", Label = "add to this one" }, leave],
                    detected.Count == 1 ? "1 browser" : $"{detected.Count} browsers");

            case Step.Open:
                return Screen(
                    "Open Extensions",
                    $"Enter opens {name} and copies the address. Then in {name}: {PasteKeys(keys)}.",
                    "Step 1 of 3",
                    [
                        Cell("open", $"OPEN {name.ToUpperInvariant()}", $"and copy {url}"),
                        Cell("next", "NEXT STEP", "the Extensions page is open"),
                    ],
                    [new() { Key = "Enter", Label = "do it" }, back, leave],
                    "Step 1 of 3");

            case Step.DevMode:
                return Screen(
                    "Turn on Developer mode",
                    "Flip the Developer mode switch, top right of the Extensions page.",
                    "Step 2 of 3",
                    [Cell("next", "NEXT STEP", "Developer mode is on")],
                    [new() { Key = "Enter", Label = "next step" }, back, leave],
                    "Step 2 of 3");

            case Step.Load:
                return Screen(
                    "Load Wire Copy",
                    $"Click Load unpacked, then pick the Wire Copy folder: {FolderKeys(keys)}.",
                    "Step 3 of 3",
                    [
                        Cell("copyFolder", "COPY THE FOLDER", Shorten(folder)),
                        Cell("reveal", keys == Keys.Mac ? "SHOW IN FINDER" : "SHOW THE FOLDER", "if you'd rather find it yourself"),
                        Cell("loaded", "I'VE LOADED IT", "Wire Copy notices by itself"),
                    ],
                    [new() { Key = "Enter", Label = "do it" }, back, leave],
                    "Step 3 of 3");

            case Step.Waiting:
                return Screen(
                    $"Waiting for {name}",
                    $"{spinner} This turns green a moment after {name} loads the folder.",
                    "Almost done",
                    [Cell("back3", "BACK TO STEP 3", "pick the folder again")],
                    [new() { Key = "Enter", Label = "back to step 3" }, leave],
                    "Almost done")
                    with
                {
                    HintRow = hint ?? "Nothing yet? Check that Developer mode is on and that the folder you chose is WireCopy-Extension.",
                };

            default:
                var cells = new List<TileCell> { Cell("finish", "DONE", "save an article and it lands in your Reading List") };
                if (canChoose)
                {
                    cells.Add(Cell("another", "ADD TO ANOTHER BROWSER", "Chrome, Brave, Edge, Vivaldi…"));
                }

                return Screen(
                    $"Wire Copy is in {name}",
                    "Pin it: puzzle piece in the toolbar → pin Wire Copy. Then click it on any article.",
                    null,
                    cells,
                    [new() { Key = "Enter", Label = "done" }, leave],
                    "✓ added");
        }
    }

    /// <summary>The address of the browser's own extensions page.</summary>
    internal static string ExtensionsUrl(string browserId) => browserId switch
    {
        "brave" or "edge" or "vivaldi" or "arc" => browserId + ExtensionsPath,
        _ => "chrome" + ExtensionsPath,
    };

    /// <summary>"⌘T, ⌘V, Return" — open a tab and paste the address.</summary>
    internal static string PasteKeys(Keys keys) => keys == Keys.Mac ? "⌘T, ⌘V, Return" : "Ctrl+T, Ctrl+V, Enter";

    /// <summary>How to paste a folder into the browser's "choose a folder" window.</summary>
    internal static string FolderKeys(Keys keys) => keys switch
    {
        Keys.Mac => "⌘⇧G, ⌘V, Return, then Select",
        Keys.Windows => "Ctrl+V in the folder box, Enter, then Select Folder",
        _ => "click Home, then Ctrl+L, Ctrl+V, Open",
    };

    /// <summary>The line under the step-1 tiles after Enter.</summary>
    internal static string OpenedHint(string name, string url, Keys keys, bool copied, bool opened) => (copied, opened) switch
    {
        (true, true) => $"Opened {name} and copied {url} — now in {name}: {PasteKeys(keys)}",
        (false, true) => $"Opened {name} — open a new tab and type {url}",
        (true, false) => $"Couldn't open {name} — open it yourself, then {PasteKeys(keys)} ({url} is copied)",
        _ => $"Couldn't open {name} — open it yourself and type {url} in a new tab",
    };

    private static Keys PlatformKeys()
    {
        if (OperatingSystem.IsMacOS())
        {
            return Keys.Mac;
        }

        return OperatingSystem.IsWindows() ? Keys.Windows : Keys.Linux;
    }

    private static Step FirstStep(BrowserRegistration? browser, int detectedCount, IReadOnlyDictionary<string, BrowserConnection> resolved)
    {
        if (browser is not null)
        {
            return resolved.ContainsKey(browser.Id) ? Step.Done : Step.Open;
        }

        return detectedCount == 0 ? Step.NoBrowser : Step.Choose;
    }

    private static string? DefaultTile(Step step) => step switch
    {
        Step.Open => "open",
        Step.Load => "copyFolder",
        _ => null,
    };

    private static Step? Previous(Step step, bool canChoose) => step switch
    {
        Step.Open => canChoose ? Step.Choose : null,
        Step.DevMode => Step.Open,
        Step.Load => Step.DevMode,
        Step.Waiting => Step.Load,
        _ => null,
    };

    private static string Name(BrowserRegistration browser) => BrowserExtensionCard.ShortName(browser.DisplayName);

    private static bool OpenGuide(BrowserRegistration browser, string folder)
    {
        var guide = BrowserExtensionPaths.GuidePath();
        return File.Exists(guide)
            && BrowserExtensionLauncher.OpenGuidePage(browser, Name(browser), guide, folder, ExtensionsUrl(browser.Id));
    }

    private static string Shorten(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return !string.IsNullOrEmpty(home) && path.StartsWith(home, StringComparison.Ordinal) ? "~" + path[home.Length..] : path;
    }

    private static IReadOnlyList<(string Key, string What)> HelpKeys() =>
    [
        ("ENTER", "Do what the lit tile says"),
        ("1-9", "Jump to a tile"),
        ("← ↑ ↓ →", "Move"),
        ("B", "Previous step"),
        ("ESC", "Leave the set-up"),
    ];
}
