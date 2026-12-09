// Licensed under the MIT License. See LICENSE in the repository root.

namespace WireCopy.Infrastructure.Mail;

/// <summary>workspace-ja1oc — what Wire Copy keeps of one message: who wrote it, what it is called, and its words.</summary>
/// <param name="Title">The subject; of a forwarded message, the original one.</param>
/// <param name="Sender">Who wrote it; of a forwarded message, the original writer.</param>
/// <param name="SenderAddress">The address the message actually came from (the forwarder's, when forwarded).</param>
/// <param name="Paragraphs">The text, one entry per paragraph, in reading order.</param>
internal sealed record MailText(string Title, string Sender, string SenderAddress, IReadOnlyList<string> Paragraphs)
{
    /// <summary>The whole text, paragraphs separated by a blank line.</summary>
    public string Text => string.Join("\n\n", Paragraphs);

    /// <summary>How many words the text has.</summary>
    public int Words => Paragraphs.Sum(CountWords);

    /// <summary>Counts the words in a piece of text.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The number of whitespace-separated words.</returns>
    public static int CountWords(string text)
    {
        var count = 0;
        var inWord = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                inWord = false;
            }
            else if (!inWord)
            {
                inWord = true;
                count++;
            }
        }

        return count;
    }
}
