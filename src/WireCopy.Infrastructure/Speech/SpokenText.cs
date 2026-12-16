// <copyright file="SpokenText.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using System.Text.RegularExpressions;

namespace WireCopy.Infrastructure.Speech;

/// <summary>
/// A paragraph as it should be said (workspace-76pwr): the words, without the things a
/// voice would stumble over or spell out - web addresses, footnote marks, list bullets.
/// </summary>
internal static partial class SpokenText
{
    /// <summary>Prepares a paragraph for the speech program.</summary>
    /// <param name="paragraph">The paragraph as shown.</param>
    /// <returns>What to say; empty when there is nothing sayable in it.</returns>
    public static string For(string? paragraph)
    {
        if (string.IsNullOrWhiteSpace(paragraph))
        {
            return string.Empty;
        }

        var text = WebAddress().Replace(paragraph, " link ");
        text = FootnoteMark().Replace(text, " ");
        text = LeadingMark().Replace(text, string.Empty);

        // A table row's cells, and a byline's parts, are joined with " · ": said as a pause.
        text = text.Replace(" · ", ", ", StringComparison.Ordinal);
        text = Spaces().Replace(text, " ").Trim();
        return text.Any(char.IsLetterOrDigit) ? text : string.Empty;
    }

    [GeneratedRegex(@"https?://\S+", RegexOptions.IgnoreCase)]
    private static partial Regex WebAddress();

    [GeneratedRegex(@"\[\d{1,3}\]")]
    private static partial Regex FootnoteMark();

    [GeneratedRegex(@"^\s*(?:[#>*•·▪–—]+\s*|-\s+)+")]
    private static partial Regex LeadingMark();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
