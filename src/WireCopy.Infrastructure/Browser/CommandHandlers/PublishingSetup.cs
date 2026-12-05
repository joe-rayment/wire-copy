// Licensed under the MIT License. See LICENSE in the repository root.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WireCopy.Application.DTOs.Podcast;
using WireCopy.Application.Interfaces.Podcast;
using WireCopy.Infrastructure.Podcast;
using WireCopy.Infrastructure.Podcast.AudioEngine;

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>
/// workspace-hkwv4 — the one way from Wire Copy to where the podcast feed is set. Publishing
/// belongs to audio-engine (its bucket, key and default feed live there and nowhere else), so
/// every place that says "not published" leads here: audio-engine is started when it is a
/// local one that is down, asked what is missing, and its page for that is opened.
/// </summary>
internal static class PublishingSetup
{
    /// <summary>How long a screen waits for audio-engine's answer before drawing without it.</summary>
    public static readonly TimeSpan ScreenPatience = TimeSpan.FromSeconds(8);

    /// <summary>Asks audio-engine whether it would publish, within <paramref name="patience"/>.</summary>
    /// <param name="scopes">The scope factory.</param>
    /// <param name="patience">How long to wait.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The answer; null when audio-engine can't be asked or does not answer in time.</returns>
    public static async Task<NarrationPublishing?> ProbeAsync(IServiceScopeFactory scopes, TimeSpan patience, CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var narrator = scope.ServiceProvider.GetRequiredService<IPodcastNarrator>();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(patience);
            return await narrator.GetPublishingAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception)
        {
            // Broad by design: this feeds a line on a screen, and must never take the screen down.
            return null;
        }
    }

    /// <summary>What a screen says about where episodes go: the feed's name, or what is missing.</summary>
    /// <param name="publishing">audio-engine's answer; null when it has not answered.</param>
    /// <returns>The words, or null when nothing is known.</returns>
    public static string? Describe(NarrationPublishing? publishing)
    {
        if (publishing is null)
        {
            return null;
        }

        if (publishing.WillPublish)
        {
            var feed = publishing.Feed!;
            return $"published to {(string.IsNullOrWhiteSpace(feed.Title) ? feed.Name : feed.Title)}";
        }

        return $"NOT published: {PublishingText.Why(publishing.Gap)}";
    }

    /// <summary>
    /// The fix for "not published": opens the page of audio-engine's own web interface where
    /// the missing piece is set, in the computer's browser.
    /// </summary>
    /// <param name="ctx">The command context.</param>
    /// <param name="paint">Shows an interim line while audio-engine is started and asked; may be null.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The line to show afterwards.</returns>
    public static async Task<string> OpenAsync(CommandContext ctx, Action<string>? paint, CancellationToken ct)
    {
        paint?.Invoke("Asking audio-engine what is missing…");
        ctx.Logger.LogInformation("Set up publishing: asking audio-engine what is missing");
        using var scope = ctx.ScopeFactory.CreateScope();
        var narrator = scope.ServiceProvider.GetRequiredService<IPodcastNarrator>();
        var launcher = scope.ServiceProvider.GetService<IAudioEngineLauncher>();
        var status = await NarratorPreflight.EnsureReadyAsync(narrator, launcher, ct).ConfigureAwait(false);
        var url = SettingsCommandHandler.ResolveAudioEngineUrl(scope);
        if (!status.Reachable)
        {
            return $"audio-engine isn't running at {url}, so its podcast feed settings can't be opened. Start it, then try again.";
        }

        var publishing = await ProbeAsync(ctx.ScopeFactory, ScreenPatience, ct).ConfigureAwait(false);
        if (publishing is { WillPublish: true })
        {
            return $"audio-engine now publishes to {publishing.Feed!.Title}.";
        }

        var gap = publishing?.Gap ?? PublishingGap.NoBucket;
        var page = PublishingText.SetupUrl(url, gap);
        ctx.Logger.LogInformation("Set up publishing: {Why}; opening {Page}", PublishingText.Why(gap), page);
        if (!SettingsCommandHandler.OpenExternal(page, ctx.Logger))
        {
            return $"Couldn't open a browser. The podcast feed is set at {page}";
        }

        var detail = string.IsNullOrWhiteSpace(publishing?.Detail) ? string.Empty : publishing!.Detail!.TrimEnd('.') + ". ";
        return $"Opened audio-engine’s podcast feed settings. {detail}{PublishingText.Steps(gap)}";
    }
}
