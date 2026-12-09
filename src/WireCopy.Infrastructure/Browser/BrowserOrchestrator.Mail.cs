// Licensed under the MIT License. See LICENSE in the repository root.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WireCopy.Application.DTOs.Browser;
using WireCopy.Domain.Entities.Browser;
using WireCopy.Domain.Enums.Browser;
using WireCopy.Domain.ValueObjects.Browser;
using WireCopy.Infrastructure.Mail;

namespace WireCopy.Infrastructure.Browser;

/// <summary>
/// Mail in (workspace-ja1oc): Wire Copy reads a mail account by itself while it is open, and
/// g m lists what it took. Only this interactive session starts the reading — a routine run in
/// another process never does — and the home footer always carries one line about it.
/// </summary>
public partial class BrowserOrchestrator
{
    private MailCollector? _mail;
    private MailStore? _mailStore;
    private MailAudio? _mailAudio;
    private volatile bool _mailChanged;
    private string? _mailShown;

    /// <summary>
    /// The page a kept mail is read on: its title, who wrote it and the paragraphs that were
    /// kept. It has no HTML, no links and no web address; null when its words are gone.
    /// </summary>
    private static Page? BuildMailPage(MailItem item, string? text)
    {
        var paragraphs = MailArticles.Body(item.Title, text);
        if (paragraphs.Count == 0)
        {
            return null;
        }

        var content = ReadableContent.Create(
            item.Title,
            string.Join("\n\n", paragraphs),
            paragraphs,
            author: string.IsNullOrWhiteSpace(item.Sender) ? null : item.Sender,
            publishedDate: item.ReceivedAt.LocalDateTime);
        var page = Page.Create(item.Url, string.Empty, new PageMetadata { Title = item.Title });
        page.SetReadableContent(content);
        page.SetClassification(PageClassification.Article);
        return page;
    }

    /// <summary>Starts reading mail in the background. With no account typed in yet, each look ends at once.</summary>
    private void StartMail()
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            _mailStore = scope.ServiceProvider.GetService<MailStore>();
            _mail = scope.ServiceProvider.GetService<MailCollector>();
            if (_mail is null || _mailStore is null)
            {
                return;
            }

            _mail.Changed += OnMailChanged;
            _mailStore.Changed += OnMailChanged;

            // Before the first look: a mail that arrives is sent to audio at once, and one that
            // was still waiting when the app last closed is sent again now.
            _mailAudio = scope.ServiceProvider.GetService<MailAudio>();
            _mailAudio?.Start();
            _mail.Start();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            _logger.LogWarning("Reading mail could not start ({Kind})", ex.GetType().Name);
            _navigationService.SetStatusMessage("Mail is not being read: it could not be started", TimeSpan.FromSeconds(8));
        }
    }

    private void UnwatchMail()
    {
        if (_mail is not null)
        {
            _mail.Changed -= OnMailChanged;
        }

        if (_mailStore is not null)
        {
            _mailStore.Changed -= OnMailChanged;
        }

        _mailAudio?.Dispose();
    }

    private void OnMailChanged(object? sender, EventArgs e) => _mailChanged = true;

    /// <summary>What the home footer says beside g m; null when mail was never set up.</summary>
    private string? GetMailHint() =>
        _mail is null || _mailStore is null ? null : CommandHandlers.MailPage.HomeHint(_mail.Status, _mailStore.Items());

    /// <summary>
    /// Called on the main loop's idle tick: when mail arrived, or reading it started to fail,
    /// while the home screen sat idle, its footer line is redrawn. Returns true when it repainted.
    /// </summary>
    private async Task<bool> ShowMailChangesAsync(CancellationToken cancellationToken)
    {
        if (!_mailChanged)
        {
            return false;
        }

        _mailChanged = false;
        var hint = GetMailHint();
        if (string.Equals(hint, _mailShown, StringComparison.Ordinal) || !_navigationService.InLauncherMode)
        {
            return false;
        }

        await RenderCurrentPageAsync(GetCurrentRenderOptions(), cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>The Mail page: what Wire Copy took from the mailbox it reads. Enter there opens a mail in the reader.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <param name="select">The mail to light when the page opens; null lights the newest.</param>
    private async Task OpenMailAsync(CancellationToken cancellationToken, string? select = null)
    {
        var open = await CommandHandlers.MailCommandHandler.OpenPageAsync(_commandContext, select, cancellationToken).ConfigureAwait(false);
        Console.Write("\x1b[2J\x1b[H");
        _lineCacheManager.InvalidateLineCache();
        if (open is not null)
        {
            ShowMail(open);
        }

        await RenderCurrentPageAsync(GetCurrentRenderOptions(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Puts a kept mail on screen in the reader, from the store. Says so in one line when it is no longer kept.</summary>
    private void ShowMail(string id)
    {
        var item = _mailStore?.Find(id);
        var page = item is null ? null : BuildMailPage(item, _mailStore?.TextOf(id));
        if (page is null)
        {
            _navigationService.SetStatusMessage("That mail is no longer kept", TimeSpan.FromSeconds(6));
            return;
        }

        CancelBackgroundLoad();
        _qualityRetryTask = null;
        _qualityRetryUrl = null;
        var mode = _navigationService.CurrentContext.ViewMode;
        if (mode is ViewMode.CollectionItems or ViewMode.CollectionList)
        {
            _navigationService.SaveCollectionReturnPoint();
        }

        _navigationService.NavigateTo(page);
        _navigationService.SetViewMode(ViewMode.Readable);
        _navigationService.SetCacheInfo(false, null);
        _lineCacheManager.InvalidateLineCache();
    }

    /// <summary>
    /// The gate every command passes while a kept mail is on screen. Back goes back to the Mail
    /// page with that mail lit; what would need a web address is refused in one line. True when
    /// the command was dealt with here.
    /// </summary>
    private async Task<bool> TryHandleMailCommandAsync(NavigationCommand command, RenderOptions options, CancellationToken cancellationToken)
    {
        var page = _navigationService.CurrentPage;
        if (MailItem.IdOf(page?.Url) is not { } id || _navigationService.CurrentContext.ViewMode != ViewMode.Readable)
        {
            return false;
        }

        if (command.Type == CommandType.GoBack && !_commandContext.IsPreloadDetailVisible)
        {
            LeaveMail(page!.Url);
            await OpenMailAsync(cancellationToken, id).ConfigureAwait(false);
            return true;
        }

        if (MailCommandPolicy.IsAllowed(command.Type))
        {
            return false;
        }

        _navigationService.SetStatusMessage(MailCommandPolicy.Refusal(command.Type), TimeSpan.FromSeconds(6));
        await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Takes a kept mail off the screen and out of the history: the view is where the user was before it.</summary>
    private void LeaveMail(string url)
    {
        StopReadAloud();
        if (!_navigationService.TryRestoreCollectionReturnPoint())
        {
            if (_navigationService.CanGoBack)
            {
                _navigationService.GoBack();
            }
            else
            {
                _navigationService.ClearHistory();
                _navigationService.EnterLauncher();
            }
        }

        _navigationService.ForgetPage(url); // Back parks a page on the forward side; a kept mail is reached from the Mail page
        _lineCacheManager.InvalidateLineCache();
    }
}
