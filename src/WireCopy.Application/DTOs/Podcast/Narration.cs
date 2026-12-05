// Licensed under the MIT License. See LICENSE in the repository root.

namespace WireCopy.Application.DTOs.Podcast;

/// <summary>
/// Why a narration call did not succeed. Lets the UI and <c>PodcastFailureClassifier</c> route
/// a failure without parsing message text.
/// </summary>
public enum NarrationErrorKind
{
    /// <summary>No error.</summary>
    None,

    /// <summary>The audio-engine URL has not been set.</summary>
    NotConfigured,

    /// <summary>audio-engine could not be reached (not running, wrong address).</summary>
    Unreachable,

    /// <summary>audio-engine rejected the API key (401/403).</summary>
    Unauthorized,

    /// <summary>The selected engine inside audio-engine has no credentials (for example no OpenAI key).</summary>
    EngineNotConfigured,

    /// <summary>audio-engine refused the job because its estimated cost is over the budget (402).</summary>
    BudgetExceeded,

    /// <summary>audio-engine rejected the request itself (409/422).</summary>
    Rejected,

    /// <summary>The job ran and failed inside audio-engine.</summary>
    Failed,

    /// <summary>The caller cancelled the narration.</summary>
    Cancelled,

    /// <summary>A retryable server-side or network failure (5xx, dropped connection).</summary>
    Transient,
}

/// <summary>Coarse stage of a narration job, mapped from audio-engine's job phase.</summary>
public enum NarrationPhase
{
    /// <summary>Waiting in audio-engine's queue.</summary>
    Queued,

    /// <summary>Turning chapter text into audio.</summary>
    Synthesizing,

    /// <summary>Joining chapters into the final file.</summary>
    Assembling,

    /// <summary>Finished.</summary>
    Done,
}

/// <summary>One chapter of a narration request (one article of a reading list).</summary>
/// <param name="Title">Chapter title shown in the audiobook's chapter list.</param>
/// <param name="Text">The text to speak.</param>
/// <param name="SourceUrl">The article URL, if any (informational).</param>
public sealed record NarrationChapter(string Title, string Text, string? SourceUrl = null);

/// <summary>Everything audio-engine needs to narrate one audiobook.</summary>
public sealed record NarrationRequest
{
    /// <summary>Gets the audiobook title.</summary>
    public required string Title { get; init; }

    /// <summary>Gets the author tag.</summary>
    public string? Author { get; init; }

    /// <summary>Gets the album tag.</summary>
    public string? Album { get; init; }

    /// <summary>Gets the description tag.</summary>
    public string? Description { get; init; }

    /// <summary>Gets the genre tag.</summary>
    public string? Genre { get; init; }

    /// <summary>Gets the path of a JPEG or PNG cover image; ignored when the file does not exist.</summary>
    public string? CoverArtPath { get; init; }

    /// <summary>Gets the chapters, in order.</summary>
    public required IReadOnlyList<NarrationChapter> Chapters { get; init; }

    /// <summary>Gets the path the finished m4b is written to.</summary>
    public required string OutputPath { get; init; }

    /// <summary>Gets the reading list id, recorded as job metadata and part of the idempotency key.</summary>
    public string? ListId { get; init; }
}

/// <summary>Cost and cache estimate for one chapter.</summary>
public sealed record NarrationChapterEstimate(int Index, string? Title, int ChunksTotal, int ChunksCached, decimal EstimateUsd);

/// <summary>What narrating a <see cref="NarrationRequest"/> would cost, without doing it.</summary>
public sealed record NarrationEstimate
{
    /// <summary>Gets a value indicating whether the estimate was obtained.</summary>
    public bool Success { get; init; }

    /// <summary>Gets the user-facing failure message (starts with "audio-engine"); null on success.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>Gets the failure category.</summary>
    public NarrationErrorKind ErrorKind { get; init; }

    /// <summary>Gets the cost of the chunks not already cached in audio-engine.</summary>
    public decimal EstimateUsd { get; init; }

    /// <summary>Gets the cost with nothing cached.</summary>
    public decimal FullEstimateUsd { get; init; }

    /// <summary>Gets the estimated audio length in seconds.</summary>
    public double EstimatedDurationSeconds { get; init; }

    /// <summary>Gets a value indicating whether audio-engine's budget allows this job.</summary>
    public bool BudgetAllowed { get; init; } = true;

    /// <summary>Gets the reason the budget disallows the job, if it does.</summary>
    public string? BudgetReason { get; init; }

    /// <summary>Gets audio-engine's budget limit in USD, when one is set.</summary>
    public decimal? BudgetLimitUsd { get; init; }

    /// <summary>Gets the engine audio-engine priced this job for.</summary>
    public string EngineName { get; init; } = string.Empty;

    /// <summary>Gets a value indicating whether the job costs nothing (the engine runs locally; the full price is zero).</summary>
    public bool EngineIsLocal { get; init; }

    /// <summary>Gets the per-chapter breakdown.</summary>
    public IReadOnlyList<NarrationChapterEstimate> Chapters { get; init; } = [];
}

/// <summary>A progress update while a narration job runs.</summary>
public sealed record NarrationProgress
{
    /// <summary>Gets the coarse stage.</summary>
    public NarrationPhase Phase { get; init; }

    /// <summary>Gets overall completion from 0 to 1.</summary>
    public double Fraction { get; init; }

    /// <summary>Gets the 0-based chapter being narrated, when known.</summary>
    public int? ChapterIndex { get; init; }

    /// <summary>Gets the title of the chapter being narrated, when known.</summary>
    public string? ChapterTitle { get; init; }

    /// <summary>Gets the number of chapters, when known.</summary>
    public int? ChaptersTotal { get; init; }

    /// <summary>Gets the number of text chunks already synthesized.</summary>
    public int ChunksDone { get; init; }

    /// <summary>Gets the total number of text chunks.</summary>
    public int ChunksTotal { get; init; }

    /// <summary>Gets a free-text status line from audio-engine.</summary>
    public string? Message { get; init; }

    /// <summary>Gets audio-engine's own estimate of the time left, when it gives one.</summary>
    public TimeSpan? Remaining { get; init; }

    /// <summary>
    /// Gets a value indicating whether audio-engine has stopped answering and the wait for it to
    /// come back is still on (the other values are the last ones it reported).
    /// </summary>
    public bool EngineNotAnswering { get; init; }

    /// <summary>
    /// Gets the title of the job audio-engine is narrating ahead of this one while this one waits
    /// its turn; null when it is not waiting (workspace-wxll0.5).
    /// </summary>
    public string? WaitingBehind { get; init; }

    /// <summary>Gets how many parts the jobs ahead have narrated so far (with <see cref="WaitingBehind"/>).</summary>
    public int QueueDone { get; init; }

    /// <summary>Gets how many parts the jobs ahead have in all (with <see cref="WaitingBehind"/>).</summary>
    public int QueueTotal { get; init; }
}

/// <summary>
/// The series an episode belongs to, such as a routine (workspace-wxll0.5): a new episode replaces
/// an earlier one of the same series that the narration service has not finished.
/// </summary>
/// <param name="Key">A stable id of the series, for example <c>routine:&lt;id&gt;</c>.</param>
/// <param name="ListId">The reading list id of the episode about to be narrated; null to only cancel earlier ones.</param>
/// <param name="EpisodeNamePrefix">How the series' episode names start ("NYT daily · "): recognises jobs sent before the series was written on them.</param>
public sealed record NarrationSeries(string Key, string? ListId, string? EpisodeNamePrefix);

/// <summary>A chapter audio-engine skipped because narrating it failed.</summary>
public sealed record NarrationSkippedChapter(int Index, string? Title, string? Error);

/// <summary>Where audio-engine published a narrated episode. <c>Status</c> is pending, published or failed.</summary>
/// <param name="FeedName">The audio-engine feed name.</param>
/// <param name="Status">pending, published or failed.</param>
/// <param name="AudioUrl">The episode's audio URL once published.</param>
/// <param name="Error">Why publishing failed, when it did.</param>
public sealed record NarrationPublication(string FeedName, string Status, string? AudioUrl, string? Error);

/// <summary>The audio-engine feed episodes are published to by default.</summary>
/// <param name="Name">The feed's slug.</param>
/// <param name="Title">The feed's display title.</param>
/// <param name="SubscribeUrl">The secret RSS URL for podcast apps.</param>
public sealed record NarrationFeed(string Name, string Title, string? SubscribeUrl);

/// <summary>What audio-engine is missing when an episode sent to its default feed would not be published.</summary>
public enum PublishingGap
{
    /// <summary>Nothing: the episode would be published.</summary>
    None,

    /// <summary>No storage bucket is set for podcast feeds.</summary>
    NoBucket,

    /// <summary>A bucket is set, and audio-engine's own test of it failed.</summary>
    BucketUnusable,

    /// <summary>No feed exists.</summary>
    NoFeed,

    /// <summary>Feeds exist, and none is chosen as the default (or the chosen one is gone).</summary>
    NoDefaultFeed,
}

/// <summary>Whether audio-engine would publish an episode sent to its default feed, and what is missing when it would not.</summary>
/// <param name="Feed">The feed episodes go to; null when they would not be published.</param>
/// <param name="Gap">What is missing.</param>
/// <param name="Detail">audio-engine's own words about the gap, when it gave more than the gap's name; else null.</param>
public sealed record NarrationPublishing(NarrationFeed? Feed, PublishingGap Gap, string? Detail = null)
{
    /// <summary>Gets a value indicating whether an episode sent now would reach a feed.</summary>
    public bool WillPublish => Feed is not null && Gap == PublishingGap.None;
}

/// <summary>The outcome of a narration call.</summary>
public sealed record NarrationResult
{
    /// <summary>Gets a value indicating whether the m4b was produced and downloaded.</summary>
    public bool Success { get; init; }

    /// <summary>Gets the path of the downloaded file; null on failure.</summary>
    public string? OutputPath { get; init; }

    /// <summary>Gets the audio length.</summary>
    public TimeSpan Duration { get; init; }

    /// <summary>Gets the size of the downloaded file in bytes.</summary>
    public long Bytes { get; init; }

    /// <summary>Gets the cost audio-engine recorded for the job.</summary>
    public decimal CostUsd { get; init; }

    /// <summary>Gets the chapters audio-engine skipped (the file was still produced).</summary>
    public IReadOnlyList<NarrationSkippedChapter> SkippedChapters { get; init; } = [];

    /// <summary>Gets the user-facing failure message (starts with "audio-engine"); null on success.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>Gets the failure category.</summary>
    public NarrationErrorKind ErrorKind { get; init; }

    /// <summary>Gets the audio-engine job id, when a job was created.</summary>
    public string? JobId { get; init; }

    /// <summary>Gets where audio-engine published the episode; null when it has no default feed (narrated, not published).</summary>
    public NarrationPublication? Publication { get; init; }
}

/// <summary>One narration engine hosted by audio-engine; <c>IsDefault</c> marks the one it will narrate with.</summary>
public sealed record NarratorEngine(string Name, bool IsConfigured, bool IsDefault);

/// <summary>Result of <see cref="Interfaces.Podcast.IPodcastNarrator.CheckAsync"/>: can narration run right now?</summary>
public sealed record NarratorStatus
{
    /// <summary>Gets the audio-engine address that was checked.</summary>
    public string Url { get; init; } = string.Empty;

    /// <summary>Gets a value indicating whether audio-engine answered.</summary>
    public bool Reachable { get; init; }

    /// <summary>Gets a value indicating whether the API key was accepted.</summary>
    public bool Authorized { get; init; }

    /// <summary>Gets a value indicating whether every check passed and narration can start.</summary>
    public bool Ready { get; init; }

    /// <summary>Gets the engine audio-engine is set to narrate with (empty when it could not be asked).</summary>
    public string EngineName { get; init; } = string.Empty;

    /// <summary>Gets a value indicating whether the engine audio-engine is set to use is ready.</summary>
    public bool EngineConfigured { get; init; }

    /// <summary>Gets the engines audio-engine reports (empty when it could not be asked).</summary>
    public IReadOnlyList<NarratorEngine> Engines { get; init; } = [];

    /// <summary>Gets the user-facing message (starts with "audio-engine"); describes readiness or the first failure.</summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>Gets the failure category; <see cref="NarrationErrorKind.None"/> when ready.</summary>
    public NarrationErrorKind ErrorKind { get; init; }
}
