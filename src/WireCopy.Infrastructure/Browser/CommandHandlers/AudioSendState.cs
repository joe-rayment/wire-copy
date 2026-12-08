// Licensed under the MIT License. See LICENSE in the repository root.

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>Where one thing sent to audio stands.</summary>
internal enum AudioSendState
{
    /// <summary>Waiting behind another send.</summary>
    Queued,

    /// <summary>Checking (and, when local, starting) audio-engine; waiting for a routine's narration to end.</summary>
    GettingReady,

    /// <summary>Collecting, narrating, putting together or publishing.</summary>
    Running,

    /// <summary>An episode was made.</summary>
    Done,

    /// <summary>No episode was made.</summary>
    Failed,

    /// <summary>Stopped by the user.</summary>
    Cancelled,
}
