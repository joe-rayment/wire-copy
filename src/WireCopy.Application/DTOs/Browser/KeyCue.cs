// Licensed under the MIT License. See LICENSE in the repository root.

namespace WireCopy.Application.DTOs.Browser;

/// <summary>
/// A shortcut the person probably needs right now. While one is set, that key's hint is
/// drawn as a KEY CUE wherever it appears — the status line, a box's hint line, the
/// link-tree footer, the live-page rail: the highlight colour, pulsing. At most one at a
/// time, and only for as long as the need lasts; a cue that never goes out is noise.
/// Field names are camelCase on the wire.
/// </summary>
public sealed record KeyCue
{
    /// <summary>The key exactly as its hints print it, e.g. "|".</summary>
    public required string Key { get; init; }

    /// <summary>What the key does, worded as a hint label ("live page").</summary>
    public required string Action { get; init; }

    /// <summary>Why it is needed now, one short line ("captcha at example.com"); null when the hint says it already.</summary>
    public string? Reason { get; init; }
}
