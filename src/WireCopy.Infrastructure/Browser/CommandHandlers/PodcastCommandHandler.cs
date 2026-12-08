// Licensed under the MIT License. See LICENSE in the repository root.

using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WireCopy.Application.DTOs.Browser;
using WireCopy.Application.DTOs.Podcast;
using WireCopy.Application.Interfaces;
using WireCopy.Application.Interfaces.Browser;
using WireCopy.Application.Interfaces.Podcast;
using WireCopy.Domain.Enums.Browser;
using WireCopy.Domain.ValueObjects.Podcast;
using WireCopy.Infrastructure.Browser.Themes;
using WireCopy.Infrastructure.Browser.UI.Animations;
using WireCopy.Infrastructure.Browser.UI.Components;
using WireCopy.Infrastructure.Browser.UI.Renderers;
using WireCopy.Infrastructure.Configuration;
using WireCopy.Infrastructure.Podcast;
using WireCopy.Infrastructure.Podcast.AudioEngine;

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>
/// What is left of the old podcast screens: shared constants, the cost-gate settings and the
/// narrator check. Sending to audio is <see cref="AudioCommandHandler"/> (workspace-ifd19).
/// </summary>
internal static class PodcastCommandHandler
{
    internal const string Reset = "\x1b[0m";
    internal const int AnimationIntervalMs = 500;
    internal const int SpinnerIntervalMs = 250;
    internal static readonly string[] AnimationFrames = [".", "..", "..."];
    internal static readonly string[] SpinnerFrames = ["\u25d0", "\u25d3", "\u25d1", "\u25d2"];

    internal enum ArticleState
    {
        Pending,
        Processing,
        Completed,
        Failed,
        Cached,
    }

    /// <summary>
    /// Legacy entry point for the ":settings" command — now an alias for the
    /// unified Setup screen (<see cref="SettingsCommandHandler.HandleConfigScreen"/>).
    /// workspace-ny44 (Phase 6 of workspace-mhwa) retired the old podcast
    /// confirmation/settings screen in favour of a single canonical place to
    /// edit every credential + preference.
    /// </summary>
    public static Task HandlePodcastSettings(
        CommandContext ctx,
        RenderOptions options,
        CancellationToken ct) =>
        SettingsCommandHandler.HandleConfigScreen(ctx, options, ct);

    /// <summary>
    /// Runs <see cref="IPodcastNarrator.CheckAsync"/> with a 5 s budget so an unreachable audio-engine
    /// never blocks the keypress. A timeout (as opposed to the user cancelling) becomes a not-ready
    /// status whose message the failure classifier routes to the "start audio-engine" remediation.
    /// </summary>
    /// <param name="narrator">The narrator to check.</param>
    /// <param name="ct">The user's cancellation token.</param>
    /// <returns>The narrator's status, or a synthetic not-ready status on timeout.</returns>
    internal static Task<NarratorStatus> CheckNarratorAsync(IPodcastNarrator narrator, CancellationToken ct)
        => NarratorPreflight.CheckAsync(narrator, ct);

    /// <summary>
    /// Reads cost-gate thresholds from the user-settings store, falling back
    /// to the <see cref="PodcastCostGateConfig"/> defaults (workspace-lr80).
    /// Keys: <c>PodcastCostGateThresholdUsd</c>, <c>PodcastCostGateArticleThreshold</c>,
    /// <c>PodcastCostGateAlwaysShow</c>.
    /// </summary>
    internal static PodcastCostGateConfig LoadCostGateConfig(IUserSettingsStore settingsStore)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);

        var defaults = new PodcastCostGateConfig();
        var thresholdRaw = settingsStore.Get("PodcastCostGateThresholdUsd");
        var articleRaw = settingsStore.Get("PodcastCostGateArticleThreshold");
        var alwaysRaw = settingsStore.Get("PodcastCostGateAlwaysShow");

        var thresholdUsd = decimal.TryParse(thresholdRaw, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var t) && t >= 0
            ? t
            : defaults.ThresholdUsd;
        var articleThreshold = int.TryParse(articleRaw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var a) && a > 0
            ? a
            : defaults.ArticleThreshold;
        var alwaysShow = bool.TryParse(alwaysRaw, out var b) && b;

        return new PodcastCostGateConfig
        {
            ThresholdUsd = thresholdUsd,
            ArticleThreshold = articleThreshold,
            AlwaysShow = alwaysShow,
        };
    }

    internal static void RenderBox(RenderHelpers helpers, ThemePalette p, string title, int width)
    {
        helpers.WriteLine();
        helpers.WriteLine($"{p.HeaderBorderFg.AnsiFg}╭{new string('─', width - 2)}╮{Reset}");
        var displayTitle = RenderHelpers.TruncateText(title, width - 4);
        helpers.WriteLine(
            $"{p.HeaderBorderFg.AnsiFg}│ {p.HeaderTitleFg.AnsiFg}" +
            $"{displayTitle.PadRight(width - 4)}{p.HeaderBorderFg.AnsiFg} │{Reset}");
        helpers.WriteLine($"{p.HeaderBorderFg.AnsiFg}╰{new string('─', width - 2)}╯{Reset}");
    }

    internal sealed class ArticleStatus
    {
        public required string Title { get; init; }

        public ArticleState State { get; set; }

        public string? Method { get; set; }

        /// <summary>
        /// workspace-i3kh: wall-clock timestamp when the article entered the
        /// Processing state. Null while Pending. Set on the Pending→Processing
        /// transition so <see cref="Elapsed"/> can compute a meaningful
        /// duration on completion.
        /// </summary>
        public DateTime? StartedAtUtc { get; set; }

        /// <summary>
        /// workspace-i3kh: wall-clock timestamp when the article reached a
        /// terminal state (Completed / Failed / Cached). Null while
        /// Processing. Together with <see cref="StartedAtUtc"/> drives the
        /// "· {elapsed}" suffix on the per-article line.
        /// </summary>
        public DateTime? FinishedAtUtc { get; set; }

        /// <summary>
        /// workspace-i3kh: convenience accessor for the elapsed duration
        /// rendered on the progress screen. Returns null while still
        /// Processing or if no start timestamp was captured (defensive).
        /// </summary>
        public TimeSpan? Elapsed
            => StartedAtUtc.HasValue && FinishedAtUtc.HasValue
                ? FinishedAtUtc.Value - StartedAtUtc.Value
                : null;
    }
}
