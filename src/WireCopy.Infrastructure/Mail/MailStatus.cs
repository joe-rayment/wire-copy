// Licensed under the MIT License. See LICENSE in the repository root.

namespace WireCopy.Infrastructure.Mail;

/// <summary>What the Mail page and the home footer say about reading mail.</summary>
internal sealed record MailStatus
{
    /// <summary>Whether a mail account has been typed in.</summary>
    public bool SetUp { get; init; }

    /// <summary>Whether the mailbox is being read right now.</summary>
    public bool Checking { get; init; }

    /// <summary>What went wrong at the last look, in plain words; null when it went well.</summary>
    public string? Problem { get; init; }

    /// <summary>When the mailbox was last read successfully.</summary>
    public DateTimeOffset? LastChecked { get; init; }

    /// <summary>The mailbox being watched: "name · folder".</summary>
    public string? Watching { get; init; }

    /// <summary>How many messages were already in the folder when it was first watched (none was taken).</summary>
    public int LeftAlone { get; init; }
}
