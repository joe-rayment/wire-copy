// Licensed under the MIT License. See LICENSE in the repository root.

using System.Globalization;
using WireCopy.Application.DTOs.Browser;
using WireCopy.Application.DTOs.Podcast;
using WireCopy.Infrastructure.Podcast;
using WireCopy.Infrastructure.Scheduling;

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>
/// Builds the audio page (workspace-ifd19) out of the same tiles as a routine's run page: what is
/// being narrated, what is in line, and what to do with what is finished. The page is opened on
/// purpose (Shift+P) and never landed on; nothing on it needs waiting for.
/// </summary>
internal static class AudioPage
{
    private const string App = "Audio";

    public static TileScreen For(AudioSend? send, IReadOnlyList<AudioSend> all, int ahead, DateTimeOffset now, string? hintRow)
    {
        if (send is null)
        {
            return Empty(hintRow);
        }

        return send.IsFinished ? Finished(send, all, hintRow) : Live(send, all, ahead, now, hintRow);
    }

    /// <summary>What a failed send's page offers as the fix, when the cause has one in Settings.</summary>
    /// <param name="send">The failed send.</param>
    /// <returns>The classification of the failure.</returns>
    public static PodcastFailureClassification Classify(AudioSend send) =>
        PodcastFailureClassifier.Classify(
            send.Result?.FailureDetail,
            send.Error ?? send.Result?.ErrorMessage,
            send.Result?.FailedArticleDetails ?? Array.Empty<ArticleFailure>());

    private static TileScreen Empty(string? hintRow) => new()
    {
        Screen = "audio",
        Eyebrow = App,
        Title = "Nothing sent yet",
        Tagline = "Send something to audio and carry on reading: it is narrated behind the page",
        HintRow = hintRow,
        Numbered = false,
        Cells = new List<TileCell>
        {
            new() { Tile = new Tile { Id = "how:story", Title = "A STORY", Hint = "light it on a page and press p", Disabled = true } },
            new() { Tile = new Tile { Id = "how:several", Title = "SEVERAL", Hint = "mark them with Space, then p", Disabled = true } },
            new() { Tile = new Tile { Id = "how:article", Title = "AN ARTICLE", Hint = "press p while reading it", Disabled = true } },
            new() { Tile = new Tile { Id = "how:list", Title = "A LIST", Hint = "open it and press p", Disabled = true } },
        },
        Columns = 2,
        Selected = 0,
        AppLabel = App,
        RoutineTiles = false,
        Hints = new List<LauncherHint> { new() { Key = "Esc", Label = "back" } },
    };

    private static TileScreen Live(AudioSend send, IReadOnlyList<AudioSend> all, int ahead, DateTimeOffset now, string? hintRow)
    {
        var p = send.State == AudioSendState.Running ? send.Progress : null;
        var stage = p is null ? -1 : StageOf(p.Phase);
        var wontPublish = send.Targets?.NotPublishedWhy is { Length: > 0 } why ? why : null;

        string title;
        string tagline;
        var sent = send.SentAt.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (send.State == AudioSendState.Queued)
        {
            title = "In line";
            tagline = $"{AudioText.Stories(send.StoryCount)} · sent {sent} · {ahead} ahead of it · it starts by itself";
        }
        else if (send.CancelRequested)
        {
            title = "Stopping…";
            tagline = $"{AudioText.Stories(send.StoryCount)} · sent {sent}";
        }
        else
        {
            if (send.State == AudioSendState.GettingReady)
            {
                title = send.WaitingFor is null ? "Getting ready…" : "Waiting its turn…";
            }
            else
            {
                title = p is null ? "Starting…" : PhaseTitle(p.Phase);
            }

            var parts = new List<string> { "Keeps going while you read", AudioText.Stories(send.StoryCount) };
            if (send.StartedAt is { } started)
            {
                parts.Add($"{RoutineText.Took(now - started)} so far");
            }
            else
            {
                parts.Add(send.WaitingFor is null ? "asking audio-engine" : $"waiting for {send.WaitingFor}");
            }

            if (send.State == AudioSendState.Running && send.Eta is { } eta && eta > TimeSpan.FromSeconds(20))
            {
                parts.Add($"about {RoutineText.Took(eta)} left");
            }

            tagline = string.Join(" · ", parts);
        }

        var cells = new List<TileCell>
        {
            new() { Tile = StoriesTile(send, p, stage) },
            new() { Tile = NarrateTile(p, stage) },
            new() { Tile = PublishTile(stage, wontPublish is not null) },
        };
        var others = OthersCell(all, send);
        if (others is not null)
        {
            cells.Add(others);
        }

        var hints = new List<LauncherHint>
        {
            new() { Key = "x", Label = send.State == AudioSendState.Queued ? "take it out" : "stop it" },
            new() { Key = "Esc", Label = "back, it keeps going" },
        };
        if (others is not null)
        {
            hints.Insert(0, new LauncherHint { Key = "Enter", Label = "open" });
        }

        return new TileScreen
        {
            Screen = "audio",
            Numbered = false,
            Eyebrow = $"{App} › {AudioText.Short(send.Title, 60)}",
            Title = title,
            Tagline = tagline,
            CountLabel = send.State == AudioSendState.Running && p is not null ? $"{send.Percent}%" : string.Empty,
            HintRow = hintRow ?? (wontPublish is null ? null : $"Will NOT be published: {wontPublish}. The episode stays on this computer."),
            Cells = cells,
            Columns = 3,
            Selected = Math.Max(0, stage),
            AppLabel = App,
            RoutineTiles = false,
            Hints = hints,
        };
    }

    private static TileScreen Finished(AudioSend send, IReadOnlyList<AudioSend> all, string? hintRow)
    {
        var result = send.Result;
        var done = send.State == AudioSendState.Done;
        var gaps = done && result is { ArticlesFailed: > 0 };
        var took = send.StartedAt is { } s && send.FinishedAt is { } f ? RoutineText.Took(f - s) : null;
        var again = new Tile { Id = "again", Title = "SEND AGAIN", Hint = "the same stories, now" };
        var log = new Tile { Id = "log", Title = "OPEN THE LOG", Hint = "what happened, line by line" };
        var fileName = string.IsNullOrWhiteSpace(result?.LocalFilePath) ? string.Empty : Path.GetFileName(result!.LocalFilePath!);

        string title;
        string tagline;
        string? ownHint = null;
        Tile first;
        TileCell thisSend;
        if (done)
        {
            if (send.Published)
            {
                title = gaps ? "Published, with gaps" : "Published";
            }
            else
            {
                title = gaps ? "Saved with gaps, not published" : "Saved, not published";
            }

            var parts = new List<string> { AudioText.Stories(result!.ArticlesProcessed) };
            if (result.TotalDuration > TimeSpan.Zero)
            {
                parts.Add($"{RoutineText.Took(result.TotalDuration)} of audio");
            }

            if (took is not null)
            {
                parts.Add($"took {took}");
            }

            if (result.TotalCost > 0)
            {
                parts.Add("$" + result.TotalCost.ToString("0.00", CultureInfo.InvariantCulture));
            }

            if (!send.Published)
            {
                var why = send.Targets?.NotPublishedWhy is { Length: > 0 } known ? known : PublishingText.WhyFrom(result.PublicationNote);
                parts.Add($"not published: {why}");
            }

            tagline = string.Join(" · ", parts);
            first = new Tile { Id = "play", Title = "PLAY EPISODE", Hint = Path.GetFileNameWithoutExtension(fileName) };
            var showFile = new Tile { Id = "showFile", Title = "SHOW FILE", Hint = fileName };
            var top = send.Published
                ? new Tile { Id = "copyFeed", Title = "COPY FEED URL", Hint = "paste it into your podcast app" }
                : new Tile { Id = "publishing", Title = "SET UP PUBLISHING", Hint = "the fix · Enter opens audio-engine’s podcast feed settings" };
            thisSend = new TileCell { Legend = "This episode", Top = top, Bottom = showFile };
        }
        else if (send.State == AudioSendState.Failed)
        {
            var why = Classify(send);
            title = why.RelevantSetupRow is not null || (send.Error ?? string.Empty).StartsWith("audio-engine", StringComparison.OrdinalIgnoreCase)
                ? "Couldn’t narrate"
                : "No episode";

            // As a routine's run page says it: the known cause in a few words, else the first sentence.
            var cause = RoutineRunDiagnosis.ShortFor(send.Error ?? why.Reason, 110);
            tagline = RoutineRunDiagnosis.IsKnownShort(cause) ? $"{cause}, so nothing could read it aloud" : cause;
            ownHint = string.IsNullOrWhiteSpace(why.Fix) ? null : why.Fix;
            if (why.RelevantSetupRow is not null)
            {
                first = new Tile { Id = "fix", Title = "OPEN THE SETTING", Hint = "the fix · Enter opens it, then send again" };
                thisSend = new TileCell { Legend = "This send", Top = again, Bottom = log };
            }
            else
            {
                first = again;
                thisSend = new TileCell { Legend = "This send", Top = log };
            }
        }
        else
        {
            title = "Stopped";
            tagline = took is null ? "You took it out of the line" : $"You stopped it after {took}";
            first = again;
            thisSend = new TileCell { Legend = "This send", Top = log };
        }

        var cells = new List<TileCell> { new() { Tile = first }, thisSend };
        if (gaps)
        {
            var left = result!.FailedArticleDetails;
            var named = left.Count > 0 ? $" · {AudioText.Short(left[0].Title, 40)}" : string.Empty;
            cells.Add(new TileCell
            {
                Tile = new Tile
                {
                    Id = "gaps",
                    Title = "LEFT OUT",
                    Hint = $"⚠ {result.ArticlesFailed} could not be read{named}",
                    Detail = left.Count > 1 ? string.Join(" · ", left.Skip(1).Select(a => AudioText.Short(a.Title, 40))) : null,
                },
            });
        }

        var others = OthersCell(all, send);
        if (others is not null)
        {
            cells.Add(others);
        }

        return new TileScreen
        {
            Screen = "audio",
            Eyebrow = $"{App} › {AudioText.Short(send.Title, 60)}",
            Title = title,
            Tagline = tagline,
            CountLabel = $"sent {send.SentAt.ToString("HH:mm", CultureInfo.InvariantCulture)}",
            HintRow = hintRow ?? ownHint,
            Cells = cells,
            Columns = 2,
            Selected = 0,
            AppLabel = App,
            RoutineTiles = false,
            Hints = new List<LauncherHint>
            {
                new() { Key = "Enter", Label = "open" },
                new() { Key = "1-9", Label = "jump" },
                new() { Key = "r", Label = "send again" },
                new() { Key = "l", Label = "log" },
                new() { Key = "Esc", Label = "back" },
            },
        };
    }

    private static int StageOf(PodcastPhase phase) => phase switch
    {
        PodcastPhase.CachingContent => 0,
        PodcastPhase.Publishing => 2,
        _ => 1,
    };

    private static string PhaseTitle(PodcastPhase phase) => phase switch
    {
        PodcastPhase.CachingContent => "Collecting…",
        PodcastPhase.GeneratingAudio => "Narrating…",
        PodcastPhase.AssemblingAudio => "Putting it together…",
        PodcastPhase.Publishing => "Publishing…",
        _ => "Working…",
    };

    private static Tile StoriesTile(AudioSend send, PodcastProgress? p, int stage)
    {
        var title = send.StoryCount == 1 ? "STORY" : "STORIES";
        if (stage < 0)
        {
            return new Tile { Id = "stage:stories", Title = title, Hint = "waiting", Disabled = true };
        }

        if (stage > 0 || p is null)
        {
            return new Tile { Id = "stage:stories", Title = title, Hint = $"✓ {AudioText.Stories(send.StoryCount)} collected" };
        }

        var at = Math.Clamp(p.CurrentArticle, 1, Math.Max(1, p.TotalArticles));
        return new Tile
        {
            Id = "stage:stories",
            Title = title,
            Hint = $"reading {at} of {Math.Max(1, p.TotalArticles)}",
            Detail = string.IsNullOrWhiteSpace(p.ArticleTitle) ? null : AudioText.Short(p.ArticleTitle, 60),
        };
    }

    private static Tile NarrateTile(PodcastProgress? p, int stage)
    {
        if (stage < 1 || p is null)
        {
            return new Tile { Id = "stage:narrate", Title = "NARRATE", Hint = "waiting", Disabled = true };
        }

        if (stage > 1)
        {
            return new Tile { Id = "stage:narrate", Title = "NARRATE", Hint = "✓ narrated" };
        }

        string hint;
        if (p.Phase == PodcastPhase.AssemblingAudio)
        {
            hint = "putting the episode together";
        }
        else if (p.EngineNotAnswering)
        {
            hint = "audio-engine isn’t answering · still trying";
        }
        else if (!string.IsNullOrWhiteSpace(p.WaitingBehind))
        {
            hint = $"audio-engine is busy with {AudioText.Short(p.WaitingBehind, 30)}";
        }
        else
        {
            var total = Math.Max(1, p.TotalArticles);
            hint = total == 1 ? "narrating" : $"story {Math.Clamp(p.CurrentArticle, 1, total)} of {total}";
            if (p.CurrentArticleChunkTotal > 1 && p.CurrentArticleChunkIndex > 0)
            {
                hint += $" · part {Math.Min(p.CurrentArticleChunkIndex, p.CurrentArticleChunkTotal)} of {p.CurrentArticleChunkTotal}";
            }
        }

        return new Tile
        {
            Id = "stage:narrate",
            Title = "NARRATE",
            Hint = hint,
            Detail = string.IsNullOrWhiteSpace(p.ArticleTitle) ? null : AudioText.Short(p.ArticleTitle, 60),
        };
    }

    private static Tile PublishTile(int stage, bool wontPublish)
    {
        if (stage == 2)
        {
            return new Tile { Id = "stage:publish", Title = "PUBLISH", Hint = "sending it to the podcast feed" };
        }

        return new Tile
        {
            Id = "stage:publish",
            Title = "PUBLISH",
            Hint = wontPublish ? "waiting · it will stay on this computer" : "waiting",
            Disabled = true,
        };
    }

    /// <summary>The other sends, two at a time: what is in line first, then what finished last.</summary>
    private static TileCell? OthersCell(IReadOnlyList<AudioSend> all, AudioSend shown)
    {
        var rest = all.Where(s => s.Id != shown.Id).ToList();
        var ordered = rest.Where(s => s.IsLive)
            .Concat(rest.Where(s => s.State == AudioSendState.Queued).Reverse())
            .Concat(rest.Where(s => s.IsFinished))
            .Take(2)
            .ToList();
        if (ordered.Count == 0)
        {
            return null;
        }

        var legend = rest.Count > 2 ? $"Other sends · {rest.Count} in all" : "Other sends";
        return new TileCell
        {
            Legend = legend,
            Top = OtherTile(ordered[0]),
            Bottom = ordered.Count > 1 ? OtherTile(ordered[1]) : null,
        };
    }

    private static Tile OtherTile(AudioSend send) => new()
    {
        Id = $"send:{send.Id}",
        Title = send.SentAt.ToString("HH:mm", CultureInfo.InvariantCulture),
        Hint = $"{AudioText.StatusWord(send)} · {AudioText.Short(send.Title, 36)}",
    };
}
