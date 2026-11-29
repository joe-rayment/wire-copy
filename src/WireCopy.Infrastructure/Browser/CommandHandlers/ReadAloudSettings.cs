// <copyright file="ReadAloudSettings.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using WireCopy.Application.Interfaces;
using WireCopy.Infrastructure.Speech;

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>
/// The Settings row for the voice that reads aloud (workspace-76pwr). On a Mac the row
/// steps through: the best voice installed, the system voice (the only way to a Siri
/// voice), then each voice installed for the reader's language. A computer whose speech
/// program has one voice says so; a computer with none says that.
/// </summary>
internal static class ReadAloudSettings
{
    /// <summary>The words under the row.</summary>
    public const string Helper =
        "Shift+F in the reader reads the article aloud. On a Mac, better voices are a download: System Settings, Accessibility, Spoken Content (Read & Speak on newer versions), System voice, Manage Voices";

    private static SpeechProgram? _program;
    private static IReadOnlyList<SayVoices.Voice> _voices = [];
    private static bool _looked;

    /// <summary>Gets a value indicating whether this computer can read aloud at all.</summary>
    public static bool Available => _program is not null;

    /// <summary>Looks once for the speech program and its voices; the row is drawn from what was found.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task that ends when the look is over.</returns>
    public static async Task WarmUpAsync(CancellationToken ct)
    {
        if (_looked)
        {
            return;
        }

        _program = SpeechProgram.Find();
        if (_program is not null)
        {
            _voices = await BrowserOrchestrator.InstalledVoicesAsync(_program, ct).ConfigureAwait(false);
        }

        _looked = true;
    }

    /// <summary>What the row shows as its value.</summary>
    /// <param name="store">The settings.</param>
    /// <returns>The voice in words.</returns>
    public static string Describe(IUserSettingsStore store)
    {
        if (_program is null)
        {
            return "No speech program on this computer";
        }

        if (!_program.HasVoices)
        {
            return $"{_program.Name} (its own voice)";
        }

        var setting = store.Get(BrowserOrchestrator.ReadAloudVoiceKey);
        if (string.IsNullOrWhiteSpace(setting))
        {
            var best = SayVoices.Best(_voices, BrowserOrchestrator.ReadAloudLocale());
            return best is null
                ? "Best installed — none better than the system voice"
                : $"Best installed — {best.Name}";
        }

        return setting.Equals(SayVoices.System, StringComparison.OrdinalIgnoreCase)
            ? "System voice (chosen in macOS; can be a Siri voice)"
            : setting;
    }

    /// <summary>Moves the choice on by one.</summary>
    /// <param name="store">The settings.</param>
    /// <returns>One line saying what is now chosen, or why nothing changed.</returns>
    public static string Next(IUserSettingsStore store)
    {
        if (_program is null)
        {
            return "No speech program on this computer: there is no voice to choose";
        }

        if (!_program.HasVoices)
        {
            return $"{_program.Name} has the one voice here";
        }

        var choices = SayVoices.Choices(_voices, BrowserOrchestrator.ReadAloudLocale());
        var current = store.Get(BrowserOrchestrator.ReadAloudVoiceKey) ?? SayVoices.Auto;
        var at = -1;
        for (var i = 0; i < choices.Count; i++)
        {
            if (choices[i].Equals(current, StringComparison.OrdinalIgnoreCase))
            {
                at = i;
                break;
            }
        }

        var next = choices[(at + 1) % choices.Count];
        if (next.Length == 0)
        {
            store.Remove(BrowserOrchestrator.ReadAloudVoiceKey);
        }
        else
        {
            store.Set(BrowserOrchestrator.ReadAloudVoiceKey, next);
        }

        return $"Read-aloud voice: {Describe(store)}";
    }
}
