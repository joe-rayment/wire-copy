// Licensed under the MIT License. See LICENSE in the repository root.

using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WireCopy.Application.DTOs.Browser;
using WireCopy.Application.Interfaces;
using WireCopy.Application.Interfaces.Browser;
using WireCopy.Application.Interfaces.Podcast;
using WireCopy.Domain.Entities.Browser;
using WireCopy.Domain.Entities.Collections;
using WireCopy.Domain.Enums.Browser;
using WireCopy.Domain.ValueObjects.Browser;
using WireCopy.Infrastructure.Browser.CommandHandlers;
using WireCopy.Infrastructure.Browser.Themes;
using WireCopy.Infrastructure.Browser.UI;

namespace WireCopy.Infrastructure.Browser;

public partial class BrowserOrchestrator
{
    /// <summary>
    /// Creates render options from current terminal dimensions.
    /// </summary>
    private RenderOptions GetCurrentRenderOptions()
    {
        var width = Console.WindowWidth;
        var height = Console.WindowHeight;

        // workspace-vzmr: the app renders to its REAL terminal size, always. The old
        // overlap model (browser docked over the terminal, app squeezed into the
        // uncovered columns) is gone — the user owns window placement; the dock only
        // positions the slim browser window beside the terminal. The flag still feeds
        // the status bar's docked affordance; it no longer affects layout.
        var browserDocked = (_browserSession as IBrowserSession)?.IsWindowDocked ?? false;
        var (contentLeftOffset, renderWidth) = (0, width);

        var colorTerm = Environment.GetEnvironmentVariable("COLORTERM");
        var use256 = string.Equals(colorTerm, "truecolor", StringComparison.OrdinalIgnoreCase)
                  || string.Equals(colorTerm, "24bit", StringComparison.OrdinalIgnoreCase)
                  || !string.IsNullOrEmpty(colorTerm);

        // Launcher chrome is rendered by LauncherRenderer (header + URL bar +
        // bookmark grid + footer) and does NOT consume cache/podcast/paywall
        // /layout-label fields. Computing them here is wasted work — and
        // GetMergedCachedUrls + GetMissingPaywalledCookieDomains are
        // genuinely expensive (set unions, async-cached lookups). Short-circuit
        // when on the launcher so those fields stay null/empty/zero.
        // CurrentContext is a COMPUTED snapshot (announcement TTL check +
        // activity lock + sort) — materialize it once per options build
        // instead of once per consumed field.
        var navContext = _navigationService.CurrentContext;
        var isLauncher = navContext.ViewMode == ViewMode.Launcher;

        // Surface the typed human-action signal raised by the preload service so
        // status-bar / reader-view consumers can render variant-aware copy
        // (workspace-0b9s). When non-null, the status bar replaces the legacy
        // 🍪✗ cookie badge with "⏸ {verb} at {domain} · |:open".
        // workspace-c8v3: also populate CacheProgress on the launcher when the
        // user has explicitly toggled the prefetch detail overlay on, so the
        // panel has something to render. Otherwise keep the launcher fast.
        var needPreloadProgress = !isLauncher || _commandContext.IsPreloadDetailVisible;
        var preloadProgress = needPreloadProgress ? _preloadService.GetProgress() : null;

        // A gate the page on screen stopped at outranks one a background fetch met. Either
        // can only be answered in the live page, so its key is cued until the page is out.
        var pageGate = isLauncher ? null : ActivePageGate();
        var requiredAction = pageGate ?? preloadProgress?.BlockedAction;
        var keyCue = isLauncher ? null : CueFor(requiredAction, onScreen: pageGate != null);
        PublishRailState(
            !isLauncher && BrowserDockCommandHandler.IsSummonableUrl(navContext.CurrentPage?.Url),
            keyCue);

        var uiMode = "normal";
        var uiModeVariant = _themeProvider.BaseTheme == Domain.Enums.Browser.ThemeName.Amber ? "cyan" : "amber";
        try
        {
            using var modeScope = _scopeFactory.CreateScope();
            var modeService = modeScope.ServiceProvider.GetService<IUiModeService>();
            if (modeService?.Current == UiMode.Routine)
            {
                uiMode = "routine";
            }
        }
        catch (InvalidOperationException)
        {
            // Best-effort: stay in normal mode.
        }

        var routinePick = BuildRoutinePickView();

        // workspace-ja1oc: the home footer's words about mail; remembered so an idle tick only repaints when they change.
        var mailHint = isLauncher ? GetMailHint() : null;
        if (isLauncher)
        {
            _mailShown = mailHint;
        }

        return new RenderOptions
        {
            RoutinePick = routinePick,
            TerminalWidth = renderWidth,
            TerminalHeight = height,
            MaxContentWidth = ComputeContentWidth(renderWidth),
            Use256Colors = use256,
            CachedUrls = isLauncher ? null : GetMergedCachedUrls(),
            CacheProgress = preloadProgress,
            StatusMessage = navContext.StatusMessage,
            PodcastButtonState = isLauncher ? 0 : GetPodcastButtonState(),
            PodcastProgressFraction = isLauncher ? 0 : (ActiveListSend()?.Percent ?? 0) / 100.0,
            AudioIndicator = GetAudioIndicator(),
            NetworkNotice = GetNetworkNotice(),
            PodcastArticleCount = isLauncher ? 0 : GetPodcastArticleCount(),
            PodcastFeedUrl = isLauncher ? null : ActiveListSend()?.Targets?.FeedUrl,
            PodcastNotPublishedWhy = isLauncher ? null : ActiveListSend()?.Targets?.NotPublishedWhy,
            CacheUsagePercent = isLauncher ? 0 : GetCacheUsagePercent(),
            LayoutVariantLabel = isLauncher ? null : GetLayoutVariantLabel(),
            LayoutVariant = _layoutVariantProvider.GetCurrentVariant(navContext.ViewMode),
            MissingCookieDomains = isLauncher
                ? null
                : _preloadService.GetMissingPaywalledCookieDomains(
                    navContext.CurrentPage?.Url),
            ShowSetupHint = HasIncompleteSetup(),
            ShowExtensionHint = isLauncher && !CommandHandlers.BrowserExtensionCard.AnyConnected(),
            ScheduledRunBadge = isLauncher ? GetScheduledRunBadge() : null,
            ReadingListItemCount = isLauncher ? GetReadingListItemCount() : null,
            RoutinesHint = isLauncher ? GetRoutinesHint() : null,
            OpenDocuments = isLauncher ? _documentShelf.Count : 0,
            MailHint = mailHint,
            RequiredAction = requiredAction,
            KeyCue = keyCue,
            ShowPreloadDetail = _commandContext.IsPreloadDetailVisible,
            BrowserDocked = browserDocked,
            ContentLeftOffset = contentLeftOffset,
            ShellPane = _shellChannel is not null && _shellChannel.IsConnected,
            UiMode = uiMode,
            UiModeVariant = uiModeVariant,
        };
    }

    /// <summary>
    /// workspace-wyvga.6: the link tree's pick-mode overlay, or null unless a routine
    /// pick session is active.
    /// </summary>
    private RoutinePickView? BuildRoutinePickView()
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var session = scope.ServiceProvider.GetService<Scheduling.RoutinePickSession>();
            if (session is not { Active: true })
            {
                return null;
            }

            var picks = session.Picks;
            var sections = picks.Values.Count(p => p.TakeMode != Domain.Enums.Scheduling.TakeMode.Slots);
            var slots = picks.Values.Where(p => p.TakeMode == Domain.Enums.Scheduling.TakeMode.Slots).Sum(p => p.Positions.Count);
            var badges = BuildSlotBadges(scope.ServiceProvider, session);
            return new RoutinePickView
            {
                BadgeFor = url => badges.TryGetValue(url, out var b) ? b : null,
                Eyebrow = Scheduling.RoutineText.Eyebrow(session.RoutineName),
                FooterHint = Scheduling.RoutineText.PickFooter(sections, slots),
                ChipFor = (title, count) =>
                {
                    var found = picks.TryGetValue(title, out var pick);
                    return (Scheduling.RoutineText.Chip(found ? pick : null, count), found);
                },
            };
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// workspace-wyvga.7: for every section with a Slots pick, resolves its WholeSection list ONCE against
    /// today's links and maps picked position to the URL now holding it (badges follow POSITIONS).
    /// </summary>
    private Dictionary<string, string> BuildSlotBadges(IServiceProvider sp, Scheduling.RoutinePickSession session)
    {
        var badges = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var resolver = sp.GetService<Application.Interfaces.Scheduling.ISectionResolver>();
        if (resolver is null || session.Config is null || !session.Picks.Values.Any(p => p.TakeMode == Domain.Enums.Scheduling.TakeMode.Slots))
        {
            return badges;
        }

        foreach (var step in session.ToSteps().Where(s => s.TakeMode == Domain.Enums.Scheduling.TakeMode.Slots))
        {
            var list = resolver.Resolve(
                session.Config,
                session.TodaysLinks,
                step with { TakeMode = Domain.Enums.Scheduling.TakeMode.WholeSection, TakeCount = null, Positions = [] });
            foreach (var pos in step.Positions)
            {
                if (pos >= 1 && pos <= list.Items.Count)
                {
                    badges[list.Items[pos - 1].Url] = Scheduling.RoutineText.SlotBadge(pos, step.SectionName);
                }
            }
        }

        return badges;
    }

    /// <summary>
    /// workspace-0jxo: pushes the launcher URL bar's in-progress buffer + cursor
    /// to the shell's HTML launcher pane on each keystroke, reusing the same
    /// view-model builder the grid render uses (URL bar focused ⇒ selectedIndex
    /// -1, with the typed buffer attached). Fire-and-forget and a no-op without a
    /// live shell; never throws into the input loop.
    /// </summary>
    private Task SendLauncherUrlTypingAsync(string buffer, int cursor)
    {
        if (_shellChannel is null || !_shellChannel.IsConnected)
        {
            return Task.CompletedTask;
        }

        var options = GetCurrentRenderOptions();
        if (_commandContext.LauncherOptionsOverride is { } over)
        {
            options = over(options);
        }

        var bookmarks = _commandContext.Bookmarks
            ?? Array.Empty<Domain.Entities.Bookmarks.Bookmark>();
        var state = UI.Renderers.LauncherRenderer.BuildViewState(
            bookmarks,
            selectedIndex: -1,
            options,
            new LauncherUrlTyping { Buffer = buffer, Cursor = cursor });
        return _shellChannel.SendLauncherStateAsync(true, state);
    }

    /// <summary>
    /// Returns the live non-expired saved-item count for the Reading List, used
    /// by the launcher tile's subtitle (workspace-fbcn). Counts only items within
    /// the same TTL the purge uses (<see cref="ReadingListExpiryHours"/>) so the
    /// subtitle never shows a stale total for items that have since expired
    /// (workspace-hlzy). Backed by a single COUNT query — no row materialization —
    /// so the sync wait over SQLite is sub-millisecond. On failure (DB unavailable
    /// etc.) returns 0 so the empty-state copy renders rather than letting the
    /// launcher fail to render.
    /// </summary>
    private int GetReadingListItemCount()
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var collections = scope.ServiceProvider.GetRequiredService<ICollectionService>();
            return collections
                .CountReadingListItemsAsync(TimeSpan.FromHours(ReadingListExpiryHours))
                .GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to read Reading List item count for launcher subtitle");
            return 0;
        }
    }

    /// <summary>The launcher Routines tile hint (workspace-wyvga.3); falls back to the empty-state copy on failure.</summary>
    private string GetRoutinesHint()
    {
        var now = DateTimeOffset.Now;
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var store = scope.ServiceProvider
                .GetRequiredService<Application.Interfaces.Scheduling.IScheduleStore>();
            var recipes = store.GetAllAsync().GetAwaiter().GetResult();
            return Scheduling.RoutineText.LauncherHint(recipes, now);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to read routines for launcher hint");
            return Scheduling.RoutineText.LauncherHint([], now);
        }
    }

    /// <summary>
    /// workspace-frpl.13 (B11) — the launcher badge for unacknowledged scheduled-run
    /// failures/recoveries (null when nothing needs attention). Read on each launcher
    /// frame so a run that finished while the user was away surfaces on next focus.
    /// </summary>
    private void WatchRoutineRuns()
    {
        if (_routineRunTracker is not null)
        {
            return;
        }

        try
        {
            using var scope = _scopeFactory.CreateScope();
            _routineRunTracker = scope.ServiceProvider
                .GetService<Application.Interfaces.Scheduling.IRoutineRunTracker>();
            if (_routineRunTracker is not null)
            {
                _lastActiveRoutineRuns = _routineRunTracker.Active.Count;
                _routineRunTracker.Changed += OnRoutineRunChanged;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to watch routine runs for launcher repaint");
        }
    }

    /// <summary>workspace-ifd19: follows what was sent to audio, so every view's one line about it stays true.</summary>
    private void WatchAudioSends()
    {
        if (_audioSends is not null)
        {
            return;
        }

        try
        {
            using var scope = _scopeFactory.CreateScope();
            _audioSends = scope.ServiceProvider.GetService<CommandHandlers.AudioSends>();
            if (_audioSends is not null)
            {
                _audioSends.Changed += OnAudioChanged;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to watch audio sends");
        }
    }

    private void UnwatchAudioSends()
    {
        if (_audioSends is not null)
        {
            _audioSends.Changed -= OnAudioChanged;
            _audioSends = null;
        }
    }

    private void OnAudioChanged(object? sender, EventArgs e) => _audioChanged = true;

    /// <summary>The one line about audio that every view shows (see <see cref="CommandHandlers.AudioText.Indicator"/>).</summary>
    private string? GetAudioIndicator()
    {
        WatchAudioSends();
        return _audioSends is null ? null : CommandHandlers.AudioText.Indicator(_audioSends.All());
    }

    /// <summary>The send that is narrating (or waiting to narrate) the list on screen; null when none.</summary>
    private CommandHandlers.AudioSend? ActiveListSend()
    {
        if (_audioSends is null
            || _navigationService.CurrentContext.ViewMode != ViewMode.CollectionItems
            || _navigationService.ActiveCollection is not { } list)
        {
            return null;
        }

        return _audioSends.Pending(list.Id);
    }

    /// <summary>
    /// Called on the main loop's idle tick: says, once, that a send ended, and repaints the view
    /// when its line about audio would read differently. Returns true when it repainted.
    /// </summary>
    private async Task<bool> ShowAudioChangesAsync(CancellationToken cancellationToken)
    {
        if (_audioSends is null)
        {
            return false;
        }

        var ended = _audioSends.TakeUnannounced();
        if (ended.Count > 0)
        {
            _navigationService.Announce(
                null,
                CommandHandlers.AudioText.Ended(ended[^1]),
                ttl: TimeSpan.FromSeconds(8),
                shortText: CommandHandlers.AudioText.EndedShort(ended[^1]));
        }
        else if (!_audioChanged)
        {
            return false;
        }

        _audioChanged = false;
        var line = CommandHandlers.AudioText.Indicator(_audioSends.All());
        if (ended.Count == 0 && string.Equals(line, _audioShown, StringComparison.Ordinal))
        {
            return false;
        }

        _audioShown = line;
        await RenderCurrentPageAsync(GetCurrentRenderOptions(), cancellationToken).ConfigureAwait(false);
        return true;
    }

    private void UnwatchRoutineRuns()
    {
        if (_routineRunTracker is not null)
        {
            _routineRunTracker.Changed -= OnRoutineRunChanged;
            _routineRunTracker = null;
        }
    }

    private void OnRoutineRunChanged(object? sender, EventArgs e)
    {
        var count = _routineRunTracker?.Active.Count ?? 0;
        if (count < _lastActiveRoutineRuns)
        {
            _routineRunEnded = true;
        }

        _lastActiveRoutineRuns = count;
    }

    private string? GetScheduledRunBadge()
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var repo = scope.ServiceProvider
                .GetService<Application.Interfaces.Scheduling.IScheduledRunRepository>();
            if (repo is null)
            {
                return null;
            }

            var unacked = repo.GetUnacknowledgedFinishedRunsAsync().GetAwaiter().GetResult();
            return Scheduling.ScheduledRunBadge.Describe(unacked);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to read scheduled-run badge for launcher");
            return null;
        }
    }

    private int ComputeContentWidth(int terminalWidth)
    {
        var min = Math.Min(MinContentWidth, terminalWidth - 2);

        if (_commandContext.ContentWidthOverride.HasValue)
        {
            return Math.Clamp(
                Math.Min(_commandContext.ContentWidthOverride.Value, terminalWidth - 2),
                min,
                MaxContentWidth);
        }

        // In reader view, use the layout variant to determine content width
        var isReaderView = _navigationService.CurrentContext.ViewMode == ViewMode.Readable;
        if (isReaderView)
        {
            var variant = _layoutVariantProvider.GetCurrentVariant(ViewMode.Readable);
            var readerWidth = variant switch
            {
                "FullWidth" => terminalWidth - 2,
                "Narrow" => Math.Min(50, terminalWidth - 2),
                _ => Math.Min(60, terminalWidth - 2), // Comfortable (default) — narrow for tighter, more readable lines
            };
            return Math.Clamp(readerWidth, min, MaxContentWidth);
        }

        return Math.Clamp(terminalWidth - 2, min, MaxContentWidth);
    }

    private bool IsNarratorConfigured()
    {
        if (!_narratorResolved)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                _narrator = scope.ServiceProvider.GetService<IPodcastNarrator>();
            }
            catch
            {
                // Podcast services may not be registered
            }

            _narratorResolved = true;
        }

        return _narrator?.IsConfigured ?? false;
    }

    /// <summary>
    /// Returns the union of page-cached URLs and article-cached URLs from preloading.
    /// Used by renderers to show cache indicators for collection items.
    /// </summary>
    private double GetCacheUsagePercent()
    {
        var stats = _pageCache.GetStats();
        return stats?.UsagePercent ?? 0;
    }

    private string? GetLayoutVariantLabel()
    {
        var mode = _navigationService.CurrentContext.ViewMode;
        var total = _layoutVariantProvider.GetTotalVariants(mode);
        if (total <= 1)
        {
            return null;
        }

        var variant = _layoutVariantProvider.GetCurrentVariant(mode);
        var index = _layoutVariantProvider.GetCurrentIndex(mode) + 1; // 1-based
        return $"{variant} {index}/{total}";
    }

    private IReadOnlySet<string> GetMergedCachedUrls()
    {
        var pageCachedUrls = _pageCache.GetCachedUrls();
        var articleCachedUrls = _preloadService.GetArticleCachedUrls();

        if (articleCachedUrls.Count == 0)
        {
            return pageCachedUrls;
        }

        var merged = new HashSet<string>(pageCachedUrls);
        merged.UnionWith(articleCachedUrls);
        return merged;
    }

    /// <summary>
    /// Returns the podcast button state integer for RenderOptions.
    /// 0=Idle, 2=Disabled, 3=Unconfigured, 4=Selected, 5=Generating.
    /// </summary>
    private int GetPodcastButtonState()
    {
        // Generating state takes priority — the list on screen is being narrated or waits in line
        if (ActiveListSend() is not null)
        {
            return 5; // Generating
        }

        // Empty collections → Disabled (dimmed/inactive button)
        if (_navigationService.CurrentContext.ViewMode == ViewMode.CollectionItems
            && _navigationService.ActiveCollection is { } col
            && col.Items.Count == 0)
        {
            return 2; // Disabled
        }

        if (_navigationService.CurrentContext.ViewMode == ViewMode.CollectionItems
            && _navigationService.CollectionItemSelectedIndex == -1)
        {
            return 4; // Selected
        }

        return IsNarratorConfigured() ? 0 : 3; // Idle or Unconfigured
    }

    /// <summary>
    /// Returns the number of articles in the active collection for podcast CTA metadata display.
    /// </summary>
    private int GetPodcastArticleCount()
    {
        if (_navigationService.CurrentContext.ViewMode == ViewMode.CollectionItems
            && _navigationService.ActiveCollection is { } col)
        {
            return col.Items.Count;
        }

        return 0;
    }
}
