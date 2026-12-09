// Licensed under the MIT License. See LICENSE in the repository root.

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WireCopy.Domain.Entities.Collections;
using WireCopy.Infrastructure.Browser.CommandHandlers;
using WireCopy.Infrastructure.Configuration;
using WireCopy.Infrastructure.Podcast;

namespace WireCopy.Infrastructure.Mail;

/// <summary>
/// workspace-ja1oc — a kept mail becomes an episode without anyone pressing a key. Each mail
/// that arrives is put in the same line <c>p</c> uses (<see cref="AudioSends"/>), one episode
/// per mail, and what becomes of it is written on the item, so the Mail page can say where it
/// stands and a mail that was still waiting when the app closed is sent again when it opens.
/// </summary>
/// <remarks>
/// A mail is always sent as the same one-item list under the same id (<see cref="ListFor"/>).
/// The audio engine tells jobs apart by that id, the title and the text, so a repeat send
/// (after a restart, or <c>p</c> on the Mail page) is the same job: one episode, not two.
/// </remarks>
internal sealed class MailAudio : IDisposable
{
    private readonly MailStore _store;
    private readonly MailCollector _collector;
    private readonly MailArticles _articles;
    private readonly AudioSends _sends;
    private readonly ILogger<MailAudio> _logger;
    private readonly int _minimumWords;
    private readonly object _lock = new();
    private bool _started;

    public MailAudio(
        MailStore store,
        MailCollector collector,
        MailArticles articles,
        AudioSends sends,
        IOptions<PodcastConfiguration> podcast,
        ILogger<MailAudio> logger)
    {
        ArgumentNullException.ThrowIfNull(podcast);
        _store = store;
        _collector = collector;
        _articles = articles;
        _sends = sends;
        _logger = logger;
        _minimumWords = podcast.Value.MinimumWordCount;
    }

    /// <summary>The fewest words a mail needs to be read aloud.</summary>
    public int MinimumWords => _minimumWords;

    /// <summary>The list a kept mail is narrated from: that mail alone, under the id it always has.</summary>
    /// <param name="item">The kept mail.</param>
    /// <returns>A list that is never saved; its name is the episode's name.</returns>
    public static Collection ListFor(MailItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var name = AudioText.Short(item.Title, 90);
        if (!string.IsNullOrWhiteSpace(item.Sender) && item.Sender != "Unknown sender")
        {
            name += " · " + AudioText.Short(item.Sender, 40);
        }

        var list = Collection.CreateWithId(item.ListId == Guid.Empty ? Guid.NewGuid() : item.ListId, name);
        list.AddItem(item.Url, item.Title);
        return list;
    }

    /// <summary>
    /// Starts sending: every mail that arrives from now on, and every mail that was waiting or
    /// being narrated when the app last closed. Safe to call again.
    /// </summary>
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

        _collector.Arrived += OnArrived;
        _sends.Changed += OnSendsChanged;

        // Oldest first, so the episodes reach the feed in the order the mail came.
        foreach (var item in _store.Items().Where(i => i.Audio is MailAudioState.Waiting or MailAudioState.Narrating).Reverse())
        {
            TrySend(item);
        }
    }

    /// <summary>How many words of a mail would be read aloud (its headline is not counted twice).</summary>
    /// <param name="item">The kept mail.</param>
    /// <returns>The count; zero when its words are gone.</returns>
    public int WordsToRead(MailItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return _articles.Find(item.Url)?.WordCount ?? 0;
    }

    /// <summary>
    /// Puts a kept mail in the audio line. A mail too short to read aloud is marked so and not
    /// sent; one already in the line is not put there twice.
    /// </summary>
    /// <param name="item">The kept mail.</param>
    /// <returns>The send; null when the mail was not sent.</returns>
    public AudioSend? Send(MailItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Audio == MailAudioState.NotTaken)
        {
            return null;
        }

        var words = WordsToRead(item);
        if (words < _minimumWords)
        {
            _store.Update(item.Id, i => i with { Audio = MailAudioState.TooShort, AudioDetail = null, Percent = 0 });
            _logger.LogInformation("Mail: '{Title}' is too short to read aloud ({Words} words, the least is {Min})", item.Title, words, _minimumWords);
            return null;
        }

        var list = ListFor(item);
        var send = _sends.Pending(list) ?? _sends.Enqueue(list, list.Name);
        Follow();
        return send;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _collector.Arrived -= OnArrived;
        _sends.Changed -= OnSendsChanged;
    }

    private void OnArrived(object? sender, MailItem item) => TrySend(item);

    private void OnSendsChanged(object? sender, EventArgs e) => Follow();

    private void TrySend(MailItem item)
    {
        try
        {
            Send(item);
        }
        catch (Exception ex)
        {
            // The mail is kept either way; the Mail page says what became of the send.
            _logger.LogError("A kept mail could not be sent to audio ({Kind})", ex.GetType().Name);
            _store.Update(item.Id, i => i with { Audio = MailAudioState.Failed, AudioDetail = "it could not be put in the audio line", Percent = 0 });
        }
    }

    /// <summary>Writes on each kept mail where its send stands. The newest send of a mail is the one that counts.</summary>
    private void Follow()
    {
        lock (_lock)
        {
            var sends = _sends.All();
            if (sends.Count == 0)
            {
                return;
            }

            var items = _store.Items();
            var looked = new HashSet<Guid>();
            foreach (var send in sends)
            {
                if (!looked.Add(send.Collection.Id))
                {
                    continue;
                }

                var item = items.FirstOrDefault(i => i.ListId == send.Collection.Id);
                if (item is not null)
                {
                    Write(item, send);
                }
            }
        }
    }

    private void Write(MailItem item, AudioSend send)
    {
        MailAudioState state;
        string? detail = null;
        var percent = 0;
        switch (send.State)
        {
            case AudioSendState.Queued or AudioSendState.GettingReady:
                state = MailAudioState.Waiting;
                detail = send.WaitingFor;
                break;
            case AudioSendState.Running:
                state = MailAudioState.Narrating;
                percent = send.Percent;
                break;
            case AudioSendState.Done when send.Published:
                state = MailAudioState.InFeed;
                detail = send.Result?.FeedTitle;
                percent = 100;
                break;
            case AudioSendState.Done:
                state = MailAudioState.Saved;
                detail = send.Targets?.NotPublishedWhy is { Length: > 0 } known ? known : PublishingText.WhyFrom(send.Result?.PublicationNote);
                percent = 100;
                break;
            case AudioSendState.Failed:
                state = MailAudioState.Failed;
                detail = string.IsNullOrWhiteSpace(send.Error) ? "audio-engine gave no reason" : send.Error;
                break;
            default:
                // Stopped on the audio page: it is kept, and p sends it again.
                state = MailAudioState.Kept;
                detail = "stopped";
                break;
        }

        _store.Update(item.Id, i => i with { Audio = state, AudioDetail = detail, Percent = percent });
    }
}
