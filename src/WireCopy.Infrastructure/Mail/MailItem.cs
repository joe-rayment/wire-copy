// Licensed under the MIT License. See LICENSE in the repository root.

using System.Text.Json.Serialization;

namespace WireCopy.Infrastructure.Mail;

/// <summary>Where a kept mail stands on its way to the podcast feed.</summary>
internal enum MailAudioState
{
    /// <summary>Kept; nothing has been sent to audio.</summary>
    Kept,

    /// <summary>In line to be narrated.</summary>
    Waiting,

    /// <summary>Being narrated now.</summary>
    Narrating,

    /// <summary>Narrated and published: it is in the podcast feed.</summary>
    InFeed,

    /// <summary>Narrated and saved on this computer, but not published.</summary>
    Saved,

    /// <summary>Narration made no episode; the detail says why.</summary>
    Failed,

    /// <summary>Too few words to read aloud; never sent.</summary>
    TooShort,

    /// <summary>Seen in the mailbox and left alone; the detail is the reason, worded to follow "left alone:".</summary>
    NotTaken,
}

/// <summary>workspace-ja1oc — one message Wire Copy took from the mailbox. Its words live beside the list, in a file of their own.</summary>
internal sealed record MailItem
{
    /// <summary>The start of every kept mail's address inside the app.</summary>
    public const string Scheme = "mail:";

    /// <summary>Wire Copy's own name for the item: sixteen hex digits, also the name of its text file.</summary>
    public required string Id { get; init; }

    /// <summary>The message's own Message-ID, by which a repeat is recognised.</summary>
    public string MessageId { get; init; } = string.Empty;

    /// <summary>The message's number in the watched folder.</summary>
    public uint Uid { get; init; }

    /// <summary>The subject; of a forwarded message, the original one.</summary>
    public required string Title { get; init; }

    /// <summary>Who wrote it; of a forwarded message, the original writer.</summary>
    public string Sender { get; init; } = string.Empty;

    /// <summary>The address it actually came from.</summary>
    public string SenderAddress { get; init; } = string.Empty;

    /// <summary>When the mail server received it.</summary>
    public DateTimeOffset ReceivedAt { get; init; }

    /// <summary>How many words its text has.</summary>
    public int Words { get; init; }

    /// <summary>Where it stands on its way to the feed.</summary>
    public MailAudioState Audio { get; init; }

    /// <summary>What the state needs said with it: the feed's name, the reason it failed or was left.</summary>
    public string? AudioDetail { get; init; }

    /// <summary>How far the narration is, 0-100, while <see cref="Audio"/> is <see cref="MailAudioState.Narrating"/>.</summary>
    public int Percent { get; init; }

    /// <summary>The reading-list id every send of this item uses, so a repeat send replays the same audio job.</summary>
    public Guid ListId { get; init; }

    /// <summary>Whether the Mail page has been opened since it arrived.</summary>
    public bool Seen { get; init; }

    /// <summary>The item's address inside the app.</summary>
    [JsonIgnore]
    public string Url => Scheme + Id;

    /// <summary>The item id inside a <c>mail:</c> address; null for any other address.</summary>
    /// <param name="url">An address.</param>
    /// <returns>The id, or null.</returns>
    public static string? IdOf(string? url) =>
        url is not null && url.StartsWith(Scheme, StringComparison.Ordinal) && IsId(url[Scheme.Length..]) ? url[Scheme.Length..] : null;

    /// <summary>Whether a string is an item id: exactly sixteen lowercase hex digits, so it is always safe as a file name.</summary>
    /// <param name="id">The candidate.</param>
    /// <returns>True when it is one.</returns>
    public static bool IsId(string? id) => id is { Length: 16 } && id.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
}
