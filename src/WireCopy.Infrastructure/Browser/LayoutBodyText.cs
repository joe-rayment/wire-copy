// <copyright file="LayoutBodyText.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using WireCopy.Domain.Entities.Browser;

namespace WireCopy.Infrastructure.Browser;

/// <summary>The body found in a page: its headline, its paragraphs (headings among them) and where reading starts.</summary>
/// <param name="Title">The page's headline, or empty when none was found.</param>
/// <param name="Paragraphs">Paragraphs, list items, table rows and headings, in reading order.</param>
/// <param name="Headings">Indexes into <paramref name="Paragraphs"/> that are section headings.</param>
/// <param name="Start">The paragraph the page's address points at (its #fragment); 0 for the top.</param>
/// <param name="Words">Words in the body, headings left out.</param>
internal sealed record LayoutBodyText(string Title, List<string> Paragraphs, IReadOnlyList<int> Headings, int Start, int Words)
{
    /// <summary>
    /// As readable content. The byline and date come from what the article extractor found
    /// in the same page, when it found anything; the body finder looks for neither.
    /// </summary>
    /// <param name="fallbackTitle">The page's title, when no headline was found.</param>
    /// <param name="alongside">The article extractor's content for the same page, or null.</param>
    /// <returns>The content.</returns>
    internal ReadableContent ToContent(string? fallbackTitle, ReadableContent? alongside)
    {
        var title = Title;
        if (title.Length == 0)
        {
            title = string.IsNullOrWhiteSpace(fallbackTitle) ? alongside?.Title ?? "Untitled" : fallbackTitle;
        }

        return ReadableContent.CreateWithHeadings(
            title,
            Paragraphs,
            Headings,
            alongside?.Author,
            alongside?.PublishedDate,
            alongside?.IsPaywalled ?? false,
            Start);
    }
}
