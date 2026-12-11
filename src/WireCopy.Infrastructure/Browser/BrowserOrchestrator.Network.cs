// Licensed under the MIT License. See LICENSE in the repository root.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WireCopy.Application.Interfaces;
using WireCopy.Application.Interfaces.Network;
using WireCopy.Domain.Enums.Browser;

namespace WireCopy.Infrastructure.Browser;

/// <summary>
/// Availability (workspace-5i3dy): as the app loads it checks that this computer can look up
/// website names, and again as each page load starts. While it cannot, the start screen carries
/// one line saying so, a load in progress says so instead of "Loading...", and a load that fails
/// gives that as its reason instead of the browser's "Timeout 30000ms exceeded".
/// </summary>
public partial class BrowserOrchestrator
{
    /// <summary>A bad answer this recent is the reason for a failed load without asking again.</summary>
    private static readonly TimeSpan NetworkAnswerIsFresh = TimeSpan.FromSeconds(30);

    private INetworkAvailability? _network;
    private bool _networkWatchTried;
    private volatile bool _networkChanged;
    private string? _networkShown;

    /// <summary>The start screen's line while websites cannot be reached; null when they can. The first call starts the check.</summary>
    private string? GetNetworkNotice()
    {
        WatchNetwork();
        return _network?.Last?.Notice;
    }

    /// <summary>What a load in progress says instead of its stage while websites cannot be reached; null when they can.</summary>
    private string? GetNetworkLoadStage() => _network?.Last?.Reason;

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

    private void OnNetworkChanged(object? sender, EventArgs e) => _networkChanged = true;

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

    /// <summary>Asks about one site as its load starts, without holding the load up; the answer lands in the loading line.</summary>
    private void CheckAvailabilityFor(string url)
    {
        WatchNetwork();
        if (_network is not { } network)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await network.CheckAsync([url]).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Availability check for {Url} failed", url);
            }
        });
    }

    /// <summary>
    /// Called on the main loop's idle tick: repaints the start screen when its line about
    /// availability would read differently. Returns true when it repainted.
    /// </summary>
    private async Task<bool> ShowNetworkChangesAsync(CancellationToken cancellationToken)
    {
        if (!_networkChanged)
        {
            return false;
        }

        _networkChanged = false;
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
