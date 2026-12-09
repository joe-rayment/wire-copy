// Licensed under the MIT License. See LICENSE in the repository root.

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using MimeKit;

namespace WireCopy.Infrastructure.Mail;

/// <summary>
/// workspace-ja1oc — turns one mail message into a title, a writer and plain paragraphs fit to
/// be read aloud. The message's HTML is only ever parsed for its words: nothing in it is
/// rendered, run or fetched. A forwarded message is read as the original: the forwarding
/// header is taken off, and its From and Subject become the writer and the title.
/// </summary>
internal static partial class MailMessageReader
{
    /// <summary>How far into a message a forwarding header is looked for (above it sits, at most, a short note).</summary>
    private const int ForwardSearchDepth = 30;

    /// <summary>
    /// How deep a message's HTML may nest. Mail is written by strangers: tens of thousands of
    /// tags opened inside each other would otherwise exhaust the stack and end the whole app,
    /// which no handler can catch. A real newsletter nests a few dozen deep; past this the
    /// parser refuses the message and it is listed as one Wire Copy could not read.
    /// </summary>
    private const int MaxNesting = 256;

    /// <summary>A footer line is only dropped when it is this short: a real paragraph that mentions unsubscribing stays.</summary>
    private const int BoilerplateMaxWords = 16;

    private static readonly HashSet<string> SkippedElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "head", "title", "meta", "link", "noscript", "svg", "img", "picture", "video", "audio",
        "iframe", "object", "embed", "form", "input", "button", "select", "textarea", "map", "template",
    };

    private static readonly HashSet<string> BlockElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "td", "th", "tr", "table", "tbody", "thead", "tfoot", "li", "ul", "ol", "h1", "h2", "h3", "h4", "h5", "h6",
        "blockquote", "hr", "section", "article", "header", "footer", "aside", "main", "nav", "pre", "center", "dl", "dt", "dd",
        "address", "figure", "figcaption",
    };

    /// <summary>Reads a message.</summary>
    /// <param name="message">The parsed message.</param>
    /// <returns>Its title, writer and paragraphs. The paragraphs are empty when the message has no words.</returns>
    public static MailText Read(MimeMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var from = message.From.Mailboxes.FirstOrDefault();
        var senderAddress = from?.Address ?? string.Empty;
        var sender = DisplayName(from?.Name, senderAddress);
        var title = StripSubjectPrefixes(message.Subject);

        var html = message.HtmlBody;
        var paragraphs = string.IsNullOrWhiteSpace(html) ? FromText(message.TextBody ?? string.Empty) : FromHtml(html);

        if (UnwrapForward(paragraphs) is { } forward)
        {
            paragraphs = forward.Body;
            sender = forward.Sender ?? sender;
            title = forward.Subject ?? title;
        }

        paragraphs = Clean(paragraphs);
        if (string.IsNullOrWhiteSpace(title))
        {
            title = "(no subject)";
        }

        return new MailText(title, sender, senderAddress, paragraphs);
    }

    /// <summary>The paragraphs of an HTML body, in reading order, with nothing hidden and no markup.</summary>
    /// <param name="html">The HTML.</param>
    /// <returns>One entry per block of text.</returns>
    internal static List<string> FromHtml(string html)
    {
        var doc = new HtmlDocument { OptionMaxNestedChildNodes = MaxNesting };
        doc.LoadHtml(html);
        var root = doc.DocumentNode.SelectSingleNode("//body") ?? doc.DocumentNode;
        var paragraphs = new List<string>();
        var line = new StringBuilder();
        Walk(root, line, paragraphs, 0);
        Flush(line, paragraphs);
        return paragraphs;
    }

    /// <summary>The paragraphs of a text-only body: blank lines separate them, hard line breaks inside one are joined.</summary>
    /// <param name="text">The text body.</param>
    /// <returns>One entry per paragraph; a forwarding header line is always its own entry.</returns>
    internal static List<string> FromText(string text)
    {
        var paragraphs = new List<string>();
        var line = new StringBuilder();
        foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var current = QuotePrefix().Replace(raw, string.Empty).Trim();
            if (current.Length == 0)
            {
                Flush(line, paragraphs);
                continue;
            }

            if (HeaderLine().IsMatch(current) || ForwardMarker().IsMatch(current))
            {
                Flush(line, paragraphs);
                Append(line, current);
                Flush(line, paragraphs);
                continue;
            }

            if (line.Length > 0)
            {
                line.Append(' '); // the line break inside a paragraph stood for a space
            }

            Append(line, current);
        }

        Flush(line, paragraphs);
        return paragraphs;
    }

    /// <summary>A subject without the Fwd:/Re: its travels added.</summary>
    /// <param name="subject">The subject as sent.</param>
    /// <returns>The bare subject.</returns>
    internal static string StripSubjectPrefixes(string? subject)
    {
        var text = Normalize(subject ?? string.Empty);
        while (true)
        {
            var stripped = SubjectPrefix().Replace(text, string.Empty, 1).TrimStart();
            if (stripped.Length == text.Length)
            {
                return text;
            }

            text = stripped;
        }
    }

    private static (List<string> Body, string? Sender, string? Subject)? UnwrapForward(List<string> paragraphs)
    {
        var limit = Math.Min(paragraphs.Count, ForwardSearchDepth);
        for (var i = 0; i < limit; i++)
        {
            var first = HeaderLine().Match(paragraphs[i]);
            if (!first.Success || !first.Groups["name"].Value.Equals("From", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? sender = null;
            string? subject = null;
            var dated = false;
            var end = i;
            while (end < paragraphs.Count && HeaderLine().Match(paragraphs[end]) is { Success: true } header)
            {
                var value = header.Groups["value"].Value.Trim();
                switch (header.Groups["name"].Value.ToUpperInvariant())
                {
                    case "FROM":
                        sender ??= ForwardedSender(value);
                        break;
                    case "SUBJECT":
                        subject ??= StripSubjectPrefixes(value);
                        break;
                    case "DATE" or "SENT":
                        dated = true;
                        break;
                    default:
                        break;
                }

                end++;
            }

            // A lone "From: ..." line in running text is not a forwarding header: it takes the
            // run of From + Date/Sent or Subject that every mail program writes.
            if (end - i >= 3 && (dated || subject != null))
            {
                return (paragraphs.GetRange(end, paragraphs.Count - end), sender, string.IsNullOrWhiteSpace(subject) ? null : subject);
            }
        }

        return null;
    }

    private static string? ForwardedSender(string value)
    {
        // "Name <a@b>", "Name [mailto:a@b]", "a@b", with quotes or emphasis marks around the name.
        var text = MailtoBracket().Replace(value, string.Empty);
        var angle = text.IndexOf('<', StringComparison.Ordinal);
        var name = (angle >= 0 ? text[..angle] : text).Trim().Trim('"', '\'', '*', '_').Trim();
        if (name.Length > 0)
        {
            return name;
        }

        var address = AddressInText().Match(value);
        return address.Success ? address.Value : null;
    }

    private static string DisplayName(string? name, string address)
    {
        var text = Normalize(name ?? string.Empty).Trim('"', '\'');
        if (text.Length > 0)
        {
            return text;
        }

        return address.Length > 0 ? address : "Unknown sender";
    }

    private static List<string> Clean(List<string> paragraphs)
    {
        var kept = new List<string>(paragraphs.Count);
        foreach (var paragraph in paragraphs)
        {
            var text = WebAddress().Replace(paragraph, string.Empty);
            text = EmptyBrackets().Replace(text, string.Empty);
            text = Normalize(text);
            if (!text.Any(char.IsLetterOrDigit))
            {
                continue;
            }

            if (MailText.CountWords(text) <= BoilerplateMaxWords && Boilerplate().IsMatch(text))
            {
                continue;
            }

            if (kept.Count > 0 && string.Equals(kept[^1], text, StringComparison.Ordinal))
            {
                continue;
            }

            kept.Add(text);
        }

        return kept;
    }

    private static void Walk(HtmlNode node, StringBuilder line, List<string> paragraphs, int depth)
    {
        if (depth > MaxNesting)
        {
            throw new FormatException("The message's HTML nests too deep to be read.");
        }

        switch (node.NodeType)
        {
            case HtmlNodeType.Text:
                Append(line, HtmlEntity.DeEntitize(node.InnerText));
                return;
            case HtmlNodeType.Comment:
                return;
            default:
                break;
        }

        var name = node.Name;
        if (node.NodeType == HtmlNodeType.Element)
        {
            if (SkippedElements.Contains(name) || IsHidden(node))
            {
                return;
            }

            if (name.Equals("br", StringComparison.OrdinalIgnoreCase))
            {
                Flush(line, paragraphs);
                return;
            }

            // A link whose text is its own address says nothing aloud.
            if (name.Equals("a", StringComparison.OrdinalIgnoreCase)
                && node.ChildNodes.Count > 0
                && node.ChildNodes.All(c => c.NodeType == HtmlNodeType.Text)
                && IsOnlyAnAddress(HtmlEntity.DeEntitize(string.Concat(node.ChildNodes.Select(c => c.InnerText))).Trim()))
            {
                return;
            }
        }

        var block = node.NodeType == HtmlNodeType.Element && BlockElements.Contains(name);
        if (block)
        {
            Flush(line, paragraphs);
        }

        foreach (var child in node.ChildNodes)
        {
            Walk(child, line, paragraphs, depth + 1);
        }

        if (block)
        {
            Flush(line, paragraphs);
        }
    }

    private static bool IsOnlyAnAddress(string text)
    {
        var match = WebAddress().Match(text);
        return match.Success && match.Index == 0 && match.Length == text.Length;
    }

    private static bool IsHidden(HtmlNode node)
    {
        if (node.Attributes.Contains("hidden"))
        {
            return true;
        }

        var style = node.GetAttributeValue("style", string.Empty);
        if (style.Length == 0)
        {
            return false;
        }

        // The preview line mail programs show beside the subject is hidden text at the top of the body.
        var compact = style.Replace(" ", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        return HiddenStyle().IsMatch(compact);
    }

    private static void Append(StringBuilder line, string text)
    {
        foreach (var c in text)
        {
            // Padding characters (zero-width, soft hyphen, the joiner preview lines are stuffed with) are not text.
            if (c == '͏' || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format)
            {
                continue;
            }

            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                if (line.Length > 0 && line[^1] != ' ')
                {
                    line.Append(' ');
                }

                continue;
            }

            line.Append(c);
        }
    }

    private static void Flush(StringBuilder line, List<string> paragraphs)
    {
        var text = line.ToString().Trim();
        line.Clear();
        if (text.Length > 0)
        {
            paragraphs.Add(text);
        }
    }

    private static string Normalize(string text)
    {
        var line = new StringBuilder(text.Length);
        Append(line, text);
        return line.ToString().Trim();
    }

    [GeneratedRegex(@"^(?:\s*(?:fwd?|fw|re|aw|wg|tr|rv)\s*:\s*)", RegexOptions.IgnoreCase)]
    private static partial Regex SubjectPrefix();

    [GeneratedRegex(@"^[*_]{0,2}(?<name>From|Date|Sent|Subject|To|Cc|Reply-To)\s*:[*_]{0,2}\s*(?<value>.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex HeaderLine();

    [GeneratedRegex(@"^(?:-{2,}\s*Forwarded message\s*-{2,}|Begin forwarded message:|-{2,}\s*Original Message\s*-{2,}|_{8,})\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex ForwardMarker();

    [GeneratedRegex(@"^(?:\s*>)+\s?")]
    private static partial Regex QuotePrefix();

    [GeneratedRegex(@"\[mailto:[^\]]*\]", RegexOptions.IgnoreCase)]
    private static partial Regex MailtoBracket();

    [GeneratedRegex(@"[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}", RegexOptions.IgnoreCase)]
    private static partial Regex AddressInText();

    [GeneratedRegex(@"<?(?:https?://|www\.)[^\s<>]+>?", RegexOptions.IgnoreCase)]
    private static partial Regex WebAddress();

    [GeneratedRegex(@"\(\s*\)|\[\s*\]|<\s*>")]
    private static partial Regex EmptyBrackets();

    [GeneratedRegex(@"display:none|visibility:hidden|mso-hide:all|max-height:0(?![.\d])|font-size:0(?![.\d])|opacity:0(?![.\d])")]
    private static partial Regex HiddenStyle();

    [GeneratedRegex(
        @"unsubscribe|view (?:this |it )?(?:email |message |post |newsletter )?(?:in|on) (?:your |a |the )?(?:web )?browser|view (?:it |this )?online|read (?:it |this )?(?:online|in (?:your |the )?(?:browser|app))|open in (?:the )?app|manage (?:your )?(?:email )?(?:preferences|subscription)|update (?:your )?(?:email )?preferences|email preferences|forwarded this (?:email|message|newsletter)|was this (?:email |newsletter )?forwarded to you|subscribe here|sign up here|sent from my |get the app|privacy policy|terms of service|all rights reserved|add us to your address book|no longer wish to receive|you(?: are|'re|’re) receiving this",
        RegexOptions.IgnoreCase)]
    private static partial Regex Boilerplate();
}
