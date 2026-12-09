// Licensed under the MIT License. See LICENSE in the repository root.

namespace WireCopy.Infrastructure.Mail;

/// <summary>What Wire Copy remembers of the watched folder, so each message is taken once.</summary>
/// <param name="Key">Which mailbox this is about (<see cref="MailAccount.Key"/>).</param>
/// <param name="UidValidity">The folder's validity number; a new one means its message numbers started over.</param>
/// <param name="LastUid">The highest message number already looked at.</param>
/// <param name="LeftAlone">How many messages were in the folder when it was first watched; none of them was taken.</param>
/// <param name="Since">When the folder was first watched.</param>
internal sealed record MailboxMark(string Key, uint UidValidity, uint LastUid, int LeftAlone, DateTimeOffset Since);
