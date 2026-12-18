// Licensed under the MIT License. See LICENSE in the repository root.

using System.Threading.Channels;

namespace WireCopy.Application.Interfaces.Browser;

/// <summary>
/// Detects terminal resize events and signals them via a channel.
/// </summary>
public interface IResizeDetector : IDisposable
{
    /// <summary>
    /// Channel reader that emits true when a resize is detected.
    /// </summary>
    ChannelReader<bool> Resizes { get; }

    /// <summary>
    /// Starts polling for resize events.
    /// </summary>
    Task StartAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Asks for the screen to be drawn again as after a resize, although the terminal's size
    /// has not changed: a pane has reported sizes the last frame did not know (workspace-knw9x.1).
    /// </summary>
    void Nudge()
    {
    }
}
