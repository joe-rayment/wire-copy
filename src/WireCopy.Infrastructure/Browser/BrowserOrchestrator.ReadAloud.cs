// <copyright file="BrowserOrchestrator.ReadAloud.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WireCopy.Application.DTOs.Browser;
using WireCopy.Application.Interfaces;
using WireCopy.Domain.Entities.Browser;
using WireCopy.Domain.Enums.Browser;
using WireCopy.Domain.ValueObjects.Browser;
using WireCopy.Infrastructure.Browser.UI;
using WireCopy.Infrastructure.Browser.UI.Renderers;
using WireCopy.Infrastructure.Speech;

namespace WireCopy.Infrastructure.Browser;

/// <summary>
/// Reading aloud (workspace-76pwr): Shift+F in the reader has the computer's own voice read the
/// article from where the reader is, a paragraph at a time, the reader's marker moving to
/// the paragraph being spoken. It is the quick, live counterpart of the podcast: nothing
/// is rendered ahead, nothing is kept, and audio-engine is not involved.
/// </summary>
public partial class BrowserOrchestrator
{
    /// <summary>Settings key: the voice to read aloud with ("" best installed, "system", or a voice's name).</summary>
    internal const string ReadAloudVoiceKey = "ReadAloudVoice";

    /// <summary>Settings key: the speaking rate, in words per minute.</summary>
    internal const string ReadAloudRateKey = "ReadAloudRate";

    private const int ReadAloudRateStep = 20;
    private LiveSpeech? _readAloud;
    private Page? _readAloudPage;
    private bool _readAloudSaysTitle;
    private int _readAloudSeen;

    /// <summary>The locale voices are chosen for: the computer's, or US English when it has none.</summary>
    /// <returns>A locale such as en_US.</returns>
    internal static string ReadAloudLocale()
    {
        var name = CultureInfo.CurrentUICulture.Name;
        return string.IsNullOrEmpty(name) ? "en_US" : name.Replace('-', '_');
    }

    /// <summary>Asks a speech program that has voices which ones are installed.</summary>
    /// <param name="program">The speech program.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The voices; none when the program has none to list or did not answer in time.</returns>
    internal static async Task<IReadOnlyList<SayVoices.Voice>> InstalledVoicesAsync(SpeechProgram program, CancellationToken cancellationToken)
    {
        if (!program.HasVoices)
        {
            return [];
        }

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

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                var listing = await process.StandardOutput.ReadToEndAsync(limit.Token).ConfigureAwait(false);
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
                return SayVoices.Parse(listing);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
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

    private async Task ToggleReadAloudAsync(RenderOptions options, CancellationToken cancellationToken)
    {
        if (_readAloud is not null)
        {
            StopReadAloud();
            _navigationService.Announce("⏸", "Reading aloud stopped", ttl: TimeSpan.FromSeconds(2));
            await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
            return;
        }

        var page = _navigationService.CurrentPage;
        if (_navigationService.CurrentContext.ViewMode != ViewMode.Readable || page?.HasReadableContent() != true)
        {
            _navigationService.SetStatusMessage("Reading aloud works in the reader: open an article first");
            await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
            return;
        }

        var program = SpeechProgram.Find();
        if (program is null)
        {
            _navigationService.SetStatusMessage(
                OperatingSystem.IsMacOS()
                    ? "This Mac's speech program (say) was not found: nothing can be read aloud"
                    : "No speech program on this computer (espeak-ng): nothing can be read aloud",
                TimeSpan.FromSeconds(6));
            await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
            return;
        }

        _lineCacheManager.EnsureLineCache(options);
        var spans = _lineCacheManager.ParagraphSpans;
        var texts = _lineCacheManager.ParagraphTexts;
        if (spans is null || texts is null || spans.Count == 0)
        {
            _navigationService.SetStatusMessage("Nothing here to read aloud");
            await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
            return;
        }

        // From where the reader is: the paragraph under the marker, or the headline first
        // when the reader has not left the top.
        var cursor = _navigationService.ReaderCursorLine;
        var title = SpokenText.For(page.Metadata.Title);
        var saysTitle = cursor < spans[0].StartLine && title.Length > 0;
        var passages = new List<string>(texts.Count + 1);
        if (saysTitle)
        {
            passages.Add(title);
        }

        passages.AddRange(texts.Select(SpokenText.For));
        var from = 0;
        if (!saysTitle)
        {
            var under = 0;
            while (under < spans.Count - 1 && cursor > spans[under].EndLine)
            {
                under++;
            }

            from = under;
        }

        var (voice, rate) = await ReadAloudChoiceAsync(program, cancellationToken).ConfigureAwait(false);
        _navigationService.StopSpeedRead();
        _readAloud = new LiveSpeech(program, passages, voice, rate, _logger);
        _readAloudSeen = _readAloud.Version;
        _readAloudPage = page;
        _readAloudSaysTitle = saysTitle;
        _readAloud.SpeakFrom(from);
        _navigationService.SetReadingAloud(true, rate);
        PlaceReadAloudMarker(options);

        var voiceName = voice ?? (program.HasVoices ? "the system voice" : program.Name);
        _navigationService.Announce(
            StatusBarRenderer.ReadAloudGlyph,
            $"Reading aloud — {voiceName}, {rate} wpm",
            new[]
            {
                new StatusKeyHint(KeyRegistry.KeyFor(CommandType.ToggleReadAloud), "stop"),
                new StatusKeyHint($"{KeyRegistry.KeyFor(CommandType.MoveDown)}/{KeyRegistry.KeyFor(CommandType.MoveUp)}", "skip"),
                new StatusKeyHint($"{KeyRegistry.KeyFor(CommandType.SpeedReadSlower)}/{KeyRegistry.KeyFor(CommandType.SpeedReadFaster)}", "speed"),
            },
            TimeSpan.FromSeconds(5),
            $"{StatusBarRenderer.ReadAloudGlyph}{rate}");
        await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The keys that steer the voice while it reads: slower and faster, next and previous
    /// paragraph, and Space to stop. Every other key does what it always does.
    /// </summary>
    /// <returns>True when the key was used up here.</returns>
    private async Task<bool> SteerReadAloudAsync(NavigationCommand command, RenderOptions options, CancellationToken cancellationToken)
    {
        var speech = _readAloud;
        if (speech is null)
        {
            return false;
        }

        switch (command.Type)
        {
            case CommandType.SpeedReadFaster:
            case CommandType.SpeedReadSlower:
                var rate = SpeechProgram.ClampRate(
                    speech.WordsPerMinute + (command.Type == CommandType.SpeedReadFaster ? ReadAloudRateStep : -ReadAloudRateStep));
                speech.SetRate(rate);
                _navigationService.SetReadingAloud(true, rate);
                StoreReadAloudRate(rate);
                _navigationService.Announce(
                    StatusBarRenderer.ReadAloudGlyph,
                    $"{rate} wpm",
                    ttl: TimeSpan.FromSeconds(1.5),
                    shortText: $"{StatusBarRenderer.ReadAloudGlyph}{rate}");
                break;

            case CommandType.MoveDown:
            case CommandType.MoveUp:
                var to = speech.Current + (command.Type == CommandType.MoveDown ? 1 : -1);
                if (to < 0 || to >= ReadAloudPassageCount())
                {
                    _navigationService.SetStatusMessage(to < 0 ? "Top of article" : "Last paragraph");
                    break;
                }

                speech.SpeakFrom(to);
                PlaceReadAloudMarker(options);
                break;

            case CommandType.ToggleSelection:
                StopReadAloud();
                _navigationService.Announce("⏸", "Reading aloud stopped", ttl: TimeSpan.FromSeconds(2));
                break;

            case CommandType.ToggleSpeedRead:
                // Speed read takes over: one or the other.
                StopReadAloud();
                return false;

            default:
                return false;
        }

        await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>The voice moved to another paragraph, reached the end, or failed: show it.</summary>
    private async Task FollowReadAloudAsync(RenderOptions options, CancellationToken cancellationToken)
    {
        var speech = _readAloud;
        if (speech is null)
        {
            return;
        }

        if (speech.TakeNote() is { } note)
        {
            // Said now, in place of the start line: a plain status message would wait
            // behind that line's key hints and show only when they had gone.
            _navigationService.Announce(StatusBarRenderer.ReadAloudGlyph, note, ttl: TimeSpan.FromSeconds(7));
        }

        if (speech.Problem is { } problem)
        {
            StopReadAloud();
            _navigationService.SetStatusMessage(problem, TimeSpan.FromSeconds(8), StatusSeverity.Error);
        }
        else if (speech.Finished)
        {
            StopReadAloud();
            _navigationService.Announce("✓", "Finished reading aloud", ttl: TimeSpan.FromSeconds(3));
        }
        else
        {
            PlaceReadAloudMarker(options);
        }

        await RenderCurrentPageAsync(options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The voice belongs to the article it started on, in the reader. Anywhere else - the
    /// link list, another page, the same page loaded again - it stops, and says so when
    /// the reader is still on screen to say it in.
    /// </summary>
    /// <returns>True when it stopped the voice.</returns>
    private bool StopReadAloudIfElsewhere()
    {
        if (_readAloud is null)
        {
            return false;
        }

        var inReader = _navigationService.CurrentContext.ViewMode == ViewMode.Readable;
        if (inReader && ReferenceEquals(_navigationService.CurrentPage, _readAloudPage))
        {
            return false;
        }

        StopReadAloud();
        if (inReader)
        {
            _navigationService.SetStatusMessage(
                $"The page changed: reading aloud stopped — {KeyRegistry.KeyFor(CommandType.ToggleReadAloud)} starts it again");
        }

        return true;
    }

    private void StopReadAloud()
    {
        _readAloud?.Dispose();
        _readAloud = null;
        _readAloudPage = null;
        _navigationService.SetReadingAloud(false, 0);
    }

    private int ReadAloudPassageCount() =>
        (_lineCacheManager.ParagraphSpans?.Count ?? 0) + (_readAloudSaysTitle ? 1 : 0);

    /// <summary>Puts the reader's marker on the paragraph being spoken and brings it into view.</summary>
    private void PlaceReadAloudMarker(RenderOptions options)
    {
        var speech = _readAloud;
        _lineCacheManager.EnsureLineCache(options);
        var spans = _lineCacheManager.ParagraphSpans;
        var lines = _lineCacheManager.CachedLines;
        if (speech is null || spans is null || lines is null || spans.Count == 0)
        {
            return;
        }

        var paragraph = speech.Current - (_readAloudSaysTitle ? 1 : 0);
        int first;
        int last;
        if (paragraph < 0)
        {
            // The headline: the marker goes on its line, not on the blank one above it.
            first = 0;
            while (first < spans[0].StartLine - 1 && string.IsNullOrWhiteSpace(lines[first]))
            {
                first++;
            }

            last = spans[0].StartLine - 1;
        }
        else
        {
            var span = spans[Math.Min(paragraph, spans.Count - 1)];
            first = span.StartLine;
            last = span.EndLine;
        }

        _navigationService.SetReaderCursorLine(first);

        // Keep the whole paragraph on screen when it fits: when its start or end is out
        // of view, its first line goes near the top.
        var scroll = _navigationService.CurrentContext.ScrollOffset;
        var height = GetReaderViewportHeight(options);
        if (first < scroll || last > scroll + height - 1)
        {
            var target = Math.Clamp(first - 2, 0, Math.Max(0, lines.Count - height));
            _navigationService.SetScrollOffset(target);
        }
    }

    private async Task<(string? Voice, int Rate)> ReadAloudChoiceAsync(SpeechProgram program, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var settings = scope.ServiceProvider.GetService<IUserSettingsStore>();
        var rate = int.TryParse(settings?.Get(ReadAloudRateKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out var stored)
            ? SpeechProgram.ClampRate(stored)
            : SpeechProgram.DefaultRate;
        if (!program.HasVoices)
        {
            return (null, rate);
        }

        var voices = await InstalledVoicesAsync(program, cancellationToken).ConfigureAwait(false);
        return (SayVoices.Resolve(settings?.Get(ReadAloudVoiceKey), voices, ReadAloudLocale()), rate);
    }

    private void StoreReadAloudRate(int rate)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            scope.ServiceProvider.GetService<IUserSettingsStore>()?.Set(ReadAloudRateKey, rate.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug("The read-aloud rate could not be kept ({Kind})", ex.GetType().Name);
        }
    }
}
