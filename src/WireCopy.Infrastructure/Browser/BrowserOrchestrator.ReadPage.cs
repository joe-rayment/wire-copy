// <copyright file="BrowserOrchestrator.ReadPage.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using WireCopy.Application.DTOs.Browser;
using WireCopy.Domain.Entities.Browser;
using WireCopy.Domain.Enums.Browser;

namespace WireCopy.Infrastructure.Browser;

/// <summary>
/// Pages read aloud: a web address dragged onto the window from a browser, or a saved
/// address (.webloc) dropped on the window or the app icon. The page is loaded fresh, its
/// body found as it is laid out (<see cref="LayoutBody"/>), shown in the reader, and read
/// aloud from where its text starts — or from where the address's #fragment points —
/// while the person follows along in their own browser. A page that stops at a gate (a
/// sign-in, a CAPTCHA) shows the gate with the live-page key cued, and is read as soon as
/// it gets through. Nothing here logs the address.
/// </summary>
public partial class BrowserOrchestrator
{
    // The address of the page to read aloud once it is on screen; null when none waits.
    private string? _readWhenLoaded;

    private void OnPageToReadWaiting() => _documentSignal.TrySetResult();

    /// <summary>True while the page at <paramref name="url"/> waits to be read aloud.</summary>
    private bool IsToBeRead(string? url) =>
        url != null && string.Equals(_readWhenLoaded, url, StringComparison.Ordinal);

    /// <summary>
    /// Starts loading the page the shell handed over to be read aloud. Called at the top of
    /// the main loop, next to the documents. True when there was one.
    /// </summary>
    private bool ReadWaitingPage(RenderOptions options, CancellationToken cancellationToken)
    {
        if (_shellChannel == null || !_shellChannel.TryTakePageToRead(out var url))
        {
            return false;
        }

        StopReadAloud();
        CancelHumanActionWatcher();
        CancelBackgroundLoad();
        _qualityRetryTask = null;
        _qualityRetryUrl = null;
        _preloadService.Pause();

        // Always fresh, never from a cache: the body is found in the page as it is laid out
        // now, and a cached copy carries no layout.
        _readWhenLoaded = url;
        ShowSkeletonPage(url);
        _navigationService.SetActivity("load", "Loading the page to read it aloud…", priority: 0);
        StartBackgroundLoad(url, options, cancellationToken);
        return true;
    }

    /// <summary>
    /// The page that was to be read aloud is on screen: into the reader with it, and the
    /// voice starts — with the headline, or at the paragraph the address points at.
    /// </summary>
    private async Task ReadIfAskedAsync(string url, RenderOptions options, CancellationToken cancellationToken)
    {
        if (!IsToBeRead(url))
        {
            return;
        }

        _readWhenLoaded = null;
        var page = _navigationService.CurrentPage;
        if (page?.ReadableContent is not { } content || !page.HasReadableContent())
        {
            _navigationService.SetStatusMessage("Nothing on this page to read aloud", TimeSpan.FromSeconds(6));
            await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_navigationService.CurrentContext.ViewMode != ViewMode.Readable)
        {
            _navigationService.SetViewMode(ViewMode.Readable);
            _lineCacheManager.InvalidateLineCache();
        }

        await StartReadAloudAsync(options, cancellationToken, content.StartParagraph).ConfigureAwait(false);
    }

    /// <summary>
    /// The page goes to the reader when it is an article, or when it is to be read aloud.
    /// </summary>
    private bool OpensInReader(Page page, string? url) =>
        page.HasReadableContent() && (page.Classification == PageClassification.Article || IsToBeRead(url));
}
