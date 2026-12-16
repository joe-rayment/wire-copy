// <copyright file="LayoutBody.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using System.Globalization;
using System.Reflection;
using HtmlAgilityPack;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using WireCopy.Domain.Entities.Browser;

namespace WireCopy.Infrastructure.Browser;

/// <summary>
/// The body of a page as it is laid out: found in the rendered page by layout-body.js
/// (which marks it in the page, so the HTML snapshot carries it) and read back here. It is
/// what a dropped page is read aloud from, and what the reader falls back on when the
/// article extractor finds nothing. See layout-body.js for how the body is found.
/// </summary>
internal static class LayoutBody
{
    /// <summary>The fewest words a found body must have to stand in for the article extractor's.</summary>
    internal const int FallbackWords = 100;

    private const string ResourceName = "WireCopy.Browser.layout-body.js";

    private static readonly Lazy<string> ScriptText = new(LoadScript);

    /// <summary>
    /// Finds the body of the page now in <paramref name="page"/> and marks it there.
    /// Best-effort: a failure leaves the page unmarked and loading goes on without it.
    /// </summary>
    /// <param name="page">The loaded page.</param>
    /// <param name="readThrough">Scroll through the page first, for text that arrives as it is scrolled to.</param>
    /// <param name="logger">For one debug line; never the page's address or text.</param>
    /// <returns>A task.</returns>
    internal static async Task MarkAsync(IPage page, bool readThrough, ILogger logger)
    {
        try
        {
            var marked = await page.EvaluateAsync<int?>(ScriptText.Value, new { readThrough }).ConfigureAwait(false);
            logger.LogDebug("Body finder marked {Count} blocks", marked ?? 0);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Body finder failed (non-fatal)");
        }
    }

    /// <summary>The body marked in a page's HTML, or null when it carries none.</summary>
    /// <param name="html">The HTML snapshot of a page the body finder ran in.</param>
    /// <returns>The headline, paragraphs, headings and where reading starts.</returns>
    internal static LayoutBodyText? Read(string? html)
    {
        if (string.IsNullOrEmpty(html) || !html.Contains("data-wc-body=\"", StringComparison.Ordinal))
        {
            return null;
        }

        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var nodes = doc.DocumentNode.SelectNodes("//*[@data-wc-body]");
        if (nodes == null)
        {
            return null;
        }

        var blocks = new List<(int Order, string Text, bool Heading, bool Start)>();
        foreach (var node in nodes)
        {
            if (!int.TryParse(node.GetAttributeValue("data-wc-body", string.Empty), NumberStyles.None, CultureInfo.InvariantCulture, out var order))
            {
                continue;
            }

            var text = Tidy(node.Attributes["data-wc-body-t"]?.DeEntitizeValue);
            if (text.Length > 0)
            {
                blocks.Add((order, text, node.Attributes["data-wc-body-h"] != null, node.Attributes["data-wc-body-start"] != null));
            }
        }

        if (blocks.Count == 0)
        {
            return null;
        }

        blocks.Sort((a, b) => a.Order.CompareTo(b.Order));
        var paragraphs = new List<string>(blocks.Count);
        var headings = new List<int>();
        var start = 0;
        var words = 0;
        foreach (var block in blocks)
        {
            if (block.Start && start == 0)
            {
                start = paragraphs.Count;
            }

            if (block.Heading)
            {
                headings.Add(paragraphs.Count);
            }
            else
            {
                words += block.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            }

            paragraphs.Add(block.Text);
        }

        var title = Tidy(doc.DocumentNode.SelectSingleNode("/html")?.Attributes["data-wc-body-title"]?.DeEntitizeValue);
        return new LayoutBodyText(title, paragraphs, headings, start, words);
    }

    private static string Tidy(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? string.Empty
            : string.Join(' ', text.Replace(' ', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // The file opens with a comment explaining it; what is handed to the page is the
    // function itself, which Playwright recognises as one and calls with its argument.
    private static string LoadScript()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{ResourceName}' is missing from the build");
        using var reader = new StreamReader(stream);
        var text = reader.ReadToEnd();
        var at = text.IndexOf("async (opts)", StringComparison.Ordinal);
        return at >= 0 ? text[at..] : text;
    }
}
