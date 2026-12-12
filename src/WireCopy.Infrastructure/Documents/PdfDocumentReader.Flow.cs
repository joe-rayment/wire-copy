// <copyright file="PdfDocumentReader.Flow.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using System.Text;
using WireCopy.Application.DTOs.Documents;

namespace WireCopy.Infrastructure.Documents;

/// <summary>
/// The second half of reading a PDF: turning the lines left on each page into paragraphs
/// and headings, and joining what the page cut — a paragraph that runs over a column or
/// page break, a word hyphenated at a line end — so the text reads straight through.
/// </summary>
internal sealed partial class PdfDocumentReader
{
    private static List<FlowBlock> BuildFlow(List<PageText> pages, double bodySize)
    {
        var knownWords = KnownWords(pages);
        var flow = new List<FlowBlock>();
        var heldNotes = new List<FlowBlock>();
        FlowBlock? open = null; // the paragraph a break may have cut: a later region may carry on from it

        foreach (var page in pages)
        {
            var items = PageItems(page, bodySize, knownWords, out var notes);
            for (var n = 0; n < items.Count; n++)
            {
                var item = items[n];
                if (item.Consumed)
                {
                    continue;
                }

                if (open != null && item.StartsRegion)
                {
                    var rest = Continues(open, item) ? item : ContinuationPastFloats(open, items, n);
                    if (rest != null)
                    {
                        open.Text = JoinPieces(open.Text, rest.Text, knownWords);
                        open.LastLineFull = rest.LastLineFull;
                        open.PageIndex = rest.PageIndex;
                        open.RegionTop = rest.RegionTop;
                        open.RegionBottom = rest.RegionBottom;
                        rest.Consumed = true;
                        flow.AddRange(heldNotes);
                        heldNotes.Clear();
                        if (!rest.EndsRegion || !MayRunOn(open))
                        {
                            open = null;
                        }

                        if (ReferenceEquals(rest, item))
                        {
                            continue;
                        }
                    }
                }

                flow.Add(item);
                if (open == null || !IsFloat(item, open))
                {
                    flow.AddRange(heldNotes);
                    heldNotes.Clear();
                    open = item.Kind == DocumentBlockKind.Paragraph && item.EndsRegion && !item.IsRow && MayRunOn(item) ? item : null;
                }
            }

            // A footnote belongs after the paragraph it hangs from — and when that paragraph
            // runs over the page, after its second half, not in the middle of its sentence.
            if (open != null)
            {
                heldNotes.AddRange(notes);
            }
            else
            {
                flow.AddRange(notes);
            }
        }

        flow.AddRange(heldNotes);
        return flow;
    }

    /// <summary>A page's paragraphs in reading order, its footnotes set aside.</summary>
    private static List<FlowBlock> PageItems(PageText page, double bodySize, HashSet<string> knownWords, out List<FlowBlock> notes)
    {
        var items = new List<FlowBlock>();
        notes = [];
        foreach (var region in page.Regions)
        {
            var lines = region.Lines.Where(l => !l.Furniture && !IsStrayMark(l, bodySize)).ToList();
            if (lines.Count == 0 || IsChartDebris(lines, bodySize))
            {
                continue;
            }

            var paragraphs = SplitParagraphs(lines, bodySize, knownWords, page.Index, region.Rows);
            if (IsFootnote(region, lines, page, bodySize))
            {
                notes.AddRange(paragraphs.Select(AsNote));
                continue;
            }

            for (var i = 0; i < paragraphs.Count; i++)
            {
                paragraphs[i].StartsRegion = i == 0;
                paragraphs[i].EndsRegion = i == paragraphs.Count - 1;
                paragraphs[i].RegionTop = region.Top;
                paragraphs[i].RegionBottom = region.Bottom;
                paragraphs[i].IsRow = region.Rows;
            }

            items.AddRange(paragraphs);
        }

        return items;
    }

    /// <summary>
    /// A figure, its labels and its caption often sit between the two halves of a paragraph
    /// (the column ends, the next one opens with a chart). Looks past such floats — smaller
    /// type, table rows, stray short lines — for the piece that carries the sentence on.
    /// </summary>
    private static FlowBlock? ContinuationPastFloats(FlowBlock open, List<FlowBlock> items, int from)
    {
        for (var n = from; n < items.Count && n < from + 14; n++)
        {
            var candidate = items[n];
            if (candidate.Consumed)
            {
                continue;
            }

            if (n > from && candidate.StartsRegion && candidate.Text.Length > 0 && char.IsLower(candidate.Text[0]) && Continues(open, candidate))
            {
                return candidate;
            }

            if (!IsFloat(candidate, open))
            {
                return null;
            }
        }

        return null;
    }

    private static bool IsFloat(FlowBlock block, FlowBlock body) =>
        block.IsRow || block.Size < body.Size * 0.97 || block.Text.Length < 60;

    private static bool MayRunOn(FlowBlock block) =>
        block.Text.EndsWith('-') || !FlowText.EndsSentence(block.Text);

    /// <summary>True when <paramref name="next"/> is the rest of the paragraph <paramref name="open"/> began.</summary>
    private static bool Continues(FlowBlock open, FlowBlock next)
    {
        if (next.Kind != DocumentBlockKind.Paragraph || Math.Abs(open.Size - next.Size) > open.Size * 0.1)
        {
            return false;
        }

        if (FlowText.StartsWithListMarker(next.Text))
        {
            return false;
        }

        if (open.Text.EndsWith('-'))
        {
            return true;
        }

        if (FlowText.EndsSentence(open.Text))
        {
            return false;
        }

        // A lower-case start carries on a sentence wherever it is. A capital only does
        // across a break (the next column, the next page), and only when the paragraph's
        // last line ran full width: it did not end there, the column did.
        var startsLower = next.Text.Length > 0 && char.IsLower(next.Text[0]);
        var acrossBreak = next.PageIndex != open.PageIndex || next.RegionTop > open.RegionBottom;
        return startsLower || (open.LastLineFull && acrossBreak);
    }

    /// <summary>
    /// Splits a region's lines into paragraphs. A new one starts after extra space, at a
    /// change of size or weight (a heading), at a list item, at a contents entry, at a
    /// first-line indent, or after a short line that ends a sentence.
    /// </summary>
    private static List<FlowBlock> SplitParagraphs(List<Line> lines, double bodySize, HashSet<string> knownWords, int pageIndex, bool rows)
    {
        var left = lines.Min(l => l.Left);
        var right = lines.Max(l => l.Right);
        var width = Math.Max(right - left, 1);
        var pitch = lines.Count < 2
            ? 0
            : Median(Enumerable.Range(1, lines.Count - 1).Select(i => lines[i - 1].Bottom - lines[i].Bottom));

        // How this region marks a new paragraph, read off its left edge. Either paragraphs
        // OPEN with an indent (the indented lines follow sentence ends), or entries HANG
        // (first line flush, the rest indented: a list of names, a bibliography).
        var indent = lines.ConvertAll(l => l.Left - left > l.Size * 0.9);
        var indentStarts = 0;
        var indentStartsAfterSentence = 0;
        for (var i = 1; i < lines.Count; i++)
        {
            if (indent[i] && !indent[i - 1])
            {
                indentStarts++;
                indentStartsAfterSentence += FlowText.EndsSentence(lines[i - 1].Text) ? 1 : 0;
            }
        }

        var indentCount = indent.Count(x => x);
        var opensWithIndent = indentStarts > 0 && indentStartsAfterSentence >= indentStarts * 0.6;
        var indentedLefts = lines.Where((_, i) => indent[i]).Select(l => l.Left).ToList();
        var hangs = !opensWithIndent && !indent[0] && indentCount > 0
            && lines.Count - indentCount >= 2
            && indentCount >= (lines.Count - indentCount) * 0.3
            && indentedLefts.Max() - indentedLefts.Min() <= lines[0].Size * 0.6; // one shared indent: centred lines do not have it

        // A list set one item to a line: most lines stop well short of the edge by choice,
        // where wrapped prose runs each line out to it.
        // (A line that stops short and is followed by a lower-case start, or ends on a
        // hyphen, was cut by wrapping all the same.)
        var shortLines = 0;
        var itemStarts = 0;
        for (var i = 0; i < lines.Count - 1; i++)
        {
            if (lines[i].Right < right - (width * 0.15) && !lines[i].Text.EndsWith('-'))
            {
                shortLines++;
                itemStarts += char.IsLower(lines[i + 1].Text[0]) ? 0 : 1;
            }
        }

        var oneItemPerLine = rows
            || (!hangs && lines.Count >= 3 && shortLines >= (lines.Count - 1) / 2.0 && itemStarts >= shortLines * 0.6);

        var groups = new List<List<Line>> { new() { lines[0] } };
        for (var i = 1; i < lines.Count; i++)
        {
            var previous = lines[i - 1];
            var current = lines[i];

            var gap = previous.Bottom - current.Bottom;
            var spaced = pitch > 0 && gap > pitch * 1.45;
            var resized = Math.Abs(current.Size - previous.Size) > Math.Max(current.Size, previous.Size) * 0.12;
            var reweighted = current.Bold != previous.Bold && (current.Bold ? current : previous).Text.Length <= 90
                && !IsRunIn(previous, current);
            var item = FlowText.StartsWithListMarker(current.Text);
            var entry = FlowText.StripContentsLeader(current.Text) != null || FlowText.StripContentsLeader(previous.Text) != null;
            var indented = opensWithIndent && indent[i] && !indent[i - 1] && FlowText.EndsSentence(previous.Text);
            var outdented = hangs && !indent[i];
            var ended = lines.Count >= 3
                && previous.Right < right - (width * 0.2)
                && FlowText.EndsSentence(previous.Text);

            if (spaced || resized || reweighted || item || entry || indented || outdented || ended || oneItemPerLine)
            {
                groups.Add([]);
            }

            groups[^1].Add(current);
        }

        var result = new List<FlowBlock>(groups.Count);
        foreach (var group in groups)
        {
            var text = JoinLines(group, knownWords);
            if (text.Length == 0)
            {
                continue;
            }

            var size = group.GroupBy(l => l.Size).OrderByDescending(g => g.Sum(l => l.Text.Length)).First().Key;
            var last = group[^1];
            result.Add(new FlowBlock
            {
                Text = text,
                Kind = IsHeading(group, text, size, bodySize) ? DocumentBlockKind.Heading : DocumentBlockKind.Paragraph,
                Size = size,
                Left = group[0].Left,
                PageIndex = pageIndex,
                LastLineFull = group.Count >= 2 && last.Right >= group.Max(l => l.Right) - (width * 0.07),
            });
        }

        return result;
    }

    /// <summary>A bold lead-in that carries straight on into its sentence ("Scope. This agreement…") is not a heading.</summary>
    private static bool IsRunIn(Line previous, Line current) =>
        previous.Bold && !current.Bold && !FlowText.EndsSentence(previous.Text) && previous.Right > current.Right - (current.Size * 2);

    private static bool IsHeading(List<Line> group, string text, double size, double bodySize)
    {
        if (group.Count > 3 || text.Length > 140 || !text.Any(char.IsLetter))
        {
            return false;
        }

        var end = text[^1];
        if (end == '.' || end == ',' || end == ';')
        {
            return false;
        }

        if (size >= bodySize * 1.15)
        {
            return true;
        }

        if (size < bodySize * 0.95)
        {
            return false;
        }

        if (group.TrueForAll(l => l.Bold) && text.Length <= 100)
        {
            return true;
        }

        var letters = text.Where(char.IsLetter).ToList();
        return letters.Count >= 4 && text.Length <= 80 && letters.TrueForAll(char.IsUpper);
    }

    /// <summary>
    /// A small mark on a line of its own: a footnote reference (or a footnote's own number)
    /// that the layout pass split off from its word. In a flow it is a stray digit.
    /// </summary>
    private static bool IsStrayMark(Line line, double bodySize)
    {
        if (line.Text.Length > 3 || line.Size > bodySize * 0.85)
        {
            return false;
        }

        return line.Text.All(c => char.IsDigit(c) || "*†‡§".Contains(c, StringComparison.Ordinal));
    }

    /// <summary>
    /// The lettering inside a chart or diagram — axis ticks, legend keys, box labels: type
    /// far smaller than the body, a word or two to a line. Out of its picture it is noise.
    /// </summary>
    private static bool IsChartDebris(List<Line> lines, double bodySize)
    {
        if (lines.Exists(l => l.Size > bodySize * 0.7))
        {
            return false;
        }

        var words = lines.Sum(l => l.Text.Count(c => c == ' ') + 1);
        return words <= lines.Count * 3;
    }

    /// <summary>
    /// Footnotes are set smaller than the body, at the foot of their column, with nothing
    /// in body size beneath them. (A caption is small too, but the text carries on below it.)
    /// </summary>
    private static bool IsFootnote(Region region, List<Line> lines, PageText page, double bodySize)
    {
        var size = lines.GroupBy(l => l.Size).OrderByDescending(g => g.Sum(l => l.Text.Length)).First().Key;
        if (size > bodySize * 0.92)
        {
            return false;
        }

        if ((region.Top - page.Bottom) / page.Height > 0.5)
        {
            return false;
        }

        foreach (var other in page.Regions)
        {
            if (ReferenceEquals(other, region) || other.Top >= region.Bottom)
            {
                continue;
            }

            var overlaps = other.Left < region.Right && other.Right > region.Left;
            var bodySized = other.Lines.Exists(l => !l.Furniture && l.Size > bodySize * 0.92);
            if (overlaps && bodySized)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// A footnote, as it reads in a flow: after its paragraph, announced as a note. Its
    /// number is dropped along with the reference marks in the text — without pages the
    /// numbers no longer point anywhere.
    /// </summary>
    private static FlowBlock AsNote(FlowBlock block)
    {
        var text = block.Text;
        var digits = 0;
        while (digits < text.Length && digits < 3 && (char.IsDigit(text[digits]) || "*†‡§".Contains(text[digits], StringComparison.Ordinal)))
        {
            digits++;
        }

        if (digits > 0 && digits < text.Length && !char.IsDigit(text[digits]))
        {
            text = text[digits..].TrimStart(' ', '.', ')');
        }

        block.Text = "Note: " + text;
        block.Kind = DocumentBlockKind.Paragraph;
        block.IsNote = true;
        return block;
    }

    private static string JoinLines(List<Line> lines, HashSet<string> knownWords)
    {
        var text = string.Empty;
        foreach (var piece in lines.Select(l => FlowText.StripContentsLeader(l.Text) ?? l.Text))
        {
            text = text.Length == 0 ? piece : JoinPieces(text, piece, knownWords);
        }

        return FlowText.CloseUpStops(text);
    }

    /// <summary>
    /// Joins two pieces a line break separated. A word broken with a hyphen is made whole
    /// again ("infra-" + "structure"), unless the document itself writes it with the hyphen
    /// elsewhere ("long-term"), in which case the hyphen is the word's own.
    /// </summary>
    private static string JoinPieces(string head, string tail, HashSet<string> knownWords)
    {
        if (tail.Length == 0)
        {
            return head;
        }

        if (head.Length < 2 || head[^1] != '-' || !char.IsLetter(head[^2]))
        {
            return head + " " + tail;
        }

        if (!char.IsLower(tail[0]))
        {
            return head + tail; // "COVID-" + "19", "Smith-" + "Jones": the hyphen is real
        }

        var start = head.Length - 1;
        while (start > 0 && (char.IsLetter(head[start - 1]) || head[start - 1] == '-'))
        {
            start--;
        }

        var end = 0;
        while (end < tail.Length && char.IsLetter(tail[end]))
        {
            end++;
        }

        var hyphenated = (head[start..] + tail[..end]).ToLowerInvariant();
        return knownWords.Contains(hyphenated) ? head + tail : head[..^1] + tail;
    }

    /// <summary>Every word the document writes whole, to tell a word's own hyphen from a line-break hyphen.</summary>
    private static HashSet<string> KnownWords(List<PageText> pages)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        var sb = new StringBuilder();
        foreach (var text in pages.SelectMany(p => p.Regions).SelectMany(r => r.Lines).Select(l => l.Text))
        {
            foreach (var ch in text)
            {
                if (char.IsLetter(ch) || ch == '-')
                {
                    sb.Append(char.ToLowerInvariant(ch));
                    continue;
                }

                Flush();
            }

            sb.Clear(); // the line's last word may be the broken one: it proves nothing
        }

        return words;

        void Flush()
        {
            if (sb.Length > 2 && sb.ToString().Trim('-').Contains('-', StringComparison.Ordinal))
            {
                words.Add(sb.ToString().Trim('-'));
            }

            sb.Clear();
        }
    }

    /// <summary>
    /// The document's title: the largest heading on its first page, when it is clearly
    /// larger than the body. It is taken out of the flow, since the reader shows it on top.
    /// </summary>
    private static string? TakeTitle(List<FlowBlock> flow, double bodySize)
    {
        if (flow.Count == 0)
        {
            return null;
        }

        var firstPage = flow[0].PageIndex;
        var best = flow
            .Where(b => b.PageIndex == firstPage && b.Kind == DocumentBlockKind.Heading && b.Text.Length is >= 4 and <= 200)
            .OrderByDescending(b => b.Size)
            .FirstOrDefault();
        if (best == null || best.Size < bodySize * 1.2)
        {
            return null;
        }

        flow.Remove(best);
        return best.Text;
    }

    /// <summary>One block of the flow while it is being put together.</summary>
    private sealed class FlowBlock
    {
        public required string Text { get; set; }

        public required DocumentBlockKind Kind { get; set; }

        public double Size { get; init; }

        /// <summary>Where the block's first line starts: on a slide, how deep a bullet is indented.</summary>
        public double Left { get; init; }

        public int PageIndex { get; set; }

        /// <summary>Where on its page the region this block ended in sits: tells a column break from a gap.</summary>
        public double RegionTop { get; set; }

        public double RegionBottom { get; set; }

        /// <summary>True when the paragraph's last line ran the full width: it did not end, it was cut.</summary>
        public bool LastLineFull { get; set; }

        public bool IsNote { get; set; }

        /// <summary>First paragraph of its region: the only place a cut paragraph can resume.</summary>
        public bool StartsRegion { get; set; }

        /// <summary>Last paragraph of its region: the only one a break can have cut.</summary>
        public bool EndsRegion { get; set; }

        /// <summary>A row of a table: never joined to its neighbours.</summary>
        public bool IsRow { get; set; }

        /// <summary>Already joined onto the paragraph it continued.</summary>
        public bool Consumed { get; set; }
    }
}
