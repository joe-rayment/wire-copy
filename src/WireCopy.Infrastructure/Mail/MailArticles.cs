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

    /// <inheritdoc/>
    public bool Owns(string url) => url is not null && url.StartsWith(MailItem.Scheme, StringComparison.Ordinal);

    /// <inheritdoc/>
    public ExtractedArticle? Find(string url)
    {
        var id = MailItem.IdOf(url);
        var item = _store.Find(id);
        var text = _store.TextOf(id);
        if (item is null || string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        // Narration says the title before the text. A newsletter's own headline is the first
        // line of its body, and would be said twice.
        var paragraphs = text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        if (paragraphs.Length > 1 && SameLine(paragraphs[0], item.Title))
        {
            text = string.Join("\n\n", paragraphs.Skip(1));
        }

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
