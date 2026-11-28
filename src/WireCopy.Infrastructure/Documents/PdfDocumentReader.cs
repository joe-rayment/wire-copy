// <copyright file="PdfDocumentReader.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.DocumentLayoutAnalysis;
using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;
using UglyToad.PdfPig.DocumentLayoutAnalysis.ReadingOrderDetector;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;
using UglyToad.PdfPig.Exceptions;
using WireCopy.Application.DTOs.Documents;

namespace WireCopy.Infrastructure.Documents;

/// <summary>
/// Reads a PDF as one flow of text. A PDF only says where each glyph sits on each page, so
/// this rebuilds the reading: glyphs → words → lines → regions in reading order (columns
/// respected), then removes what belongs to the PAGE rather than the text — lines that
/// repeat at the same height page after page (running headers and footers), page numbers,
/// anything outside the visible page — and hands the rest to the flow builder, which joins
/// what a page or column break split.
/// </summary>
internal sealed partial class PdfDocumentReader : IDocumentFormatReader
{
    /// <summary>The top and bottom share of a page where running heads, feet and page numbers live.</summary>
    private const double MarginBand = 0.15;

    /// <summary>Lines whose baselines are within this many points sit at "the same height".</summary>
    private const double SameHeightTolerance = 8;

    public DocumentKind Kind => DocumentKind.Pdf;

    public ParsedDocument Read(Stream file, string fallbackTitle, CancellationToken cancellationToken)
    {
        PdfDocument pdf;
        try
        {
            pdf = PdfDocument.Open(file, new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true });
        }
        catch (PdfDocumentEncryptedException)
        {
            throw new DocumentReadException(DocumentParseFailure.PasswordProtected);
        }

        using (pdf)
        {
            var pages = new List<PageText>(pdf.NumberOfPages);
            for (var number = 1; number <= pdf.NumberOfPages; number++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                pages.Add(ReadPage(pdf, number));
            }

            if (pages.TrueForAll(p => p.Regions.Count == 0))
            {
                throw new DocumentReadException(DocumentParseFailure.NoText);
            }

            MarkFurniture(pages);
            var bodySize = DominantSize(pages);
            var flow = BuildFlow(pages, bodySize);
            var title = TakeTitle(flow, bodySize) ?? UsableMetadataTitle(pdf.Information?.Title) ?? fallbackTitle;
            var blocks = flow.ConvertAll(b => new DocumentBlock(b.Text, b.Kind));
            return new ParsedDocument(title, DocumentKind.Pdf, pdf.NumberOfPages, blocks);
        }
    }

    private static PageText ReadPage(PdfDocument pdf, int number)
    {
        var empty = new PageText(number - 1, 0, 1, []);
        try
        {
            var page = pdf.GetPage(number);
            var bounds = page.CropBox.Bounds;
            var upright = page.Rotation.Value == 0 && bounds.Height > 0;
            var bottom = upright ? bounds.Bottom : 0;
            var height = upright ? bounds.Height : page.Height;
            var letters = VisibleLetters(page, upright);
            if (letters.Count == 0)
            {
                return new PageText(number - 1, bottom, height, []);
            }

            var words = NearestNeighbourWordExtractor.Instance.GetWords(letters).ToList();
            var regions = new List<Region>();
            foreach (var block in InReadingOrder(words))
            {
                var lines = block.TextLines
                    .Select(BuildLine)
                    .Where(l => l.Text.Length > 0)
                    .OrderByDescending(l => l.Bottom)
                    .ToList();
                if (lines.Count > 0)
                {
                    regions.Add(new Region(lines));
                }
            }

            return new PageText(number - 1, bottom, height, regions);
        }
#pragma warning disable CA1031 // One damaged page must not cost the reader the rest of the document.
        catch (Exception)
#pragma warning restore CA1031
        {
            return empty;
        }
    }

    /// <summary>
    /// The glyphs a person would see reading the page: upright (a stamp set sideways up the
    /// margin is not part of the text), inside the visible page (printers' proof marks sit
    /// outside it), and without the doubled glyphs some software draws for a bold look.
    /// </summary>
    private static IReadOnlyList<Letter> VisibleLetters(Page page, bool upright)
    {
        var all = page.Letters;
        var horizontal = all.Where(l => l.TextOrientation == TextOrientation.Horizontal).ToList();
        if (horizontal.Count < all.Count * 0.2)
        {
            // A page set sideways throughout: better read at an angle than not at all.
            horizontal = [.. all];
        }

        if (upright)
        {
            var b = page.CropBox.Bounds;
            horizontal = horizontal
                .Where(l =>
                {
                    var c = l.BoundingBox.Centroid;
                    return c.X >= b.Left - 2 && c.X <= b.Right + 2 && c.Y >= b.Bottom - 2 && c.Y <= b.Top + 2;
                })
                .ToList();
        }

        return horizontal.Count == 0 ? horizontal : DuplicateOverlappingTextProcessor.Get(horizontal);
    }

    private static IEnumerable<TextBlock> InReadingOrder(List<Word> words)
    {
        var blocks = DocstrumBoundingBoxes.Instance.GetBlocks(words);
        return UnsupervisedReadingOrderDetector.Instance.Get(blocks);
    }

    /// <summary>
    /// One printed line. Footnote reference marks — small raised digits after a word — are
    /// left out: in a flow they are stray numbers in the middle of a sentence.
    /// </summary>
    private static Line BuildLine(TextLine textLine)
    {
        var letters = textLine.Words.SelectMany(w => w.Letters).Where(l => !string.IsNullOrWhiteSpace(l.Value)).ToList();
        var size = DominantSize(letters);
        var baseline = letters.Count == 0
            ? textLine.BoundingBox.Bottom
            : Median(letters.Where(l => SizeOf(l) >= size * 0.9).Select(l => l.StartBaseLine.Y).DefaultIfEmpty(textLine.BoundingBox.Bottom));
        var parts = new List<string>(textLine.Words.Count);
        var boldLetters = 0;
        var first = true;
        foreach (var word in textLine.Words.OrderBy(w => w.BoundingBox.Left))
        {
            var text = first ? word.Text : WithoutRaisedMark(word, size, baseline);
            text = FlowText.Clean(text);
            if (text.Length == 0)
            {
                continue;
            }

            first = false;
            parts.Add(text);
            boldLetters += word.Letters.Count(l => IsBold(l.FontName));
        }

        var box = textLine.BoundingBox;
        return new Line(string.Join(' ', parts), box.Left, box.Right, baseline, box.Top, size, letters.Count > 0 && boldLetters >= letters.Count * 0.8);
    }

    private static string WithoutRaisedMark(Word word, double lineSize, double baseline)
    {
        var letters = word.Letters;
        var keep = letters.Count;
        while (keep > 0 && IsRaisedMark(letters[keep - 1], lineSize, baseline))
        {
            keep--;
        }

        if (keep == letters.Count || letters.Count - keep > 3)
        {
            return word.Text;
        }

        return string.Concat(letters.Take(keep).Select(l => l.Value));
    }

    private static bool IsRaisedMark(Letter letter, double lineSize, double baseline)
    {
        var value = letter.Value;
        if (value.Length != 1 || !(char.IsDigit(value[0]) || "*†‡§".Contains(value[0], StringComparison.Ordinal)))
        {
            return false;
        }

        return SizeOf(letter) <= lineSize * 0.8 && letter.StartBaseLine.Y >= baseline + (lineSize * 0.15);
    }

    private static bool IsBold(string? fontName)
    {
        if (string.IsNullOrEmpty(fontName))
        {
            return false;
        }

        return fontName.Contains("Bold", StringComparison.OrdinalIgnoreCase)
            || fontName.Contains("Black", StringComparison.OrdinalIgnoreCase)
            || fontName.Contains("Heavy", StringComparison.OrdinalIgnoreCase)
            || fontName.Contains("Semibold", StringComparison.OrdinalIgnoreCase)
            || fontName.Contains("Demi", StringComparison.OrdinalIgnoreCase)
            || fontName.EndsWith("Medi", StringComparison.OrdinalIgnoreCase);
    }

    private static double SizeOf(Letter letter)
    {
        var size = letter.PointSize;
        return size > 1.5 ? size : Math.Max(letter.BoundingBox.Height * 1.4, 1);
    }

    private static double DominantSize(List<Letter> letters)
    {
        if (letters.Count == 0)
        {
            return 10;
        }

        return letters
            .GroupBy(l => Math.Round(SizeOf(l) * 2) / 2)
            .OrderByDescending(g => g.Count())
            .ThenByDescending(g => g.Key)
            .First()
            .Key;
    }

    /// <summary>The size most of the document's text is set in: the body, against which headings and footnotes are judged.</summary>
    private static double DominantSize(List<PageText> pages)
    {
        var weights = new Dictionary<double, int>();
        foreach (var line in pages.SelectMany(p => p.Regions).SelectMany(r => r.Lines).Where(l => !l.Furniture))
        {
            var key = Math.Round(line.Size * 2) / 2;
            weights[key] = weights.GetValueOrDefault(key) + line.Text.Length;
        }

        return weights.Count == 0 ? 10 : weights.OrderByDescending(w => w.Value).First().Key;
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        return sorted.Count == 0 ? 0 : sorted[sorted.Count / 2];
    }

    /// <summary>
    /// Marks the lines that belong to the page, not the text. A running header or footer is
    /// a line that says the same thing (digits aside) at the same height on several pages,
    /// in the top or bottom margin; a line that does so on most pages is furniture wherever
    /// it sits (a watermark, a margin stamp). A page number is recognised by its shape and,
    /// when it is a bare number, by counting upwards from page to page — which a column of
    /// figures in a table does not do.
    /// </summary>
    private static void MarkFurniture(List<PageText> pages)
    {
        var byKey = new Dictionary<string, List<(Line Line, PageText Page)>>(StringComparer.Ordinal);
        foreach (var page in pages)
        {
            foreach (var line in page.Regions.SelectMany(r => r.Lines))
            {
                var key = FlowText.FurnitureKey(line.Text);
                if (key.Length == 0 || (!key.Any(char.IsLetterOrDigit) && !key.Contains('#', StringComparison.Ordinal)))
                {
                    line.Furniture = true; // a printed rule or a row of dots: nothing to read
                    continue;
                }

                if (!byKey.TryGetValue(key, out var list))
                {
                    byKey[key] = list = [];
                }

                list.Add((line, page));
            }
        }

        var need = pages.Count <= 3 ? 2 : 3;
        var most = Math.Max(3, (int)Math.Ceiling(pages.Count * 0.6));
        foreach (var (key, occurrences) in byKey)
        {
            var bareNumber = FlowText.IsPageNumberKey(key);
            foreach (var cluster in ClusterByHeight(occurrences))
            {
                var pageCount = cluster.Select(o => o.Page.Index).Distinct().Count();
                var inMargin = cluster.TrueForAll(o => o.Page.InMargin(o.Line, MarginBand));
                var repeats = (inMargin && pageCount >= need) || (pages.Count >= 3 && pageCount >= most);
                if (repeats && (!bareNumber || CountsUpwards(cluster)))
                {
                    cluster.ForEach(o => o.Line.Furniture = true);
                }
            }
        }

        foreach (var page in pages)
        {
            MarkLonePageNumber(page);
        }
    }

    private static IEnumerable<List<(Line Line, PageText Page)>> ClusterByHeight(List<(Line Line, PageText Page)> occurrences)
    {
        var sorted = occurrences.OrderBy(o => o.Line.Bottom - o.Page.Bottom).ToList();
        var cluster = new List<(Line Line, PageText Page)>();
        double? last = null;
        foreach (var o in sorted)
        {
            var y = o.Line.Bottom - o.Page.Bottom;
            if (last is { } previous && y - previous > SameHeightTolerance)
            {
                yield return cluster;
                cluster = [];
            }

            cluster.Add(o);
            last = y;
        }

        if (cluster.Count > 0)
        {
            yield return cluster;
        }
    }

    /// <summary>Page numbers climb with the pages; the same figure repeated down a table does not.</summary>
    private static bool CountsUpwards(List<(Line Line, PageText Page)> cluster)
    {
        var numbers = cluster
            .OrderBy(o => o.Page.Index)
            .Select(o => FirstNumber(o.Line.Text))
            .ToList();
        if (numbers.Count < 2 || numbers.Exists(n => n < 0))
        {
            return false;
        }

        var rising = 0;
        for (var i = 1; i < numbers.Count; i++)
        {
            if (numbers[i] > numbers[i - 1])
            {
                rising++;
            }
        }

        return rising >= (numbers.Count - 1) * 0.8;
    }

    private static int FirstNumber(string text)
    {
        var start = -1;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsDigit(text[i]))
            {
                start = i;
                break;
            }
        }

        if (start < 0)
        {
            return -1;
        }

        var end = start;
        while (end < text.Length && char.IsDigit(text[end]) && end - start < 6)
        {
            end++;
        }

        return int.Parse(text.AsSpan(start, end - start), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// A page number that repeats nowhere (a short document, roman-numbered front matter):
    /// the outermost line of the page, in its margin, shaped like a page number.
    /// </summary>
    private static void MarkLonePageNumber(PageText page)
    {
        var lines = page.Regions.SelectMany(r => r.Lines).Where(l => !l.Furniture).ToList();
        if (lines.Count < 2)
        {
            return;
        }

        var top = lines.MaxBy(l => l.Bottom)!;
        var bottom = lines.MinBy(l => l.Bottom)!;
        foreach (var line in new[] { top, bottom }.Where(l => page.InMargin(l, 0.12)))
        {
            var key = FlowText.FurnitureKey(line.Text);
            if (FlowText.IsPageNumberKey(key) || (line.Text.Length <= 7 && FlowText.IsRomanNumeral(line.Text.ToLowerInvariant())))
            {
                line.Furniture = true;
            }
        }
    }

    private static string? UsableMetadataTitle(string? title)
    {
        var text = FlowText.Clean(title);
        const string wordPrefix = "Microsoft Word - ";
        if (text.StartsWith(wordPrefix, StringComparison.OrdinalIgnoreCase))
        {
            text = text[wordPrefix.Length..];
        }

        var extension = new[] { ".docx", ".doc", ".pdf", ".pptx", ".ppt", ".rtf" }
            .FirstOrDefault(e => text.EndsWith(e, StringComparison.OrdinalIgnoreCase));
        if (extension != null)
        {
            text = text[..^extension.Length];
        }

        text = text.Trim();
        if (text.Length < 3
            || text.StartsWith("untitled", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("PowerPoint Presentation", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return text;
    }

    /// <summary>One printed line of a page.</summary>
    private sealed class Line(string text, double left, double right, double bottom, double top, double size, bool bold)
    {
        public string Text { get; } = text;

        public double Left { get; } = left;

        public double Right { get; } = right;

        /// <summary>The baseline, in page units from the page's lower edge.</summary>
        public double Bottom { get; } = bottom;

        public double Top { get; } = top;

        public double Size { get; } = size;

        public bool Bold { get; } = bold;

        /// <summary>True for a line that belongs to the page (header, footer, page number), not the text.</summary>
        public bool Furniture { get; set; }
    }

    /// <summary>A block of lines that sit together on the page: a paragraph, a column, a heading.</summary>
    private sealed class Region(List<Line> lines)
    {
        public List<Line> Lines { get; } = lines;

        public double Left { get; } = lines.Min(l => l.Left);

        public double Right { get; } = lines.Max(l => l.Right);

        public double Top { get; } = lines.Max(l => l.Top);

        public double Bottom { get; } = lines.Min(l => l.Bottom);
    }

    /// <summary>A page's regions in reading order, with the page's lower edge and height to place lines by.</summary>
    private sealed class PageText(int index, double bottom, double height, List<Region> regions)
    {
        public int Index { get; } = index;

        public double Bottom { get; } = bottom;

        public double Height { get; } = height;

        public List<Region> Regions { get; } = regions;

        public bool InMargin(Line line, double band)
        {
            var share = (((line.Bottom + line.Top) / 2) - Bottom) / Height;
            return share <= band || share >= 1 - band;
        }
    }
}
