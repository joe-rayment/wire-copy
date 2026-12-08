// Licensed under the MIT License. See LICENSE in the repository root.

using WireCopy.Application.DTOs.Podcast;
using WireCopy.Domain.Entities.Collections;

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>
/// One thing sent to audio with <c>p</c> (workspace-ifd19): a story, a marked handful of stories,
/// the article being read, or a whole list. Written by the worker in <see cref="AudioSends"/>,
/// read by the screens; every change raises <see cref="AudioSends.Changed"/>.
/// </summary>
internal sealed class AudioSend
{
    private readonly object _sync = new();
    private readonly PodcastProgressAggregator _aggregator = new();

    public Guid Id { get; } = Guid.NewGuid();

    /// <summary>Gets what is narrated: a real list, or a list made up for this send alone.</summary>
    public required Collection Collection { get; init; }

    /// <summary>Gets the episode's name.</summary>
    public required string Title { get; init; }

    public required int StoryCount { get; init; }

    public required DateTimeOffset SentAt { get; init; }

    public AudioSendState State { get; internal set; }

    /// <summary>Gets what the send is waiting for while <see cref="AudioSendState.GettingReady"/>; null when nothing.</summary>
    public string? WaitingFor { get; internal set; }

    public DateTimeOffset? StartedAt { get; internal set; }

    public DateTimeOffset? FinishedAt { get; internal set; }

    public PodcastProgress? Progress { get; internal set; }

    /// <summary>Gets where the episode goes; known once the send starts.</summary>
    public PodcastTargets? Targets { get; internal set; }

    public PodcastResult? Result { get; internal set; }

    /// <summary>Gets why no episode was made (<see cref="AudioSendState.Failed"/>).</summary>
    public string? Error { get; internal set; }

    public bool CancelRequested { get; internal set; }

    /// <summary>Gets a value indicating whether the user has opened the audio page since this send finished.</summary>
    public bool Seen { get; internal set; }

    /// <summary>Gets a value indicating whether the app has said, once, that this send finished.</summary>
    public bool Announced { get; internal set; }

    public bool IsFinished => State is AudioSendState.Done or AudioSendState.Failed or AudioSendState.Cancelled;

    public bool IsLive => State is AudioSendState.GettingReady or AudioSendState.Running;

    /// <summary>Gets a value indicating whether an episode was made and reached a podcast feed.</summary>
    public bool Published => State == AudioSendState.Done && !string.IsNullOrWhiteSpace(Result?.FeedUrl);

    /// <summary>Gets the whole send's progress, 0 to 100.</summary>
    public int Percent
    {
        get
        {
            lock (_sync)
            {
                return (int)Math.Round(Math.Clamp(_aggregator.GlobalPercent, 0.0, 1.0) * 100);
            }
        }
    }

    /// <summary>Gets how long the rest is expected to take; null when not known yet.</summary>
    public TimeSpan? Eta
    {
        get
        {
            lock (_sync)
            {
                return Progress?.Remaining ?? _aggregator.Eta;
            }
        }
    }

    internal CancellationTokenSource Cts { get; } = new();

    internal void Observe(PodcastProgress progress)
    {
        lock (_sync)
        {
            _aggregator.Observe(progress);
            Progress = progress;
        }
    }
}
