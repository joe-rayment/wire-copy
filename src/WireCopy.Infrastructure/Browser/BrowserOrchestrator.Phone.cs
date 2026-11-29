// <copyright file="BrowserOrchestrator.Phone.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WireCopy.Application.DTOs.Browser;
using WireCopy.Domain.Enums.Browser;
using WireCopy.Infrastructure.Phone;

namespace WireCopy.Infrastructure.Browser;

/// <summary>
/// Collecting from a phone (workspace-20vcl): g p shows how the phone hands over what it
/// saved, and what has arrived. Once this computer has been used with a phone, every
/// session also refreshes its card in iCloud Drive and watches the inbox from the start.
/// </summary>
public partial class BrowserOrchestrator
{
    private volatile PhoneInbox? _phoneInbox;
    private int _phoneSeen;

    private Task OpenPhoneTillAsync(CancellationToken cancellationToken) =>
        CommandHandlers.PhoneTillScreen.OpenAsync(_commandContext, cancellationToken);

    /// <summary>
    /// On a computer already used with a phone: collect what arrived while the app was
    /// closed, keep watching, and make sure the phone still has this computer's card.
    /// Off the UI thread - the folders involved can sit behind a macOS permission prompt -
    /// and never before the feature was first used, so nobody is asked for anything they
    /// did not turn on.
    /// </summary>
    private void StartPhoneCollection()
    {
        _ = Task.Run(() =>
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var inbox = scope.ServiceProvider.GetService<PhoneInbox>();
                _phoneInbox = inbox;
                if (inbox is null || !inbox.StartIfInUse())
                {
                    return;
                }

                using var identity = TillIdentity.LoadOrCreate(TillIdentity.DefaultPath(), Environment.MachineName);
                var published = PhonePublisher.Publish(identity, PhoneCloudFolder.Find());
                if (published.Outcome == PhonePublisher.Outcome.Failed)
                {
                    _navigationService.SetStatusMessage(published.Problem!, TimeSpan.FromSeconds(8));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                _logger.LogWarning("Phone collection could not start ({Kind})", ex.GetType().Name);
            }
        });
    }

    /// <summary>
    /// The inbox works in the background and nothing else redraws an idle screen: when a
    /// page was filed (or left, or the folder could not be read) since the last look, show
    /// it now - the line in the status bar, and the page itself when the Reading List is up.
    /// </summary>
    /// <returns>True when the screen was redrawn.</returns>
    private async Task<bool> ShowPhoneArrivalsAsync(RenderOptions options, CancellationToken cancellationToken)
    {
        var version = _phoneInbox?.Version ?? 0;
        if (version == _phoneSeen)
        {
            return false;
        }

        _phoneSeen = version;
        if (_navigationService.CurrentContext.ViewMode is ViewMode.CollectionItems or ViewMode.CollectionList)
        {
            await RefreshCollectionsAsync(cancellationToken).ConfigureAwait(false);
        }

        await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
        return true;
    }
}
