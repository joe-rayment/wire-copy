// Licensed under the MIT License. See LICENSE in the repository root.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WireCopy.Application.DTOs.Browser;
using WireCopy.Application.Interfaces;
using WireCopy.Application.Interfaces.Network;
using WireCopy.Domain.Enums.Browser;

namespace WireCopy.Infrastructure.Browser;

/// <summary>
/// Availability (workspace-5i3dy): as the app loads it checks that this computer can look up
/// website names, and again as each page load starts. While it cannot, the start screen carries
/// one line saying so, a load in progress says what it is waiting for, and a load that fails
/// gives that as its reason instead of the browser's "Timeout 30000ms exceeded".
/// <para>Recovery (workspace-5do18): a page that could not load for a network reason loads by
/// itself once websites can be reached again, the way a browser's error page does.</para>
/// </summary>
public partial class BrowserOrchestrator
{
    /// <summary>A bad answer this recent is the reason for a failed load without asking again.</summary>
    private static readonly TimeSpan NetworkAnswerIsFresh = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a load waits to hear whether names can be looked up before it starts anyway:
    /// long enough for a dead lookup to be noticed (4 s) and replaced by the public one.
    /// </summary>
    private static readonly TimeSpan LoadWaitsForAnswer = TimeSpan.FromSeconds(6);

    private INetworkAvailability? _network;
    private bool _networkWatchTried;
    private volatile bool _networkChanged;
    private string? _networkShown;

    /// <summary>When the verdict last changed, in ticks (read and written from different threads).</summary>
    private long _networkChangedAtTicks;

    /// <summary>When the load now running, or last run, began.</summary>
    private DateTimeOffset _loadBeganAt;

    /// <summary>The page whose failure box is showing for a network reason, and what it was drawn with; null otherwise.</summary>
    private string? _networkFailedUrl;
    private RenderOptions? _networkFailedOptions;

    /// <summary>The page already loaded again by itself after a failure, so one that keeps failing ends on its failure box.</summary>
    private string? _loadedAgainUrl;

    /// <summary>The start screen's line while websites cannot be reached; null when they can. The first call starts the check.</summary>
    private string? GetNetworkNotice()
    {
        WatchNetwork();
        return _network?.Last?.Notice;
    }

    /// <summary>What a load in progress says instead of its stage while websites cannot be reached; null when they can.</summary>
    private string? GetNetworkLoadStage() => _network?.Last?.Waiting;

    private void WatchNetwork()
    {
        if (_networkWatchTried)
        {
            return;
        }

        _networkWatchTried = true;
        try
        {
            using var scope = _scopeFactory.CreateScope();
            _network = scope.ServiceProvider.GetService<INetworkAvailability>();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to watch network availability");
        }

        if (_network is null)
        {
            return;
        }

        _network.Changed += OnNetworkChanged;
        _ = CheckAvailabilityAtLoadAsync(_network);
    }

    private void UnwatchNetwork()
    {
        if (_network is not null)
        {
            _network.Changed -= OnNetworkChanged;
        }
    }

    private void OnNetworkChanged(object? sender, EventArgs e)
    {
        Interlocked.Exchange(ref _networkChangedAtTicks, DateTimeOffset.UtcNow.UtcTicks);
        _networkChanged = true;
    }

    /// <summary>The check made as the app loads: the names of the sites on the start screen, off the main loop.</summary>
    private async Task CheckAvailabilityAtLoadAsync(INetworkAvailability network)
    {
        try
        {
            var sites = new List<string?>();
            await using (var scope = _scopeFactory.CreateAsyncScope())
            {
                if (scope.ServiceProvider.GetService<IBookmarkService>() is { } bookmarks)
                {
                    sites.AddRange((await bookmarks.GetAllBookmarksAsync().ConfigureAwait(false)).Select(b => b.Url));
                }
            }

            await network.CheckAsync(sites).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Availability check at load failed");
        }
    }

    /// <summary>
    /// Asks about one site as its load starts; the answer lands in the loading line. The task ends
    /// when the answer is in, or after <see cref="LoadWaitsForAnswer"/>, whichever is first, and never throws.
    /// <para>workspace-39bia: the load waits for it. A working lookup answers in milliseconds and
    /// the page load then finds the name already looked up. A lookup that is not answering is
    /// replaced by the public one inside this wait, so the load begins on a lookup that works. A
    /// load begun on the dead one stays held by it for its full 30 s even after the switch: the
    /// browser makes a second attempt at the same site wait behind the first one's lookup (seen in
    /// its own network log, 11 Dec 2026).</para>
    /// </summary>
    private Task CheckAvailabilityFor(string url)
    {
        WatchNetwork();
        if (_network is not { } network)
        {
            return Task.CompletedTask;
        }

        // Already known to be unreachable: asking again is how a recovery is noticed, but the load does not
        // wait for an answer that takes 4 s to say "still not".
        var wait = network.Last is { IsOk: false } ? TimeSpan.Zero : LoadWaitsForAnswer;
        return Task.Run(async () =>
        {
            try
            {
                await network.CheckAsync([url]).WaitAsync(wait).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Still asking: the load goes ahead, and the answer lands in the loading line when it comes.
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Availability check for {Url} failed", url);
            }
        });
    }

    /// <summary>
    /// Called on the main loop's idle tick: loads again the page whose failure box is showing once
    /// websites can be reached, and repaints the start screen when its line about availability
    /// would read differently. Returns true when it did either.
    /// </summary>
    private async Task<bool> ShowNetworkChangesAsync(RenderOptions options, CancellationToken cancellationToken)
    {
        if (!_networkChanged)
        {
            return false;
        }

        _networkChanged = false;

        // workspace-5do18: the failure box for a network reason is still on screen and the network is back.
        if (_networkFailedUrl is { } failedUrl && _network?.Last is { IsOk: true })
        {
            var again = _networkFailedOptions ?? options;
            ForgetNetworkFailure();
            if (!HasActiveBackgroundLoad() && _navigationService.CurrentPage is { IsSkeleton: true } current && current.Url == failedUrl)
            {
                _logger.LogInformation("Websites can be reached again: loading {Url:l} again", failedUrl);
                LoadAgain(failedUrl, again, cancellationToken);
                return true;
            }
        }

        var line = _network?.Last?.Notice;
        if (string.Equals(line, _networkShown, StringComparison.Ordinal))
        {
            return false;
        }

        _networkShown = line;
        if (_navigationService.CurrentContext.ViewMode != ViewMode.Launcher)
        {
            return false;
        }

        await RenderCurrentPageAsync(GetCurrentRenderOptions(), cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// workspace-5do18: whether a load that just failed is worth one more try straight away: the
    /// failure reads like network trouble, websites can be reached now, and that became so while
    /// this load was already waiting (it began on a lookup that has since been replaced or restored).
    /// </summary>
    private bool NetworkCameBackDuringLoad(string message, string url)
    {
        if (!INetworkAvailability.LooksLikeNetworkTrouble(message)
            || _network?.Last is not { IsOk: true }
            || string.Equals(_loadedAgainUrl, url, StringComparison.Ordinal))
        {
            return false;
        }

        return Interlocked.Read(ref _networkChangedAtTicks) > _loadBeganAt.UtcTicks;
    }

    /// <summary>Starts the same load again on the loading screen that is still showing.</summary>
    private void LoadAgain(string url, RenderOptions options, CancellationToken cancellationToken)
    {
        _loadedAgainUrl = url;
        _preloadService.Pause();
        _navigationService.SetActivity("load", "Loading...", priority: 0);
        StartBackgroundLoad(url, options, cancellationToken, again: true);
    }

    /// <summary>Remembers that the failure box now showing for this page has a network reason.</summary>
    private void RememberNetworkFailure(string message, string url, RenderOptions options)
    {
        if (_network?.Last is { IsOk: false } && INetworkAvailability.LooksLikeNetworkTrouble(message))
        {
            _networkFailedUrl = url;
            _networkFailedOptions = options;
        }
    }

    private void ForgetNetworkFailure()
    {
        _networkFailedUrl = null;
        _networkFailedOptions = null;
    }

    /// <summary>
    /// The reason to show for a load that failed: when the failure reads like network trouble and
    /// this computer cannot reach websites, that; otherwise the failure's own text.
    /// </summary>
    private async Task<string> ExplainLoadFailureAsync(string message, string url, CancellationToken cancellationToken)
    {
        WatchNetwork();
        if (_network is not { } network || !INetworkAvailability.LooksLikeNetworkTrouble(message))
        {
            return message;
        }

        try
        {
            var last = network.Last;
            var answer = last is { IsOk: false } && DateTimeOffset.UtcNow - last.CheckedAt < NetworkAnswerIsFresh
                ? last
                : await network.CheckAsync([url], cancellationToken).ConfigureAwait(false);
            return answer.Reason ?? message;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Availability check after a failed load of {Url} failed", url);
            return message;
        }
    }
}
