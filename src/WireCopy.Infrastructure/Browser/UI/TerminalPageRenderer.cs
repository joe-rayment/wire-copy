// Licensed under the MIT License. See LICENSE in the repository root.

using Microsoft.Extensions.Logging;
using WireCopy.Application.DTOs.Browser;
using WireCopy.Application.Interfaces.Browser;
using WireCopy.Domain.Entities.Bookmarks;
using WireCopy.Domain.Entities.Browser;
using WireCopy.Domain.Entities.Collections;
using WireCopy.Domain.Entities.Scheduling;
using WireCopy.Domain.Enums.Browser;
using WireCopy.Domain.ValueObjects.Browser;
using WireCopy.Infrastructure.Browser.Shell;
using WireCopy.Infrastructure.Browser.Themes;
using WireCopy.Infrastructure.Browser.UI.Components;
using WireCopy.Infrastructure.Browser.UI.Renderers;

namespace WireCopy.Infrastructure.Browser.UI;

/// <summary>
/// Renders pages to the terminal.
/// Thin dispatcher that delegates to view-specific sub-renderers.
/// </summary>
public class TerminalPageRenderer : IPageRenderer
{
    /// <summary>
    /// workspace-u5vu: the pointer shown when Shift+I was likely a reach for
    /// the layout setup wizard (which lives on the 'g l' chord / ':layout').
    /// </summary>
    public const string LayoutSetupPointer = "Looking for layout setup? Esc, then g l.";

    private const string Reset = "\x1b[0m";
    private const int MinBoxWidth = 30;

    // Maximum inner width (content + 2 padding spaces) of the centered status box.
    // Practical content cap = MaxBoxContentWidth - 2 = 54 chars per line. Sized to
    // accommodate longest plausible variant copy with a 22-char domain (e.g.
    // "subdomain.nytimes.com") while still fitting an 80-col terminal:
    //   boxWidth = 56 + 4 = 60, leftPad = (80 - 60) / 2 = 10. Bumped from 46 in
    //   workspace-0b9s after QA flagged TwoFactor and Login overflow at 80 cols.
    private const int MaxBoxContentWidth = 56;
    private static readonly char[] SpinnerFrames = ['\u280B', '\u2819', '\u2839', '\u2838', '\u283C', '\u2834', '\u2826', '\u2827', '\u2807', '\u280F'];

    private readonly IThemeProvider _themeProvider;
    private readonly RenderHelpers _helpers;
    private readonly LinkTreeRenderer _linkTreeRenderer;
    private readonly ArticleRenderer _articleRenderer;
    private readonly CollectionRenderer _collectionRenderer;
    private readonly LauncherRenderer _launcherRenderer;
    private readonly StatusBarRenderer _statusBarRenderer;
    private readonly PreloadDetailRenderer _preloadDetailRenderer;
    private readonly IShellChannel _shellChannel;
    private IReadOnlyList<LineCacheManager.ParagraphSpan>? _paragraphSpans;

    // workspace-0jxo: true once a launcherState with visible:true has been pushed,
    // so the NEXT non-launcher render can push visible:false exactly once (the
    // launcher-leave signal). Only meaningful under a live shell.
    private bool _launcherStateVisible;

    // workspace-vingi: true once a linkTreeState with visible:true has been pushed,
    // so leaving the link list hides the shell's HTML link-tree pane exactly once.
    private bool _linkTreeStateVisible;

    // workspace-up3zx: the ':' / '/' prompt line currently mirrored into the HTML
    // panes, plus the last state pushed for each pane so a keystroke can re-send
    // it with the new prompt text without re-running the render. _promptLock keeps
    // the (prompt, cached state, send) triple coherent between the render thread
    // and the input thread.
    private readonly object _promptLock = new();
    private PromptLineState? _promptLine;
    private LinkTreeChooser? _chooser;
    private LauncherViewState? _lastLauncherState;
    private LinkTreeViewState? _lastLinkTreeState;
    private bool _launcherHiddenForOverlay; // workspace-wyvga.8: launcher pane hidden because a terminal card is up over it
    private bool _linkTreeHiddenForOverlay; // workspace-olkxx: the pane was hidden BECAUSE an overlay card is up

    public TerminalPageRenderer(IThemeProvider themeProvider, ILogger<TerminalPageRenderer> logger)
        : this(themeProvider, logger, podcastJobManager: null, shellChannel: null)
    {
    }

    // workspace-vkhr Phase D: podcast job manager is optional so existing
    // tests that construct the renderer without DI still compile. The DI
    // registration in BrowserDependencyInjection ALWAYS provides one, so
    // the production path renders the detached-job badge correctly.
    public TerminalPageRenderer(
        IThemeProvider themeProvider,
        ILogger<TerminalPageRenderer> logger,
        IPodcastBackgroundJobManager? podcastJobManager)
        : this(themeProvider, logger, podcastJobManager, shellChannel: null)
    {
    }

    // workspace-0jxo: the shell channel is optional so terminal-only tests keep
    // compiling; DI always provides one (a NullShellChannel in plain-terminal
    // mode). When absent we substitute NullShellChannel so no null checks are
    // needed and terminal mode is byte-identical (IsConnected is always false).
    public TerminalPageRenderer(
        IThemeProvider themeProvider,
        ILogger<TerminalPageRenderer> logger,
        IPodcastBackgroundJobManager? podcastJobManager,
        IShellChannel? shellChannel)
    {
        _themeProvider = themeProvider;
        _helpers = new RenderHelpers();
        _linkTreeRenderer = new LinkTreeRenderer(_helpers, themeProvider);
        _articleRenderer = new ArticleRenderer(_helpers, themeProvider);
        _collectionRenderer = new CollectionRenderer(_helpers, themeProvider);
        _launcherRenderer = new LauncherRenderer(_helpers, themeProvider);
        _statusBarRenderer = new StatusBarRenderer(_helpers, themeProvider, podcastJobManager);
        _preloadDetailRenderer = new PreloadDetailRenderer(_helpers, themeProvider);
        _shellChannel = shellChannel ?? new NullShellChannel();
    }

    /// <summary>
    /// workspace-olkxx: true while the orchestrator has an overlay painter (a wizard,
    /// strategy-chooser or schedule card) that draws into the TERMINAL grid. Under the
    /// Electron shell the link-tree HTML pane sits over the terminal, so while this is
    /// set the pane must be hidden or the card is invisible. Set by the orchestrator
    /// before every page render.
    /// </summary>
    public bool OverlayActive { get; set; }

    /// <inheritdoc />
    public bool HtmlPaneShowing
    {
        get
        {
            lock (_promptLock)
            {
                return _shellChannel.IsConnected && (_launcherStateVisible || _linkTreeStateVisible);
            }
        }
    }

    /// <summary>
    /// The key to draw as a key cue in the next box screen (the human-action box's hint
    /// line); null for none. Set by the orchestrator, which knows whether the live page
    /// is already out. Screens rendered from <see cref="RenderOptions"/> take theirs from
    /// <see cref="RenderOptions.KeyCue"/> instead.
    /// </summary>
    public KeyCue? KeyCue { get; set; }

    /// <summary>
    /// workspace-olkxx: called the moment the orchestrator's overlay painter goes away
    /// (a wizard / chooser / schedule card closed). Several exits clear the painter
    /// WITHOUT re-rendering (cancel paths), which would leave the link-tree pane hidden
    /// and the terminal's own text tree showing until the next keypress. When the pane
    /// was hidden for the card, re-send the last link-tree state as visible so it comes
    /// back immediately; the render that usually follows then refreshes it. No-op when
    /// the pane was not hidden for an overlay (reader / launcher / terminal mode).
    /// </summary>
    public void RestorePaneAfterOverlay()
    {
        lock (_promptLock)
        {
            OverlayActive = false;
            if (_launcherHiddenForOverlay)
            {
                _launcherHiddenForOverlay = false;
                if (_shellChannel.IsConnected && !_launcherStateVisible && _lastLauncherState is { } launcherState)
                {
                    _ = _shellChannel.SendLauncherStateAsync(true, launcherState with { PromptLine = _promptLine });
                    _launcherStateVisible = true;
                }
            }

            if (!_linkTreeHiddenForOverlay)
            {
                return;
            }

            _linkTreeHiddenForOverlay = false;
            if (_shellChannel.IsConnected && !_linkTreeStateVisible && _lastLinkTreeState is { } linkState)
            {
                // Same send pattern as the render path: the channel serialises writes in
                // call order, so this follows the earlier hide and precedes any later render.
                _ = _shellChannel.SendLinkTreeStateAsync(true, linkState with { PromptLine = _promptLine, Chooser = _chooser });
                _linkTreeStateVisible = true;
            }
        }
    }

    public void RenderHierarchical(Page page, NavigationContext context, RenderOptions options)
    {
        LeaveLauncherIfShown(); // workspace-0jxo
        _helpers.TerminalHeight = options.TerminalHeight;
        _helpers.Clear();
        _helpers.ColumnOffset = options.ContentLeftOffset; // workspace-8fkv: shift into the uncovered columns when docked

        var linkCount = page.LinkTree?.TotalLinks ?? 0;
        var sectionCount = page.LinkTree?.Root.Children.Count(c => c.IsGroupHeader) ?? 0;
        _linkTreeRenderer.RenderHeader(page.Metadata, page.Url, options, linkCount, sectionCount);

        // Status bar is 2 lines (separator + content row) at the bottom; reserve both.
        var remainingHeight = Math.Max(3, options.TerminalHeight - _helpers.LinesWritten - 2);

        if (page.LinkTree != null)
        {
            _linkTreeRenderer.RenderLinkTree(page.LinkTree, context, remainingHeight, options);

            // workspace-vingi: mirror the link list to the shell as an HTML pane.
            // The view-model replays the SAME admission window the grid render
            // used (same remainingHeight budget). Fire and forget — the shell
            // round-trip must never block or throw into the render path.
            if (_shellChannel.IsConnected && OverlayActive)
            {
                // workspace-olkxx: a wizard / chooser / schedule card is being painted into
                // the terminal grid. The HTML pane sits OVER the terminal, so keep it hidden
                // (the terminal's own text tree + the card show through). The first render
                // after the painter clears pushes visible:true again.
                LeaveLinkTreeIfShown();

                // Deliberately keep _lastLinkTreeState as the pre-card page: a chooser/wizard
                // preview swaps candidate trees in under the card, and a cancel must bring
                // back the ORIGINAL tree, not whichever candidate was last previewed.
                lock (_promptLock)
                {
                    _linkTreeHiddenForOverlay = true;
                }
            }
            else if (_shellChannel.IsConnected)
            {
                var linkState = LinkTreeRenderer.BuildViewState(
                    page, context, options, remainingHeight, linkCount, sectionCount);
                lock (_promptLock)
                {
                    _lastLinkTreeState = linkState;
                    _ = _shellChannel.SendLinkTreeStateAsync(true, linkState with { PromptLine = _promptLine, Chooser = _chooser });
                    _linkTreeStateVisible = true;
                    _linkTreeHiddenForOverlay = false;
                }
            }
        }
        else
        {
            LeaveLinkTreeIfShown(); // workspace-vingi: no tree — the pane must not linger
            var ep = BuiltInThemes.Get(_themeProvider.CurrentTheme);
            _helpers.WriteLine();
            _helpers.WriteLine($"  {ep.SecondaryText.AnsiFg}This page is keeping its links to itself.{Reset}");
            if (page.ReadableContent != null)
            {
                _helpers.WriteLine($"  {ep.SecondaryText.AnsiFg}Try reader view \u2014 press{Reset} {ep.GetAccentFg().AnsiFg}v{Reset}");
            }

            _helpers.WriteLine();
        }

        _helpers.PositionAtBottom();
        _statusBarRenderer.RenderStatusBar(context, ViewMode.Hierarchical, options.TerminalWidth, options.CacheProgress, options.CacheUsagePercent, layoutVariantLabel: options.LayoutVariantLabel, missingCookieDomains: options.MissingCookieDomains, requiredAction: options.RequiredAction, browserDocked: options.BrowserDocked, preloadDetailVisible: options.ShowPreloadDetail, audioIndicator: options.AudioIndicator, keyCue: options.KeyCue);
        RenderPreloadDetailOverlay(options);
        RenderToastOverlay(context, options.TerminalWidth);
    }

    public void RenderReadable(Page page, NavigationContext context, RenderOptions options, List<string>? wrappedLines = null)
    {
        var paragraphSpans = _paragraphSpans;
        _paragraphSpans = null; // Consume — set fresh each render cycle
        LeaveLauncherIfShown(); // workspace-0jxo
        LeaveLinkTreeIfShown(); // workspace-vingi
        _helpers.TerminalHeight = options.TerminalHeight;
        _helpers.Clear();
        _helpers.ColumnOffset = options.ContentLeftOffset; // workspace-8fkv: shift into the uncovered columns when docked

        // Title bar matching LinkView format: "Title                              domain"
        var titleText = page.ReadableContent?.Title ?? page.Metadata?.Title ?? "Untitled";

        // workspace-80vp3: where a web page shows its site, a dropped document shows the
        // file it came from and that it is not being kept. workspace-ja1oc: a kept mail has
        // no site either; it says what it is and where Esc goes.
        string? subtitle = null;
        if (page.Document is { } document)
        {
            subtitle = $"{document.FileName} \u00b7 private document, not saved";
        }
        else if (Mail.MailItem.IdOf(page.Url) is not null)
        {
            subtitle = "mail kept by Wire Copy \u00b7 Esc returns to your mail";
        }

        _linkTreeRenderer.RenderHeader(
            page.Metadata ?? new Domain.ValueObjects.Browser.PageMetadata { Title = titleText },
            page.Url,
            options,
            subtitleOverride: subtitle);

        if (page.ReadableContent == null)
        {
            _helpers.WriteLine();
            if (page.Classification == Domain.Enums.Browser.PageClassification.LinkList)
            {
                _helpers.WriteLine("  This is a link directory. Press 'v' to browse links.");
            }
            else
            {
                RenderExtractionFailureBox(options.TerminalWidth);
            }

            _helpers.PositionAtBottom();
            _statusBarRenderer.RenderStatusBar(context, ViewMode.Readable, options.TerminalWidth, layoutVariantLabel: options.LayoutVariantLabel, missingCookieDomains: options.MissingCookieDomains, requiredAction: options.RequiredAction, browserDocked: options.BrowserDocked, preloadDetailVisible: options.ShowPreloadDetail, audioIndicator: options.AudioIndicator, keyCue: options.KeyCue);
            RenderPreloadDetailOverlay(options);
            RenderToastOverlay(context, options.TerminalWidth);
            return;
        }

        // workspace-umi7: viewport height MUST agree with BrowserOrchestrator's
        // GetReaderViewportHeight so the speed-read scroller doesn't think the
        // visible area is taller than what we actually paint. Both routes go
        // through ReaderLayout.ComputeContentHeight. An invariant test verifies
        // that LinkTreeRenderer.RenderHeader writes exactly ReaderLayout.HeaderLines
        // lines so this stays correct as the codebase evolves.
        var viewportHeight = ReaderLayout.ComputeContentHeight(options.TerminalHeight);
        var palette = BuiltInThemes.Get(_themeProvider.CurrentTheme);

        // Center article content when narrower than terminal
        _helpers.LeftMargin = Math.Max(0, (options.TerminalWidth - options.MaxContentWidth) / 2);

        if (wrappedLines != null)
        {
            _articleRenderer.RenderLineBasedContent(wrappedLines, context, viewportHeight, options, paragraphSpans);
            _helpers.LeftMargin = 0;
            _helpers.RenderEndOfContentRule(palette, options.TerminalWidth);
            _helpers.PositionAtBottom();
            _statusBarRenderer.RenderStatusBar(
                context,
                ViewMode.Readable,
                options.TerminalWidth,
                readerTotalLines: wrappedLines.Count,
                readerContentWidth: options.MaxContentWidth,
                readerViewportHeight: viewportHeight,
                layoutVariantLabel: options.LayoutVariantLabel,
                missingCookieDomains: options.MissingCookieDomains,
                requiredAction: options.RequiredAction,
                browserDocked: options.BrowserDocked,
                preloadDetailVisible: options.ShowPreloadDetail,
                audioIndicator: options.AudioIndicator,
                keyCue: options.KeyCue);
        }
        else
        {
            _articleRenderer.RenderArticleContent(page.ReadableContent, context, viewportHeight, options);
            _helpers.LeftMargin = 0;
            _helpers.RenderEndOfContentRule(palette, options.TerminalWidth);
            _helpers.PositionAtBottom();
            _statusBarRenderer.RenderStatusBar(context, ViewMode.Readable, options.TerminalWidth, layoutVariantLabel: options.LayoutVariantLabel, missingCookieDomains: options.MissingCookieDomains, requiredAction: options.RequiredAction, browserDocked: options.BrowserDocked, preloadDetailVisible: options.ShowPreloadDetail, audioIndicator: options.AudioIndicator, keyCue: options.KeyCue);
        }

        RenderPreloadDetailOverlay(options);
        RenderToastOverlay(context, options.TerminalWidth);
    }

    public void RenderLoading(string url, string? status = null)
    {
        RenderLoading(url, status, elapsedMs: 0);
    }

    public void RenderLoading(string url, string? status, long elapsedMs)
    {
        var p = BuiltInThemes.Get(_themeProvider.CurrentTheme);
        var label = status ?? "Loading...";

        // Animated spinner: cycles through 10 braille frames every 500ms
        var frameIndex = (int)((elapsedMs / 500) % SpinnerFrames.Length);
        var spinner = SpinnerFrames[frameIndex];

        // Elapsed seconds — visible proof the app is running
        var elapsed = elapsedMs >= 1000 ? $" {elapsedMs / 1000}s" : string.Empty;

        var truncatedUrl = RenderHelpers.TruncateUrl(url, MaxBoxContentWidth - 2);

        var lines = new List<CenteredBoxLine>
        {
            CenteredBoxLine.Empty,
            new($"{p.PromptFg.AnsiFg}{spinner}{Reset} {p.PrimaryText.AnsiFg}{label}{Reset}{(elapsed.Length > 0 ? $"{p.SecondaryText.AnsiFg}{elapsed}{Reset}" : string.Empty)}", $"{spinner} {label}{elapsed}"),
            CenteredBoxLine.Empty,
            new($"{p.SecondaryText.AnsiFg}{truncatedUrl}{Reset}", truncatedUrl),
            CenteredBoxLine.Empty,
            new($"{p.GetAccentFg().AnsiFg}Esc{Reset}{p.SecondaryText.AnsiFg}:cancel{Reset}", "Esc:cancel"),
            CenteredBoxLine.Empty,
        };

        RenderCenteredBox(lines, p.GetMutedFg());
    }

    public void RenderError(string message, string url)
    {
        var p = BuiltInThemes.Get(_themeProvider.CurrentTheme);
        var truncatedUrl = RenderHelpers.TruncateUrl(url, MaxBoxContentWidth - 2);
        var truncatedMsg = RenderHelpers.TruncateText(message, MaxBoxContentWidth - 2);

        var lines = new List<CenteredBoxLine>
        {
            CenteredBoxLine.Empty,
            new($"{p.PrimaryText.AnsiFg}Something went wrong{Reset}", "Something went wrong"),
            CenteredBoxLine.Empty,
            new($"{p.SecondaryText.AnsiFg}{truncatedMsg}{Reset}", truncatedMsg),
            CenteredBoxLine.Empty,
            new($"{p.SecondaryText.AnsiFg}{truncatedUrl}{Reset}", truncatedUrl),
            CenteredBoxLine.Empty,
            new(
                $"{p.GetAccentFg().AnsiFg}b{Reset}{p.SecondaryText.AnsiFg}:back{Reset}  {p.GetAccentFg().AnsiFg}Shift+R{Reset}{p.SecondaryText.AnsiFg}:retry{Reset}",
                "b:back  Shift+R:retry"),
            CenteredBoxLine.Empty,
        };

        RenderCenteredBox(lines, p.ErrorFg);
    }

    public void RenderChallenge(string url)
    {
        // Legacy entry-point preserved for any caller still wired to the old API
        // (workspace-0b9s leaves this in place per "thin wrapper" rule). New code
        // should prefer RenderHumanAction with a typed HumanActionRequired signal.
        var domain = ExtractDomainSafe(url);
        RenderHumanAction(
            new HumanActionRequired(Domain.Enums.Browser.HumanActionVariant.Captcha, domain),
            url);
    }

    public void RenderHumanAction(HumanActionRequired action, string url)
    {
        var p = BuiltInThemes.Get(_themeProvider.CurrentTheme);
        var domain = !string.IsNullOrWhiteSpace(action.Domain) ? action.Domain : ExtractDomainSafe(url);
        var truncatedUrl = RenderHelpers.TruncateUrl(url, MaxBoxContentWidth - 2);

        var copy = GetHumanActionCopy(action.Variant, domain);
        var (headlinePlain, bodyPlain, hintPlain) = copy;

        var headlineStyled = $"{p.GetWarningFg().AnsiFg}\u2847{Reset} {p.PrimaryText.AnsiFg}{headlinePlain}{Reset}";
        var headlineFull = $"\u2847 {headlinePlain}";

        var bodyStyled = $"{p.SecondaryText.AnsiFg}{bodyPlain}{Reset}";

        // Hint line: highlight the key verbs (| / Shift+R / Shift+I / b); the cued key,
        // when the hint offers it, is drawn as the key cue (and measured with its margins).
        var cueKey = KeyCue?.Key;
        if (cueKey != null && hintPlain.Contains($"{cueKey}:", StringComparison.Ordinal))
        {
            hintPlain = hintPlain.Replace($"{cueKey}:", $"{Components.KeyCueMark.Text(cueKey)}:", StringComparison.Ordinal);
        }
        else
        {
            cueKey = null;
        }

        var hintStyled = StyleHintLine(hintPlain, p, cueKey);

        var lines = new List<CenteredBoxLine>
        {
            CenteredBoxLine.Empty,
            new(headlineStyled, headlineFull),
            CenteredBoxLine.Empty,
            new(bodyStyled, bodyPlain),
            CenteredBoxLine.Empty,
            new($"{p.SecondaryText.AnsiFg}{truncatedUrl}{Reset}", truncatedUrl),
            CenteredBoxLine.Empty,
            new(hintStyled, hintPlain),
            CenteredBoxLine.Empty,
        };

        RenderCenteredBox(lines, p.GetWarningFg());
    }

    /// <summary>
    /// Public so tests can verify the variant copy without going through the
    /// rendering pipeline. Returns the (headline, body, hint) plain-text triple
    /// that <see cref="RenderHumanAction"/> renders inside the warning-bordered box.
    /// </summary>
#pragma warning disable SA1204 // Static members should appear before non-static members — kept adjacent to RenderHumanAction for readability.
    public static (string Headline, string Body, string Hint) GetHumanActionCopy(
        Domain.Enums.Browser.HumanActionVariant variant,
        string domain)
    {
        var d = string.IsNullOrWhiteSpace(domain) ? "this site" : domain;

        return variant switch
        {
            Domain.Enums.Browser.HumanActionVariant.Captcha => (
                "Site is showing a CAPTCHA",
                $"Solve it in the browser window, then press R",
                $"{d} \u2014 |:open  b:back"),
            Domain.Enums.Browser.HumanActionVariant.Login => (
                $"Log in at {d} in your browser",
                "Then press R to refresh.",
                "|:open  b:back  Shift+I:import cookies"),
            Domain.Enums.Browser.HumanActionVariant.CookieConsent => (
                "Cookie consent banner blocking content",
                "Accept it in the browser, then press R",
                $"{d} \u2014 |:open  b:back"),
            Domain.Enums.Browser.HumanActionVariant.TwoFactor => (
                $"Two-factor code required at {d}",
                "Complete verification in the browser, then press R",
                "|:open  b:back"),
            Domain.Enums.Browser.HumanActionVariant.Paywall => (
                $"Article is paywalled at {d}",
                "Log in or open in browser",
                "|:open  b:back"),
            Domain.Enums.Browser.HumanActionVariant.RegionBlock => (
                "Site blocks this region (HTTP 451)",
                "Try a different network or VPN",
                "b:back"),
            Domain.Enums.Browser.HumanActionVariant.RedirectLoop => (
                "Site is stuck in a redirect loop",
                "Open it in your browser, then press R",
                $"{d} \u2014 |:open  b:back"),
            _ => (
                $"Action needed at {d}",
                "Open it in your browser, then press R",
                "|:open  b:back"),
        };
    }
#pragma warning restore SA1204

    public void RenderInteractiveRefresh(string url, HumanActionRequired? requiredAction, bool layoutSetupHint = false)
    {
        var p = BuiltInThemes.Get(_themeProvider.CurrentTheme);
        var truncatedUrl = RenderHelpers.TruncateUrl(url, MaxBoxContentWidth - 2);
        var body = GetInteractiveRefreshBody(requiredAction);

        var lines = new List<CenteredBoxLine>
        {
            CenteredBoxLine.Empty,
            new($"{p.PrimaryText.AnsiFg}Interactive refresh{Reset}", "Interactive refresh"),
            CenteredBoxLine.Empty,
            new($"{p.SecondaryText.AnsiFg}{truncatedUrl}{Reset}", truncatedUrl),
            CenteredBoxLine.Empty,
            new($"{p.SecondaryText.AnsiFg}{body}{Reset}", body),
            new(
                $"{p.GetAccentFg().AnsiFg}Enter{Reset}{p.SecondaryText.AnsiFg}:accept{Reset}  {p.GetAccentFg().AnsiFg}Esc{Reset}{p.SecondaryText.AnsiFg}:cancel{Reset}",
                "Enter:accept  Esc:cancel"),
            CenteredBoxLine.Empty,
        };

        if (layoutSetupHint)
        {
            lines.Insert(
                lines.Count - 1,
                new CenteredBoxLine($"{p.GetDimFg().AnsiFg}{LayoutSetupPointer}{Reset}", LayoutSetupPointer));
        }

        RenderCenteredBox(lines, p.GetMutedFg());
    }

    /// <summary>
    /// Verdict-aware body copy for the interactive-refresh prompt
    /// (workspace-lmwm). The old copy asserted "Complete any captcha or login"
    /// unconditionally — even when the headed load succeeded with no gate
    /// detected, which read as "the app thinks there's a captcha" on perfectly
    /// healthy pages. Public so tests can pin the copy per variant.
    /// </summary>
#pragma warning disable SA1204 // Static members should appear before non-static members — kept adjacent to RenderInteractiveRefresh for readability.
    public static string GetInteractiveRefreshBody(HumanActionRequired? requiredAction)
    {
        if (requiredAction == null)
        {
            return "Page loaded — accept it, or interact with the browser first.";
        }

        return requiredAction.Variant switch
        {
            Domain.Enums.Browser.HumanActionVariant.Captcha => "Solve the CAPTCHA in the browser window.",
            Domain.Enums.Browser.HumanActionVariant.Login => "Log in in the browser window.",
            Domain.Enums.Browser.HumanActionVariant.CookieConsent => "Accept the cookie banner in the browser window.",
            Domain.Enums.Browser.HumanActionVariant.TwoFactor => "Complete two-factor verification in the browser window.",
            Domain.Enums.Browser.HumanActionVariant.Paywall => "Log in past the paywall in the browser window.",
            Domain.Enums.Browser.HumanActionVariant.RegionBlock => "This site blocks your region — a VPN may be required.",
            Domain.Enums.Browser.HumanActionVariant.RedirectLoop => "Resolve the redirect loop in the browser window.",
            _ => "Complete the required action in the browser window.",
        };
    }
#pragma warning restore SA1204

    public void RenderManualLogin(string url, string domain, long elapsedMs = 0, long timeoutMs = 0)
    {
        var p = BuiltInThemes.Get(_themeProvider.CurrentTheme);
        var truncatedUrl = RenderHelpers.TruncateUrl(url, MaxBoxContentWidth - 2);
        var loginMsg = RenderHelpers.TruncateText($"Login required for {domain}", MaxBoxContentWidth - 2);

        // workspace-mokw: the manual-login wait polls for up to 3 minutes —
        // without a moving spinner + elapsed/timeout clock the box reads as
        // a hang. Spinner reuses the RenderLoading frame cadence.
        var frameIndex = (int)((elapsedMs / 500) % SpinnerFrames.Length);
        var spinner = SpinnerFrames[frameIndex];
        string waitingPlain;
        string waitingStyled;
        if (timeoutMs > 0)
        {
            var clock = $"Waiting for login... {FormatWaitClock(elapsedMs)} elapsed ({FormatWaitClock(timeoutMs)} timeout)";
            waitingPlain = $"{spinner} {clock}";
            waitingStyled = $"{p.PromptFg.AnsiFg}{spinner}{Reset} {p.SecondaryText.AnsiFg}{clock}{Reset}";
        }
        else
        {
            waitingPlain = "Waiting for login to complete...";
            waitingStyled = $"{p.SecondaryText.AnsiFg}{waitingPlain}{Reset}";
        }

        var lines = new List<CenteredBoxLine>
        {
            CenteredBoxLine.Empty,
            new($"{p.PrimaryText.AnsiFg}{loginMsg}{Reset}", loginMsg),
            CenteredBoxLine.Empty,
            new($"{p.SecondaryText.AnsiFg}{truncatedUrl}{Reset}", truncatedUrl),
            CenteredBoxLine.Empty,
            new(waitingStyled, waitingPlain),
            CenteredBoxLine.Empty,
        };

        RenderCenteredBox(lines, p.GetMutedFg());
    }

    /// <summary>
    /// workspace-mokw: formats a millisecond count as a compact wall-clock
    /// string for the manual-login wait line — "45s" under a minute,
    /// "2m15s" (or "3m" when the seconds are zero) above it. Static and
    /// public so tests can pin the format without rendering.
    /// </summary>
#pragma warning disable SA1204 // Static members should appear before non-static members — kept adjacent to RenderManualLogin for readability.
    public static string FormatWaitClock(long ms)
    {
        var totalSeconds = Math.Max(0, ms / 1000);
        if (totalSeconds < 60)
        {
            return $"{totalSeconds}s";
        }

        var minutes = totalSeconds / 60;
        var seconds = totalSeconds % 60;
        return seconds == 0 ? $"{minutes}m" : $"{minutes}m{seconds}s";
    }
#pragma warning restore SA1204

    public void RenderCollectionList(List<Collection> collections, int selectedIndex, Guid? defaultCollectionId, int scrollOffset, RenderOptions options)
    {
        LeaveLauncherIfShown(); // workspace-0jxo
        ShowInStoryPane(() => ReadingListPane.BuildCollections(collections, selectedIndex, defaultCollectionId, scrollOffset, options));
        _helpers.TerminalHeight = options.TerminalHeight;
        _helpers.Clear();
        _helpers.ColumnOffset = options.ContentLeftOffset; // workspace-8fkv: shift into the uncovered columns when docked
        _collectionRenderer.RenderCollectionList(collections, selectedIndex, defaultCollectionId, scrollOffset, options);
        _helpers.PositionAtBottom();
        _statusBarRenderer.RenderStatusBar(new NavigationContext { ViewMode = ViewMode.CollectionList, StatusMessage = options.StatusMessage }, ViewMode.CollectionList, options.TerminalWidth, layoutVariantLabel: options.LayoutVariantLabel, audioIndicator: options.AudioIndicator, keyCue: options.KeyCue);
    }

    public void RenderCollectionItems(Collection collection, int selectedIndex, int scrollOffset, RenderOptions options)
    {
        LeaveLauncherIfShown(); // workspace-0jxo
        ShowInStoryPane(() => ReadingListPane.BuildItems(collection, selectedIndex, scrollOffset, options));
        _helpers.TerminalHeight = options.TerminalHeight;
        _helpers.Clear();
        _helpers.ColumnOffset = options.ContentLeftOffset; // workspace-8fkv: shift into the uncovered columns when docked
        _collectionRenderer.RenderCollectionItems(collection, selectedIndex, scrollOffset, options);
        _helpers.PositionAtBottom();
        _statusBarRenderer.RenderStatusBar(new NavigationContext { ViewMode = ViewMode.CollectionItems, StatusMessage = options.StatusMessage }, ViewMode.CollectionItems, options.TerminalWidth, options.CacheProgress, options.CacheUsagePercent, layoutVariantLabel: options.LayoutVariantLabel, preloadDetailVisible: options.ShowPreloadDetail, audioIndicator: options.AudioIndicator, keyCue: options.KeyCue);
        RenderPreloadDetailOverlay(options);
    }

    public void RenderLauncher(List<Bookmark> bookmarks, int selectedIndex, int scrollOffset, RenderOptions options)
    {
        LeaveLinkTreeIfShown(); // workspace-vingi
        _helpers.TerminalHeight = options.TerminalHeight;
        _helpers.Clear();
        _helpers.ColumnOffset = options.ContentLeftOffset; // workspace-8fkv: shift into the uncovered columns when docked
        _launcherRenderer.RenderLauncher(bookmarks, selectedIndex, scrollOffset, options);
        _helpers.PositionAtBottom();
        _launcherRenderer.RenderFooter(options.TerminalWidth, bookmarks.Count, options.ScheduledRunBadge, options.StatusMessage ?? options.NetworkNotice, options.ShowExtensionHint, options.OpenDocuments, options.MailHint);
        RenderPreloadDetailOverlay(options);

        // workspace-0jxo: mirror the launcher to the shell as an HTML pane. The
        // view-model reuses the SAME slot composition the grid just drew. Fire
        // and forget — the shell round-trip must never block or throw into the
        // render path (it fails soft on a lost channel). No-op in terminal mode
        // (NullShellChannel.IsConnected is false).
        if (_shellChannel.IsConnected && OverlayActive)
        {
            // workspace-wyvga.8: a terminal-drawn card is up over the launcher; the HTML
            // launcher pane would cover it. Keep the pane hidden (and its last state)
            // until RestorePaneAfterOverlay brings it back with the same selection.
            lock (_promptLock)
            {
                _launcherHiddenForOverlay = true;
            }

            LeaveLauncherIfShown();
        }
        else if (_shellChannel.IsConnected)
        {
            var state = LauncherRenderer.BuildViewState(bookmarks, selectedIndex, options);
            lock (_promptLock)
            {
                _launcherHiddenForOverlay = false;
                _lastLauncherState = state;
                _ = _shellChannel.SendLauncherStateAsync(true, state with { PromptLine = _promptLine });
                _launcherStateVisible = true;
            }
        }
    }

    /// <inheritdoc />
    public void RenderTileScreen(TileScreen screen, RenderOptions options, bool paneOnly = false)
    {
        LeaveLinkTreeIfShown();
        if (!paneOnly)
        {
            _helpers.TerminalHeight = options.TerminalHeight;
            _helpers.ColumnOffset = options.ContentLeftOffset;
            TileScreenPainter.Paint(_helpers, BuiltInThemes.Get(_themeProvider.CurrentTheme), screen, options);
        }

        if (_shellChannel.IsConnected)
        {
            var state = TileScreenRenderer.BuildViewState(screen, options);
            lock (_promptLock)
            {
                _launcherHiddenForOverlay = false;
                _lastLauncherState = state;
                _ = _shellChannel.SendLauncherStateAsync(true, state with { PromptLine = screen.Confirm ?? _promptLine });
                _launcherStateVisible = true;
            }
        }
    }

    /// <inheritdoc />
    public void HideLauncherPane() => LeaveLauncherIfShown();

    /// <inheritdoc />
    public void HideLinkTreePane() => LeaveLinkTreeIfShown();

    /// <summary>
    /// workspace-up3zx: mirrors the terminal's ':' / '/' prompt line into whichever
    /// HTML pane (link tree or launcher) is currently up, by re-sending that pane's
    /// last state with <see cref="LauncherViewState.PromptLine"/> set (null clears
    /// it). The prompt is remembered so later pane re-renders keep carrying it.
    /// Nothing is sent when no pane is visible or the shell channel is not
    /// connected (terminal mode — the prompt is already visible on the terminal).
    /// Fire-and-forget: a lost channel fails soft.
    /// </summary>
    /// <param name="line">The prompt prefix/buffer/cursor, or null when the prompt closed.</param>
    /// <returns>A task that completes once the state has been handed to the channel.</returns>
    public Task SetPromptLineAsync(PromptLineState? line)
    {
        lock (_promptLock)
        {
            _promptLine = line;
            if (!_shellChannel.IsConnected)
            {
                return Task.CompletedTask;
            }

            if (_linkTreeStateVisible && _lastLinkTreeState is { } linkState)
            {
                return _shellChannel.SendLinkTreeStateAsync(true, linkState with { PromptLine = line, Chooser = _chooser });
            }

            if (_launcherStateVisible && _lastLauncherState is { } launcherState)
            {
                return _shellChannel.SendLauncherStateAsync(true, launcherState with { PromptLine = line });
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Shows (or, with null, removes) the in-pane chooser box over the link-tree
    /// pane and re-sends the pane's last state carrying it. Nothing is sent when the
    /// link-tree pane is not showing; later renders keep carrying the stored chooser.
    /// </summary>
    /// <param name="chooser">The chooser to show, or null to clear it.</param>
    /// <returns>A task that completes once the state has been handed to the channel.</returns>
    public Task SetLinkTreeChooserAsync(LinkTreeChooser? chooser)
    {
        lock (_promptLock)
        {
            _chooser = chooser;
            if (_shellChannel.IsConnected && _linkTreeStateVisible && _lastLinkTreeState is { } linkState)
            {
                return _shellChannel.SendLinkTreeStateAsync(true, linkState with { PromptLine = _promptLine, Chooser = chooser });
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Hides both HTML panes (launcher and link tree) for a full-screen terminal
    /// screen that is drawn without going through a Render* method, such as the
    /// Settings screen. Each pane is hidden at most once and the next launcher /
    /// link-tree render shows it again.
    /// </summary>
    public void LeaveHtmlPanes()
    {
        lock (_promptLock)
        {
            LeaveLauncherIfShown();
            LeaveLinkTreeIfShown();
        }
    }

    public void RenderStatusBar(NavigationContext context, ViewMode mode)
    {
        _statusBarRenderer.RenderStatusBar(context, mode);
    }

    public void Clear()
    {
        _helpers.Clear();
    }

    /// <summary>
    /// Starts buffering all subsequent helper writes into a single frame so the
    /// orchestrator can emit it atomically (workspace-1f5a).
    /// </summary>
    public void BeginFrame() => _helpers.BeginFrame();

    /// <summary>
    /// Flushes the buffered frame as a single Console.Out.Write + Flush.
    /// </summary>
    public void EndFrame() => _helpers.EndFrame();

    internal void SetParagraphSpans(IReadOnlyList<LineCacheManager.ParagraphSpan>? spans) => _paragraphSpans = spans;

    /// <summary>
    /// Renders the prefetch detail overlay (workspace-v75w) when the toggle is
    /// active and there is preload progress to show. No-op otherwise so the
    /// existing view paints unchanged.
    /// </summary>
    private void RenderPreloadDetailOverlay(RenderOptions options)
    {
        if (!options.ShowPreloadDetail || options.CacheProgress == null)
        {
            return;
        }

        // workspace-c8v3: the panel is an OVERLAY — it must NOT call _helpers.Clear()
        // (resets cursor + _linesWritten) or _helpers.ClearRemainingLines() (writes
        // \x1b[K from _linesWritten downward, wiping the status bar already painted
        // by the calling view). Both are layout-management ops that conflict with
        // the "render on top of existing chrome" contract. Position absolutely
        // instead.
        _preloadDetailRenderer.Render(options.CacheProgress, options.TerminalWidth, options.TerminalHeight);
    }

    /// <summary>
    /// Renders the active toast notification as an overlay in the top-right corner.
    /// Called after the main content and status bar have been rendered.
    /// </summary>
    private void RenderToastOverlay(NavigationContext context, int terminalWidth)
    {
        if (context.ActiveToast == null)
        {
            return;
        }

        var palette = BuiltInThemes.Get(_themeProvider.CurrentTheme);
        ToastRenderer.RenderToast(context.ActiveToast, palette, terminalWidth, _helpers);
    }

    /// <summary>
    /// Renders an inline rounded box for the "extraction failed" state in reader view.
    /// Unlike RenderCenteredBox, this preserves the header that was already drawn —
    /// it just emits a centered, WarningFg-bordered box at the current cursor position
    /// with verb-led copy and the four recovery key bindings (workspace-d799).
    /// </summary>
    private void RenderExtractionFailureBox(int terminalWidth)
    {
        var p = BuiltInThemes.Get(_themeProvider.CurrentTheme);

        var lines = new List<CenteredBoxLine>
        {
            CenteredBoxLine.Empty,
            new($"{p.PrimaryText.AnsiFg}Couldn't extract this article.{Reset}", "Couldn't extract this article."),
            new($"{p.SecondaryText.AnsiFg}Try a fresh fetch, or open it in your browser.{Reset}", "Try a fresh fetch, or open it in your browser."),
            CenteredBoxLine.Empty,
            new(
                $"{p.GetAccentFg().AnsiFg}o{Reset}{p.SecondaryText.AnsiFg}:open in browser{Reset}",
                "o:open in browser"),
            new(
                $"{p.GetAccentFg().AnsiFg}Shift+R{Reset}{p.SecondaryText.AnsiFg}:refresh{Reset}",
                "Shift+R:refresh"),
            new(
                $"{p.GetAccentFg().AnsiFg}Shift+I{Reset}{p.SecondaryText.AnsiFg}:headed re-fetch{Reset}",
                "Shift+I:headed re-fetch"),
            new(
                $"{p.GetAccentFg().AnsiFg}v{Reset}{p.SecondaryText.AnsiFg}:toggle view{Reset}",
                "v:toggle view"),
            CenteredBoxLine.Empty,
        };

        // Box width = longest content + 4 (2 border chars + 2 padding spaces).
        var maxContentWidth = 0;
        foreach (var line in lines)
        {
            var w = RenderHelpers.GetDisplayWidth(line.PlainText);
            if (w > maxContentWidth)
            {
                maxContentWidth = w;
            }
        }

        var innerWidth = Math.Max(MinBoxWidth - 4, maxContentWidth + 2);
        var boxWidth = innerWidth + 4;
        var leftPad = Math.Max(0, (terminalWidth - boxWidth) / 2);
        var pad = new string(' ', leftPad);
        var borderFg = p.GetWarningFg().AnsiFg;

        // Top border
        _helpers.WriteLine($"{pad}{borderFg}╭{new string('─', boxWidth - 2)}╮{Reset}");

        foreach (var line in lines)
        {
            var displayWidth = RenderHelpers.GetDisplayWidth(line.PlainText);
            var rightPadding = Math.Max(0, innerWidth - displayWidth);
            _helpers.WriteLine($"{pad}{borderFg}│{Reset} {line.StyledText}{new string(' ', rightPadding)} {borderFg}│{Reset}");
        }

        _helpers.WriteLine($"{pad}{borderFg}╰{new string('─', boxWidth - 2)}╯{Reset}");
    }

    /// <summary>
    /// Renders a centered rounded box with the given content lines.
    /// The box is horizontally centered and positioned at 1/3 from the top.
    /// </summary>
    /// <summary>
    /// Pushes a <c>launcherState</c> with <c>visible:false</c> when a non-launcher
    /// screen has just replaced the launcher (workspace-0jxo), so the shell hides
    /// its HTML launcher pane. Fires at most once per launcher-leave and is a
    /// no-op in terminal mode. Called at the top of every non-launcher render.
    /// </summary>
    private void LeaveLauncherIfShown()
    {
        if (!_launcherStateVisible)
        {
            return;
        }

        _launcherStateVisible = false;
        if (_shellChannel.IsConnected)
        {
            _ = _shellChannel.SendLauncherStateAsync(false, null);
        }
    }

    /// <summary>
    /// Shows a list that is not a page's link tree (the reading list, the collections) in the
    /// shell's story pane (workspace-knw9x.3); the terminal's own drawing of it stays underneath.
    /// While a card is being painted into the terminal the pane stays hidden, as it does for a
    /// link tree, and comes back with this state when the card goes. No-op in a plain terminal.
    /// </summary>
    private void ShowInStoryPane(Func<LinkTreeViewState> build)
    {
        if (!_shellChannel.IsConnected)
        {
            return;
        }

        if (OverlayActive)
        {
            LeaveLinkTreeIfShown();
            lock (_promptLock)
            {
                _linkTreeHiddenForOverlay = true;
            }

            return;
        }

        var state = build();
        lock (_promptLock)
        {
            _lastLinkTreeState = state;
            _ = _shellChannel.SendLinkTreeStateAsync(true, state with { PromptLine = _promptLine, Chooser = _chooser });
            _linkTreeStateVisible = true;
            _linkTreeHiddenForOverlay = false;
        }
    }

    /// <summary>
    /// Pushes a <c>linkTreeState</c> with <c>visible:false</c> when a non-link-tree
    /// screen has just replaced the link list (workspace-vingi), so the shell hides
    /// its HTML link-tree pane. Fires at most once per leave and is a no-op in
    /// terminal mode. Called at the top of every non-link-tree render.
    /// </summary>
    private void LeaveLinkTreeIfShown()
    {
        _linkTreeHiddenForOverlay = false; // any other screen taking over supersedes "hidden for an overlay"
        if (!_linkTreeStateVisible)
        {
            return;
        }

        _linkTreeStateVisible = false;
        if (_shellChannel.IsConnected)
        {
            _ = _shellChannel.SendLinkTreeStateAsync(false, null);
        }
    }

    private void RenderCenteredBox(List<CenteredBoxLine> lines, ThemeColor borderColor)
    {
        LeaveLauncherIfShown(); // workspace-0jxo: a box screen (loading/error/human-action) replaced the launcher
        LeaveLinkTreeIfShown(); // workspace-vingi: same for the link-tree pane

        // Calculate box width from longest content line + 4 (2 border chars + 2 padding)
        var maxContentWidth = 0;
        foreach (var line in lines)
        {
            var w = RenderHelpers.GetDisplayWidth(line.PlainText);
            if (w > maxContentWidth)
            {
                maxContentWidth = w;
            }
        }

        // Box inner width is content + 2 spaces padding per side
        var innerWidth = Math.Max(MinBoxWidth - 4, Math.Min(maxContentWidth + 2, MaxBoxContentWidth));
        var boxWidth = innerWidth + 4; // 2 border chars + 2 padding spaces

        int termWidth;
        int termHeight;
        try
        {
            termWidth = Console.WindowWidth;
            termHeight = _helpers.TerminalHeight;
        }
        catch
        {
            termWidth = 80;
            termHeight = 24;
        }

        var leftPad = Math.Max(0, (termWidth - boxWidth) / 2);
        var boxHeight = lines.Count + 2; // content lines + top/bottom borders
        var topPad = Math.Max(0, (termHeight - boxHeight) / 3);
        var pad = new string(' ', leftPad);
        var borderFg = borderColor.AnsiFg;

        _helpers.Clear();

        // Top padding
        for (var i = 0; i < topPad; i++)
        {
            _helpers.WriteLine();
        }

        // Top border: ╭────────╮
        _helpers.WriteLine($"{pad}{borderFg}\u256d{new string('\u2500', boxWidth - 2)}\u256e{Reset}");

        // Content lines
        foreach (var line in lines)
        {
            var displayWidth = RenderHelpers.GetDisplayWidth(line.PlainText);
            var rightPadding = Math.Max(0, innerWidth - displayWidth);
            _helpers.WriteLine($"{pad}{borderFg}\u2502{Reset} {line.StyledText}{new string(' ', rightPadding)} {borderFg}\u2502{Reset}");
        }

        // Bottom border: ╰────────╯
        _helpers.WriteLine($"{pad}{borderFg}\u2570{new string('\u2500', boxWidth - 2)}\u256f{Reset}");

        _helpers.ClearRemainingLines();
    }

#pragma warning disable SA1204 // Static helpers kept after the methods that use them for readability.
    private static string StyleHintLine(string hint, ThemePalette p, string? cueKey = null)
    {
        // Style recognised key tokens (|, Shift+R, Shift+I, Enter, b, Esc) in AccentFg
        // and the surrounding ":verb" descriptors in DimFg/SecondaryText. Falls back to a
        // single-color render when the hint contains no recognised tokens.
        var styled = hint;
        var tokens = new[] { "Shift+R", "Shift+I", "Enter", "Esc", "|" };
        foreach (var token in tokens)
        {
            if (!styled.Contains(token, StringComparison.Ordinal))
            {
                continue;
            }

            if (token == cueKey)
            {
                var cueText = Components.KeyCueMark.Text(token);
                styled = styled.Replace(cueText, $"{Components.KeyCueMark.Paint(token, p)}{p.SecondaryText.AnsiFg}", StringComparison.Ordinal);
                continue;
            }

            styled = styled.Replace(token, $"{p.GetAccentFg().AnsiFg}{token}{Reset}{p.SecondaryText.AnsiFg}", StringComparison.Ordinal);
        }

        return $"{p.SecondaryText.AnsiFg}{styled}{Reset}";
    }

    private static string ExtractDomainSafe(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url;
    }
#pragma warning restore SA1204

    /// <summary>
    /// Represents a line inside a centered box, carrying both styled (ANSI) and plain text
    /// so the box can measure display width from plain text while rendering styled text.
    /// </summary>
    private readonly record struct CenteredBoxLine(string StyledText, string PlainText)
    {
        /// <summary>An empty line (no text content).</summary>
        public static CenteredBoxLine Empty => new(string.Empty, string.Empty);
    }
}
