// Licensed under the MIT License. See LICENSE in the repository root.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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

    /// <summary>The Mail page: what Wire Copy took from the mailbox it reads.</summary>
    private async Task OpenMailAsync(CancellationToken cancellationToken)
    {
        await CommandHandlers.MailCommandHandler.OpenPageAsync(_commandContext, cancellationToken).ConfigureAwait(false);
        Console.Write("\x1b[2J\x1b[H");
        _lineCacheManager.InvalidateLineCache();
        await RenderCurrentPageAsync(GetCurrentRenderOptions(), cancellationToken).ConfigureAwait(false);
    }
}
