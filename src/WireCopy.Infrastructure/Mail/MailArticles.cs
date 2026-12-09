// Licensed under the MIT License. See LICENSE in the repository root.

using WireCopy.Infrastructure.Podcast;

namespace WireCopy.Infrastructure.Mail;

/// <summary>
/// workspace-ja1oc — hands a kept mail to the audio line as an article: its title, its writer
/// and the words that were kept. Nothing is loaded from anywhere.
/// </summary>
internal sealed class MailArticles : IStoredArticleSource
{
    private readonly MailStore _store;

    public MailArticles(MailStore store)
    {
        _store = store;
    }

    /// <summary>
    /// A kept mail's paragraphs as they are read and narrated. The title is said, and shown,
    /// before the text; a newsletter's own headline is the first line of its body and would
    /// come twice, so that line is left out.
    /// </summary>
    /// <param name="title">The mail's title.</param>
    /// <param name="text">The kept text, paragraphs separated by a blank line.</param>
    /// <returns>The paragraphs; empty when there is no text.</returns>
    public static List<string> Body(string title, string? text)
    {
        var paragraphs = (text ?? string.Empty)
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        if (paragraphs.Count > 1 && SameLine(paragraphs[0], title))
        {
            paragraphs.RemoveAt(0);
        }

        return paragraphs;
    }

    /// <inheritdoc/>
    public bool Owns(string url) => url is not null && url.StartsWith(MailItem.Scheme, StringComparison.Ordinal);

    /// <inheritdoc/>
    public ExtractedArticle? Find(string url)
    {
        var id = MailItem.IdOf(url);
        var item = _store.Find(id);
        var paragraphs = item is null ? [] : Body(item.Title, _store.TextOf(id));
        if (item is null || paragraphs.Count == 0)
        {
            return null;
        }

        var text = string.Join("\n\n", paragraphs);
        return new ExtractedArticle
        {
            Title = item.Title,
            CleanedText = text,
            Author = string.IsNullOrWhiteSpace(item.Sender) || item.Sender == "Unknown sender" ? null : item.Sender,
            Url = item.Url,
            WordCount = MailText.CountWords(text),
        };
    }

    private static bool SameLine(string a, string b) =>
        string.Equals(Letters(a), Letters(b), StringComparison.OrdinalIgnoreCase);

    private static string Letters(string text) => new(text.Where(char.IsLetterOrDigit).ToArray());
}
