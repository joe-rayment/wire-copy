// <copyright file="PrivateDocuments.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using System.Collections.Concurrent;

namespace WireCopy.Infrastructure.Documents;

/// <summary>
/// The rules that keep a dropped document private (workspace-80vp3).
/// <para>
/// ADDRESS. A document's page has the URL <c>document:&lt;n&gt;</c> — a counter, never its
/// path or its name — so every store and sender can refuse it by address alone, whoever
/// calls (<see cref="IsDocumentUrl"/>, <see cref="Guard"/>).
/// </para>
/// <para>
/// CONTENT. Some outlets never see an address, only text: the log, the narrator, the AI
/// client. For those the class keeps MARKS of every document read this session — one-way
/// hashes of its path, file name, title and of every run of five consecutive words of its
/// text — and <see cref="Mentions"/> answers whether a piece of text carries any of them.
/// The marks are hashes, not text, so they are kept until the app quits even after a
/// document is forgotten: nothing readable is retained, and a late log line still cannot
/// leak it.
/// </para>
/// </summary>
public static class PrivateDocuments
{
    public const string Scheme = "document";

    /// <summary>The one line every refused action answers with.</summary>
    public const string NotSaved = "Documents stay in memory only and are gone when you quit";

    /// <summary>What a log line that mentioned a document is replaced by.</summary>
    public const string Withheld = "[withheld: this line mentioned a private document]";

    private const int RunLength = 5;
    private const int MinSingleWord = 3;
    private const int PassageRuns = 8;

    // Runs[0] holds five-word runs; Runs[n] (n = 1..4) holds whole phrases of n words
    // (a short title, a file name) that are too short to make a five-word run.
    private static readonly ConcurrentDictionary<ulong, byte>[] Runs =
    [
        new(), new(), new(), new(), new(),
    ];

    private static int _next;
    private static int _marked;

    /// <summary>True once any document was read this session: the outlets start checking text.</summary>
    public static bool AnyMarked => Volatile.Read(ref _marked) != 0;

    /// <summary>True for a document's address: such a URL must never be stored, fetched or sent.</summary>
    public static bool IsDocumentUrl(string? url) =>
        url != null && url.StartsWith(Scheme + ":", StringComparison.OrdinalIgnoreCase);

    /// <summary>A fresh address for a document opened this session.</summary>
    public static string NextUrl() => $"{Scheme}:{Interlocked.Increment(ref _next)}";

    /// <summary>Refuses a document's address at a store or a sender: throws, so nothing is written.</summary>
    /// <exception cref="PrivateDocumentException">The URL is a document's.</exception>
    public static void Guard(string? url)
    {
        if (IsDocumentUrl(url))
        {
            throw new PrivateDocumentException();
        }
    }

    /// <summary>Refuses text that carries a passage of a document at an outlet that sends text away.</summary>
    /// <exception cref="PrivateDocumentException">The text carries a passage of a document.</exception>
    public static void GuardText(params string?[] texts)
    {
        if (texts.Any(Carries))
        {
            throw new PrivateDocumentException();
        }
    }

    /// <summary>
    /// Marks a file before it is read: its path and its name, which appear on screen while
    /// it is being read and when it is refused.
    /// </summary>
    public static void MarkFile(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        Volatile.Write(ref _marked, 1);
        MarkPhrase(path);
        try
        {
            MarkPhrase(Path.GetFileName(path));
            MarkPhrase(Path.GetFileNameWithoutExtension(path));
        }
        catch (ArgumentException)
        {
            // An odd path: the whole of it is marked already.
        }
    }

    /// <summary>Marks a document's title and every run of five consecutive words of its text.</summary>
    public static void MarkText(string? title, IEnumerable<string> paragraphs)
    {
        ArgumentNullException.ThrowIfNull(paragraphs);
        Volatile.Write(ref _marked, 1);
        MarkPhrase(title);
        foreach (var paragraph in paragraphs)
        {
            var words = Words(paragraph);
            if (words.Count >= 2)
            {
                MarkWords(words);
            }
        }
    }

    /// <summary>True when the text carries a path, a file name, a title or five consecutive words of a document.</summary>
    public static bool Mentions(string? text)
    {
        if (!AnyMarked || string.IsNullOrEmpty(text))
        {
            return false;
        }

        var words = Words(text);
        for (var length = 1; length <= RunLength; length++)
        {
            var set = Runs[length % RunLength];
            if (set.IsEmpty || words.Count < length)
            {
                continue;
            }

            for (var start = 0; start + length <= words.Count; start++)
            {
                if (set.ContainsKey(Hash(words, start, length)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// True when the text carries a PASSAGE of a document: several runs of five consecutive
    /// words. For outlets that send text away (the narrator, the AI client), where a single
    /// shared phrase ("at the end of the") must not stop an ordinary article.
    /// </summary>
    public static bool Carries(string? text)
    {
        if (!AnyMarked || string.IsNullOrEmpty(text) || Runs[0].IsEmpty)
        {
            return false;
        }

        var words = Words(text);
        var hits = 0;
        for (var start = 0; start + RunLength <= words.Count; start++)
        {
            if (Runs[0].ContainsKey(Hash(words, start, RunLength)) && ++hits >= PassageRuns)
            {
                return true;
            }
        }

        return false;
    }

    private static void MarkPhrase(string? phrase)
    {
        if (string.IsNullOrWhiteSpace(phrase))
        {
            return;
        }

        var words = Words(phrase);
        if (words.Count == 1 && words[0].Length < MinSingleWord)
        {
            return; // "1" or "a" identifies nothing and would withhold every log line
        }

        MarkWords(words);
    }

    private static void MarkWords(List<string> words)
    {
        if (words.Count == 0)
        {
            return;
        }

        if (words.Count < RunLength)
        {
            Runs[words.Count][Hash(words, 0, words.Count)] = 0;
            return;
        }

        for (var start = 0; start + RunLength <= words.Count; start++)
        {
            Runs[0][Hash(words, start, RunLength)] = 0;
        }
    }

    // Words as the marks see them: runs of letters and digits, lower-case. Punctuation,
    // quoting, escaping and line breaks between the words make no difference.
    private static List<string> Words(string text)
    {
        var words = new List<string>();
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && char.IsLetterOrDigit(text[i]))
            {
                if (start < 0)
                {
                    start = i;
                }

                continue;
            }

            if (start >= 0)
            {
                words.Add(text[start..i].ToLowerInvariant());
                start = -1;
            }
        }

        return words;
    }

    // FNV-1a over the words, with a separator so ("ab","c") and ("a","bc") differ.
    private static ulong Hash(List<string> words, int start, int length)
    {
        var hash = 14695981039346656037UL;
        for (var i = start; i < start + length; i++)
        {
            foreach (var ch in words[i])
            {
                hash = (hash ^ ch) * 1099511628211UL;
            }

            hash = (hash ^ 0x1F) * 1099511628211UL;
        }

        return hash;
    }
}
