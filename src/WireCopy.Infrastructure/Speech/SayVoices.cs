// <copyright file="SayVoices.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using System.Text.RegularExpressions;

namespace WireCopy.Infrastructure.Speech;

/// <summary>
/// The voices macOS has installed, read from what <c>say -v ?</c> prints (workspace-76pwr),
/// and which of them to read aloud with. macOS marks its better voices in the name:
/// "(Premium)" above "(Enhanced)" above the small ones every Mac ships with. Siri voices
/// are never in the list: <c>say</c> only uses one when it is the Mac's system voice and
/// no voice is named.
/// </summary>
internal static partial class SayVoices
{
    /// <summary>The setting value that means "the best voice installed".</summary>
    public const string Auto = "";

    /// <summary>The setting value that means "whatever macOS has as its system voice".</summary>
    public const string System = "system";

    /// <summary>Reads a voice listing.</summary>
    /// <param name="listing">What <c>say -v ?</c> printed.</param>
    /// <returns>The voices, in the order listed.</returns>
    public static IReadOnlyList<Voice> Parse(string? listing)
    {
        var voices = new List<Voice>();
        foreach (var line in (listing ?? string.Empty).Split('\n'))
        {
            var match = ListingLine().Match(line.TrimEnd('\r'));
            if (!match.Success)
            {
                continue;
            }

            var name = match.Groups["name"].Value.Trim();
            voices.Add(new Voice(name, match.Groups["locale"].Value, TierOf(name)));
        }

        return voices;
    }

    /// <summary>The best of the better voices for a language, when one is installed.</summary>
    /// <param name="voices">The installed voices.</param>
    /// <param name="locale">The reader's locale, such as en_US or en-GB.</param>
    /// <returns>A Premium or Enhanced voice, or null when only the small voices are installed.</returns>
    public static Voice? Best(IReadOnlyList<Voice> voices, string locale)
    {
        var wanted = locale.Replace('-', '_');
        var language = wanted.Split('_')[0];
        return voices
            .Where(voice => voice.Tier > 0 && voice.Locale.Split('_')[0].Equals(language, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(voice => voice.Tier)
            .ThenByDescending(voice => voice.Locale.Equals(wanted, StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();
    }

    /// <summary>What a stored choice comes to on this computer.</summary>
    /// <param name="setting">The stored choice: <see cref="Auto"/>, <see cref="System"/>, or a voice's name.</param>
    /// <param name="voices">The installed voices.</param>
    /// <param name="locale">The reader's locale.</param>
    /// <returns>The voice to name to <c>say</c>, or null to let macOS use its system voice.</returns>
    public static string? Resolve(string? setting, IReadOnlyList<Voice> voices, string locale)
    {
        if (string.IsNullOrWhiteSpace(setting))
        {
            return Best(voices, locale)?.Name;
        }

        return setting.Equals(System, StringComparison.OrdinalIgnoreCase) ? null : setting;
    }

    /// <summary>The choices the Settings row steps through: best installed, system voice, then each better voice.</summary>
    /// <param name="voices">The installed voices.</param>
    /// <param name="locale">The reader's locale.</param>
    /// <returns>The stored values, in the order offered.</returns>
    public static IReadOnlyList<string> Choices(IReadOnlyList<Voice> voices, string locale)
    {
        var language = locale.Replace('-', '_').Split('_')[0];
        var choices = new List<string> { Auto, System };
        choices.AddRange(voices
            .Where(voice => voice.Locale.Split('_')[0].Equals(language, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(voice => voice.Tier)
            .Select(voice => voice.Name));
        return choices;
    }

    private static int TierOf(string name)
    {
        if (name.Contains("(Premium)", StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        return name.Contains("(Enhanced)", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
    }

    // "Ava (Premium)       en_US    # Hello! My name is Ava."
    [GeneratedRegex(@"^(?<name>.+?)\s+(?<locale>[a-z]{2,3}_[A-Za-z0-9]{2,}(?:[_@-][A-Za-z0-9]+)?)\s+#")]
    private static partial Regex ListingLine();

    /// <summary>One installed voice.</summary>
    /// <param name="Name">Its name, as <c>say -v</c> takes it.</param>
    /// <param name="Locale">Its locale, such as en_US.</param>
    /// <param name="Tier">2 for Premium, 1 for Enhanced, 0 otherwise.</param>
    public sealed record Voice(string Name, string Locale, int Tier);
}
