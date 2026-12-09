// Licensed under the MIT License. See LICENSE in the repository root.

using System.Globalization;
using System.Net.Sockets;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using WireCopy.Application.Interfaces;

namespace WireCopy.Infrastructure.Mail;

/// <summary>
/// workspace-ja1oc — Wire Copy reads the mail account itself: shortly after the app starts,
/// then every five minutes while it is open, and at once when asked. Each look signs in over
/// an encrypted connection, opens the folder READ-ONLY, takes every message that arrived since
/// the last look and signs out. Nothing in the mailbox is ever changed. What goes wrong is
/// kept as one plain sentence for the Mail page and the home footer, never only in the log.
/// </summary>
internal sealed class MailCollector : IDisposable
{
    /// <summary>A message larger than this is listed and left: a newsletter is never this big, an attachment is.</summary>
    private const long TooLargeBytes = 10L * 1024 * 1024;

    private static readonly TimeSpan DefaultEvery = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FirstLookAfter = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ServerPatience = TimeSpan.FromSeconds(30);

    private readonly IUserSettingsStore _settings;
    private readonly MailStore _store;
    private readonly ILogger<MailCollector> _logger;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private readonly object _lock = new();
    private TaskCompletionSource _wake = NewWake();
    private MailStatus _status = new();
    private bool _started;

    /// <summary>
    /// The account (a digest of it) whose sign-in the server refused. The clock does not send
    /// that name and password again: providers lock an account that keeps trying a wrong
    /// password. A changed account, or the user asking for a look, tries again.
    /// </summary>
    private string? _refused;

    public MailCollector(IUserSettingsStore settings, MailStore store, ILogger<MailCollector> logger, TimeProvider? clock = null)
    {
        _settings = settings;
        _store = store;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        Every = EveryFromEnvironment() ?? DefaultEvery;
    }

    /// <summary>Raised, on whatever thread it happened, when <see cref="Status"/> changes.</summary>
    public event EventHandler? Changed;

    /// <summary>Raised once for every message that was kept (not for one that was left alone).</summary>
    public event EventHandler<MailItem>? Arrived;

    /// <summary>How long between looks.</summary>
    public TimeSpan Every { get; }

    /// <summary>What reading mail last came to.</summary>
    public MailStatus Status
    {
        get
        {
            lock (_lock)
            {
                return _status;
            }
        }
    }

    /// <summary>Starts reading mail in the background. Safe to call again.</summary>
    public void Start()
    {
        lock (_lock)
        {
            if (_started)
            {
                return;
            }

            _started = true;
        }

        _ = Task.Run(() => LoopAsync(_stop.Token));
    }

    /// <summary>Looks at the mailbox now instead of at the next five-minute mark.</summary>
    public void CheckNow()
    {
        lock (_lock)
        {
            _wake.TrySetResult();
        }
    }

    /// <summary>One look at the mailbox. Looks never overlap: a second caller waits for the first.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <param name="asked">True when the user asked for this look (or just saved the account); false when the clock did.</param>
    /// <returns>The status after the look.</returns>
    public async Task<MailStatus> CheckOnceAsync(CancellationToken ct, bool asked = true)
    {
        await _oneAtATime.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var account = MailAccount.Load(_settings);
            if (account is null)
            {
                _refused = null;
                return Set(new MailStatus());
            }

            var watching = $"{account.Address} · {account.Folder}";
            var digest = Digest(account);
            if (!asked && string.Equals(_refused, digest, StringComparison.Ordinal))
            {
                // The server said no to exactly this name and password: the page already says so, and it is not sent again.
                return Status;
            }

            Set(Status with { SetUp = true, Checking = true, Watching = watching });
            try
            {
                var (mark, folderProblem) = await CollectAsync(account, ct).ConfigureAwait(false);
                if (folderProblem is not null)
                {
                    _logger.LogWarning("Mail could not be read: {Problem}", folderProblem);
                    return Set(Status with { SetUp = true, Checking = false, Watching = watching, Problem = folderProblem });
                }

                _refused = null;
                return Set(new MailStatus
                {
                    SetUp = true,
                    Watching = watching,
                    LastChecked = _clock.GetLocalNow(),
                    LeftAlone = mark?.LeftAlone ?? 0,
                });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Set(Status with { Checking = false });
                throw;
            }
            catch (Exception ex) when (IsMailFailure(ex))
            {
                var problem = SayProblem(ex, account);
                _refused = ex is AuthenticationException ? digest : null;

                // The kind and the server's own words: never the password, never mail text.
                _logger.LogWarning("Mail could not be read ({Kind}): {Problem}", ex.GetType().Name, problem);
                return Set(Status with { SetUp = true, Checking = false, Watching = watching, Problem = problem });
            }
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        try
        {
            _stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already stopped.
        }

        _stop.Dispose();
        _oneAtATime.Dispose();
    }

    /// <summary>The sentence shown for a failure.</summary>
    /// <param name="ex">What was thrown.</param>
    /// <param name="account">The account being read.</param>
    /// <returns>One plain sentence (two when the provider needs a special password).</returns>
    internal static string SayProblem(Exception ex, MailAccount account)
    {
        switch (ex)
        {
            case AuthenticationException:
                var hint = MailAccount.PasswordHint(account.Server);
                return $"The mail server refused the sign-in for {account.Address}." + (hint is null ? " Check the name and the password." : " " + hint);
            case SslHandshakeException:
                return $"The encrypted connection to {account.Server} could not be trusted, so the password was not sent.";
            case NotSupportedException:
                return $"{account.Server} offers no encrypted connection on port {account.Port}, so the password was not sent. The usual port is {MailAccount.DefaultPort}.";
            case SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain }:
                return $"There is no mail server called {account.Server}. Check its name.";
            case SocketException or IOException or TimeoutException or OperationCanceledException:
                return $"Could not reach {account.Server} on port {account.Port}. Wire Copy will try again.";
            default:
                return $"The mail server answered in a way Wire Copy did not expect: {FirstLine(ex.Message)}";
        }
    }

    private static bool IsMailFailure(Exception ex) =>
        ex is AuthenticationException or SslHandshakeException or NotSupportedException or SocketException
            or IOException or TimeoutException or OperationCanceledException or ProtocolException or CommandException
            or ServiceNotConnectedException or ServiceNotAuthenticatedException;

    private static string FirstLine(string text)
    {
        var line = text.Split('\n', 2)[0].Trim();
        return line.Length <= 160 ? line : line[..160] + "…";
    }

    private static TimeSpan? EveryFromEnvironment() =>
        int.TryParse(Environment.GetEnvironmentVariable("WIRECOPY_MAIL_EVERY_SECONDS"), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : null;

    private static TaskCompletionSource NewWake() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A digest that changes when anything about the sign-in changes; the password itself is not kept a second time.</summary>
    private static string Digest(MailAccount account) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(account.Key + "\n" + account.Password)));

    private static string NewId() => Guid.NewGuid().ToString("N")[..16];

    private async Task LoopAsync(CancellationToken ct)
    {
        var wait = Every < FirstLookAfter ? Every : FirstLookAfter;
        while (!ct.IsCancellationRequested)
        {
            Task wake;
            lock (_lock)
            {
                wake = _wake.Task;
            }

            try
            {
                await Task.WhenAny(Task.Delay(wait, _clock, ct), wake).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var asked = wake.IsCompleted;
                lock (_lock)
                {
                    _wake = NewWake();
                }

                await CheckOnceAsync(ct, asked).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Whatever it was, mail is read again at the next mark; and the page says so.
                _logger.LogError("Reading mail failed unexpectedly ({Kind})", ex.GetType().Name);
                Set(Status with { Checking = false, Problem = "Reading mail failed unexpectedly. Wire Copy will try again." });
            }

            wait = Every;
        }
    }

    private async Task<(MailboxMark? Mark, string? FolderProblem)> CollectAsync(MailAccount account, CancellationToken ct)
    {
        using var client = new ImapClient();
        client.Timeout = (int)ServerPatience.TotalMilliseconds;

        // The password only ever travels encrypted: 993 is TLS from the first byte, any other
        // port must upgrade (STARTTLS) before sign-in or the look ends. No plain fallback.
        var secure = account.Port == MailAccount.DefaultPort ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;
        await client.ConnectAsync(account.Server, account.Port, secure, ct).ConfigureAwait(false);
        try
        {
            await client.AuthenticateAsync(account.Address, account.Password, ct).ConfigureAwait(false);
            var (folder, folderProblem) = await OpenFolderAsync(client, account, ct).ConfigureAwait(false);
            if (folder is null)
            {
                return (null, folderProblem);
            }

            var mark = _store.GetMark();
            if (mark is null || mark.Key != account.Key || mark.UidValidity != folder.UidValidity)
            {
                // First look at this folder: what is already there is counted and left alone,
                // so pointing Wire Copy at a full inbox narrates none of it.
                var last = folder.UidNext is { } next
                    ? next.Id - 1
                    : (await folder.SearchAsync(MailKit.Search.SearchQuery.All, ct).ConfigureAwait(false)).Select(u => u.Id).DefaultIfEmpty(0u).Max();
                mark = new MailboxMark(account.Key, folder.UidValidity, last, folder.Count, _clock.GetLocalNow());
                _store.SetMark(mark);
                _logger.LogInformation("Mail: watching a folder from now on; {Count} messages already there are left alone", folder.Count);
                return (mark, null);
            }

            if (folder.UidNext is { } upcoming && upcoming.Id <= mark.LastUid + 1)
            {
                return (mark, null);
            }

            var range = new UniqueIdRange(new UniqueId(mark.LastUid + 1), UniqueId.MaxValue);
            var request = new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Size | MessageSummaryItems.Envelope | MessageSummaryItems.InternalDate);
            var summaries = await folder.FetchAsync(range, request, ct).ConfigureAwait(false);

            // "n:*" always answers with the newest message, even when it is older than n.
            foreach (var summary in summaries.Where(s => s.UniqueId.Id > mark.LastUid).OrderBy(s => s.UniqueId.Id))
            {
                await TakeAsync(folder, summary, account, ct).ConfigureAwait(false);
                mark = mark with { LastUid = summary.UniqueId.Id };
                _store.SetMark(mark);
            }

            return (mark, null);
        }
        finally
        {
            await QuietlyDisconnectAsync(client).ConfigureAwait(false);
        }
    }

    private async Task TakeAsync(IMailFolder folder, IMessageSummary summary, MailAccount account, CancellationToken ct)
    {
        var messageId = summary.Envelope?.MessageId ?? string.Empty;
        if (messageId.Length > 0 && _store.HasTaken(messageId))
        {
            return;
        }

        var received = summary.InternalDate ?? summary.Envelope?.Date ?? _clock.GetLocalNow();
        var envelopeFrom = summary.Envelope?.From?.Mailboxes.FirstOrDefault();
        var item = new MailItem
        {
            Id = NewId(),
            MessageId = messageId,
            Uid = summary.UniqueId.Id,
            Title = MailMessageReader.StripSubjectPrefixes(summary.Envelope?.Subject) is { Length: > 0 } subject ? subject : "(no subject)",
            Sender = envelopeFrom?.Name is { Length: > 0 } name ? name : envelopeFrom?.Address ?? "Unknown sender",
            SenderAddress = envelopeFrom?.Address ?? string.Empty,
            ReceivedAt = received,
            ListId = Guid.NewGuid(),
        };

        // Who it is from and how big it is are known before a byte of it is downloaded.
        if (!account.Accepts(item.SenderAddress))
        {
            Keep(item with { Audio = MailAudioState.NotTaken, AudioDetail = "its sender is not on your list" }, string.Empty);
            return;
        }

        if (summary.Size is { } size && size > TooLargeBytes)
        {
            Keep(item with { Audio = MailAudioState.NotTaken, AudioDetail = $"too large ({size / (1024 * 1024)} MB)" }, string.Empty);
            return;
        }

        // Fetching can fail because the connection did (that ends this look, and the message is
        // fetched again at the next one). Making sense of what was fetched is another matter: mail
        // is written by strangers, and one message Wire Copy cannot read must not stop the ones
        // after it, now or at any later look.
        MimeKit.MimeMessage message;
        try
        {
            message = await folder.GetMessageAsync(summary.UniqueId, ct).ConfigureAwait(false);
        }
        catch (FormatException ex)
        {
            LeaveUnreadable(item, ex);
            return;
        }

        MailText text;
        try
        {
            text = MailMessageReader.Read(message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            LeaveUnreadable(item, ex);
            return;
        }

        if (text.Paragraphs.Count == 0)
        {
            Keep(item with { Title = text.Title, Sender = text.Sender, Audio = MailAudioState.NotTaken, AudioDetail = "there are no words in it" }, string.Empty);
            return;
        }

        var kept = item with { Title = text.Title, Sender = text.Sender, Words = text.Words, Audio = MailAudioState.Kept };
        Keep(kept, text.Text);
        try
        {
            Arrived?.Invoke(this, kept);
        }
        catch (Exception ex)
        {
            _logger.LogError("A kept mail could not be passed on ({Kind})", ex.GetType().Name);
        }
    }

    private void LeaveUnreadable(MailItem item, Exception ex)
    {
        _logger.LogWarning("A message could not be read ({Kind}); it is listed and left alone", ex.GetType().Name);
        Keep(item with { Audio = MailAudioState.NotTaken, AudioDetail = "Wire Copy could not read it" }, string.Empty);
    }

    private void Keep(MailItem item, string text)
    {
        _store.Add(item, text);
        _logger.LogInformation("Mail: '{Title}' — {Outcome}", item.Title, item.Audio == MailAudioState.NotTaken ? $"left alone: {item.AudioDetail}" : $"kept ({item.Words} words)");
    }

    private async Task<(IMailFolder? Folder, string? Problem)> OpenFolderAsync(ImapClient client, MailAccount account, CancellationToken ct)
    {
        IMailFolder folder;
        try
        {
            folder = string.Equals(account.Folder, MailAccount.DefaultFolder, StringComparison.OrdinalIgnoreCase)
                ? client.Inbox
                : await client.GetFolderAsync(account.Folder, ct).ConfigureAwait(false);
        }
        catch (FolderNotFoundException)
        {
            var names = new List<string>();
            try
            {
                if (client.PersonalNamespaces.Count > 0)
                {
                    var all = await client.GetFoldersAsync(client.PersonalNamespaces[0], cancellationToken: ct).ConfigureAwait(false);
                    names.AddRange(all.Select(f => f.FullName).Where(n => n.Length > 0).Order(StringComparer.OrdinalIgnoreCase).Take(12));
                }
            }
            catch (Exception ex) when (ex is ProtocolException or CommandException or IOException)
            {
                _logger.LogDebug("Could not list the mailbox's folders ({Kind})", ex.GetType().Name);
            }

            return (null, names.Count == 0
                ? $"There is no folder called \"{account.Folder}\" in this mailbox."
                : $"There is no folder called \"{account.Folder}\" in this mailbox. It has: {string.Join(", ", names)}.");
        }

        // Read-only: looking at a message does not mark it read, and nothing can be moved or deleted.
        await folder.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);
        return (folder, null);
    }

    private async Task QuietlyDisconnectAsync(ImapClient client)
    {
        try
        {
            if (client.IsConnected)
            {
                using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await client.DisconnectAsync(true, patience.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ProtocolException or CommandException or OperationCanceledException or ObjectDisposedException)
        {
            _logger.LogDebug("Signing out of the mail server did not finish cleanly ({Kind})", ex.GetType().Name);
        }
    }

    private MailStatus Set(MailStatus status)
    {
        lock (_lock)
        {
            _status = status;
        }

        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "A mail-status listener threw");
        }

        return status;
    }
}
