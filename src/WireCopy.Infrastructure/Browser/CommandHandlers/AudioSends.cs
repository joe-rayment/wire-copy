// Licensed under the MIT License. See LICENSE in the repository root.

using Microsoft.Extensions.Logging;
using WireCopy.Application.DTOs.Podcast;
using WireCopy.Application.Interfaces.Podcast;
using WireCopy.Domain.Entities.Collections;
using WireCopy.Infrastructure.Podcast;
using WireCopy.Infrastructure.Podcast.AudioEngine;

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>
/// workspace-ifd19 — everything sent to audio, narrated one at a time behind the screens.
/// <c>p</c> puts a send here and returns at once: nothing about the narration belongs to a
/// screen, so the user carries on reading while it runs, a second <c>p</c> lines up instead of
/// being refused, and the audio page (Shift+P) only ever looks at what is here.
/// </summary>
internal sealed class AudioSends
{
    /// <summary>How many finished sends are kept for the audio page.</summary>
    private const int Kept = 12;

    private readonly IPodcastOrchestrator _orchestrator;
    private readonly IPodcastNarrator _narrator;
    private readonly IAudioEngineLauncher _launcher;
    private readonly IPodcastGenerationGate _gate;
    private readonly ILogger<AudioSends> _logger;
    private readonly TimeProvider _clock;
    private readonly object _lock = new();
    private readonly List<AudioSend> _sends = new();
    private bool _draining;

    public AudioSends(
        IPodcastOrchestrator orchestrator,
        IPodcastNarrator narrator,
        IAudioEngineLauncher launcher,
        IPodcastGenerationGate gate,
        ILogger<AudioSends> logger,
        TimeProvider? clock = null)
    {
        _orchestrator = orchestrator;
        _narrator = narrator;
        _launcher = launcher;
        _gate = gate;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Raised, on whatever thread the change happened, when a send is added, moves on or ends.</summary>
    public event EventHandler? Changed;

    /// <summary>Everything sent, newest first.</summary>
    /// <returns>A copy of the list.</returns>
    public IReadOnlyList<AudioSend> All()
    {
        lock (_lock)
        {
            return _sends.AsEnumerable().Reverse().ToList();
        }
    }

    /// <summary>The send being worked on now; null when none is.</summary>
    /// <returns>The live send.</returns>
    public AudioSend? Live()
    {
        lock (_lock)
        {
            return _sends.Find(s => s.IsLive);
        }
    }

    /// <summary>How many sends wait in line ahead of <paramref name="send"/> (the live one counts).</summary>
    /// <param name="send">A send in the line.</param>
    /// <returns>The count.</returns>
    public int Ahead(AudioSend send)
    {
        lock (_lock)
        {
            var at = _sends.IndexOf(send);
            return at < 0 ? 0 : _sends.Take(at).Count(s => !s.IsFinished);
        }
    }

    /// <summary>Whether this list is being narrated now or waits in line.</summary>
    /// <param name="listId">The list's id.</param>
    /// <returns>The send, or null.</returns>
    public AudioSend? Pending(Guid listId)
    {
        lock (_lock)
        {
            return _sends.Find(s => !s.IsFinished && s.Collection.Id == listId);
        }
    }

    /// <summary>
    /// Whether the same thing is already being narrated or waits in line: the same list, or the
    /// same stories in the same order (a second <c>p</c> on a story is a slip, not a second episode).
    /// </summary>
    /// <param name="collection">What is about to be sent.</param>
    /// <returns>The send already there, or null.</returns>
    public AudioSend? Pending(Collection collection)
    {
        var urls = collection.Items.Select(i => i.Url).ToList();
        lock (_lock)
        {
            return _sends.Find(s => !s.IsFinished
                && (s.Collection.Id == collection.Id || s.Collection.Items.Select(i => i.Url).SequenceEqual(urls, StringComparer.Ordinal)));
        }
    }

    /// <summary>Puts a send in the line and starts the line when it is idle.</summary>
    /// <param name="collection">What to narrate.</param>
    /// <param name="title">The episode's name.</param>
    /// <returns>The send.</returns>
    public AudioSend Enqueue(Collection collection, string title)
    {
        ArgumentNullException.ThrowIfNull(collection);
        var send = new AudioSend
        {
            Collection = collection,
            Title = title,
            StoryCount = collection.Items.Count,
            SentAt = _clock.GetLocalNow(),
            State = AudioSendState.Queued,
        };

        bool start;
        lock (_lock)
        {
            _sends.Add(send);
            var finished = _sends.Where(s => s.IsFinished).ToList();
            foreach (var old in finished.Take(Math.Max(0, finished.Count - Kept)))
            {
                _sends.Remove(old);
            }

            start = !_draining;
            _draining = true;
        }

        _logger.LogInformation("Sent to audio: '{Title}' ({Stories} stories)", title, send.StoryCount);
        if (start)
        {
            _ = Task.Run(DrainAsync);
        }

        Raise();
        return send;
    }

    /// <summary>Stops a send: one in line leaves the line, the live one is cancelled.</summary>
    /// <param name="id">The send.</param>
    /// <returns>True when there was something to stop.</returns>
    public bool Cancel(Guid id)
    {
        AudioSend? send;
        lock (_lock)
        {
            send = _sends.Find(s => s.Id == id);
            if (send is null || send.IsFinished)
            {
                return false;
            }

            send.CancelRequested = true;
            if (send.State == AudioSendState.Queued)
            {
                send.State = AudioSendState.Cancelled;
                send.FinishedAt = _clock.GetLocalNow();
                send.Announced = true;
                send.Seen = true;
            }
        }

        try
        {
            send.Cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // It ended between the check and the cancel.
        }

        _logger.LogInformation("Audio send stopped by the user: '{Title}'", send.Title);
        Raise();
        return true;
    }

    /// <summary>The user has looked at the audio page: finished sends no longer need pointing at.</summary>
    public void MarkSeen()
    {
        var changed = false;
        lock (_lock)
        {
            foreach (var send in _sends.Where(s => s.IsFinished && !s.Seen))
            {
                send.Seen = true;
                send.Announced = true;
                changed = true;
            }
        }

        if (changed)
        {
            Raise();
        }
    }

    /// <summary>Finished sends the app has not yet said anything about; each is returned once.</summary>
    /// <returns>The sends, oldest first.</returns>
    public IReadOnlyList<AudioSend> TakeUnannounced()
    {
        lock (_lock)
        {
            var fresh = _sends.Where(s => s.IsFinished && !s.Announced).ToList();
            foreach (var send in fresh)
            {
                send.Announced = true;
            }

            return fresh;
        }
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            AudioSend? next;
            lock (_lock)
            {
                next = _sends.Find(s => s.State == AudioSendState.Queued);
                if (next is null)
                {
                    _draining = false;
                    return;
                }

                next.State = AudioSendState.GettingReady;
            }

            Raise();
            await RunAsync(next).ConfigureAwait(false);
            next.Cts.Dispose();
            Raise();
        }
    }

    private async Task RunAsync(AudioSend send)
    {
        var ct = send.Cts.Token;
        try
        {
            // Narration runs in audio-engine: ask it whether it is up (a local one that is down
            // is started), before anything is collected.
            var status = await NarratorPreflight.EnsureReadyAsync(_narrator, _launcher, ct).ConfigureAwait(false);
            if (!status.Ready)
            {
                Fail(send, string.IsNullOrWhiteSpace(status.Message) ? "audio-engine isn't ready." : status.Message);
                return;
            }

            // One narration at a time, routines included: wait for the other one, never refuse.
            if (_gate.IsHeld)
            {
                send.WaitingFor = "another narration to finish";
                Raise();
            }

            using var lease = await _gate.AcquireAsync(ct).ConfigureAwait(false);
            send.WaitingFor = null;

            try
            {
                send.Targets = await _orchestrator.ResolveTargetsAsync(send.Collection, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not work out where the episode '{Title}' will go", send.Title);
            }

            if (send.Targets?.NotPublishedWhy is { Length: > 0 } why)
            {
                _logger.LogWarning("'{Title}' will be saved on this computer and NOT published: {Why}", send.Title, why);
            }

            send.StartedAt = _clock.GetLocalNow();
            send.State = AudioSendState.Running;
            Raise();

            var progress = new SyncProgress<PodcastProgress>(p =>
            {
                send.Observe(p);
                Raise();
            });
            var result = await _orchestrator.GeneratePodcastAsync(send.Collection, progress, ct).ConfigureAwait(false);
            send.Result = result;
            send.FinishedAt = _clock.GetLocalNow();
            if (result.Success)
            {
                send.State = AudioSendState.Done;
                _logger.LogInformation(
                    "Audio ready: '{Title}' at {Path}{Feed}",
                    send.Title,
                    result.LocalFilePath,
                    string.IsNullOrWhiteSpace(result.FeedUrl) ? " (not published)" : " (published)");
            }
            else
            {
                Fail(send, result.ErrorMessage ?? "Unknown error");
            }
        }
        catch (OperationCanceledException)
        {
            send.FinishedAt = _clock.GetLocalNow();
            send.State = AudioSendState.Cancelled;

            // The user stopped it and knows: nothing to point at afterwards.
            send.Announced = true;
            send.Seen = true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Audio send '{Title}' failed", send.Title);
            Fail(send, ex.Message);
        }
    }

    private void Fail(AudioSend send, string why)
    {
        send.Error = why;
        send.FinishedAt = _clock.GetLocalNow();
        send.State = AudioSendState.Failed;
        _logger.LogWarning("Audio send '{Title}' made no episode: {Why}", send.Title, why);
    }

    private void Raise()
    {
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            // A screen's handler must never end the narration.
            _logger.LogDebug(ex, "An audio-send listener threw");
        }
    }
}
