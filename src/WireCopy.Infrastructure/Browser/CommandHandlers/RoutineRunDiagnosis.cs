// Licensed under the MIT License. See LICENSE in the repository root.

using System.Text.Json;
using WireCopy.Application.DTOs.Scheduling;
using WireCopy.Domain.Entities.Scheduling;
using WireCopy.Domain.Enums.Scheduling;
using WireCopy.Infrastructure.Podcast;
using WireCopy.Infrastructure.Scheduling;

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>
/// workspace-9undz: pure mapping from a finished <see cref="ScheduledRun"/> to the plain-language
/// "what happened / at which step / how to fix" the run-details screen shows. No I/O.
/// </summary>
internal static class RoutineRunDiagnosis
{
    private static readonly RunFix None = new(RunFixKind.None, string.Empty);
    private static readonly RunFix OpenEngineSettings = new(RunFixKind.OpenEngineSettings, "Open audio-engine's Settings");
    private static readonly RunFix Again = new(RunFixKind.RunAgain, "Run again");

    /// <summary>Known failure messages and the fixed whole phrase shown for each; first hit wins.</summary>
    private static readonly (string Match, string Phrase)[] KnownShorts =
    {
        ("couldn't find it", "can't find audio-engine to start it"),
        ("wants an API key", "audio-engine wants an API key"),
        ("rejected the API key", "audio-engine rejected the API key"),
        ("Finish setting it up in audio-engine", "audio-engine's narration engine is not ready"),
        ("isn't set up", "audio-engine isn't set up"),
        ("but isn't ready", "audio-engine is running but isn't ready"),
        ("isn't running at", "audio-engine isn't running"),
    };

    internal static IReadOnlyList<RunStepOutcome> Steps(ScheduledRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (string.IsNullOrWhiteSpace(run.StepOutcomesJson))
        {
            return Array.Empty<RunStepOutcome>();
        }

        try
        {
            return JsonSerializer.Deserialize<List<RunStepOutcome>>(run.StepOutcomesJson) ?? new List<RunStepOutcome>();
        }
        catch (JsonException)
        {
            return Array.Empty<RunStepOutcome>();
        }
    }

    internal static RunDiagnosis Diagnose(ScheduledRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        var attention = ScheduledRunBadge.NeedsAttention(run);
        if (run.Status == ScheduledRunStatus.Completed)
        {
            if (!RoutineText.IsUnpublished(run))
            {
                return Make("✓ Published", run.ErrorMessage ?? string.Empty, null, null, None, attention);
            }

            // workspace-hkwv4: narrated and saved, and it reached no podcast feed. Not a success to tick off.
            var detail = PublishingText.DetailFrom(run.ErrorMessage);
            return Make(
                "⚠ Saved, not published",
                $"{PublishingText.WhyFrom(run.ErrorMessage)}.{(detail.Length > 0 ? " " + detail : string.Empty)}",
                "Publishing",
                "Set up the podcast feed in audio-engine, then run again.",
                None,
                attention);
        }

        if (run.Status == ScheduledRunStatus.Skipped && run.ErrorClass == "MissedPastGrace")
        {
            return Make("missed", run.ErrorMessage ?? string.Empty, null, null, None, attention);
        }

        if (run.Status == ScheduledRunStatus.Skipped && run.ErrorClass == "NothingToCollect")
        {
            return Make("Skipped — nothing to collect yet", string.Empty, null, null, None, attention);
        }

        if (run.ErrorClass is "NarrationNotReady" or "GenerationFailed")
        {
            var c = PodcastFailureClassifier.Classify(run.ErrorMessage, Array.Empty<WireCopy.Application.DTOs.Podcast.ArticleFailure>());
            var fix = Again;
            if (c.RelevantSetupRow is { } row)
            {
                fix = new RunFix(RunFixKind.SetupRow, "Fix it: " + RowName(row), row);
            }
            else if (run.ErrorMessage?.Contains("Finish setting it up in audio-engine", StringComparison.OrdinalIgnoreCase) == true
                || run.ErrorMessage?.Contains("but isn't ready", StringComparison.OrdinalIgnoreCase) == true)
            {
                fix = OpenEngineSettings;
            }

            return Make("✗ Failed", c.Reason, c.Step, TrimRetry(c.Fix), fix, attention);
        }

        if (run.ErrorClass == "NoContentResolved" || run.Status == ScheduledRunStatus.PartialSuccess)
        {
            var steps = Steps(run);
            var bad = run.Status == ScheduledRunStatus.PartialSuccess
                ? steps.FirstOrDefault(s => s.Status != "Resolved")
                : steps.Where(s => s.ItemsContributed == 0).OrderByDescending(s => s.Required).FirstOrDefault();
            if (bad is not null)
            {
                var head = "✗ Failed";
                if (run.Status == ScheduledRunStatus.PartialSuccess)
                {
                    head = RoutineText.IsUnpublished(run) ? "⚠ Saved with a problem, not published" : "⚠ Published, with a problem";
                }

                var host = Host(bad.SourceUrl);
                var section = bad.SectionName;
                switch (bad.Status)
                {
                    case "Blocked":
                        return Make(head, $"{host} asked for a sign-in or showed a paywall, so the routine couldn't read it.", $"Loading {host}", "Open it here and sign in — routine runs reuse that sign-in.", new RunFix(RunFixKind.OpenSite, $"Open {host} to sign in", null, bad.SourceUrl), attention);
                    case "LoadFailed":
                        return Make(head, bad.Diagnostic ?? $"{host} didn't load.", $"Loading {host}", "Usually temporary — run it again.", Again, attention);
                    case "Recovered":
                        return Make(head, $"{section} on {host} was found a different way than when you set it up (the site changed).", null, null, new RunFix(RunFixKind.OpenSite, $"Check sections on {host}", null, bad.SourceUrl), attention);
                    default:
                        return Make(head, bad.Diagnostic ?? $"{section} matched no stories on {host}.", $"Finding {section} on {host}", "Re-pick the section so the routine can find it again.", new RunFix(RunFixKind.OpenSite, $"Re-pick sections on {host}", null, bad.SourceUrl), attention);
                }
            }
        }

        if (run.Status == ScheduledRunStatus.Interrupted && run.ErrorClass == "Cancelled")
        {
            return Make("Stopped", "You stopped this run", null, null, Again, false);
        }

        if (run.Status == ScheduledRunStatus.Interrupted)
        {
            return Make("✗ Interrupted", run.ErrorMessage ?? "The run was interrupted.", null, null, Again, attention);
        }

        return Make("✗ Failed", run.ErrorMessage ?? run.ErrorClass ?? "Unknown error", null, "The log below has the detail.", Again, attention);
    }

    internal static string RowName(SettingsCommandHandler.SetupRow row) => row switch
    {
        SettingsCommandHandler.SetupRow.AudioEngine => "audio-engine address",
        SettingsCommandHandler.SetupRow.AudioEngineKey => "audio-engine API key",
        SettingsCommandHandler.SetupRow.AudioEngineProgram => "find audio-engine and start it",
        SettingsCommandHandler.SetupRow.OpenAiKey => "OpenAI key",
        _ => row.ToString(),
    };

    /// <summary>True when <paramref name="shortText"/> is one of the fixed whole phrases for a known failure.</summary>
    internal static bool IsKnownShort(string shortText) => KnownShorts.Any(k => k.Phrase == shortText);

    /// <summary>
    /// The one-line summary of a raw failure message (the audio page uses it, workspace-ifd19):
    /// the fixed phrase when the failure is a known one, else its first sentence cut to
    /// <paramref name="max"/>.
    /// </summary>
    internal static string ShortFor(string? message, int max)
    {
        var text = (message ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ');
        var known = KnownShorts.FirstOrDefault(k => text.Contains(k.Match, StringComparison.OrdinalIgnoreCase));
        return known.Phrase ?? PlainSentence(text, max);
    }

    /// <summary>
    /// First sentence of a raw message with any http(s) URL removed, cut at a word boundary
    /// with "…" when longer than <paramref name="max"/>.
    /// </summary>
    internal static string PlainSentence(string message, int max)
    {
        var text = RoutineText.StripUrls(message.Replace('\r', ' ').Replace('\n', ' '));
        var cut = text.IndexOf(". ", StringComparison.Ordinal);
        var sentence = (cut >= 0 ? text[..cut] : text).TrimEnd('.', ' ');
        if (sentence.Length <= max)
        {
            return sentence;
        }

        var space = sentence.LastIndexOf(' ', max - 1);
        var head = space > 0 ? sentence[..space] : sentence[..(max - 1)];
        return head.TrimEnd(',', ':', ';', '(', '—', '-', ' ') + "…";
    }

    private static RunDiagnosis Make(string headline, string what, string? step, string? how, RunFix fix, bool attention)
    {
        var oneLine = what.Replace('\r', ' ').Replace('\n', ' ');
        var cut = oneLine.IndexOf(". ", StringComparison.Ordinal);
        var firstSentence = cut >= 0 ? oneLine[..cut] : oneLine.TrimEnd('.');
        var shortText = ShortPhrase(oneLine, firstSentence);
        return new RunDiagnosis(headline, shortText, what, step, how, fix, attention);
    }

    /// <summary>
    /// Builds the one-line summary: a fixed phrase for known failures, else the
    /// first sentence, cut at a word boundary (never mid-word) when over 60 characters.
    /// </summary>
    private static string ShortPhrase(string message, string firstSentence)
    {
        foreach (var (match, phrase) in KnownShorts)
        {
            if (message.Contains(match, StringComparison.OrdinalIgnoreCase))
            {
                return phrase;
            }
        }

        return PlainSentence(firstSentence, 60);
    }

    private static string TrimRetry(string fix)
    {
        var tail = new[] { ", then press p again", ", then retry", " then press p again", " then retry" }
            .FirstOrDefault(t => fix.EndsWith(t, StringComparison.Ordinal));
        if (tail is not null)
        {
            return fix[..^tail.Length];
        }

        return fix;
    }

    private static string Host(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : (url ?? "the site");
}
