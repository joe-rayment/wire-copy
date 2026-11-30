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
/// <para>
/// While it reads, one more run of the program is kept started and waiting for its text
/// (workspace-njoda): starting the program is the slow part of a new passage, so the
/// next paragraph, and a skip, are given to a program that has already done it. Nothing
/// waits when nothing is being read.
/// </para>
/// </summary>
internal sealed class LiveSpeech : IDisposable
{
    private const int TooFastMs = 250;
    private const int EnoughWords = 8;

    // How far into a passage the waiting program is started: late enough not to compete
    // with the program that has just been given its words, and to have seen a voice that
    // cannot be used fail first; early enough to be ready when a short passage ends.
    private const int WaitingProgramAfterMs = 200;
    private static readonly UTF8Encoding Plain = new(encoderShouldEmitUTF8Identifier: false);

    private readonly SpeechProgram _program;
    private readonly IReadOnlyList<string> _passages;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private TaskCompletionSource _moved = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _run;
    private Process? _process;
    private Process? _waiting;
    private string? _waitingVoice;
    private int _waitingRate;
    private string? _voice;
    private int _rate;
    private int _current;
    private int _generation;
    private int _version;
    private bool _finished;
    private string? _problem;
    private string? _note;
    private string? _voiceRemark;

    /// <summary>Initializes a new instance of the <see cref="LiveSpeech"/> class.</summary>
    /// <param name="program">The speech program.</param>
    /// <param name="passages">What to say, in order, as shown: each is made sayable when its turn comes. Empty passages are passed over.</param>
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

    /// <summary>Takes the one-line remark waiting to be shown, if any (a voice that could not be used, a voice changed).</summary>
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
            SilenceSpeaker();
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

    /// <summary>
    /// Changes the voice from the next passage on: the one being spoken is left to finish
    /// in the voice it started with.
    /// </summary>
    /// <param name="voice">A voice by name, or null for the computer's own choice.</param>
    /// <param name="remark">The line to show when the change is heard.</param>
    public void UseVoice(string? voice, string remark)
    {
        var wanted = string.IsNullOrWhiteSpace(voice) ? null : voice;
        int generation;
        lock (_gate)
        {
            if (string.Equals(_voice, wanted, StringComparison.Ordinal))
            {
                return;
            }

            _voice = wanted;
            _voiceRemark = remark;

            // The program that is waiting was started for the old voice.
            DropWaiting();
            if (_run is null)
            {
                return;
            }

            generation = _generation;
        }

        StartWaiting(generation);
    }

    /// <summary>Stops speaking, now, and leaves nothing running.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            _generation++;
            SilenceSpeaker();
            DropWaiting();
        }
    }

    /// <inheritdoc/>
    public void Dispose() => Stop();

    private static int WordCount(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    // Caller holds the lock.
    private void SilenceSpeaker()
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

    // Caller holds the lock.
    private void DropWaiting()
    {
        var waiting = _waiting;
        _waiting = null;
        if (waiting is not null)
        {
            Kill(waiting);
            waiting.Dispose();
        }
    }

    // Caller holds the lock. The waiting program, when it was started for this voice and
    // rate; one started for another voice or rate is no use and is ended.
    private Process? TakeWaiting(string? voice, int rate)
    {
        var waiting = _waiting;
        if (waiting is null)
        {
            return null;
        }

        if (string.Equals(_waitingVoice, voice, StringComparison.Ordinal) && _waitingRate == rate)
        {
            _waiting = null;
            return waiting;
        }

        DropWaiting();
        return null;
    }

    /// <summary>Starts the program that will say the passage after this one, and leaves it waiting for its words.</summary>
    private void StartWaiting(int generation)
    {
        string? voice;
        int rate;
        lock (_gate)
        {
            if (generation != _generation || _waiting is not null)
            {
                return;
            }

            voice = _voice;
            rate = _rate;
        }

        // Started outside the lock: the screen reads Current under it.
        var started = Launch(voice, rate);
        if (started is null)
        {
            return;
        }

        lock (_gate)
        {
            if (generation == _generation && _waiting is null)
            {
                _waiting = started;
                _waitingVoice = voice;
                _waitingRate = rate;
                return;
            }
        }

        Kill(started);
        started.Dispose();
    }

    private Process? Launch(string? voice, int rate)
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

        try
        {
            return Process.Start(start);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            _logger.LogDebug("Speech program could not be started ({Kind})", ex.GetType().Name);
            return null;
        }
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
            var text = SpokenText.For(_passages[passage]);
            if (text.Length == 0)
            {
                passage++;
                continue;
            }

            string? voice;
            int rate;
            Process? waiting;
            lock (_gate)
            {
                if (generation != _generation)
                {
                    return;
                }

                voice = _voice;
                rate = _rate;
                waiting = TakeWaiting(voice, rate);
                if (_current != passage || _voiceRemark is not null)
                {
                    _current = passage;
                    _note = _voiceRemark ?? _note;
                    _voiceRemark = null;
                    Signal();
                }
            }

            var spoken = await SpeakOneAsync(waiting, text, voice, rate, generation, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            // A program that returns at once from a real sentence said nothing: some macOS
            // versions pass over a voice that way instead of failing.
            var silent = spoken.Exit == 0 && spoken.Milliseconds < TooFastMs && WordCount(text) >= EnoughWords;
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
                    _voiceRemark = null;
                    _note = $"The voice {voice} could not be used: reading with the system voice";
                    Signal();
                    continue;
                }

                _problem = Describe(spoken.Exit, spoken.Error, silent);
                DropWaiting();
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
                DropWaiting();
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

    /// <summary>
    /// Says one passage: gives the words to a program that was started ahead and is
    /// waiting, or to one started now, and returns when it has finished.
    /// </summary>
    private async Task<(int Exit, string? Error, bool Started, long Milliseconds)> SpeakOneAsync(
        Process? waiting, string text, string? voice, int rate, int generation, CancellationToken ct)
    {
        var process = waiting ?? Launch(voice, rate);
        if (process is null)
        {
            return (-1, "could not be started", false, 0);
        }

        using (process)
        {
            lock (_gate)
            {
                if (generation != _generation)
                {
                    Kill(process);
                    return (-1, null, true, 0);
                }

                _process = process;
            }

            var clock = Stopwatch.StartNew();
            try
            {
                var errors = process.StandardError.ReadToEndAsync(ct);
                var output = process.StandardOutput.ReadToEndAsync(ct);
                try
                {
                    await process.StandardInput.WriteAsync(text.AsMemory(), ct).ConfigureAwait(false);
                    process.StandardInput.Close();
                }
                catch (IOException)
                {
                    // The program closed its input without reading it: it has ended, or is
                    // about to, and its exit code and what it printed say why.
                }

                var ended = process.WaitForExitAsync(ct);
                var pause = Task.Delay(WaitingProgramAfterMs, ct);
                if (await Task.WhenAny(ended, pause).ConfigureAwait(false) == pause && !ct.IsCancellationRequested)
                {
                    StartWaiting(generation);
                }

                await ended.ConfigureAwait(false);
                await output.ConfigureAwait(false);
                var said = (await errors.ConfigureAwait(false)).Trim();
                var firstLine = said.Split('\n')[0].Trim();
                return (process.ExitCode, firstLine.Length > 120 ? firstLine[..120] : firstLine, true, clock.ElapsedMilliseconds);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
            {
                Kill(process);
                return (-1, null, true, clock.ElapsedMilliseconds);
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
