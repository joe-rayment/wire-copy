// <copyright file="LiveSpeech.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;

namespace WireCopy.Infrastructure.Speech;

/// <summary>
/// One spell of reading aloud (workspace-76pwr): a list of passages spoken in order by
/// the computer's speech program, one run of the program per passage, starting when the
/// one before has finished. The passage being spoken is always known, so the screen can
/// follow it; stopping kills the program, which is what makes the sound stop at once.
/// </summary>
internal sealed class LiveSpeech : IDisposable
{
    private const int TooFastMs = 250;
    private const int EnoughWords = 8;
    private static readonly UTF8Encoding Plain = new(encoderShouldEmitUTF8Identifier: false);

    private readonly SpeechProgram _program;
    private readonly IReadOnlyList<string> _passages;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private TaskCompletionSource _moved = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _run;
    private Process? _process;
    private string? _voice;
    private int _rate;
    private int _current;
    private int _generation;
    private int _version;
    private bool _finished;
    private string? _problem;
    private string? _note;

    /// <summary>Initializes a new instance of the <see cref="LiveSpeech"/> class.</summary>
    /// <param name="program">The speech program.</param>
    /// <param name="passages">What to say, in order. Empty passages are passed over.</param>
    /// <param name="voice">A voice by name, or null for the computer's own choice.</param>
    /// <param name="wordsPerMinute">The speaking rate.</param>
    /// <param name="logger">Where failures are logged.</param>
    public LiveSpeech(SpeechProgram program, IReadOnlyList<string> passages, string? voice, int wordsPerMinute, ILogger logger)
    {
        _program = program;
        _passages = passages;
        _voice = string.IsNullOrWhiteSpace(voice) ? null : voice;
        _rate = SpeechProgram.ClampRate(wordsPerMinute);
        _logger = logger;
    }

    /// <summary>Gets the passage being spoken (or the last one spoken).</summary>
    public int Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    /// <summary>Gets a value indicating whether the last passage has been spoken to its end.</summary>
    public bool Finished
    {
        get
        {
            lock (_gate)
            {
                return _finished;
            }
        }
    }

    /// <summary>Gets why the speech stopped by itself, when it failed.</summary>
    public string? Problem
    {
        get
        {
            lock (_gate)
            {
                return _problem;
            }
        }
    }

    /// <summary>Gets the speaking rate, in words per minute.</summary>
    public int WordsPerMinute
    {
        get
        {
            lock (_gate)
            {
                return _rate;
            }
        }
    }

    /// <summary>Gets the voice named to the program, or null when the computer chooses.</summary>
    public string? Voice
    {
        get
        {
            lock (_gate)
            {
                return _voice;
            }
        }
    }

    /// <summary>Gets a number that changes whenever <see cref="Moved"/> completes: what the screen compares to know it is behind.</summary>
    public int Version => Volatile.Read(ref _version);

    /// <summary>Gets a task that completes when the passage changes, the end is reached, or it fails.</summary>
    public Task Moved
    {
        get
        {
            lock (_gate)
            {
                return _moved.Task;
            }
        }
    }

    /// <summary>Takes the one-line remark waiting to be shown, if any (a voice that could not be used).</summary>
    /// <returns>The remark, or null.</returns>
    public string? TakeNote()
    {
        lock (_gate)
        {
            var note = _note;
            _note = null;
            return note;
        }
    }

    /// <summary>Starts speaking at a passage, dropping whatever was being said.</summary>
    /// <param name="passage">The passage to start at.</param>
    public void SpeakFrom(int passage)
    {
        CancellationTokenSource run;
        int generation;
        lock (_gate)
        {
            Silence();
            _finished = false;
            _problem = null;
            _current = Math.Clamp(passage, 0, Math.Max(0, _passages.Count - 1));
            generation = ++_generation;
            run = _run = new CancellationTokenSource();
        }

        var from = Current;
        _ = Task.Run(() => RunAsync(from, generation, run.Token));
    }

    /// <summary>Changes the speaking rate; the passage being spoken starts again at the new rate.</summary>
    /// <param name="wordsPerMinute">The new rate.</param>
    public void SetRate(int wordsPerMinute)
    {
        int passage;
        lock (_gate)
        {
            _rate = SpeechProgram.ClampRate(wordsPerMinute);
            passage = _current;
        }

        SpeakFrom(passage);
    }

    /// <summary>Stops speaking, now.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            _generation++;
            Silence();
        }
    }

    /// <inheritdoc/>
    public void Dispose() => Stop();

    private static int WordCount(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    // Caller holds the lock.
    private void Silence()
    {
        try
        {
            _run?.Cancel();
            _run?.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Already over.
        }

        _run = null;
        Kill(_process);
        _process = null;
    }

    private void Kill(Process? process)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            _logger.LogDebug("Speech program was already gone ({Kind})", ex.GetType().Name);
        }
    }

    private async Task RunAsync(int from, int generation, CancellationToken ct)
    {
        var fellBack = false;
        var passage = from;
        while (passage < _passages.Count)
        {
            var text = _passages[passage];
            if (string.IsNullOrWhiteSpace(text))
            {
                passage++;
                continue;
            }

            string? voice;
            int rate;
            lock (_gate)
            {
                if (generation != _generation)
                {
                    return;
                }

                voice = _voice;
                rate = _rate;
                if (_current != passage)
                {
                    _current = passage;
                    Signal();
                }
            }

            var clock = Stopwatch.StartNew();
            var spoken = await SpeakOneAsync(text, voice, rate, generation, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            // A program that returns at once from a real sentence said nothing: some macOS
            // versions pass over a voice that way instead of failing.
            var silent = spoken.Exit == 0 && clock.ElapsedMilliseconds < TooFastMs && WordCount(text) >= EnoughWords;
            if (spoken.Exit == 0 && !silent)
            {
                passage++;
                continue;
            }

            lock (_gate)
            {
                if (generation != _generation)
                {
                    return;
                }

                if (spoken.Started && voice is not null && !fellBack)
                {
                    // A voice that cannot be used: say so once, carry on with the
                    // computer's own voice, and say this passage again.
                    fellBack = true;
                    _voice = null;
                    _note = $"The voice {voice} could not be used: reading with the system voice";
                    Signal();
                    continue;
                }

                _problem = Describe(spoken.Exit, spoken.Error, silent);
                Signal();
            }

            _logger.LogWarning("Speech program {Program} failed (exit {Exit}, silent {Silent})", _program.Name, spoken.Exit, silent);
            return;
        }

        lock (_gate)
        {
            if (generation == _generation)
            {
                _finished = true;
                Signal();
            }
        }
    }

    private string Describe(int exit, string? error, bool silent)
    {
        if (silent)
        {
            return $"{_program.Name} finished without speaking: reading aloud stopped";
        }

        return string.IsNullOrWhiteSpace(error)
            ? $"{_program.Name} stopped with an error ({exit}): reading aloud stopped"
            : $"{_program.Name}: {error}";
    }

    private async Task<(int Exit, string? Error, bool Started)> SpeakOneAsync(string text, string? voice, int rate, int generation, CancellationToken ct)
    {
        var start = new ProcessStartInfo(_program.Path)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = Plain,
        };
        foreach (var argument in _program.SpeakArguments(rate, voice))
        {
            start.ArgumentList.Add(argument);
        }

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("no process");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return (-1, "could not be started", false);
        }

        using (process)
        {
            lock (_gate)
            {
                if (generation != _generation)
                {
                    Kill(process);
                    return (-1, null, true);
                }

                _process = process;
            }

            try
            {
                var errors = process.StandardError.ReadToEndAsync(ct);
                var output = process.StandardOutput.ReadToEndAsync(ct);
                await process.StandardInput.WriteAsync(text.AsMemory(), ct).ConfigureAwait(false);
                process.StandardInput.Close();
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
                await output.ConfigureAwait(false);
                var said = (await errors.ConfigureAwait(false)).Trim();
                var firstLine = said.Split('\n')[0].Trim();
                return (process.ExitCode, firstLine.Length > 120 ? firstLine[..120] : firstLine, true);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
            {
                Kill(process);
                return (-1, null, true);
            }
            finally
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_process, process))
                    {
                        _process = null;
                    }
                }
            }
        }
    }

    // Caller holds the lock.
    private void Signal()
    {
        var done = _moved;
        _moved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Increment(ref _version);
        done.TrySetResult();
    }
}
