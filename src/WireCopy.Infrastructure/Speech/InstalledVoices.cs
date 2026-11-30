// <copyright file="InstalledVoices.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using System.ComponentModel;
using System.Diagnostics;

namespace WireCopy.Infrastructure.Speech;

/// <summary>
/// The voices the speech program says are installed, remembered while the app is open
/// (workspace-njoda). Asking is a whole run of the program (<c>say -v ?</c>), and it used
/// to sit between the key and the first word, every time. Now the answer is kept: it is
/// asked for ahead of need, used from memory, and asked for again behind the voice's
/// back so that a voice installed since is found.
/// </summary>
internal static class InstalledVoices
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(4);
    private static readonly object Gate = new();
    private static IReadOnlyList<SayVoices.Voice>? _known;
    private static Task<IReadOnlyList<SayVoices.Voice>>? _asking;

    /// <summary>Gets the last answer, or null when the program has not answered yet.</summary>
    public static IReadOnlyList<SayVoices.Voice>? Known
    {
        get
        {
            lock (Gate)
            {
                return _known;
            }
        }
    }

    /// <summary>Asks the program which voices are installed, or joins a question already on its way.</summary>
    /// <param name="program">The speech program.</param>
    /// <returns>The voices; the last good answer when the program did not reply in time; none when it never has.</returns>
    public static Task<IReadOnlyList<SayVoices.Voice>> AskAsync(SpeechProgram program)
    {
        lock (Gate)
        {
            return _asking ??= Task.Run(() => AskOnceAsync(program));
        }
    }

    private static async Task<IReadOnlyList<SayVoices.Voice>> AskOnceAsync(SpeechProgram program)
    {
        var answer = program.HasVoices ? await ListAsync(program).ConfigureAwait(false) : [];
        lock (Gate)
        {
            // An empty answer (no reply in time) does not wipe a good one.
            if (answer.Count > 0 || _known is null)
            {
                _known = answer;
            }

            _asking = null;
            return _known;
        }
    }

    private static async Task<IReadOnlyList<SayVoices.Voice>> ListAsync(SpeechProgram program)
    {
        var start = new ProcessStartInfo(program.Path)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in SpeechProgram.ListVoicesArguments())
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(start);
            if (process is null)
            {
                return [];
            }

            using var limit = new CancellationTokenSource(Patience);
            try
            {
                var listing = await process.StandardOutput.ReadToEndAsync(limit.Token).ConfigureAwait(false);
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
                return SayVoices.Parse(listing);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                return [];
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return [];
        }
    }
}
