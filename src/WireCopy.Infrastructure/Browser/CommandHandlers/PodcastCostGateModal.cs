// Licensed under the MIT License. See LICENSE in the repository root.

using System.Globalization;
using WireCopy.Application.DTOs.Podcast;

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>
/// The words of the cost question (workspace-lr80): how many articles, what they are expected
/// to cost and how long the audio will be. The question itself is asked where the user is, in
/// one line, by <see cref="AudioCommandHandler"/> (workspace-ifd19) — only when the list is long
/// or the "always ask" setting is on.
/// </summary>
internal static class PodcastCostGateModal
{
    /// <summary>
    /// Roughly how many minutes the listener will get out of one uncached
    /// article on the default OpenAI TTS voice (rule-of-thumb so the
    /// estimated duration here lines up with the duration the orchestrator
    /// emits when generation actually runs).
    /// </summary>
    private const double MinutesPerArticleUncached = 3.5;

    /// <summary>
    /// Cached articles still take real wall-clock to upload + assemble — they
    /// don't synth, so they're cheaper, but they aren't free. ~0.5 min is a
    /// conservative read across the assembly + publish phases.
    /// </summary>
    private const double MinutesPerArticleCached = 0.5;

    internal static string BuildSummaryLine(CacheAnalysis analysis, bool engineIsLocal = false)
    {
        var totalArticles = analysis.TotalArticles;
        var cached = analysis.CachedArticles;
        var uncached = analysis.UncachedArticles;
        var costStr = analysis.EstimatedCost.ToString("0.00", CultureInfo.InvariantCulture);
        var minutes = (int)Math.Round((uncached * MinutesPerArticleUncached) + (cached * MinutesPerArticleCached));
        var durationStr = minutes <= 1 ? "~1 min" : $"~{minutes.ToString(CultureInfo.InvariantCulture)} min";

        var article = totalArticles == 1 ? "article" : "articles";

        // workspace-2xej.10: a local run costs nothing — say so honestly rather
        // than showing a bare "$0.00" that reads like a bug, and set expectations
        // that local generation is time-bound, not money-bound.
        if (engineIsLocal)
        {
            return $"Generate {totalArticles} {article} · $0.00 — generated locally · takes roughly the audio's length on a GPU, longer on CPU";
        }

        // When cached articles dominate, surface the cache savings inline so
        // the user sees they're not actually paying for the whole list.
        if (cached > 0 && cached >= uncached)
        {
            return $"Generate {totalArticles} {article} ({cached} cached · est. ${costStr}) · {durationStr}";
        }

        return $"Generate {totalArticles} {article} · est. ${costStr} · {durationStr}";
    }
}
