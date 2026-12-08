// Licensed under the MIT License. See LICENSE in the repository root.

using WireCopy.Application.DTOs.Podcast;

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>The words for things sent to audio (workspace-ifd19): the indicator every view shows, and what is said in passing.</summary>
internal static class AudioText
{
    /// <summary>The key that opens the audio page, as it is written for the user.</summary>
    public const string PageKey = "Shift+P";

    /// <summary>Said when <c>p</c> is pressed where there is nothing to send.</summary>
    public const string NothingToSend = "p sends to audio: light a story (or mark several with Space), open an article, or open a list";

    /// <summary>The same, for a status line too narrow for it (the reader beside the live page is about 60 columns).</summary>
    public const string NothingToSendShort = "p: nothing to send here";

    /// <summary><see cref="Sent"/> for a narrow status line.</summary>
    public const string SentShort = "♫ sent to audio";

    /// <summary>
    /// The one line every view shows about audio: what is being narrated and how far, how many
    /// wait in line, and what finished since the audio page was last opened. Null when there is
    /// nothing to say.
    /// </summary>
    /// <param name="all">Every send, newest first.</param>
    /// <returns>The indicator, or null.</returns>
    public static string? Indicator(IReadOnlyList<AudioSend> all)
    {
        var parts = new List<string>();
        var live = all.FirstOrDefault(s => s.IsLive);
        var queued = all.Count(s => s.State == AudioSendState.Queued);
        if (live is not null)
        {
            parts.Add("♫ " + LiveWords(live));
        }

        if (queued > 0)
        {
            parts.Add(live is null ? $"♫ {queued} in line" : $"{queued} in line");
        }

        var unseen = all.Where(s => s.IsFinished && !s.Seen).ToList();
        var failed = unseen.Count(s => s.State == AudioSendState.Failed);
        var unpublished = unseen.Count(s => s.State == AudioSendState.Done && !s.Published);
        var ready = unseen.Count(s => s.Published);
        if (failed > 0)
        {
            parts.Add(failed == 1 ? "✗ audio failed" : $"✗ {failed} audio sends failed");
        }

        if (unpublished > 0)
        {
            parts.Add(unpublished == 1 ? "⚠ audio saved, not published" : $"⚠ {unpublished} saved, not published");
        }

        if (ready > 0)
        {
            var words = ready == 1 ? "audio ready" : $"{ready} episodes ready";
            parts.Add(parts.Count == 0 ? "♫ " + words : words);
        }

        return parts.Count == 0 ? null : string.Join(" · ", parts) + " · " + PageKey;
    }

    /// <summary>What the send being worked on is doing, in two or three words.</summary>
    /// <param name="send">The live send.</param>
    /// <returns>The words.</returns>
    public static string LiveWords(AudioSend send)
    {
        if (send.CancelRequested)
        {
            return "stopping";
        }

        if (send.State == AudioSendState.GettingReady)
        {
            return send.WaitingFor is null ? "getting ready" : "waiting its turn";
        }

        return send.Progress is { } p ? $"{PhaseWord(p.Phase)} {send.Percent}%" : "starting";
    }

    public static string PhaseWord(PodcastPhase phase) => phase switch
    {
        PodcastPhase.CachingContent => "collecting",
        PodcastPhase.GeneratingAudio => "narrating",
        PodcastPhase.AssemblingAudio => "putting together",
        PodcastPhase.Publishing => "publishing",
        _ => "working",
    };

    /// <summary>Said, where the user is, the moment something is sent.</summary>
    /// <param name="send">The send.</param>
    /// <param name="ahead">How many are ahead of it in line.</param>
    /// <returns>The line.</returns>
    public static string Sent(AudioSend send, int ahead)
    {
        var what = send.StoryCount == 1 ? Short(send.Title) : $"{send.StoryCount} stories";
        var line = ahead > 0 ? $" · {ahead} ahead of it" : string.Empty;
        return $"♫ Sent to audio: {what}{line} · keep reading, {PageKey} shows it";
    }

    /// <summary>Said once, where the user is, when a send ends.</summary>
    /// <param name="send">The finished send.</param>
    /// <returns>The line.</returns>
    public static string Ended(AudioSend send) => send.State switch
    {
        AudioSendState.Done when send.Published => $"♫ Audio ready: {Short(send.Title)} · {PageKey} opens it",
        AudioSendState.Done => $"⚠ Audio saved, not published: {Short(send.Title)} · {PageKey} says why",
        AudioSendState.Failed => $"✗ Audio failed: {Short(send.Title)} · {PageKey} says why",
        _ => $"Audio stopped: {Short(send.Title)}",
    };

    /// <summary><see cref="Ended"/> for a narrow status line.</summary>
    /// <param name="send">The finished send.</param>
    /// <returns>The line.</returns>
    public static string EndedShort(AudioSend send) => send.State switch
    {
        AudioSendState.Done when send.Published => $"♫ audio ready · {PageKey}",
        AudioSendState.Done => $"⚠ audio not published · {PageKey}",
        AudioSendState.Failed => $"✗ audio failed · {PageKey}",
        _ => "audio stopped",
    };

    /// <summary>
    /// Whether the indicator would only say again what is being said in passing: a send has just
    /// ended, <see cref="Ended"/> is on the line, and nothing else is under way or in line. A status
    /// line shows one of the two then, the way speed read is not shown beside its own announcement.
    /// </summary>
    /// <param name="indicator">The line from <see cref="Indicator"/>.</param>
    /// <param name="said">What is being said in passing; null when nothing is.</param>
    /// <returns>True when the indicator adds nothing.</returns>
    public static bool RepeatsWhatIsSaid(string? indicator, string? said)
    {
        if (string.IsNullOrEmpty(indicator) || string.IsNullOrEmpty(said))
        {
            return false;
        }

        var ended = said.StartsWith("♫ Audio ready", StringComparison.Ordinal)
            || said.StartsWith("⚠ Audio saved", StringComparison.Ordinal)
            || said.StartsWith("✗ Audio failed", StringComparison.Ordinal)
            || said.StartsWith("♫ audio ready", StringComparison.Ordinal)
            || said.StartsWith("⚠ audio not published", StringComparison.Ordinal)
            || said.StartsWith("✗ audio failed", StringComparison.Ordinal);
        if (!ended)
        {
            return false;
        }

        // Whatever is under way or in line is always the indicator's first part.
        var cut = indicator.IndexOf(" · ", StringComparison.Ordinal);
        var first = cut > 0 ? indicator[..cut] : indicator;
        return first[0] != '♫'
            || first.EndsWith("audio ready", StringComparison.Ordinal)
            || first.EndsWith("episodes ready", StringComparison.Ordinal);
    }

    /// <summary>The name of an episode made from stories picked on a page.</summary>
    /// <param name="titles">The stories' titles, in order.</param>
    /// <returns>The name: the story's own title, or the first one "and N more".</returns>
    public static string EpisodeName(IReadOnlyList<string> titles)
    {
        if (titles.Count == 0)
        {
            return "Untitled";
        }

        var first = Short(titles[0].Trim(), 70);
        return titles.Count == 1 ? first : $"{first} and {titles.Count - 1} more";
    }

    public static string Short(string text, int max = 48)
    {
        var one = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return one.Length <= max ? one : one[..(max - 1)].TrimEnd() + "…";
    }

    public static string Stories(int count) => count == 1 ? "1 story" : $"{count} stories";

    /// <summary>One word (or three) on where a send stands, for a small tile.</summary>
    /// <param name="send">The send.</param>
    /// <returns>The words, with the glyph the rest of the app uses.</returns>
    public static string StatusWord(AudioSend send) => send.State switch
    {
        AudioSendState.Queued => "in line",
        AudioSendState.GettingReady or AudioSendState.Running => LiveWords(send),
        AudioSendState.Done when send.Published => "✓ published",
        AudioSendState.Done => "⚠ saved, not published",
        AudioSendState.Failed => "✗ no episode",
        _ => "stopped",
    };
}
