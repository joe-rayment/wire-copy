// <copyright file="FlowText.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using System.Text;
using System.Text.RegularExpressions;
using WireCopy.Application.DTOs.Documents;

namespace WireCopy.Infrastructure.Documents;

/// <summary>
/// Text rules shared by the document readers: tidying a run of text, recognising page
/// furniture (page numbers, lines that repeat on every page or slide) and telling where a
/// sentence ends, so a document reads as one uninterrupted flow.
/// </summary>
internal static partial class FlowText
{
    private const string SentenceEnders = ".!?:;";
    private const string ClosingMarks = "\"'”’)]»";

    /// <summary>Collapses whitespace, expands ligatures and drops soft hyphens and control characters.</summary>
    public static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var ch in text)
        {
            if (ch == '­' || ch == '﻿' || ch == '​')
            {
                continue;
            }

            if (char.IsWhiteSpace(ch) || char.IsControl(ch) || ch == ' ')
            {
                pendingSpace = sb.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }

            switch (ch)
            {
                case 'ﬀ': sb.Append("ff"); break;
                case 'ﬁ': sb.Append("fi"); break;
                case 'ﬂ': sb.Append("fl"); break;
                case 'ﬃ': sb.Append("ffi"); break;
                case 'ﬄ': sb.Append("ffl"); break;
                default: sb.Append(ch); break;
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// The bullet shown at each depth of a slide's list: "•", then "–", then "·". All
    /// three are marks the read-aloud voice passes over in silence.
    /// </summary>
    public static string Bullet(int depth) => depth switch
    {
        <= 0 => "• ",
        1 => "– ",
        _ => "· ",
    };

    /// <summary>
    /// The heading that opens a slide: "Slide 4: Costs", or "Slide 4" for a slide with no
    /// title. The number is the one PowerPoint shows beside the slide, so someone paging
    /// through the deck while listening always knows which slide is being read.
    /// </summary>
    public static string SlideHeading(int number, string? title, bool hidden = false)
    {
        var name = "Slide " + number.ToString(System.Globalization.CultureInfo.InvariantCulture) + (hidden ? " (hidden)" : string.Empty);
        return string.IsNullOrEmpty(title) ? name : name + ": " + title;
    }

    /// <summary>Closes the gap a PDF sometimes leaves before a comma or full stop ("HTTP , which").</summary>
    public static string CloseUpStops(string text) =>
        text.Contains(" ,", StringComparison.Ordinal) || text.Contains(" .", StringComparison.Ordinal)
            ? SpaceBeforeStop().Replace(text, "$1")
            : text;

    /// <summary>True when the text ends a sentence (closing quotes and brackets ignored).</summary>
    public static bool EndsSentence(string text)
    {
        var end = text.Length - 1;
        while (end >= 0 && (ClosingMarks.Contains(text[end], StringComparison.Ordinal) || char.IsWhiteSpace(text[end])))
        {
            end--;
        }

        return end >= 0 && SentenceEnders.Contains(text[end], StringComparison.Ordinal);
    }

    /// <summary>True for a line that opens a list item or a numbered clause ("•", "-", "1.", "3.2.1", "(a)", "iv)").</summary>
    public static bool StartsWithListMarker(string text) => ListMarker().IsMatch(text);

    /// <summary>
    /// A contents-list entry's dot leader and page number ("Risk factors ........ 12") mean
    /// nothing once the pages are gone: returns the entry without them, or null when the
    /// line is not such an entry.
    /// </summary>
    public static string? StripContentsLeader(string line)
    {
        var match = ContentsLeader().Match(line);
        return match.Success ? match.Groups[1].Value.TrimEnd() : null;
    }

    /// <summary>
    /// Removes a table of contents. Its entries are the document's own headings listed
    /// ahead of time with page numbers that no longer exist; in a flow it is a page of
    /// noise before the text starts. It is only removed when that is certain: a heading
    /// "Contents", then short entries, then the first entry AGAIN — the body beginning.
    /// </summary>
    public static IReadOnlyList<DocumentBlock> WithoutContentsList(IReadOnlyList<DocumentBlock> blocks)
    {
        for (var i = 0; i < blocks.Count; i++)
        {
            if (!ContentsHeading().IsMatch(blocks[i].Text))
            {
                continue;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var j = i + 1; j < blocks.Count && j - i < 600 && blocks[j].Text.Length <= 160; j++)
            {
                var key = ContentsEntryKey(blocks[j].Text);
                if (seen.Contains(key))
                {
                    return seen.Count >= 3 ? [.. blocks.Take(i), .. blocks.Skip(j)] : blocks;
                }

                seen.Add(key);
            }

            return blocks;
        }

        return blocks;
    }

    /// <summary>
    /// The form of a line used to spot repeats across pages: lower-case, every run of
    /// digits as '#', rules and leaders dropped, so "Page 3 of 12" and "Page 4 of 12" match.
    /// </summary>
    public static string FurnitureKey(string text)
    {
        var sb = new StringBuilder(text.Length);
        var lastWasDigit = false;
        var lastWasSpace = true;
        foreach (var ch in text)
        {
            if (char.IsDigit(ch))
            {
                if (!lastWasDigit)
                {
                    sb.Append('#');
                }

                lastWasDigit = true;
                lastWasSpace = false;
                continue;
            }

            lastWasDigit = false;
            if (char.IsWhiteSpace(ch) || ch == '_' || ch == '…' || ch == ' ')
            {
                if (!lastWasSpace)
                {
                    sb.Append(' ');
                }

                lastWasSpace = true;
                continue;
            }

            sb.Append(char.ToLowerInvariant(ch));
            lastWasSpace = false;
        }

        return sb.ToString().Trim();
    }

    /// <summary>True when a furniture key is nothing but a page number: "#", "page # of #", "- # -", "#/#", "p. #".</summary>
    public static bool IsPageNumberKey(string key) => PageNumberKey().IsMatch(key);

    /// <summary>True for a lone roman numeral, as front matter is often numbered (i, ii, iii).</summary>
    public static bool IsRomanNumeral(string text) => RomanNumeral().IsMatch(text);

    [GeneratedRegex(@"^\s*(?:[•‣◦▪●⁃∙·\-–—\*]\s+|\(?(?:\d{1,3}|[a-zA-Z]|[ivxlc]{1,5})[\.\)]\s+|\d{1,3}(?:\.\d{1,3})+\.?\s+)", RegexOptions.CultureInvariant)]
    private static partial Regex ListMarker();

    [GeneratedRegex(@"^(.*?\S)\s*(?:\.\s?){4,}\s*(?:\d{1,4}|[ivxlc]{1,7})\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex ContentsLeader();

    [GeneratedRegex(@"^(?:(?:page|p\.?|pg\.?)\s*)?#(?:\s*(?:of|/)\s*#)?$|^[-–—|]\s*#\s*[-–—|]$", RegexOptions.CultureInvariant)]
    private static partial Regex PageNumberKey();

    [GeneratedRegex(@"(?<=\w) ([,.])(?=\s|$)", RegexOptions.CultureInvariant)]
    private static partial Regex SpaceBeforeStop();

    private static string ContentsEntryKey(string text) =>
        TrailingPageNumber().Replace(Clean(text), string.Empty).TrimEnd('.', ' ').ToLowerInvariant();

    [GeneratedRegex(@"^\s*(?:table\s+of\s+)?contents\s*:?\s*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ContentsHeading();

    [GeneratedRegex(@"\s+(?:\d{1,4}|[ivxlc]{1,7})$", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingPageNumber();

    [GeneratedRegex(@"^[ivxlcdm]{1,7}$", RegexOptions.CultureInvariant)]
    private static partial Regex RomanNumeral();
}
