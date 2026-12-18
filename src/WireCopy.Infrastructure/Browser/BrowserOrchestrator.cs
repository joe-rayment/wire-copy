// Licensed under the MIT License. See LICENSE in the repository root.

using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WireCopy.Application.DTOs.Browser;
using WireCopy.Application.Interfaces;
using WireCopy.Application.Interfaces.Browser;
using WireCopy.Application.Interfaces.Documents;
using WireCopy.Application.Interfaces.Podcast;
using WireCopy.Domain.Entities.Browser;
using WireCopy.Domain.Entities.Collections;
using WireCopy.Domain.Enums.Browser;
using WireCopy.Domain.ValueObjects.Browser;
using WireCopy.Infrastructure.Browser.CommandHandlers;
using WireCopy.Infrastructure.Browser.Themes;
using WireCopy.Infrastructure.Browser.UI;
using WireCopy.Infrastructure.Documents;

namespace WireCopy.Infrastructure.Browser;

/// <summary>
/// Orchestrates the terminal browser functionality.
/// Coordinates page loading, navigation, rendering, and input handling.
/// </summary>
public partial class BrowserOrchestrator : IBrowserService
{
    // TTL for Reading List items. Items older than this are purged on the
    // collection-load path (RefreshCollectionsAsync) and excluded from the
    // launcher card's saved-count (GetReadingListItemCount) so the tile
    // subtitle agrees with what the Reading List view shows (workspace-hlzy).
    // Internal: the browser-extension capture reports the same count (workspace-m7aml).
    internal const int ReadingListExpiryHours = 16;

    private const int MinContentWidth = 40;
    private const int MaxContentWidth = 120;

    // workspace-exbz: cap on failed sidecar summons before the auto-engage gives up
    // for the session, so navigation never degrades into slow launch attempts on
    // every page open (no display, broken WM).
    private const int MaxSidecarSummonFailures = 2;

    // Opt-in page-load profiling. Set WIRECOPY_PROFILE_LOAD=1 to log a per-stage
    // timing breakdown for every foreground article load (cache check -> preload
    // wait -> browser navigation -> extraction -> retries). Lets a real session
    // show where the multi-second "opening articles" wait actually goes. Off by
    // default (zero overhead); mirrors the WIRECOPY_DEBUG_RENDER_FRAMES pattern.
    private static readonly bool ProfileLoadStages =
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WIRECOPY_PROFILE_LOAD"));

    private readonly IPageLoader _pageLoader;
    private readonly INavigationTreeBuilder _treeBuilder;
    private readonly IReadableContentExtractor _contentExtractor;
    private readonly IPageRenderer _renderer;
    private readonly IInputHandler _inputHandler;
    private readonly NavigationService _navigationService;
    private readonly IServiceScopeFactory _scopeFactory;
    private volatile bool _routineRunEnded;
    private volatile bool _audioChanged;
    private AudioSends? _audioSends;
    private string? _audioShown;
    private int _lastActiveRoutineRuns;
    private Application.Interfaces.Scheduling.IRoutineRunTracker? _routineRunTracker;
    private readonly Configuration.BrowserConfiguration _browserConfig;
    private readonly IBrowserSessionControl _browserSession;
    private readonly IResizeDetector _resizeDetector;
    private readonly IPageCache _pageCache;
    private readonly IPreloadService _preloadService;
    private readonly IIdleDetector _idleDetector;
    private readonly ICookieManager _cookieManager;
    private readonly IHttpCookieRefresher _httpCookieRefresher;
    private readonly ILogger<BrowserOrchestrator> _logger;
    private readonly LineCacheManager _lineCacheManager;
    private readonly PageLoadPipeline _pipeline;
    private readonly ILayoutVariantProvider _layoutVariantProvider;
    private readonly IThemeProvider _themeProvider;
    private readonly DockSpotlight _dockSpotlight;
    private readonly IShellChannel? _shellChannel;

    // Tracks FetchMethod from the last LoadPageAsync call for NavigateToAsync
    private FetchMethod _lastLoadFetchMethod;

    // workspace-exbz: sidecar auto-engage state. The sidecar (docked live window)
    // engages on navigation completion while the user wants it; failures count up
    // to MaxSidecarSummonFailures before disabling for the session.
    private int _sidecarSummonFailures;
    private bool _sidecarUnavailable;
    private bool _sidecarHintShown;

    // workspace-g801: teach the sidecar dock key once per session when the user
    // first lands on a link list with the sidecar available but not engaged.
    private bool _sidecarTeachShown;

    // workspace-mctt: lens URL the user navigated to (adoption offer target).
    private volatile string? _divergedLensUrl;

    // Background page load state for non-blocking navigation (Phase 2)
    private Task<Page>? _backgroundPageLoad;
    private string? _backgroundLoadUrl;
    private CancellationTokenSource? _backgroundLoadCts;
    private RenderOptions? _backgroundLoadOptions;
    private volatile LoadingStatus? _loadingStatus;

    // Background quality retry state (progressive loading)
    private Task<PageLoadPipelineResult>? _qualityRetryTask;
    private string? _qualityRetryUrl;

    // workspace-iv9g: background watcher that polls the headed browser after
    // a captcha / login / cookie-consent verdict is rendered. When the user
    // solves the gate in their browser window, the watcher detects the
    // arrival of real content and re-runs the page load so the app picks it
    // up automatically — no manual Shift+R / back+reload step. Null when no
    // human action is currently being awaited.
    private Task<PageLoadResult?>? _humanActionWatcher;
    private string? _humanActionWatcherUrl;
    private CancellationTokenSource? _humanActionWatcherCts;

    // Lazily resolved narrator (audio-engine) for checking IsConfigured state
    private IPodcastNarrator? _narrator;
    private bool _narratorResolved;

    // Live preload progress indicator: set by background thread, read by main loop
    private volatile bool _progressDirty;
    private DateTime _lastProgressRender = DateTime.MinValue;

    // Cache animation state: tracks previous cached count to detect new-item and warm-complete transitions
    private volatile int _prevCachedCount;
    private volatile bool _prevIsComplete;

    // Shared context for command handlers (single source of truth for mutable state)
    private readonly CommandContext _commandContext;

    // workspace-ujxu: optional anchored-overlay painter invoked at the end of
    // RenderCurrentPageAsync. Set by long-lived command handlers (e.g. the
    // layout strategy chooser) that want to paint an overlay alongside every
    // page render — cycling preview candidates, showing probe progress, etc.
    // Null when no overlay is active.
    private Action<RenderOptions>? _activeOverlayPainter;

    // workspace-knw9x.5: a screen that owns the page while it is open (Settings).
    private Action<RenderOptions>? _activeScreenPainter;

    // workspace-knw9x.5: a wizard's card drawn by the story pane itself.
    private Action<RenderOptions>? _activePaneOverlayPainter;

    public BrowserOrchestrator(
        IPageLoader pageLoader,
        ILinkExtractor linkExtractor,
        INavigationTreeBuilder treeBuilder,
        IReadableContentExtractor contentExtractor,
        IPageRenderer renderer,
        IInputHandler inputHandler,
        NavigationService navigationService,
        IServiceScopeFactory scopeFactory,
        IBrowserSessionControl browserSession,
        IThemeProvider themeProvider,
        IResizeDetector resizeDetector,
        IPageCache pageCache,
        IPreloadService preloadService,
        IIdleDetector idleDetector,
        ICookieManager cookieManager,
        IHttpCookieRefresher httpCookieRefresher,
        IOptions<Configuration.BrowserConfiguration> browserConfig,
        ILogger<BrowserOrchestrator> logger,
        PageLoadPipeline pipeline,
        ILayoutVariantProvider layoutVariantProvider,
        DockSpotlight dockSpotlight,
        IShellChannel? shellChannel = null,
        IDocumentParser? documentParser = null,
        DocumentShelf? documentShelf = null)
    {
        _pageLoader = pageLoader;
        _treeBuilder = treeBuilder;
        _contentExtractor = contentExtractor;
        _browserConfig = browserConfig.Value;
        _renderer = renderer;
        _inputHandler = inputHandler;
        _navigationService = navigationService;
        _scopeFactory = scopeFactory;
        _browserSession = browserSession;
        _resizeDetector = resizeDetector;
        _pageCache = pageCache;
        _preloadService = preloadService;
        _idleDetector = idleDetector;
        _cookieManager = cookieManager;
        _httpCookieRefresher = httpCookieRefresher;
        _logger = logger;
        _pipeline = pipeline;
        _layoutVariantProvider = layoutVariantProvider;
        _themeProvider = themeProvider;
        _dockSpotlight = dockSpotlight;
        _shellChannel = shellChannel;
        _documentParser = documentParser;
        _documentShelf = documentShelf ?? new DocumentShelf();
        if (_shellChannel != null)
        {
            _shellChannel.DocumentsWaiting += OnDocumentsWaiting;
            _shellChannel.PageToReadWaiting += OnPageToReadWaiting;

            // workspace-knw9x.1: a pane has measured itself; when the frame on screen was
            // drawn from other numbers it is drawn again, as after a resize.
            _shellChannel.PaneMetricsReported += report =>
            {
                if (UI.Renderers.PaneGeometry.Report(report))
                {
                    _resizeDetector.Nudge();
                }
            };
        }

        _dockSpotlight.StatusMessageSink = message => _navigationService.SetStatusMessage(message);

        // workspace-mctt: the user navigated the lens themselves — offer to read it
        // here instead of yanking their page away. Shown on the next render tick.
        _dockSpotlight.LensDiverged += url =>
        {
            _divergedLensUrl = url;
            _navigationService.SetStatusMessage("Browser page changed · y: read it here");
        };

        // workspace-vzmr: overlays render to the full window again — the overlap
        // model is gone, so OverlayViewport's default (full-window) provider applies.
        // The accessor stays wired through every overlay, so a future constrained-
        // viewport mode is a one-line provider away.
        UI.OverlayViewport.SetProvider(null);
        _lineCacheManager = new LineCacheManager(navigationService, themeProvider);

        // Subscribe to preload progress changes for live status bar updates
        _preloadService.ProgressChanged += OnPreloadProgressChanged;

        _commandContext = new CommandContext
        {
            NavigationService = _navigationService,
            Renderer = _renderer,
            InputHandler = _inputHandler,
            ScopeFactory = _scopeFactory,
            Logger = _logger,
            PageCache = _pageCache,
            LineCacheManager = _lineCacheManager,
            ThemeProvider = themeProvider,
            PreloadService = _preloadService,
            LayoutVariantProvider = layoutVariantProvider,
            DisableAnimations = _browserConfig.DisableAnimations,
            NavigateToAsync = NavigateToAsync,
            OpenDocumentsAsync = OpenDocumentsAsync,
            OpenMailAsync = ct => OpenMailAsync(ct),
            PumpBackgroundLoadAsync = async (opts, ct) =>
            {
                if (_backgroundPageLoad is { IsCompleted: true })
                {
                    await CompleteBackgroundLoadAsync(opts, ct).ConfigureAwait(false);
                }

                return HasActiveBackgroundLoad();
            },
            ForceRefreshAsync = ForceRefreshAsync,
            InteractiveRefreshAsync = InteractiveRefreshAsync,
            OpenInteractiveBrowserAsync = OpenInteractiveBrowserAsync,
            OpenInPaneAsync = url => _browserSession is IBrowserSession paneSession
                ? paneSession.OpenInPaneAsync(url)
                : Task.FromResult(PaneOpenResult.NotAttached),
            SetOverlayPainter = painter =>
            {
                var hadPainter = _activeOverlayPainter != null;
                _activeOverlayPainter = painter;

                // workspace-olkxx: some wizard / chooser exits clear the painter without
                // re-rendering. Bring the link-tree pane back right away so the user is
                // never left looking at the terminal's text tree until the next keypress.
                if (hadPainter && painter == null && _renderer is UI.TerminalPageRenderer paneRenderer)
                {
                    paneRenderer.RestorePaneAfterOverlay();
                }
            },
            RenderCurrentPageAsync = RenderCurrentPageAsync,
            SetScreenPainter = painter => _activeScreenPainter = painter,
            SetPaneOverlayPainter = painter => _activePaneOverlayPainter = painter,
            RefreshCollectionsAsync = RefreshCollectionsAsync,
            RefreshBookmarksAsync = RefreshBookmarksAsync,
            GetCurrentRenderOptions = GetCurrentRenderOptions,
            NotifyResizeRendered = (cols, rows) =>
                _shellChannel?.NotifyResizeRenderedAsync(cols, rows) ?? Task.FromResult(false),
            ExportLauncherUrlTyping = SendLauncherUrlTypingAsync,
            ExportPromptLine = line =>
                _renderer is UI.TerminalPageRenderer tpr ? tpr.SetPromptLineAsync(line) : Task.CompletedTask,
            CreateCollectionService = CreateCollectionService,
            GetReaderViewportHeight = GetReaderViewportHeight,
            GetHierarchicalViewportHeight = GetHierarchicalViewportHeight,
            AdjustScrollForSelection = AdjustScrollForSelection,
            ScrollToSearchMatch = ScrollToSearchMatch,
        };
    }

    public Task<Page> LoadPageAsync(string url, CancellationToken cancellationToken = default)
        => LoadPageAsync(url, forReading: false, cancellationToken);

    /// <summary>Loads a page; <paramref name="forReading"/> when it is to be read aloud (always fresh, its laid-out body).</summary>
    /// <param name="url">The page's address.</param>
    /// <param name="forReading">The page is to be read aloud.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The page.</returns>
    public async Task<Page> LoadPageAsync(string url, bool forReading, CancellationToken cancellationToken)
    {
        var loadTimer = System.Diagnostics.Stopwatch.StartNew();
        var lastStageMs = 0L;
        void ReportStage(string stage)
        {
            var nowMs = loadTimer.ElapsedMilliseconds;
            if (ProfileLoadStages)
            {
                // Delta = time spent in the PREVIOUS stage; total = wall-clock so far.
                _logger.LogInformation(
                    "[load-profile] {Stage,-24} +{DeltaMs,5}ms  (t={TotalMs}ms)  {Url}",
                    stage,
                    nowMs - lastStageMs,
                    nowMs,
                    url);
            }

            lastStageMs = nowMs;
            _loadingStatus = new LoadingStatus
            {
                Stage = stage,
                ElapsedMs = nowMs,
                Url = url,
            };
        }

        var result = await _pipeline.LoadAsync(url, ReportStage, forReading, cancellationToken).ConfigureAwait(false);
        if (ProfileLoadStages)
        {
            _logger.LogInformation(
                "[load-profile] {Stage,-24} +{DeltaMs,5}ms  (t={TotalMs}ms)  via={Method}  {Url}",
                "DONE",
                loadTimer.ElapsedMilliseconds - lastStageMs,
                loadTimer.ElapsedMilliseconds,
                result.FetchMethod,
                url);
        }

        _lastLoadFetchMethod = result.FetchMethod;

        // Store background quality retry task if the pipeline scheduled one
        if (result.QualityRetryTask != null)
        {
            _qualityRetryTask = result.QualityRetryTask;
            _qualityRetryUrl = url;
        }

        // Clear loading status now that page is ready
        _loadingStatus = null;

        return result.Page;
    }

    public Task<NavigationTree> BuildNavigationTreeAsync(Page page, CancellationToken cancellationToken = default)
    {
        if (page.LinkTree != null)
        {
            return Task.FromResult(page.LinkTree);
        }

        return _treeBuilder.BuildTreeAsync(new List<LinkInfo>(), cancellationToken);
    }

    public Task<ReadableContent?> ExtractReadableContentAsync(Page page, CancellationToken cancellationToken = default)
    {
        if (page.ReadableContent != null)
        {
            return Task.FromResult<ReadableContent?>(page.ReadableContent);
        }

        return _contentExtractor.ExtractAsync(page.RawHtml, page.Url, cancellationToken);
    }

    public Task RenderAsync(Page page, ViewMode mode, RenderOptions options, CancellationToken cancellationToken = default)
    {
        var context = _navigationService.CurrentContext;

        // workspace-1f5a: compose the entire frame into a single buffer and
        // emit it via one Console.Out.Write so OS pipe-buffer flushes can't
        // split an SGR escape sequence mid-write (which was dropping the
        // cursor highlight on the user's terminal under rapid keystrokes).
        _renderer.BeginFrame();
        try
        {
            switch (mode)
            {
                case ViewMode.Hierarchical:
                    _renderer.RenderHierarchical(page, context, options);
                    break;

                case ViewMode.Readable:
                    // workspace-7htl: attribute slow readable renders (cache rebuild vs
                    // compose) — logged below only when the frame took ≥100ms.
                    var readableSw = System.Diagnostics.Stopwatch.StartNew();
                    _lineCacheManager.EnsureLineCache(options);
                    var ensureMs = readableSw.ElapsedMilliseconds;
                    if (_renderer is UI.TerminalPageRenderer tpr)
                    {
                        tpr.SetParagraphSpans(_lineCacheManager.ParagraphSpans);
                    }

                    _renderer.RenderReadable(page, context, options, _lineCacheManager.CachedLines?.ToList());
                    if (readableSw.ElapsedMilliseconds >= 100)
                    {
                        _logger.LogInformation(
                            "[render-timing] slow readable frame: ensureCache={EnsureMs}ms compose={ComposeMs}ms width={Width}",
                            ensureMs,
                            readableSw.ElapsedMilliseconds - ensureMs,
                            options.MaxContentWidth);
                    }

                    break;

                case ViewMode.CollectionList:
                    _renderer.RenderCollectionList(
                        _commandContext.Collections?.ToList() ?? new List<Collection>(),
                        _navigationService.CollectionSelectedIndex,
                        _commandContext.DefaultCollectionId,
                        _navigationService.CollectionListScrollOffset,
                        options);
                    break;

                case ViewMode.CollectionItems:
                    var activeCollection = _navigationService.ActiveCollection;
                    if (activeCollection != null)
                    {
                        _renderer.RenderCollectionItems(
                            activeCollection,
                            _navigationService.CollectionItemSelectedIndex,
                            _navigationService.CollectionItemScrollOffset,
                            options);
                    }

                    break;

                case ViewMode.Launcher:
                    _renderer.RenderLauncher(
                        _commandContext.Bookmarks?.ToList() ?? new List<Domain.Entities.Bookmarks.Bookmark>(),
                        _navigationService.LauncherSelectedIndex,
                        _navigationService.LauncherScrollOffset,
                        options);
                    break;
            }
        }
        finally
        {
            _renderer.EndFrame();
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Main browser loop. Handles user input and navigation.
    /// Uses alternate screen buffer for clean TUI experience.
    /// </summary>
    /// <summary>
    /// workspace-wyvga.2: on every colour-mode change, drop the line cache (baked colours),
    /// tell the shell, and repaint. The event fires on the caller's thread (the command loop),
    /// so the repaint is run inline rather than racing it from another thread. Also announces
    /// the current mode once at startup.
    /// </summary>
    public void SubscribeUiMode(CancellationToken cancellationToken)
    {
        IUiModeService? modeService;
        try
        {
            using var scope = _scopeFactory.CreateScope();
            modeService = scope.ServiceProvider.GetService<IUiModeService>();
        }
        catch (InvalidOperationException)
        {
            return;
        }

        if (modeService is null)
        {
            return;
        }

        void Announce()
        {
            var routine = modeService.Current == UiMode.Routine;
            var variant = _themeProvider.BaseTheme == Domain.Enums.Browser.ThemeName.Amber ? "cyan" : "amber";
            _ = _shellChannel?.SendUiModeAsync(routine ? "routine" : "normal", variant);
            _ = _shellChannel?.SendThemeAsync(Themes.PanePalette.For(_themeProvider.CurrentTheme));
        }

        modeService.Changed += () =>
        {
            try
            {
                _lineCacheManager.InvalidateLineCache();
                Announce();
                RenderCurrentPageAsync(GetCurrentRenderOptions(), cancellationToken).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "uiMode repaint failed");
            }
        };

        Announce();
    }

    public async Task RunAsync(string? initialUrl = null, CancellationToken cancellationToken = default)
    {
        // Handle SIGINT gracefully: dispose browser session and restore console before exit
        Console.CancelKeyPress += (_, e) =>
        {
            try
            {
                _browserSession.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error disposing browser session during SIGINT");
            }

            Console.Write("\x1b[?2004l\x1b[?1006l\x1b[?1000l\x1b[?1049l");
            Console.CursorVisible = true;
            e.Cancel = false;
        };

        try
        {
            // Enter alternate screen buffer, enable mouse tracking, hide cursor,
            // and turn on bracketed-paste mode (\x1b[?2004h) so multi-line pastes
            // arrive wrapped in \x1b[200~ ... \x1b[201~ markers our input handler
            // can recognize and stream as a single chunk.
            Console.Write("\x1b[?1049h\x1b[?1000h\x1b[?1006h\x1b[?2004h");
            Console.CursorVisible = false;

            SubscribeUiMode(cancellationToken);

            // workspace-20vcl.5: pages the phone handed over while the app was closed.
            StartPhoneCollection();

            // workspace-ja1oc: the mail account Wire Copy reads by itself while it is open.
            StartMail();

            // Start resize detection and pre-loading in the background
            _ = _resizeDetector.StartAsync(cancellationToken)
                .ContinueWith(
                    t => _logger.LogError(t.Exception, "Background service faulted: ResizeDetector"),
                    TaskContinuationOptions.OnlyOnFaulted);
            _ = _preloadService.StartAsync(cancellationToken)
                .ContinueWith(
                    t => _logger.LogError(t.Exception, "Background service faulted: PreloadService"),
                    TaskContinuationOptions.OnlyOnFaulted);

            // workspace-yiary: get the CDP attach off the first navigation's critical path.
            // It costs ~570ms here (1.15s cold on the user's Mac) and used to be awaited ON
            // this input loop the first time anything was opened. Pane-neutral: the
            // sidecar's reveal moved to GetOrCreatePageAsync and is suppressed while the
            // prewarm holds the flag, so nothing appears until a real navigation. No-op
            // outside the shell, where "get a page" would launch a browser and open a
            // window — that IS the warmup Program.cs bans.
            if (_browserSession is IBrowserSession prewarmSession)
            {
                _ = prewarmSession.PrewarmAsync(cancellationToken)
                    .ContinueWith(
                        t => _logger.LogDebug(t.Exception, "Browser prewarm faulted (non-fatal)"),
                        TaskContinuationOptions.OnlyOnFaulted);
            }

            var options = GetCurrentRenderOptions();

            if (!string.IsNullOrWhiteSpace(initialUrl))
            {
                // Explicit URL provided → load directly (existing behavior)
                await NavigateToAsync(initialUrl, options, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // No URL → show launcher home screen. First-run users land here
                // too: reading flows work without API keys, and the launcher's
                // header card surfaces a non-focusable "press c" Setup hint
                // (workspace-ayt8 + workspace-jby8). Default focus stays on the
                // URL bar so Enter submits a URL and c opens Setup.
                await EnterLauncherAsync(options, cancellationToken).ConfigureAwait(false);
            }

            // Non-interactive mode: page rendered, exit cleanly (no TTY)
            if (!_inputHandler.IsInteractive)
            {
                _logger.LogInformation("Non-interactive mode: page rendered, exiting");
                return;
            }

            // Main input loop — races user input against a periodic progress check
            // so the status bar can update live during background preloading.
            // When speed reading is active, a per-line delay races as a fourth task.
            Task<NavigationCommand>? pendingInput = null;
            Task? speedReadDelay = null;
            var loopSw = Stopwatch.StartNew();
            while (!cancellationToken.IsCancellationRequested)
            {
                // workspace-7htl diagnosis: any branch that holds the loop ≥50ms delays
                // queued command dispatch (resize included) by that long.
                loopSw.Restart();

                // Re-read terminal dimensions on every iteration to handle resize
                options = GetCurrentRenderOptions();

                // workspace-76pwr: the voice reading aloud belongs to the article it started
                // on; and when it has moved to another paragraph, the marker goes with it.
                AskForVoicesAhead();
                if (StopReadAloudIfElsewhere())
                {
                    await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
                }
                else if (_readAloud is { } speaking && speaking.Version != _readAloudSeen)
                {
                    _readAloudSeen = speaking.Version;
                    await FollowReadAloudAsync(options, cancellationToken).ConfigureAwait(false);
                }

                // workspace-80vp3: a document dropped on the app (window, icon, ./run <file>)
                // opens here, where no modal screen owns the terminal.
                if (await OpenWaitingDocumentsAsync(options, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                // A web address dropped on the app: its page is loaded and read aloud.
                if (ReadWaitingPage(options, cancellationToken))
                {
                    continue;
                }

                // Start waiting for input if not already waiting
                WatchRoutineRuns();
                WatchAudioSends();
                pendingInput ??= RoutineEditorHandler.TakeParked(_commandContext) ?? _inputHandler.WaitForInputAsync(cancellationToken);

                // Build the race: input, timer, and optionally background load + speed read + quality retry
                var raceTasks = new List<Task> { pendingInput, Task.Delay(500, cancellationToken), _documentSignal.Task };
                if (_backgroundPageLoad != null)
                {
                    raceTasks.Add(_backgroundPageLoad);
                }

                if (_qualityRetryTask != null)
                {
                    raceTasks.Add(_qualityRetryTask);
                }

                // workspace-iv9g: race the human-action watcher (captcha auto-
                // resume) so the main loop wakes immediately when the user
                // solves the gate in their browser window.
                if (_humanActionWatcher != null)
                {
                    raceTasks.Add(_humanActionWatcher);
                }

                // workspace-76pwr: wake when the voice moves on, so the marker follows at once.
                var readAloudMoved = _readAloud?.Moved;
                if (readAloudMoved != null)
                {
                    raceTasks.Add(readAloudMoved);
                }

                // Persist speed reading timer across iterations (like pendingInput)
                // so it isn't reset by the 500ms status timer firing first.
                if (_navigationService.IsSpeedReadActive
                    && _navigationService.CurrentContext.ViewMode == ViewMode.Readable)
                {
                    speedReadDelay ??= Task.Delay(
                        ComputeLineDelayMs(
                            _navigationService.ReaderCursorLine,
                            _navigationService.SpeedReadWpm),
                        cancellationToken);

                    raceTasks.Add(speedReadDelay);
                }
                else
                {
                    speedReadDelay = null;

                    // Reset measured render overhead so the next speed-read session
                    // starts from the default estimate rather than a stale value.
                    _lastLineRenderMs = DefaultRenderOverheadMs;

                    // workspace-opnh: drop a stale activation timer if speed-read stopped
                    // before the first advance fired.
                    _speedReadActivationSw = null;
                }

                var preInputMs = loopSw.ElapsedMilliseconds;
                if (preInputMs >= 50)
                {
                    _logger.LogInformation("[loop-timing] pre-input work took {Ms}ms", preInputMs);
                }

                var completed = await Task.WhenAny(raceTasks).ConfigureAwait(false);
                var wasInputBranch = completed == pendingInput;
                loopSw.Restart();

                if (completed == _backgroundPageLoad)
                {
                    // Background load completed — replace skeleton with real page
                    await CompleteBackgroundLoadAsync(options, cancellationToken).ConfigureAwait(false);
                }
                else if (completed == _humanActionWatcher)
                {
                    // workspace-iv9g: the watcher finished — user either solved
                    // the gate (success result) or it timed out / cancelled
                    // (null). CompleteHumanActionWatcherAsync handles both.
                    await CompleteHumanActionWatcherAsync(options, cancellationToken).ConfigureAwait(false);
                }
                else if (completed == _qualityRetryTask)
                {
                    // Quality retry completed — replace page with improved version if better
                    await CompleteQualityRetryAsync(options, cancellationToken).ConfigureAwait(false);
                }
                else if (speedReadDelay != null && completed == speedReadDelay)
                {
                    // Speed read timer fired — advance cursor one line.
                    // Measure the actual render time so the NEXT line's delay
                    // can subtract real overhead (not a fixed 100ms guess) and
                    // the effective WPM matches the configured setting.
                    speedReadDelay = null; // Allow next line's timer to be created

                    // workspace-opnh: report wall-clock from activation to the FIRST advance
                    // (non-null only when the opt-in timing diagnostic is enabled).
                    if (_speedReadActivationSw != null)
                    {
                        _logger.LogInformation(
                            "[speedread-timing] activation → first cursor advance {Ms}ms",
                            _speedReadActivationSw.ElapsedMilliseconds);
                        _speedReadActivationSw = null;
                    }

                    var renderStopwatch = Stopwatch.StartNew();
                    if (!AdvanceSpeedReadCursor(options))
                    {
                        // Reached end of article
                        _navigationService.StopSpeedRead();

                        // workspace-eh1l.3: say WHY the ▶WPM badge vanished —
                        // a silent auto-stop read as a glitch. Short TTL.
                        _navigationService.Announce(
                            "✓",
                            "Finished reading",
                            ttl: TimeSpan.FromSeconds(2.5));
                    }

                    await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
                    renderStopwatch.Stop();
                    _lastLineRenderMs = (int)renderStopwatch.ElapsedMilliseconds;
                }
                else if (completed == readAloudMoved)
                {
                    // workspace-76pwr: nothing here - the top of the loop moves the marker.
                    continue;
                }
                else if (completed == pendingInput)
                {
                    // User input received — process it
                    var command = await pendingInput.ConfigureAwait(false);
                    pendingInput = null;

                    // Animation tick: lightweight render update for animated regions only
                    if (command.Type == CommandType.AnimationTick)
                    {
                        await HandleAnimationTickAsync(options, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    // During speed reading: f/</> control speed, any other key stops and is consumed
                    if (_navigationService.IsSpeedReadActive
                        && command.Type is not CommandType.ToggleSpeedRead
                            and not CommandType.SpeedReadFaster
                            and not CommandType.SpeedReadSlower)
                    {
                        _navigationService.StopSpeedRead();
                        speedReadDelay = null;

                        // workspace-eh1l.1: the keypress is consumed to stop the
                        // auto-advance — announce that instead of silently eating
                        // it. Deliberately NOT re-dispatched as a fresh command:
                        // Space maps to the speed-read toggle in Readable (it
                        // would restart what it just stopped) and keys like 'q'
                        // shouldn't quit from a stop-reading reflex press.
                        _navigationService.Announce(
                            "⏸",
                            "Speed reading stopped",
                            ttl: TimeSpan.FromSeconds(2));
                        await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
                        continue; // Consume the keypress
                    }

                    // workspace-76pwr: while the voice reads, a few keys steer it.
                    if (await SteerReadAloudAsync(command, options, cancellationToken).ConfigureAwait(false))
                    {
                        continue;
                    }

                    // Gate commands during background loading: only Quit, GoBack, and
                    // passive commands are allowed. All others are silently ignored.
                    if (HasActiveBackgroundLoad() && !IsCommandAllowedDuringBackgroundLoad(command.Type))
                    {
                        // Ignore the command — user will see the loading screen
                        continue;
                    }

                    // Cancel background load on GoBack (HandleGoBack will pop the skeleton)
                    if (HasActiveBackgroundLoad() && command.Type == CommandType.GoBack)
                    {
                        CancelBackgroundLoad();
                    }

                    var shouldContinue = await HandleCommandAsync(command, options, cancellationToken).ConfigureAwait(false);

                    // Reset speed read timer after any command so WPM/toggle changes take effect
                    speedReadDelay = null;

                    if (!shouldContinue)
                    {
                        CancelBackgroundLoad();
                        break;
                    }
                }
                else
                {
                    // Timer elapsed — update loading status or check preload progress
                    // workspace-20vcl.5.2: a page the phone handed over while this screen sat idle.
                    if (await ShowPhoneArrivalsAsync(options, cancellationToken).ConfigureAwait(false))
                    {
                        continue;
                    }

                    // workspace-ja1oc: mail taken, or a problem reading it, while this screen sat idle.
                    if (await ShowMailChangesAsync(cancellationToken).ConfigureAwait(false))
                    {
                        continue;
                    }

                    // workspace-ifd19: narration moves on behind the page; the view's one line about it follows.
                    if (await ShowAudioChangesAsync(cancellationToken).ConfigureAwait(false))
                    {
                        continue;
                    }

                    // workspace-5i3dy: this computer stopped, or started again, reaching websites while the start screen sat idle.
                    // workspace-5do18: and a page whose failure box is showing for that reason loads again by itself.
                    if (await ShowNetworkChangesAsync(options, cancellationToken).ConfigureAwait(false))
                    {
                        continue;
                    }

                    if (_routineRunEnded)
                    {
                        _routineRunEnded = false;
                        if (_navigationService.CurrentContext.ViewMode == ViewMode.Launcher)
                        {
                            await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
                            continue;
                        }
                    }

                    if (HasActiveBackgroundLoad() && _loadingStatus != null)
                    {
                        // workspace-wef6.5: the load stage is the activity slot's
                        // top-priority producer, not a transient message.
                        // workspace-5i3dy: a load that cannot get anywhere says why while it keeps trying.
                        var stage = GetNetworkLoadStage() ?? _loadingStatus.Stage ?? "Loading...";
                        var elapsed = _loadingStatus.ElapsedMs / 1000;
                        _navigationService.SetActivity("load", $"{stage} ({elapsed}s)", priority: 0);
                        await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        _navigationService.ClearActivity("load");
                        await CheckAndRenderProgressAsync(cancellationToken).ConfigureAwait(false);
                    }
                }

                if (loopSw.ElapsedMilliseconds >= 50)
                {
                    _logger.LogInformation(
                        "[loop-timing] branch held the loop {Ms}ms (input={WasInput})",
                        loopSw.ElapsedMilliseconds,
                        wasInputBranch);
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Browser session cancelled");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in browser loop");

            try
            {
                _renderer.RenderError(ex.Message, _navigationService.CurrentPage?.Url ?? "unknown");
            }
            catch (Exception innerEx)
            {
                _logger.LogDebug(innerEx, "Failed to render error screen");
            }
        }
        finally
        {
            // Dispose browser session and background services
            try
            {
                StopReadAloud();
                UnwatchRoutineRuns();
                UnwatchAudioSends();
                UnwatchNetwork();
                UnwatchMail();
                _preloadService.Dispose();
                _idleDetector.Dispose();
                _browserSession.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error disposing services during shutdown");
            }

            // Disable bracketed-paste, mouse tracking, and exit alternate screen buffer
            Console.Write("\x1b[?2004l\x1b[?1006l\x1b[?1000l\x1b[?1049l");
            Console.CursorVisible = true;
        }
    }

    private static int GetHierarchicalViewportHeight(RenderOptions options)
    {
        var layout = UI.Renderers.LinkTreeRenderer.ComputeLayout(options.TerminalWidth, options.TerminalHeight, options.ShellPane);
        return layout.VisibleRows;
    }

    /// <summary>
    /// Calculates the available viewport height for the reader view.
    /// The headline is now embedded in the scrollable line cache,
    /// so only the header (1) and 2-line status bar (separator + content) are reserved.
    /// </summary>
    private static int GetReaderViewportHeight(RenderOptions options)
    {
        // workspace-umi7: route through the shared ReaderLayout so the speed-read
        // scroller's threshold matches what the renderer actually paints. The old
        // `terminalHeight - 3` assumed a 1-line header but the title bar writes 3.
        return UI.ReaderLayout.ComputeContentHeight(options.TerminalHeight);
    }

    /// <summary>
    /// Creates a scoped ICollectionService instance for database operations.
    /// ICollectionService is registered as Scoped (depends on DbContext) while the orchestrator is Singleton.
    /// </summary>
    private static ICollectionService CreateCollectionService(IServiceScope scope)
    {
        return scope.ServiceProvider.GetRequiredService<ICollectionService>();
    }

    /// <summary>
    /// Calculates how many grid rows actually fit on screen from a given scroll offset,
    /// accounting for scroll indicators and variable-height group headers.
    /// Mirrors the rendering loop in LinkTreeRenderer.RenderLinkTree.
    /// </summary>
    private static int GetActualVisibleRowCount(
        IReadOnlyList<UI.Renderers.GridRow> gridRows,
        int startRow,
        UI.Renderers.LinkTreeLayout layout)
    {
        // maxLines matches what TerminalPageRenderer passes: termHeight - headerLines - statusBarLines
        var maxLines = layout.VisibleRows * layout.CellHeight;
        var linesUsed = 0;
        var rowsVisible = 0;

        // The "more above" mark, once scrolled down
        if (startRow > 0)
        {
            linesUsed += layout.TopMarkLines;
        }

        for (var row = startRow; row < gridRows.Count; row++)
        {
            var gr = gridRows[row];
            var groupCardHeight = layout.CellHeight >= 5 ? 3 : layout.CellHeight;
            var linesNeeded = gr.IsGroupHeader
                ? UI.Renderers.LinkTreeRenderer.GetLinesForGroupHeader(gr.Left, groupCardHeight)
                : layout.CellHeight;

            // Reserve 1 line for scroll-down indicator if more rows follow
            var hasMoreAfter = row + 1 < gridRows.Count;
            var available = hasMoreAfter ? maxLines - 1 : maxLines;

            if (linesUsed + linesNeeded > available)
            {
                break;
            }

            linesUsed += linesNeeded;
            rowsVisible++;
        }

        return Math.Max(1, rowsVisible);
    }

    private async Task NavigateToAsync(string url, RenderOptions options, CancellationToken cancellationToken)
    {
        // workspace-80vp3: a document lives on the shelf, in memory — never fetched, never cached.
        if (await TryShowDocumentUrlAsync(url, options, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        // The person went somewhere else: a page that was waiting to be read aloud no longer is.
        _readWhenLoaded = null;

        // Cancel any existing background load and quality retry
        CancelBackgroundLoad();
        _qualityRetryTask = null;
        _qualityRetryUrl = null;

        _preloadService.Pause();

        try
        {
            // Fast path: build cache hit (Phase 1) or page cache hit — load synchronously
            _logger.LogInformation("NavigateToAsync: checking build cache for {Url}", url);
            var buildCache = _pageCache.TryGetBuildCache(url);
            if (buildCache != null)
            {
                // Quality gate: reject build caches with stale classification logic
                if (buildCache.ClassificationVersion != PageClassifier.ClassificationVersion)
                {
                    _logger.LogInformation(
                        "NavigateToAsync: rejecting stale build cache (classification v{Old} != v{New}): {Url}",
                        buildCache.ClassificationVersion,
                        PageClassifier.ClassificationVersion,
                        url);
                    _pageCache.Remove(url);
                }

                // workspace-romy.9: stale extraction logic — see PageLoadPipeline.
                else if (buildCache.ExtractionVersion != LinkExtractor.ExtractionVersion)
                {
                    _logger.LogInformation(
                        "NavigateToAsync: rejecting stale build cache (extraction v{Old} != v{New}): {Url}",
                        buildCache.ExtractionVersion,
                        LinkExtractor.ExtractionVersion,
                        url);
                    _pageCache.Remove(url);
                }
                else if (buildCache.Classification == PageClassification.LinkList
                    && !PageClassifier.IsSectionUrlPattern(url))
                {
                    _logger.LogInformation(
                        "NavigateToAsync: rejecting stale build cache (LinkList for non-section URL): {Url}", url);
                    _pageCache.Remove(url);
                }
                else
                {
                    _logger.LogInformation("NavigateToAsync: build cache HIT for {Url}, skipping extraction", url);
                    _lastLoadFetchMethod = FetchMethod.Cached;

                    // Refresh TTL so link-list pages stay cached across revisits
                    if (buildCache.Classification == PageClassification.LinkList)
                    {
                        _pageCache.ApplyLinkListTtl(url);
                    }

                    var page = await _pipeline.RebuildFromBuildCacheAsync(buildCache, url).ConfigureAwait(false);
                    await CompleteNavigation(page, url, options).ConfigureAwait(false);
                    return;
                }
            }

            var htmlCached = _pageCache.Contains(url);
            _logger.LogInformation("NavigateToAsync: build cache MISS, HTML cache {Result} for {Url}", htmlCached ? "HIT" : "MISS", url);
            if (htmlCached)
            {
                // HTML cached — extraction is fast (especially for LinkList with content skip).
                // Load synchronously to avoid skeleton flash.
                var page = await LoadPageAsync(url, cancellationToken).ConfigureAwait(false);
                await CompleteNavigation(page, url, options).ConfigureAwait(false);
                return;
            }

            // Full cache miss — show skeleton page, load in background
            _logger.LogInformation("NavigateToAsync: full cache miss, showing skeleton for {Url}", url);
            ShowSkeletonPage(url);
            StartBackgroundLoad(url, options, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error navigating to {Url}", url);
            _renderer.RenderError(await ExplainLoadFailureAsync(ex.Message, url, cancellationToken).ConfigureAwait(false), url);
            _preloadService.Resume();
        }
    }

    /// <summary>
    /// Completes a synchronous navigation: updates navigation state, renders, and resumes preloading.
    /// </summary>
    private async Task CompleteNavigation(Page page, string url, RenderOptions options)
    {
        try
        {
            _navigationService.NavigateTo(page);

            // Auto-switch to reader view for article pages with readable content
            if (page.Classification == PageClassification.Article && page.HasReadableContent())
            {
                _navigationService.SetViewMode(ViewMode.Readable);
            }

            var isFromCache = _lastLoadFetchMethod == FetchMethod.Cached;
            var cachedAt = isFromCache ? _pageCache.GetCachedAt(url) : null;
            _navigationService.SetCacheInfo(isFromCache, cachedAt);
            _lineCacheManager.InvalidateLineCache();

            _preloadService.NotifyPageLoaded(page);
            NotifyPreloadSelectionChanged();

            await RenderCurrentPageAsync(options, CancellationToken.None).ConfigureAwait(false);

            PlayDecryptRevealAnimation(page);

            // workspace-exbz: engage the sidecar BEFORE the warmup below — the summon
            // launches the (always headful) browser, which turns the warmup into a
            // cheap page reuse instead of a fresh launch.
            await EnsureSidecarEngagedAsync(CancellationToken.None).ConfigureAwait(false);

            // workspace-g801: if the sidecar didn't auto-dock, teach the dock key once.
            await MaybeTeachSidecarDockAsync(CancellationToken.None).ConfigureAwait(false);

            // Eagerly warm up the browser for paywalled or JS-heavy domains
            var warmupBrowserAvailable = (_browserSession as IBrowserSession)?.IsBrowserAvailable ?? false;
            var needsBrowserWarmup = _browserConfig.IsPaywalledDomain(url) || _preloadService.IsDomainNeedsJs(url);
            if (warmupBrowserAvailable && needsBrowserWarmup && _lastLoadFetchMethod != FetchMethod.Browser)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        _logger.LogInformation(
                            "JS-heavy/paywalled domain detected, warming up browser session: {Url}", url);
                        await _browserSession.WarmUpAsync().ConfigureAwait(false);
                    }
                    catch (Exception warmupEx)
                    {
                        _logger.LogWarning(warmupEx, "Browser warmup failed for paywalled domain");
                    }
                });
            }
        }
        finally
        {
            _preloadService.Resume();
        }
    }

    /// <summary>
    /// Shows a minimal skeleton page so the user sees something immediately during background load.
    /// </summary>
    private void ShowSkeletonPage(string url)
    {
        try
        {
            var host = new Uri(url).Host;
            var metadata = new PageMetadata { Title = host };
            var skeletonPage = Page.Create(url, "<html></html>", metadata);

            // workspace-2ojw1: mark it so NavigationService never keeps this
            // placeholder on the back/forward stacks (Esc mid-load used to
            // leave an empty "Loading..." page on the forward stack).
            skeletonPage.MarkAsSkeleton();

            // Set as LinkList with empty tree so the hierarchical view renders
            // the page frame (header, status bar) with a loading status instead
            // of a blank "Loading..." screen. User sees the page structure immediately.
            skeletonPage.SetClassification(PageClassification.LinkList);
            var emptyTree = NavigationTree.BuildFromRoot(LinkNode.CreateRoot());
            skeletonPage.SetLinkTree(emptyTree);

            _navigationService.NavigateTo(skeletonPage);
            _navigationService.SetViewMode(ViewMode.Hierarchical);
            _navigationService.SetCacheInfo(false, null);
            _navigationService.SetStatusMessage("Loading...");
            _lineCacheManager.InvalidateLineCache();

            _renderer.RenderHierarchical(
                skeletonPage,
                _navigationService.CurrentContext,
                GetCurrentRenderOptions());
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to show skeleton page for {Url}", url);
        }
    }

    /// <summary>
    /// Plays the decrypt-reveal animation on the page title after a new page is rendered.
    /// The title resolves from noise through random letters to the correct text.
    /// Skipped when animations are disabled or the page has no title.
    /// </summary>
    private void PlayDecryptRevealAnimation(Page page)
    {
        if (_browserConfig.DisableAnimations)
        {
            return;
        }

        // workspace-a4wh — mirror RenderHeader's title source/precedence (LinkTreeRenderer: metadata.Title first)
        // so the animated title is byte-identical in length to the header's, making the in-place overdraw exact.
        var title = page.Metadata?.Title ?? page.ReadableContent?.Title;
        if (string.IsNullOrEmpty(title))
        {
            return;
        }

        try
        {
            var terminalWidth = Console.WindowWidth;
            var maxTitleWidth = Math.Max(1, (terminalWidth - 2) / 2);
            var displayTitle = UI.Renderers.RenderHelpers.TruncateText(title, maxTitleWidth);

            var palette = BuiltInThemes.Get(_themeProvider.CurrentTheme);

            // workspace-a4wh — RenderHeader (LinkTreeRenderer) draws the title at COLUMN 4, after the box prefix
            // " ╭─ " (col0=space, col1=╭, col2=─, col3=space, col4=title). Drawing the animation at col:1 was a
            // 3-column left shift that (a) overwrote the box's ╭─ left border for the 400ms animation and (b) left
            // the header's last 3 chars as a duplicated tail (e.g. "Cloudflare - Wikipedia" → "…Wikipediadia").
            // RenderHeader already cleared the line to EOL just before this, so an exact-length col:4 overdraw
            // needs no extra clear and never touches the right border.
            // workspace-ytdm3: this plays ON the input loop, so its 350ms of Thread.Sleep
            // is 350ms of dead keys on EVERY navigation. Play() takes a shouldAbort
            // predicate and jumps straight to the finished title when it fires.
            //
            // The predicate is IInputHandler.HasPendingKey, NOT Console.KeyAvailable. An
            // earlier attempt used the latter and had to be backed out: Console's Unix
            // implementation is not thread-safe and this loop runs concurrently with the
            // input handler's own Console.ReadKey on another thread, so probing it STOLE
            // keystrokes — gate-columns fell from 55/55 to 46/55, arrow keys no longer
            // moving the selection. HasPendingKey is the safe signal that attempt asked
            // for: the count of the handler's own key queue, owned and published by the
            // thread that already reads the keys, touching Console not at all.
            DecryptRevealAnimation.Play(
                displayTitle,
                row: 0,
                col: 4,
                palette,
                shouldAbort: () => _inputHandler.IsInteractive && _inputHandler.HasPendingKey);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Decrypt reveal animation failed");
        }
    }

    private async Task<bool> HandleCommandAsync(NavigationCommand command, RenderOptions options, CancellationToken cancellationToken)
    {
        _idleDetector.RecordActivity();

        // Auto-commit expired undo states
        await UndoCommandHandler.CommitIfExpired(_commandContext, cancellationToken).ConfigureAwait(false);

        // For any command other than Undo, passive commands, or DeleteItem
        // (which handles its own undo commit), commit pending undo immediately
        if (command.Type is not CommandType.Undo
            and not CommandType.NoOp
            and not CommandType.TerminalResized
            and not CommandType.DeleteItem
            && _commandContext.PendingUndo != null)
        {
            await UndoCommandHandler.ClearOnAction(_commandContext, cancellationToken).ConfigureAwait(false);
        }

        // workspace-80vp3: g d lists the documents open this session, from any screen.
        if (command.Type == CommandType.OpenDocuments)
        {
            await OpenDocumentsScreenAsync(options, cancellationToken).ConfigureAwait(false);
            return true;
        }

        // workspace-80vp3: with a private document on screen only reading and leaving are
        // allowed; anything that would store or send it answers with one line instead.
        if (await TryHandleDocumentCommandAsync(command, options, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        // workspace-ja1oc: with a kept mail on screen, Back is back to the Mail page, and what
        // would need a web address (reload, the live page, a bookmark) answers with one line.
        if (await TryHandleMailCommandAsync(command, options, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        // workspace-20vcl: g p opens the till a phone is pointed at, from any screen. After
        // the document check on purpose: with a private document up it is refused like the rest.
        if (command.Type == CommandType.OpenPhoneTill)
        {
            await OpenPhoneTillAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }

        // workspace-ja1oc: g m opens the mail Wire Copy has taken, from any screen.
        if (command.Type == CommandType.OpenMail)
        {
            await OpenMailAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }

        try
        {
            // Handle launcher-specific commands first
            if (_navigationService.InLauncherMode)
            {
                return await LauncherCommandHandler.Handle(_commandContext, command, options, cancellationToken).ConfigureAwait(false);
            }

            // Layout preview mode: intercept keys for carousel control
            if (_navigationService.IsInPreviewMode)
            {
                switch (command.Type)
                {
                    case CommandType.ExpandNode or CommandType.MoveRight:
                        await LayoutCommandHandler.HandleCycleRight(_commandContext, options, cancellationToken).ConfigureAwait(false);
                        return true;
                    case CommandType.CollapseNode or CommandType.MoveLeft:
                        await LayoutCommandHandler.HandleCycleLeft(_commandContext, options, cancellationToken).ConfigureAwait(false);
                        return true;
                    case CommandType.ActivateLink:
                        await StrategyChooserHandler.HandleApplyAsync(_commandContext, options, cancellationToken).ConfigureAwait(false);
                        return true;
                    case CommandType.GoBack:
                        await LayoutCommandHandler.HandleCancel(_commandContext, options, cancellationToken).ConfigureAwait(false);
                        return true;
                    case CommandType.InteractiveRefresh:
                        // workspace-5oe9.10: Shift+I on an AI Curated preview row
                        // launches the question-driven setup wizard.
                        await StrategyChooserHandler.HandleGuidanceRequestAsync(_commandContext, options, cancellationToken).ConfigureAwait(false);
                        return true;
                    case CommandType.Quit:
                        return false;
                    case CommandType.TerminalResized:
                        break; // Fall through to normal handling
                    default:
                        return true; // Ignore other keys in preview mode
                }
            }

            var commandType = command.Type;

            switch (commandType)
            {
                case CommandType.Quit:
                    return false;

                case CommandType.MoveDown:
                    await NavigationCommandHandler.HandleMoveDown(_commandContext, command, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.MoveUp:
                    await NavigationCommandHandler.HandleMoveUp(_commandContext, command, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.ExpandNode:
                    await NavigationCommandHandler.HandleExpandNode(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.CollapseNode:
                    await NavigationCommandHandler.HandleCollapseNode(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.ToggleNode:
                    await NavigationCommandHandler.HandleToggleNode(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.ToggleSelection:
                    // Spacebar: toggle speed read in Readable view, toggle selection in Hierarchical
                    if (_navigationService.CurrentContext.ViewMode == ViewMode.Readable)
                    {
                        await ToggleSpeedReadAndRenderAsync(options, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await NavigationCommandHandler.HandleToggleSelection(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    }

                    break;
                case CommandType.ActivateLink:
                    await NavigationCommandHandler.HandleActivateLink(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.GoBack:
                    // workspace-c8v3: when the prefetch detail overlay is up,
                    // Esc/Backspace dismisses the overlay instead of falling
                    // back to history navigation. The overlay is the closest
                    // modal-ish thing so it should consume the gesture first.
                    if (_commandContext.IsPreloadDetailVisible)
                    {
                        _commandContext.IsPreloadDetailVisible = false;
                        var refreshed = GetCurrentRenderOptions();
                        await RenderCurrentPageAsync(refreshed, cancellationToken).ConfigureAwait(false);
                        break;
                    }

                    await NavigationCommandHandler.HandleGoBack(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.TogglePreloadDetail:
                    _commandContext.IsPreloadDetailVisible = !_commandContext.IsPreloadDetailVisible;
                    var togglesOptions = GetCurrentRenderOptions();
                    await RenderCurrentPageAsync(togglesOptions, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.GoForward:
                    await NavigationCommandHandler.HandleGoForward(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.PageDown:
                    await NavigationCommandHandler.HandlePageDown(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.PageUp:
                    await NavigationCommandHandler.HandlePageUp(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.ParagraphDown:
                    await NavigationCommandHandler.HandleParagraphDown(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.ParagraphUp:
                    await NavigationCommandHandler.HandleParagraphUp(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.GoToTop:
                    await NavigationCommandHandler.HandleGoToTop(_commandContext, command, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.GoToBottom:
                    await NavigationCommandHandler.HandleGoToBottom(_commandContext, command, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.Refresh:
                    await NavigationCommandHandler.HandleRefresh(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.ForceRefresh:
                    await NavigationCommandHandler.HandleForceRefresh(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.InteractiveRefresh:
                    await NavigationCommandHandler.HandleInteractiveRefresh(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.Navigate:
                    await NavigationCommandHandler.HandleNavigate(_commandContext, command, options, cancellationToken).ConfigureAwait(false);
                    break;

                case CommandType.SwitchView:
                    await ViewCommandHandler.HandleSwitchView(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.SwitchToHierarchical:
                    await ViewCommandHandler.HandleSwitchToHierarchical(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.SwitchToReadable:
                    await ViewCommandHandler.HandleSwitchToReadable(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.ShowHelp:
                    await ViewCommandHandler.HandleShowHelp(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.IncreaseWidth:
                    await ViewCommandHandler.HandleIncreaseWidth(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.DecreaseWidth:
                    await ViewCommandHandler.HandleDecreaseWidth(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.ResetWidth:
                    await ViewCommandHandler.HandleResetWidth(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.OpenLauncher:
                    await ViewCommandHandler.HandleOpenLauncher(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.CycleTheme:
                    await ViewCommandHandler.HandleCycleTheme(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.TerminalResized:
                    await ViewCommandHandler.HandleTerminalResized(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;

                case CommandType.OpenCommandLine:
                    if (!await SearchCommandHandler.HandleOpenCommandLine(_commandContext, options, cancellationToken).ConfigureAwait(false))
                    {
                        return false;
                    }

                    break;
                case CommandType.Search:
                    await SearchCommandHandler.HandleSearch(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.SearchNext:
                    await SearchCommandHandler.HandleSearchNext(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.SearchPrevious:
                    await SearchCommandHandler.HandleSearchPrevious(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;

                case CommandType.AddToSchedule:
                    await ScheduleCommandHandler.HandleAddToScheduleAsync(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;

                case CommandType.SaveToCollection:
                    await CollectionCommandHandler.HandleSaveToCollection(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.SaveToSpecific:
                    await CollectionCommandHandler.HandleSaveToSpecific(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.SaveAllToReadingList:
                    await CollectionCommandHandler.HandleSaveAllToReadingList(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.OpenCollections:
                    await CollectionCommandHandler.HandleOpenCollections(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.DeleteItem:
                    await CollectionCommandHandler.HandleDeleteItem(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.ReorderUp:
                    await CollectionCommandHandler.HandleReorderUp(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.ReorderDown:
                    await CollectionCommandHandler.HandleReorderDown(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.ClearCollection:
                    await CollectionCommandHandler.HandleClearCollection(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;

                case CommandType.GeneratePodcast:
                    // workspace-ifd19: p sends to audio and leaves the user where they are.
                    await AudioCommandHandler.SendAsync(
                        _commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;

                case CommandType.RestorePodcastModal:
                    // workspace-ifd19: Shift+P opens the audio page; leaving it comes back here.
                    await AudioCommandHandler.OpenPageAsync(
                        _commandContext, options, cancellationToken).ConfigureAwait(false);
                    await RenderCurrentPageAsync(GetCurrentRenderOptions(), cancellationToken).ConfigureAwait(false);
                    break;

                case CommandType.ChooseLayout:
                    await StrategyChooserHandler.HandleOpenChooserAsync(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;

                case CommandType.DumpHtml:
                    await ViewCommandHandler.HandleDumpHtml(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;

                case CommandType.OpenInBrowser:
                    await ViewCommandHandler.HandleOpenInBrowser(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;

                case CommandType.ToggleBrowserDock:
                    await HandleToggleBrowserDockAsync(options, cancellationToken).ConfigureAwait(false);
                    break;

                case CommandType.AdoptLensPage:
                    await HandleAdoptLensPageAsync(options, cancellationToken).ConfigureAwait(false);
                    break;

                case CommandType.AddBookmark:
                    // Only handle in launcher mode (handled above), ignore in other views
                    break;

                case CommandType.Undo:
                    await UndoCommandHandler.HandleUndo(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;

                case CommandType.ToggleSpeedRead:
                    if (_navigationService.CurrentContext.ViewMode == ViewMode.Readable)
                    {
                        await ToggleSpeedReadAndRenderAsync(options, cancellationToken).ConfigureAwait(false);
                    }

                    break;
                case CommandType.SpeedReadFaster:
                    await AdjustSpeedReadAsync(25, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.SpeedReadSlower:
                    await AdjustSpeedReadAsync(-25, options, cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.ToggleReadAloud:
                    await ToggleReadAloudAsync(options, cancellationToken).ConfigureAwait(false);
                    break;

                case CommandType.RegenerateArticleLayout
                    when _navigationService.CurrentContext.ViewMode == ViewMode.CollectionItems
                         && ReadingListSetupRow.Shows(_navigationService.ActiveCollection):
                    // workspace-vkog4: in the Reading List, 'e' starts the browser-button walkthrough
                    // (the same as Enter on its set-up row and 'e' on the launcher).
                    await ExtensionSetupFlow.RunAsync(_commandContext, "Reading List", null, cancellationToken).ConfigureAwait(false);
                    await RenderCurrentPageAsync(GetCurrentRenderOptions(), cancellationToken).ConfigureAwait(false);
                    break;
                case CommandType.RegenerateArticleLayout:
                    await ArticleLayoutCommandHandler.HandleRegenerateAsync(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;

                case CommandType.TuneArticleLayout:
                    await ArticleTunerHandler.HandleTuneAsync(_commandContext, options, cancellationToken).ConfigureAwait(false);
                    break;
            }

            // Notify pre-loader of selection changes in hierarchical view
            NotifyPreloadSelectionChanged();

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Command handler failed for {CommandType}", command.Type);
            _renderer.RenderError(ex.Message, _navigationService.CurrentPage?.Url ?? "unknown");
            return true;
        }
    }

    /// <summary>
    /// Switcher: docks the headed browser to the right half of the screen (the
    /// "concert" view — terminal lens beside the live page) or minimizes it back to
    /// full-TUI. Surfaces the resulting state in the status bar; a no-op hint when
    /// no headed browser window exists yet.
    /// </summary>
    private async Task HandleToggleBrowserDockAsync(RenderOptions options, CancellationToken cancellationToken)
    {
        if (_browserSession is IBrowserSession session)
        {
            // Lens-on-demand (workspace-ziky): toggle an existing headed window, or summon
            // the live page beside the terminal when none exists yet. The summon path is
            // slow (launch + navigate), so paint an "opening…" status before awaiting it.
            var currentUrl = _navigationService.CurrentPage?.Url;
            var state = await BrowserDockCommandHandler.ResolveAsync(
                session,
                currentUrl,
                onSummoning: async () =>
                {
                    _navigationService.SetStatusMessage("Opening the live page beside the app…");
                    await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
                }).ConfigureAwait(false);
            if (state == BrowserWindowState.Minimized)
            {
                // Remove the highlight now so a later re-dock never reveals a
                // stale box glued to a long-gone selection.
                _dockSpotlight.RequestClear();
            }

            switch (state)
            {
                case BrowserWindowState.Docked:
                    _navigationService.Announce(
                        DockGlyph(),
                        "Live page docked",
                        new[] { new StatusKeyHint(KeyRegistry.KeyFor(CommandType.ToggleBrowserDock), "hide"), new StatusKeyHint(KeyRegistry.KeyFor(CommandType.AdoptLensPage), "adopt page") },
                        ttl: TimeSpan.FromSeconds(5),
                        shortText: DockGlyph());
                    break;
                case BrowserWindowState.Minimized:
                    _navigationService.Announce(
                        glyph: null,
                        "Live page hidden",
                        new[] { new StatusKeyHint(KeyRegistry.KeyFor(CommandType.ToggleBrowserDock), "show") },
                        ttl: TimeSpan.FromSeconds(4));
                    break;
                default:
                    // workspace-2hfr: a null state with a summonable URL means a summon
                    // was ATTEMPTED and failed — saying "open an article first" while the
                    // user is already on one is misleading. Reserve that copy for the
                    // genuinely-no-page case (launcher, skeleton, data:).
                    _navigationService.SetStatusMessage(
                        BrowserDockCommandHandler.IsSummonableUrl(currentUrl)
                            ? "Couldn't open the live page beside the app — press | to retry (details in logs/wirecopy-*.log)"
                            : "No live page to show beside the app yet — open an article first");
                    break;
            }
        }

        // The render below runs the spotlight hook, so docking immediately
        // syncs the live page to the current selection. Re-fetch options: the
        // dock/undock just RESIZED the terminal, so the `options` captured at
        // keypress carry the PRE-toggle width — rendering with them would paint
        // a wrong-width frame OVER the resize handler's corrected one (the
        // stale wide link grid seen wrapped in the docked pane, workspace-vingi).
        await RenderCurrentPageAsync(GetCurrentRenderOptions(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Adopts the page the user navigated the sidecar lens to (workspace-mctt):
    /// 'y' after the divergence hint opens it in the app, re-aligning the lens
    /// and the reader on the page the user chose.
    /// </summary>
    private async Task HandleAdoptLensPageAsync(RenderOptions options, CancellationToken cancellationToken)
    {
        var url = _divergedLensUrl;
        if (string.IsNullOrEmpty(url))
        {
            _navigationService.SetStatusMessage("Nothing new in the browser to open");
            await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
            return;
        }

        _divergedLensUrl = null;
        _navigationService.SetStatusMessage("Opening the page from your browser…");
        await NavigateToAsync(url, options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Side-aware status line shown whenever the sidecar docks (toggle or auto-engage).
    /// workspace-8fkv: the dock side is configurable, so the copy must reflect it.
    /// </summary>
    private string DockGlyph()
    {
        // Kept short: when docked the status bar has only the uncovered columns.
        return _browserConfig.DockSide == WireCopy.Infrastructure.Configuration.DockSide.Left
            ? "⇇"
            : "⇉";
    }

    /// <summary>
    /// Engages the sidecar after a completed navigation (workspace-exbz): when sidecar
    /// mode is on (config default; the dock key toggles it off into the immersive view)
    /// and the headed window is not docked yet, summon the live page beside the app and
    /// re-render at the docked width. Cache-served pages get this too — once docked,
    /// the dock spotlight follow-navigates the live window on every selection or page
    /// change. No-ops fast in the steady state (already docked / immersive / non-web
    /// page / non-interactive run).
    /// </summary>
    private async Task EnsureSidecarEngagedAsync(CancellationToken cancellationToken)
    {
        if (_sidecarUnavailable
            || !_inputHandler.IsInteractive
            || _browserSession is not IBrowserSession session)
        {
            return;
        }

        // The live page starts hidden, under the single-window shell too: the story list
        // gets the whole window, and the dock key (cued when a site wants a login or a
        // robot check — see BrowserOrchestrator.KeyCue.cs) brings the page out. Only the
        // Browser:Sidecar opt-in docks it without being asked.
        if (!session.WantsSidecar)
        {
            return;
        }

        if (session.IsDocked)
        {
            // Already engaged (a headed fetch launch auto-docks) — just surface the
            // sidecar hint once so the user learns the O switch exists.
            if (!_sidecarHintShown)
            {
                _sidecarHintShown = true;
                _navigationService.Announce(
                    DockGlyph(),
                    "Live page docked",
                    new[] { new StatusKeyHint(KeyRegistry.KeyFor(CommandType.ToggleBrowserDock), "hide"), new StatusKeyHint(KeyRegistry.KeyFor(CommandType.AdoptLensPage), "adopt page") },
                    ttl: TimeSpan.FromSeconds(5),
                    shortText: DockGlyph());
                await RenderCurrentPageAsync(GetCurrentRenderOptions(), cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        var url = _navigationService.CurrentPage?.Url;
        if (!BrowserDockCommandHandler.IsSummonableUrl(url))
        {
            return;
        }

        // A headed window cannot exist without a display — don't pay a doomed launch
        // attempt per navigation on headless hosts (CI, SSH, containers).
        if (OperatingSystem.IsLinux()
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
        {
            _sidecarUnavailable = true;
            _logger.LogInformation("Sidecar disabled for this session: no display (DISPLAY/WAYLAND_DISPLAY unset)");

            // workspace-2hfr: say it once in the TUI — otherwise the sidecar just
            // never appears and the user has no idea why. Re-render so the line is
            // painted now (this branch runs after the post-navigation render, and
            // it never runs again — _sidecarUnavailable short-circuits next time).
            _navigationService.SetStatusMessage(
                "Live page sidecar unavailable: no display detected (DISPLAY/WAYLAND_DISPLAY unset)");
            await RenderCurrentPageAsync(GetCurrentRenderOptions(), cancellationToken).ConfigureAwait(false);
            return;
        }

        // The first summon launches/switches a headed browser — slow — so paint an
        // "opening…" status before awaiting it (mirrors the manual dock-key path).
        _navigationService.SetStatusMessage("Opening the live page beside the app…");
        await RenderCurrentPageAsync(GetCurrentRenderOptions(), cancellationToken).ConfigureAwait(false);

        var state = await session.SummonAndDockAsync(url!).ConfigureAwait(false);
        if (state == BrowserWindowState.Docked)
        {
            _sidecarSummonFailures = 0;
            _sidecarHintShown = true;
            _navigationService.Announce(
                DockGlyph(),
                "Live page docked",
                new[] { new StatusKeyHint(KeyRegistry.KeyFor(CommandType.ToggleBrowserDock), "hide"), new StatusKeyHint(KeyRegistry.KeyFor(CommandType.AdoptLensPage), "adopt page") },
                ttl: TimeSpan.FromSeconds(5),
                shortText: DockGlyph());
        }
        else
        {
            // workspace-2hfr: the cause is in the file log (SummonAndDockAsync logs the
            // swallowed exception at Warning) — point there, and when this failure trips
            // the auto-engage breaker, SAY SO instead of silently never docking again.
            if (++_sidecarSummonFailures >= MaxSidecarSummonFailures)
            {
                _sidecarUnavailable = true;
                _logger.LogWarning(
                    "Sidecar disabled for this session after {Count} failed summons",
                    _sidecarSummonFailures);
                _navigationService.SetStatusMessage(
                    "Couldn't open the live page beside the app — auto-open paused for this session (| retries, details in logs/wirecopy-*.log)");
            }
            else
            {
                // workspace-khpe.6: a transient summon failure is recoverable — say
                // how (the | dock toggle re-summons), mirroring the breaker-trip copy
                // which already advertises '| retries'.
                _navigationService.SetStatusMessage(
                    "Couldn't open the live page beside the app — press | to retry (details in logs/wirecopy-*.log)");
            }
        }

        // Re-render so the app immediately shrinks into the uncovered columns (or
        // clears the "opening…" status on failure); the render hook then syncs the
        // spotlight, which follow-navigates and highlights the current selection.
        await RenderCurrentPageAsync(GetCurrentRenderOptions(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// workspace-g801: when the user first lands on a link list and the live-browser
    /// sidecar is available but NOT auto-engaged, flash the dock shortcut for a few
    /// seconds — once per session. EnsureSidecarEngagedAsync handles the auto-dock
    /// path (and its own hint), so this only fires when docking is the user's to do.
    /// </summary>
    private async Task MaybeTeachSidecarDockAsync(CancellationToken cancellationToken)
    {
        if (_sidecarTeachShown
            || _sidecarHintShown
            || _sidecarUnavailable
            || !_inputHandler.IsInteractive
            || _browserSession is not IBrowserSession session
            || session.IsDocked
            || _navigationService.CurrentContext.ViewMode != ViewMode.Hierarchical
            || !BrowserDockCommandHandler.IsSummonableUrl(_navigationService.CurrentPage?.Url))
        {
            return;
        }

        if (OperatingSystem.IsLinux()
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
        {
            return;
        }

        _sidecarTeachShown = true;
        _navigationService.Announce(
            DockGlyph(),
            "See the live page beside the app",
            new[] { new StatusKeyHint(KeyRegistry.KeyFor(CommandType.ToggleBrowserDock), "dock") },
            ttl: TimeSpan.FromSeconds(6));
        await RenderCurrentPageAsync(GetCurrentRenderOptions(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Toggles speed reading in Readable view and re-renders. Shared by the
    /// Spacebar (ToggleSelection in Readable) and 'f' (ToggleSpeedRead) commands,
    /// which previously inlined the identical start/stop/no-content logic.
    /// Callers gate on ViewMode == Readable.
    /// </summary>
    private async Task ToggleSpeedReadAndRenderAsync(RenderOptions options, CancellationToken cancellationToken)
    {
        var startingSpeedRead = false;
        if (_navigationService.IsSpeedReadActive)
        {
            _navigationService.StopSpeedRead();
        }
        else if (_navigationService.CurrentPage?.HasReadableContent() == true)
        {
            _navigationService.StartSpeedRead();
            startingSpeedRead = true;

            // workspace-wef6.4: announce the new state WITH its controls, then
            // collapse to the ambient ▶WPM badge once the announcement fades.
            _navigationService.Announce(
                "▶",
                $"Speed reading {_navigationService.SpeedReadWpm} WPM",
                new[]
                {
                    new StatusKeyHint(KeyRegistry.KeyFor(CommandType.SpeedReadSlower), "slower"),
                    new StatusKeyHint(KeyRegistry.KeyFor(CommandType.SpeedReadFaster), "faster"),
                    new StatusKeyHint(KeyRegistry.KeyFor(CommandType.ToggleSpeedRead), "stop"),
                },
                TimeSpan.FromSeconds(4),
                $"▶{_navigationService.SpeedReadWpm}");
        }
        else
        {
            _navigationService.SetStatusMessage("No readable content for speed reading");
        }

        // workspace-opnh: opt-in timing of the activation render, and arm the activation
        // stopwatch so the main loop can report time-to-first-cursor-advance. Off (and free)
        // unless WIRECOPY_DEBUG_SPEEDREAD_TIMING is set.
        if (startingSpeedRead && SpeedReadTimingEnabled)
        {
            var activationRenderSw = System.Diagnostics.Stopwatch.StartNew();
            await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
            activationRenderSw.Stop();
            _logger.LogInformation(
                "[speedread-timing] activation render {Ms}ms (cursorLine={Line}, contentWidth={Width}, docked={Docked})",
                activationRenderSw.ElapsedMilliseconds,
                _navigationService.ReaderCursorLine,
                options.MaxContentWidth,
                options.BrowserDocked);
            _speedReadActivationSw = System.Diagnostics.Stopwatch.StartNew();
            return;
        }

        await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Adjusts the speed-reading WPM by <paramref name="delta"/>, surfaces the new
    /// rate in the status bar, and re-renders. Shared by SpeedReadFaster/Slower.
    /// </summary>
    private async Task AdjustSpeedReadAsync(int delta, RenderOptions options, CancellationToken cancellationToken)
    {
        _navigationService.AdjustSpeedReadWpm(delta);
        _navigationService.Announce(
            "▶",
            $"{_navigationService.SpeedReadWpm} WPM",
            ttl: TimeSpan.FromSeconds(1.5),
            shortText: $"▶{_navigationService.SpeedReadWpm}");
        await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
    }

    #pragma warning disable S1172 // Parameter kept for delegate signature compatibility
    private async Task RenderCurrentPageAsync(RenderOptions options, CancellationToken cancellationToken)
    #pragma warning restore S1172
    {
        try
        {
            // Auto-dismiss non-sticky toasts that were already shown once
            _navigationService.MarkToastRendered();

            // Recompute options so view-mode-dependent values (e.g. reader width) are fresh
            options = GetCurrentRenderOptions();
            if (_activeScreenPainter is { } screenPainter)
            {
                screenPainter(options);
                return;
            }

            var viewMode = _navigationService.CurrentContext.ViewMode;

            // workspace-olkxx: an active overlay painter (wizard / chooser / schedule
            // card) draws into the terminal grid; tell the renderer so it keeps the
            // shell's HTML link-tree pane (which covers the terminal) hidden meanwhile.
            if (_renderer is UI.TerminalPageRenderer overlayAwareRenderer)
            {
                overlayAwareRenderer.OverlayActive = _activeOverlayPainter != null;
            }

            // Launcher view doesn't require a page - render directly
            if (viewMode == ViewMode.Launcher)
            {
                _renderer.RenderLauncher(
                    _commandContext.Bookmarks?.ToList() ?? new List<Domain.Entities.Bookmarks.Bookmark>(),
                    _navigationService.LauncherSelectedIndex,
                    _navigationService.LauncherScrollOffset,
                    options);
                return;
            }

            // Collection views don't require a page - render directly
            if (viewMode == ViewMode.CollectionList)
            {
                _renderer.RenderCollectionList(
                    _commandContext.Collections?.ToList() ?? new List<Collection>(),
                    _navigationService.CollectionSelectedIndex,
                    _commandContext.DefaultCollectionId,
                    _navigationService.CollectionListScrollOffset,
                    options);
                return;
            }

            if (viewMode == ViewMode.CollectionItems)
            {
                var activeCollection = _navigationService.ActiveCollection;
                if (activeCollection != null)
                {
                    _renderer.RenderCollectionItems(
                        activeCollection,
                        _navigationService.CollectionItemSelectedIndex,
                        _navigationService.CollectionItemScrollOffset,
                        options);
                }

                return;
            }

            var page = _navigationService.CurrentPage;
            if (page == null)
            {
                return;
            }

            // The page stopped at a gate and never arrived: its box is the screen, not
            // the loading skeleton underneath (which would say "Loading…" for ever).
            if (page.IsSkeleton && ActivePageGate() is { } gate)
            {
                RenderPageGate(gate, page.Url);
                return;
            }

            // The story pane's own box is brought up to date first, so the page is sent with it.
            _activePaneOverlayPainter?.Invoke(options);
            await RenderAsync(page, viewMode, options, cancellationToken).ConfigureAwait(false);

            // workspace-ujxu: long-lived chooser overlay paints over the
            // bottom rows after the underlying page is rendered. Null when
            // no chooser is active.
            try
            {
                _activeOverlayPainter?.Invoke(options);
            }
            catch (Exception overlayEx)
            {
                _logger.LogDebug(overlayEx, "Overlay painter threw; ignoring");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Render failed for current page");

            try
            {
                var url = _navigationService.CurrentPage?.Url ?? "unknown";
                _renderer.RenderError($"Render error: {ex.Message}", url);
            }
            catch (Exception renderEx)
            {
                // Renderer itself is broken — write minimal fallback directly
                _logger.LogError(renderEx, "Fallback render also failed");

                try
                {
                    Console.Clear();
                    Console.WriteLine();
                    Console.WriteLine("  Error rendering page. Press any key to continue.");
                    Console.WriteLine($"  Details: {ex.Message}");
                    Console.WriteLine();
                }
                catch
                {
                    // Terminal may be in an unusable state; swallow to avoid crash
                }
            }
        }
        finally
        {
            // Concert-view spotlight: mirror the link-tree selection onto the
            // docked live browser after every render (the render path is the
            // single choke point all selection changes flow through). Cheap
            // synchronous enqueue; DockSpotlight bails instantly when undocked.
            SyncDockSpotlight();
        }
    }

    /// <summary>
    /// Derives the current spotlight target from view state and hands it to the
    /// dock spotlight: a concrete link selected in the link tree highlights; reader view
    /// keeps the live page following the article being read (workspace-nqqs); anything
    /// else (launcher, collections, group headers) clears.
    /// </summary>
    private void SyncDockSpotlight()
    {
        var page = _navigationService.CurrentPage;
        var viewMode = _navigationService.CurrentContext.ViewMode;

        // Reader scroll-along: the source text of the paragraph the cursor is on is the
        // content anchor the docked live page scrolls to keep centered. The reader render
        // path (RenderAsync) has already ensured the line cache by the time this runs in
        // the render finally, so the lookup is a cheap read. Null off reader view or when
        // no cache — the target then carries no anchor and the live page just follows the
        // URL, exactly as before.
        string? readerAnchorText = viewMode == ViewMode.Readable
            ? _lineCacheManager.GetAnchorTextForLine(_navigationService.ReaderCursorLine)
            : null;

        var target = DockSpotlight.ResolveTarget(
            viewMode,
            page,
            page?.LinkTree,
            readerAnchorText);

        if (target is { } t)
        {
            _dockSpotlight.RequestSync(t);
        }
        else
        {
            _dockSpotlight.RequestClear();
        }
    }

    /// <summary>
    /// Scrolls to a search match at the given match index.
    /// In reader view, uses line-based index when cache is available.
    /// In link view, selects the matching link node.
    /// </summary>
    private void ScrollToSearchMatch(int matchIndex, RenderOptions options)
    {
        var searchQuery = _navigationService.CurrentContext.SearchQuery;
        if (string.IsNullOrEmpty(searchQuery))
        {
            return;
        }

        var page = _navigationService.CurrentPage;
        if (page == null)
        {
            return;
        }

        if (_navigationService.CurrentContext.ViewMode == ViewMode.Readable && page.ReadableContent != null)
        {
            _lineCacheManager.EnsureLineCache(options);
            var cachedLines = _lineCacheManager.CachedLines;

            if (cachedLines != null)
            {
                // Search in pre-wrapped lines for precise line-based scrolling
                var matches = new List<int>();
                for (var i = 0; i < cachedLines.Count; i++)
                {
                    if (cachedLines[i].Contains(searchQuery, StringComparison.OrdinalIgnoreCase))
                    {
                        matches.Add(i);
                    }
                }

                ReportSearchMatchOutcome(_navigationService, searchQuery, matches.Count);
                if (matches.Count > 0)
                {
                    var wrappedIndex = matchIndex % matches.Count;
                    if (wrappedIndex < 0)
                    {
                        wrappedIndex = matches.Count - 1;
                    }

                    _navigationService.SetSearchMatchIndex(wrappedIndex);
                    _navigationService.SetScrollOffset(matches[wrappedIndex]);
                    _navigationService.SetReaderCursorLine(matches[wrappedIndex]);
                }
            }
            else
            {
                // Fallback to paragraph-based search
                var matches = new List<int>();
                for (var i = 0; i < page.ReadableContent.Paragraphs.Count; i++)
                {
                    if (page.ReadableContent.Paragraphs[i].Contains(searchQuery, StringComparison.OrdinalIgnoreCase))
                    {
                        matches.Add(i);
                    }
                }

                ReportSearchMatchOutcome(_navigationService, searchQuery, matches.Count);
                if (matches.Count > 0)
                {
                    var wrappedIndex = matchIndex % matches.Count;
                    if (wrappedIndex < 0)
                    {
                        wrappedIndex = matches.Count - 1;
                    }

                    _navigationService.SetSearchMatchIndex(wrappedIndex);
                    _navigationService.SetScrollOffset(matches[wrappedIndex]);
                    _navigationService.SetReaderCursorLine(matches[wrappedIndex]);
                }
            }
        }
        else if (_navigationService.CurrentContext.ViewMode == ViewMode.Hierarchical && page.LinkTree != null)
        {
            // Find link nodes matching the query
            var visibleNodes = page.LinkTree.GetVisibleNodes().ToList();
            var matches = new List<int>();
            for (var i = 0; i < visibleNodes.Count; i++)
            {
                if (visibleNodes[i].Link.DisplayText.Contains(searchQuery, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(i);
                }
            }

            ReportSearchMatchOutcome(_navigationService, searchQuery, matches.Count);
            if (matches.Count > 0)
            {
                var wrappedIndex = matchIndex % matches.Count;
                if (wrappedIndex < 0)
                {
                    wrappedIndex = matches.Count - 1;
                }

                _navigationService.SetSearchMatchIndex(wrappedIndex);
                var nodeIndex = matches[wrappedIndex];
                page.LinkTree.SelectNodeById(visibleNodes[nodeIndex].Id);
                AdjustScrollForSelection(page.LinkTree, options);
            }
        }
    }

    /// <summary>
    /// workspace-6z3a.1/.2/.6: records the match count for the status bar's
    /// "/query 2/14 (n/N)" indicator and, when the search found NOTHING, says
    /// so instead of silently doing nothing. Lives at the single source every
    /// search entry point (/, n, N) flows through. The no-match message is
    /// Error severity so an active keyed teach hint can't swallow the feedback
    /// the user just asked for (workspace-9k27.11).
    /// </summary>
#pragma warning disable SA1202 // Kept beside ScrollToSearchMatch, the only caller — internal solely for unit tests
    internal static void ReportSearchMatchOutcome(NavigationService navigationService, string searchQuery, int matchCount)
#pragma warning restore SA1202
    {
        navigationService.SetSearchMatchCount(matchCount);
        if (matchCount == 0)
        {
            navigationService.SetStatusMessage($"No matches for \"{searchQuery}\"", StatusSeverity.Error);
        }
    }

    /// <summary>
    /// Adjusts scroll offset to keep the currently selected node visible on screen.
    /// </summary>
    private void AdjustScrollForSelection(NavigationTree? tree, RenderOptions options)
    {
        if (tree == null)
        {
            return;
        }

        var visibleNodes = tree.GetVisibleNodes().ToList();
        var selectedNode = tree.CurrentSelection;
        if (selectedNode == null)
        {
            return;
        }

        var selectedIndex = visibleNodes.IndexOf(selectedNode);
        if (selectedIndex < 0)
        {
            return;
        }

        var layout = UI.Renderers.LinkTreeRenderer.ComputeLayout(options.TerminalWidth, options.TerminalHeight, options.ShellPane);
        var gridRows = UI.Renderers.LinkTreeGridMapper.MapToGrid(visibleNodes, layout.Columns);
        var (gridRow, _) = UI.Renderers.LinkTreeGridMapper.NodeIndexToGridPosition(gridRows, selectedIndex);

        var currentOffset = _navigationService.CurrentContext.ScrollOffset;
        var contentHeight = GetActualVisibleRowCount(gridRows, currentOffset, layout);

        if (gridRow < currentOffset)
        {
            // Scroll up: keep 1 row of context above when possible
            _navigationService.SetScrollOffset(Math.Max(0, gridRow - 1));
        }
        else if (gridRow >= currentOffset + contentHeight)
        {
            // Scroll down: keep 1 row of margin below the selected item
            // so multi-line cards aren't clipped at the viewport edge.
            var idealOffset = gridRow - contentHeight + 2;
            var maxOffset = Math.Max(0, gridRows.Count - contentHeight);
            _navigationService.SetScrollOffset(Math.Min(idealOffset, maxOffset));
        }
    }

    /// <summary>
    /// Returns true when at least one of the four primary credentials is still
    /// unconfigured (workspace-9qzh). Drives the launcher's Setup hint
    /// visibility AND the `S`-key intercept's gating, so partial-setup users
    /// can still discover and reach Setup.
    /// </summary>
    private bool HasIncompleteSetup()
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var settingsStore = scope.ServiceProvider.GetRequiredService<Application.Interfaces.IUserSettingsStore>();
            return CommandHandlers.SettingsCommandHandler.HasIncompleteSetup(settingsStore);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Incomplete-setup detection failed; treating as fully configured");
            return false;
        }
    }

    /// <summary>
    /// Enters the launcher home screen.
    /// </summary>
    private async Task EnterLauncherAsync(RenderOptions options, CancellationToken cancellationToken)
    {
        try
        {
            _navigationService.EnterLauncher();
            await RefreshBookmarksAsync(cancellationToken).ConfigureAwait(false);
            await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to enter launcher mode");
        }
    }

    /// <summary>
    /// Refreshes the cached bookmarks from the database, reconciling against
    /// the user's bookmarks.json config file (creating it from shipped defaults
    /// or DB on first run, and additively merging new shipped defaults).
    /// </summary>
    private async Task RefreshBookmarksAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var bookmarkService = scope.ServiceProvider.GetRequiredService<IBookmarkService>();
            await bookmarkService.ReconcileAsync(cancellationToken).ConfigureAwait(false);
            var all = await bookmarkService.GetAllBookmarksAsync(cancellationToken).ConfigureAwait(false);
            _commandContext.Bookmarks = all.ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to refresh bookmarks");
            _commandContext.Bookmarks ??= new List<Domain.Entities.Bookmarks.Bookmark>();
        }
    }

    /// <summary>
    /// Refreshes the cached collections data from the service.
    /// Also updates the active collection reference if viewing collection items.
    /// </summary>
    private async Task RefreshCollectionsAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var collectionService = CreateCollectionService(scope);

            // Purge expired reading list items before loading
            await collectionService.PurgeExpiredReadingListItemsAsync(
                TimeSpan.FromHours(ReadingListExpiryHours), cancellationToken).ConfigureAwait(false);

            var allCollections = await collectionService.GetAllCollectionsAsync(cancellationToken).ConfigureAwait(false);
            _commandContext.Collections = allCollections.ToList();

            var defaultCollection = await collectionService.GetDefaultCollectionAsync(cancellationToken).ConfigureAwait(false);
            _commandContext.DefaultCollectionId = defaultCollection.Id;

            // Update active collection reference if we're viewing one
            if (_navigationService.ActiveCollection != null)
            {
                var savedItemIndex = _navigationService.CollectionItemSelectedIndex;
                var collections = _commandContext.Collections;
                var updatedActive = collections?.FirstOrDefault(c => c.Id == _navigationService.ActiveCollection.Id);
                if (updatedActive != null)
                {
                    // Use UpdateActiveCollection to preserve scroll offset and UI position
                    _navigationService.UpdateActiveCollection(updatedActive);

                    if (updatedActive.Items.Count == 0)
                    {
                        // Empty collection: CTA index (-1) is invalid, reset to 0
                        _navigationService.CollectionItemSelectedIndex = 0;
                    }
                    else
                    {
                        // Clamp saved index to valid range; preserve -1 (CTA) when items exist
                        var maxIndex = updatedActive.Items.Count - 1;
                        _navigationService.CollectionItemSelectedIndex =
                            savedItemIndex < 0 ? -1 : Math.Min(savedItemIndex, maxIndex);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to refresh collections");
        }
    }
}
