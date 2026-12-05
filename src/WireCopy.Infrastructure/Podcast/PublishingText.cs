// Licensed under the MIT License. See LICENSE in the repository root.

using WireCopy.Application.DTOs.Podcast;

namespace WireCopy.Infrastructure.Podcast;

/// <summary>
/// The words for an episode that was narrated and saved and did not reach a podcast feed
/// (workspace-hkwv4). One place, so the run's own record, the routine's card, the run page,
/// Settings and the podcast result screen all say the same thing.
/// </summary>
internal static class PublishingText
{
    /// <summary>What every not-published note starts its reason with.</summary>
    public const string Lead = "Not published: ";

    /// <summary>The reason when nothing more is known than that the episode was sent with no feed to go to.</summary>
    public const string UnknownWhy = "no podcast feed is set up in audio-engine";

    /// <summary>The page of audio-engine's own web interface that holds the bucket, its key and the default feed.</summary>
    private const string SettingsPage = "#/settings";

    /// <summary>The page of audio-engine's own web interface where a feed is created.</summary>
    private const string FeedsPage = "#/feeds";

    /// <summary>What is missing, as the end of "Not published: …" (no full stop).</summary>
    /// <param name="gap">The gap audio-engine reported.</param>
    /// <returns>The reason.</returns>
    public static string Why(PublishingGap gap) => gap switch
    {
        PublishingGap.NoBucket => "audio-engine has no storage bucket set",
        PublishingGap.BucketUnusable => "audio-engine can't use its storage bucket",
        PublishingGap.NoFeed => "audio-engine has no podcast feed yet",
        PublishingGap.NoDefaultFeed => "no default feed is chosen in audio-engine",
        _ => UnknownWhy,
    };

    /// <summary>The same, for the run page's publish tile while the run is under way (the tile shows about 34 characters after "waiting · ").</summary>
    /// <param name="gap">The gap audio-engine reported.</param>
    /// <returns>The tile's hint.</returns>
    public static string StageHint(PublishingGap gap) => gap switch
    {
        PublishingGap.NoBucket => "no bucket set: saved here",
        PublishingGap.BucketUnusable => "bucket unusable: saved here",
        PublishingGap.NoFeed => "no feed yet: saved here",
        _ => "no default feed: saved here",
    };

    /// <summary>The note an episode carries when it was saved and not published: kept on the run and shown on the result screen.</summary>
    /// <param name="publishing">What audio-engine says about publishing now; null when it could not be asked.</param>
    /// <returns>The note.</returns>
    public static string Note(NarrationPublishing? publishing)
    {
        if (publishing is null)
        {
            return $"Saved on this computer. {Lead}{UnknownWhy}.";
        }

        if (publishing.WillPublish)
        {
            // The feed was set up while this episode was being narrated: it was sent before that.
            return $"Saved on this computer. {Lead}the podcast feed was set up after this episode was sent. Run it again to publish it.";
        }

        var detail = string.IsNullOrWhiteSpace(publishing.Detail) ? string.Empty : " " + Sentence(publishing.Detail);
        return $"Saved on this computer. {Lead}{Why(publishing.Gap)}.{detail}";
    }

    /// <summary>The reason out of a stored note, as the end of "not published: …"; the plain reason when the note has none.</summary>
    /// <param name="note">The note stored on a run (may be an older wording, or empty).</param>
    /// <returns>The reason, with no full stop.</returns>
    public static string WhyFrom(string? note)
    {
        if (string.IsNullOrWhiteSpace(note))
        {
            return UnknownWhy;
        }

        var text = note.Replace('\r', ' ').Replace('\n', ' ').Trim();
        var at = text.IndexOf(Lead, StringComparison.Ordinal);
        if (at >= 0)
        {
            text = text[(at + Lead.Length)..];
        }

        var end = text.IndexOf(". ", StringComparison.Ordinal);
        return (end >= 0 ? text[..end] : text).TrimEnd('.', ' ');
    }

    /// <summary>Whatever a stored note says after its reason (audio-engine's own words about a bucket it cannot use); empty when nothing.</summary>
    /// <param name="note">The note stored on a run.</param>
    /// <returns>The rest of the note.</returns>
    public static string DetailFrom(string? note)
    {
        if (string.IsNullOrWhiteSpace(note))
        {
            return string.Empty;
        }

        var text = note.Replace('\r', ' ').Replace('\n', ' ').Trim();
        var at = text.IndexOf(Lead, StringComparison.Ordinal);
        if (at < 0)
        {
            return string.Empty;
        }

        var end = text.IndexOf(". ", at, StringComparison.Ordinal);
        return end < 0 ? string.Empty : text[(end + 2)..].Trim();
    }

    /// <summary>What to do on audio-engine's page, for the line shown after it has been opened.</summary>
    /// <param name="gap">The gap audio-engine reported.</param>
    /// <returns>One sentence.</returns>
    public static string Steps(PublishingGap gap) => gap switch
    {
        PublishingGap.NoBucket => "Under Podcast feeds, set the storage bucket and its key, then choose the Default feed.",
        PublishingGap.BucketUnusable => "Under Podcast feeds, Test publishing says what is wrong with the bucket.",
        PublishingGap.NoFeed => "Create a feed there, then choose it as Default feed in Settings.",
        _ => "Under Podcast feeds, choose the Default feed.",
    };

    /// <summary>The address of the page of audio-engine's web interface where this gap is closed.</summary>
    /// <param name="engineUrl">audio-engine's address.</param>
    /// <param name="gap">The gap audio-engine reported.</param>
    /// <returns>The address to open.</returns>
    public static string SetupUrl(string engineUrl, PublishingGap gap) =>
        engineUrl.TrimEnd('/') + "/" + (gap == PublishingGap.NoFeed ? FeedsPage : SettingsPage);

    private static string Sentence(string text)
    {
        var trimmed = text.Trim();
        return trimmed.EndsWith('.') || trimmed.EndsWith('!') || trimmed.EndsWith('?') ? trimmed : trimmed + ".";
    }
}
