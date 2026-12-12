// <copyright file="PdfDocumentReader.Slides.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using UglyToad.PdfPig;
using WireCopy.Application.DTOs.Documents;

namespace WireCopy.Infrastructure.Documents;

/// <summary>
/// A slide deck saved as a PDF (workspace-a0oig). Each page is one slide and is read on
/// its own, for someone listening while they page through the deck: a heading that says
/// which slide it is, then the slide's text in the order a person reads it (see
/// <see cref="ReadingOrder"/>), bullets keeping their depth. Nothing is ever joined across
/// two slides, and a title that several slides share is kept — on a page of a report the
/// same line at the same height is a running head; on a slide it is the title.
/// </summary>
internal sealed partial class PdfDocumentReader
{
    /// <summary>The share of a slide's height, from the top, in which its title is looked for.</summary>
    private const double TitleBand = 0.35;

    /// <summary>The share of a slide's height, from the bottom, where its footer and number live.</summary>
    private const double FooterBand = 0.12;

    /// <summary>Screen shapes slides are made in (4:3, 16:9, 16:10); paper is none of them.</summary>
    private static readonly double[] SlideShapes = [4.0 / 3, 16.0 / 9, 16.0 / 10];

    private static readonly string[] SlidePrograms = ["PowerPoint", "Keynote", "Impress", "Google Slides", "Prezi", "beamer"];

    /// <summary>
    /// True when the PDF is a deck: its pages lie on their side, and either it says a slide
    /// program made it, or the pages have the shape of a screen rather than of paper, or
    /// the type is the size slides are set in.
    /// </summary>
    private static bool LooksLikeSlides(PdfDocument pdf, List<PageText> pages)
    {
        if (pages.Count(p => p.Width > p.Height * 1.15) < pages.Count * 0.8)
        {
            return false;
        }

        var madeBy = pdf.Information?.Creator + " " + pdf.Information?.Producer;
        if (Array.Exists(SlidePrograms, name => madeBy.Contains(name, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (pages.Count(p => Array.Exists(SlideShapes, shape => Math.Abs((p.Width / p.Height) - shape) < shape * 0.012)) >= pages.Count * 0.8)
        {
            return true;
        }

        return DominantSize(pages) >= Median(pages.Select(p => p.Height)) * 0.022;
    }

    /// <summary>
    /// Rebuilds a page's regions the way a slide is laid out. The layout pass was made for
    /// pages of prose: on a slide it strings together words that merely share a baseline —
    /// a figure in one column and a caption in the next — into one "line" spanning both,
    /// and nothing can be put in order while a line straddles two columns. So every line is
    /// parted wherever it leaves a gap no sentence would, and the parts are regrouped: a
    /// part joins the part right under it when the two overlap and are set in like type.
    /// Each chain made that way is one block of the slide.
    /// </summary>
    private static void RegroupForSlide(PageText page)
    {
        var parts = TidyParts(page.Regions.SelectMany(r => r.Lines).SelectMany(PartAtGaps).ToList())
            .OrderByDescending(l => l.Bottom)
            .ThenBy(l => l.Left)
            .ToList();
        var under = new Dictionary<Line, Line>(); // part -> the part that continues it
        var taken = new HashSet<Line>();
        foreach (var part in parts)
        {
            var next = parts
                .Where(b => !taken.Contains(b) && IsNextLine(part, b))
                .OrderBy(b => part.Bottom - b.Bottom)
                .ThenBy(b => Math.Abs(b.Left - part.Left))
                .FirstOrDefault();
            if (next != null)
            {
                under[part] = next;
                taken.Add(next);
            }
        }

        page.Regions.Clear();
        foreach (var head in parts.Where(p => !taken.Contains(p)))
        {
            var chain = new List<Line>();
            for (var line = head; line != null; line = under.GetValueOrDefault(line))
            {
                chain.Add(line);
            }

            page.Regions.Add(new Region(chain));
        }
    }

    /// <summary>True when <paramref name="below"/> is the line straight under <paramref name="above"/> in one block of text.</summary>
    private static bool IsNextLine(Line above, Line below)
    {
        var size = Math.Max(above.Size, below.Size);
        var drop = above.Bottom - below.Bottom;
        if (drop < size * 0.5 || drop > size * 1.7 || Math.Min(above.Size, below.Size) < size * 0.75)
        {
            return false;
        }

        var shared = Math.Min(above.Right, below.Right) - Math.Max(above.Left, below.Left);
        return shared > Math.Min(above.Right - above.Left, below.Right - below.Left) * 0.3;
    }

    /// <summary>
    /// The line cut wherever two of its words stand further apart than words of one
    /// sentence do — and, first, wherever its words do not share a baseline at all: on a
    /// slide with only a few words the layout pass can string a title and the line far
    /// beneath it into one "line".
    /// </summary>
    private static IEnumerable<Line> PartAtGaps(Line line)
    {
        var levels = new List<List<Piece>>();
        foreach (var piece in line.Pieces.OrderByDescending(p => p.Bottom))
        {
            if (levels.Count > 0 && levels[^1][0].Bottom - piece.Bottom <= Math.Max(levels[^1][0].Size, piece.Size) * 0.6)
            {
                levels[^1].Add(piece);
            }
            else
            {
                levels.Add([piece]);
            }
        }

        var runs = new List<List<Piece>>();
        foreach (var level in levels)
        {
            var pieces = level.OrderBy(p => p.Left).ToList();
            runs.Add([pieces[0]]);
            for (var i = 1; i < pieces.Count; i++)
            {
                if (pieces[i].Left - pieces[i - 1].Right > Math.Max(pieces[i].Size, pieces[i - 1].Size) * 2)
                {
                    runs.Add([]);
                }

                runs[^1].Add(pieces[i]);
            }
        }

        if (runs.Count <= 1)
        {
            yield return line; // nothing to part
            yield break;
        }

        foreach (var run in runs)
        {
            var size = levels.Count == 1 ? line.Size : run.MaxBy(p => p.Text.Length).Size;
            var bottom = levels.Count == 1 ? line.Bottom : Median(run.Select(p => p.Bottom));
            var top = levels.Count == 1 ? line.Top : run.Max(p => p.Top);
            yield return new Line(string.Join(' ', run.Select(p => p.Text)), run[0].Left, run[^1].Right, bottom, top, size, line.Bold)
            {
                Marked = run[0].Bullet,
                Pieces = run,
            };
        }
    }

    /// <summary>
    /// Mends two things a slide's big figures do. A unit set small and raised after a
    /// number ("$10.1" with a little "B", "29" with "%") comes out as a part of its own
    /// and is put back on its number; a raised footnote mark after a label ("Revenue (1)")
    /// points at small print the listener is not looking for, and is dropped.
    /// </summary>
    private static List<Line> TidyParts(List<Line> parts)
    {
        var result = new List<Line>(parts);
        foreach (var part in parts)
        {
            var text = part.Text;
            var mark = text.Length <= 8 && text.All(c => char.IsDigit(c) || c is '(' or ')' or ',' or ' ' or '*') && text.Any(char.IsDigit);
            var unit = text.Length <= 2 && !text.Any(char.IsDigit) && !part.Marked;
            if (!mark && !unit)
            {
                continue;
            }

            var host = result
                .Where(h => !ReferenceEquals(h, part) && h.Left < part.Left && part.Left - h.Right < h.Size * (mark ? 1.0 : 0.4)
                    && part.Left - h.Right > -h.Size * 0.3 && part.Bottom < h.Top && part.Top > h.Bottom - (h.Size * 0.2))
                .MaxBy(h => h.Right);
            if (host == null)
            {
                continue;
            }

            if (mark && host.Text.Any(char.IsLetter) && (host.Size >= part.Size * 1.25 || text[0] == '('))
            {
                result.Remove(part);
            }
            else if (unit && host.Text.Length > 0 && char.IsDigit(host.Text[^1]))
            {
                result[result.IndexOf(host)] = new Line(host.Text + text, host.Left, part.Right, host.Bottom, host.Top, host.Size, host.Bold)
                {
                    Marked = host.Marked,
                    Pieces = [.. host.Pieces, .. part.Pieces],
                };
                result.Remove(part);
            }
        }

        return WithMarksAttached(WithTableRows(result));
    }

    /// <summary>
    /// A small table on a slide — "Revenue 2,873 / EBIT 223 / EPS $1.02" — is a column of
    /// labels and, level with each, a figure. Three or more labels that start at one edge,
    /// each with a figure beside it and the figures in a column of their own, are read as
    /// rows: the label, then its figure.
    /// </summary>
    private static List<Line> WithTableRows(List<Line> parts)
    {
        var pairs = new List<(Line Label, Line Value)>();
        foreach (var label in parts.Where(p => p.Text.Any(char.IsLetter) && !IsFigure(p.Text) && p.Text.Length <= 60))
        {
            var value = parts
                .Where(v => v.Left > label.Right && v.Left - label.Right <= label.Size * 14 && OnOneBaseline(label, v))
                .MinBy(v => v.Left);
            if (value != null && IsFigure(value.Text))
            {
                pairs.Add((label, value));
            }
        }

        var result = new List<Line>(parts);
        foreach (var column in pairs.GroupBy(p => Math.Round(p.Label.Left / Math.Max(p.Label.Size, 1))))
        {
            var rows = column.ToList();
            var aligned = rows.Max(r => r.Value.Right) - rows.Min(r => r.Value.Right) <= rows[0].Label.Size * 2
                || rows.Max(r => r.Value.Left) - rows.Min(r => r.Value.Left) <= rows[0].Label.Size * 2;
            if (rows.Count < 3 || !aligned)
            {
                continue;
            }

            foreach (var (label, value) in rows.Where(r => result.Contains(r.Label) && result.Contains(r.Value)))
            {
                result[result.IndexOf(label)] = new Line(label.Text + " \u00B7 " + value.Text, label.Left, value.Right, label.Bottom, Math.Max(label.Top, value.Top), label.Size, label.Bold)
                {
                    Row = true,
                    Pieces = [.. label.Pieces, .. value.Pieces],
                };
                result.Remove(value);
            }
        }

        return result;
    }

    /// <summary>A number as a slide prints it: "2,873", "$1.02", "(13)", "28.1%", "2.08 times".</summary>
    private static bool IsFigure(string text) =>
        text.Length <= 16 && text.Any(char.IsDigit) && (char.IsDigit(text[0]) || "$€£¥(-+–.".Contains(text[0], StringComparison.Ordinal));

    /// <summary>
    /// A block's lines as paragraphs, the way slides set them. A new paragraph starts at a
    /// bullet or a list number, at a change of type size or weight, after extra space, and
    /// after a line that stops short of the block's edge when the next begins with a
    /// capital — a wrapped line runs to the edge and carries on in lower case.
    /// </summary>
    private static List<FlowBlock> SlideParagraphs(Region region, HashSet<string> knownWords, int pageIndex)
    {
        var lines = region.Lines;
        var width = Math.Max(region.Right - region.Left, 1);
        var drops = Enumerable.Range(1, lines.Count - 1).Select(i => lines[i - 1].Bottom - lines[i].Bottom).Where(d => d > 0).ToList();
        var pitch = drops.Count == 0 ? 0 : drops.Min();

        var groups = new List<List<Line>> { new() { lines[0] } };
        for (var i = 1; i < lines.Count; i++)
        {
            var previous = lines[i - 1];
            var current = lines[i];
            var starts = current.Text.Length > 0 && !char.IsLower(current.Text[0]);
            var fresh = region.Rows
                || current.Row
                || previous.Row
                || current.Marked
                || FlowText.StartsWithListMarker(current.Text)
                || Math.Abs(current.Size - previous.Size) > Math.Max(current.Size, previous.Size) * 0.12
                || (current.Bold != previous.Bold && (current.Bold ? current : previous).Text.Length <= 90 && !IsRunIn(previous, current))
                || (pitch > 0 && previous.Bottom - current.Bottom > pitch * 1.45)
                || (starts && previous.Right < region.Right - (width * 0.15) && !previous.Text.EndsWith('-'))
                || (starts && FlowText.EndsSentence(previous.Text) && previous.Text[^1] != ';');
            if (fresh)
            {
                groups.Add([]);
            }

            groups[^1].Add(current);
        }

        return groups.ConvertAll(group => new FlowBlock
        {
            Text = JoinLines(group, knownWords),
            Kind = DocumentBlockKind.Paragraph,
            Size = group[0].Size,
            Left = group[0].Left,
            PageIndex = pageIndex,
        });
    }

    private static ParsedDocument ReadSlides(PdfDocument pdf, List<PageText> pages, string fallbackTitle)
    {
        MarkSlideFurniture(pages);
        var bodySize = DominantSize(pages);
        var knownWords = KnownWords(pages);
        var slides = pages.ConvertAll(p => ReadSlide(p, bodySize, knownWords));
        if (slides.TrueForAll(s => s.Title.Length == 0 && s.Texts.Count == 0))
        {
            throw new DocumentReadException(DocumentParseFailure.NoText);
        }

        var opening = slides[0].Title;
        var title = opening.Length >= 4 ? opening : UsableMetadataTitle(pdf.Information?.Title) ?? fallbackTitle;
        var blocks = new List<DocumentBlock>();
        for (var i = 0; i < slides.Count; i++)
        {
            // The reader shows the document's title on top: the first slide need not say it twice.
            var named = i == 0 && string.Equals(slides[i].Title, title, StringComparison.Ordinal) ? string.Empty : slides[i].Title;
            blocks.Add(new DocumentBlock(FlowText.SlideHeading(i + 1, named), DocumentBlockKind.Heading));
            blocks.AddRange(slides[i].Texts.Select(t => new DocumentBlock(t, DocumentBlockKind.Paragraph)));
        }

        return new ParsedDocument(title, DocumentKind.Pdf, pages.Count, blocks, Slides: true);
    }

    private static (string Title, List<string> Texts) ReadSlide(PageText page, double bodySize, HashSet<string> knownWords)
    {
        var regions = page.Regions
            .Select(r => (Region: r, Lines: r.Lines.Where(l => !l.Furniture && !IsStrayMark(l, bodySize)).ToList()))
            .Where(r => r.Lines.Count > 0 && !IsChartDebris(r.Lines, bodySize))
            .Select(r => new Region(r.Lines.ConvertAll(Normalised)) { Rows = r.Region.Rows })
            .ToList();

        var title = TakeSlideTitle(regions, page, bodySize, knownWords);
        var ordered = ReadingOrder.Sort(
            regions,
            r => new ReadingOrder.Box(r.Left, -r.Top, r.Right, -r.Bottom),
            overlap: bodySize * 0.1,
            sameRow: bodySize * 0.6);

        var blocks = new List<FlowBlock>();
        Region? above = null;
        foreach (var region in ordered)
        {
            var paragraphs = SlideParagraphs(region, knownWords, page.Index);
            if (above != null && blocks.Count > 0 && paragraphs.Count > 0 && CarriesOn(blocks[^1], above, paragraphs[0], region))
            {
                blocks[^1].Text = JoinPieces(blocks[^1].Text, paragraphs[0].Text, knownWords);
                paragraphs.RemoveAt(0);
            }

            if (paragraphs.Count > 0)
            {
                // Reading has gone back UP the slide: this is the head of the next column, not a deeper list.
                paragraphs[0].StartsRegion = above != null && region.Top > above.Top;
            }

            blocks.AddRange(paragraphs);
            above = region;
        }

        var indents = new List<double>(); // where each open level of a bulleted list starts
        return (title, blocks.ConvertAll(b => WithDepth(b, indents, page.Width)));
    }

    /// <summary>The line with its bullet, whatever glyph it was drawn with, written as "•".</summary>
    private static Line Normalised(Line line) =>
        line.Text.Length > 1 && (line.Marked || (IsDash(line.Text[0]) && line.Text[1] == ' '))
            ? new Line("• " + line.Text[1..].TrimStart(), line.Left, line.Right, line.Bottom, line.Top, line.Size, line.Bold) { Marked = true, Row = line.Row, Pieces = line.Pieces }
            : line;

    /// <summary>A dash or star typed as a list bullet.</summary>
    private static bool IsDash(char mark) => mark is '-' or '–' or '—' or '*';

    /// <summary>
    /// A list's numbers or bullets often stand as a column of their own beside the text
    /// ("1." "2." "3." down the left, the entries to their right), and would be read as
    /// "one, two, three" after the list — or, being bare marks, not at all. Each such mark
    /// is put back in front of the line it stands beside.
    /// </summary>
    private static List<Line> WithMarksAttached(List<Line> parts)
    {
        var labels = parts.Where(IsLoneMark).ToList();
        if (labels.Count == 0)
        {
            return parts;
        }

        var labelled = new Dictionary<Line, Line>();
        var attached = new HashSet<Line>();
        foreach (var label in labels)
        {
            var target = parts
                .Where(l => !IsLoneMark(l) && !labelled.ContainsKey(l) && l.Left >= label.Right - 1 && l.Left - label.Right <= label.Size * 6 && OnOneBaseline(label, l))
                .MinBy(l => l.Left);
            if (target != null)
            {
                var bullet = label.Marked || (label.Text.Length == 1 && IsDash(label.Text[0]));
                labelled[target] = new Line((bullet ? "\u2022" : label.Text) + " " + target.Text, label.Left, target.Right, target.Bottom, target.Top, target.Size, target.Bold)
                {
                    Marked = bullet,
                    Row = target.Row,
                    Pieces = target.Pieces,
                };
                attached.Add(label);
            }
        }

        return parts.Where(l => !attached.Contains(l)).Select(l => labelled.GetValueOrDefault(l, l)).ToList();
    }

    /// <summary>A bullet or a list number with nothing after it on its line: "•", "3.", "(b)".</summary>
    private static bool IsLoneMark(Line line) =>
        (line.Marked && line.Text.Length == 1)
        || (line.Text.Length <= 5 && FlowText.StartsWithListMarker(line.Text + " x") && !line.Text.Contains(' ', StringComparison.Ordinal));

    /// <summary>
    /// True when a paragraph was split in two by the layout pass and <paramref name="next"/>,
    /// the text right under it, is the rest of its sentence.
    /// </summary>
    private static bool CarriesOn(FlowBlock open, Region above, FlowBlock next, Region below)
    {
        if (next.Text.Length == 0 || !char.IsLower(next.Text[0]) || FlowText.StartsWithListMarker(next.Text) || above.Rows || below.Rows)
        {
            return false;
        }

        if (FlowText.EndsSentence(open.Text) || Math.Abs(open.Size - next.Size) > open.Size * 0.1)
        {
            return false;
        }

        var gap = above.Bottom - below.Top;
        return gap > -next.Size * 0.5 && gap < next.Size * 1.2 && below.Left < above.Right && below.Right > above.Left;
    }

    /// <summary>
    /// A bulleted paragraph with the bullet for its depth. Depth is read off the indent: a
    /// bullet that starts further right than the one before is a level down, one that
    /// starts back at an earlier indent returns to that level. A jump far to the right is
    /// not a deeper level but the next column's list.
    /// </summary>
    private static string WithDepth(FlowBlock block, List<double> indents, double pageWidth)
    {
        if (block.StartsRegion)
        {
            indents.Clear();
        }

        if (block.Text.Length < 3 || block.Text[0] != '•' || block.Text[1] != ' ')
        {
            if (FlowText.StartsWithListMarker(block.Text))
            {
                // A numbered entry is the top of its own list: bullets under it are a level down.
                indents.Clear();
                indents.Add(block.Left);
            }

            return block.Text;
        }

        var step = Math.Max(block.Size * 0.5, 2);
        if (indents.Count > 0 && block.Left > indents[^1] + (pageWidth * 0.25))
        {
            indents.Clear();
        }

        var depth = indents.Count(x => x < block.Left - step);
        indents.RemoveRange(depth, indents.Count - depth);
        indents.Add(block.Left);
        return FlowText.Bullet(depth) + block.Text[2..];
    }

    /// <summary>
    /// Finds the slide's title and takes it out of the regions. It is the first text set
    /// clearly larger than the deck's body type in the top of the slide; on a slide with
    /// nothing like that up there (an opening slide, with its title in the middle) it is
    /// the largest text on the slide; failing both, a single short line that stands first.
    /// </summary>
    private static string TakeSlideTitle(List<Region> regions, PageText page, double bodySize, HashSet<string> knownWords)
    {
        var candidates = regions
            .Select(r => (Region: r, Lines: TitleLines(r)))
            .Where(c => c.Lines.Count is > 0 and <= 3 && c.Lines.Sum(l => l.Text.Length) <= 200 && c.Lines.Exists(l => l.Text.Count(char.IsLetter) >= 2) && !c.Lines[0].Marked)
            .ToList();
        if (candidates.Count == 0)
        {
            return string.Empty;
        }

        double FromTop(Line line) => 1 - ((((line.Bottom + line.Top) / 2) - page.Bottom) / page.Height);

        var large = candidates.Where(c => c.Lines[0].Size >= bodySize * 1.15).ToList();
        var chosen = large.Where(c => FromTop(c.Lines[0]) <= TitleBand).OrderBy(c => FromTop(c.Lines[0])).FirstOrDefault();
        if (chosen.Region == null && large.Count > 0)
        {
            var largest = large.MaxBy(c => c.Lines[0].Size);
            var words = regions.Sum(r => r.Lines.Sum(l => l.Text.Count(ch => ch == ' ') + 1));
            chosen = page.Index == 0 || words <= 60 ? largest : default;
        }

        if (chosen.Region == null)
        {
            var first = candidates.OrderBy(c => FromTop(c.Lines[0])).First();
            var alone = first.Lines.Count == 1 && first.Lines[0].Text.Length <= 80 && FromTop(first.Lines[0]) <= 0.25
                && regions.TrueForAll(r => ReferenceEquals(r, first.Region) || r.Top < first.Lines[0].Bottom);
            chosen = alone && regions.Count > 1 ? first : default;
        }

        if (chosen.Region == null)
        {
            return string.Empty;
        }

        var at = regions.IndexOf(chosen.Region);
        var rest = chosen.Region.Lines.Except(chosen.Lines).ToList();
        if (rest.Count > 0)
        {
            regions[at] = new Region(rest) { Rows = chosen.Region.Rows };
        }
        else
        {
            regions.RemoveAt(at);
        }

        // A word of the title set apart on the same line ("Q4" ... "2024 Results") is still the title.
        var head = chosen.Lines[0];
        var level = regions
            .Where(r => r.Lines.Count == 1 && OnOneBaseline(r.Lines[0], head) && Math.Abs(r.Lines[0].Size - head.Size) <= head.Size * 0.1)
            .ToList();
        regions.RemoveAll(level.Contains);
        var titleLines = level.Select(r => r.Lines[0]).Where(l => l.Left < head.Left).OrderBy(l => l.Left)
            .Concat(chosen.Lines.Take(1))
            .Concat(level.Select(r => r.Lines[0]).Where(l => l.Left >= head.Left).OrderBy(l => l.Left))
            .Concat(chosen.Lines.Skip(1))
            .ToList();
        return JoinLines(titleLines, knownWords);
    }

    /// <summary>The lines at the head of a region set in its largest type: the title, without a smaller line that hangs under it.</summary>
    private static List<Line> TitleLines(Region region)
    {
        var size = region.Lines[0].Size;
        return region.Lines.TakeWhile(l => l.Size >= size * 0.85 && l.Size <= size * 1.18).ToList();
    }

    /// <summary>
    /// Marks what belongs to the slide frame, not to what the slide says: a line that sits
    /// at the same height on most slides (a company name, a "Confidential" stamp), a line
    /// in the footer that repeats on several, and the slide number. A line that repeats
    /// higher up on only a few slides is left alone — that is a title used more than once.
    /// </summary>
    private static void MarkSlideFurniture(List<PageText> pages)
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

        var most = Math.Max(3, (int)Math.Ceiling(pages.Count * 0.6));
        var several = pages.Count <= 3 ? 2 : 3;
        foreach (var (key, occurrences) in byKey)
        {
            var bareNumber = FlowText.IsPageNumberKey(key);
            foreach (var cluster in ClusterByHeight(occurrences))
            {
                var pageCount = cluster.Select(o => o.Page.Index).Distinct().Count();
                var inFooter = cluster.TrueForAll(o => InFooter(o.Page, o.Line));
                var repeats = pageCount >= most || (inFooter && pageCount >= several);
                if (repeats && (!bareNumber || CountsUpwards(cluster)))
                {
                    cluster.ForEach(o => o.Line.Furniture = true);
                }
            }
        }

        // A slide number that nothing else confirmed: a bare number alone in the footer.
        // And a pager — "1 2 3 4 5 6" along the top or bottom edge, the current slide
        // picked out, so that no two slides print it quite alike.
        foreach (var page in pages)
        {
            foreach (var region in page.Regions.Where(r => r.Lines.Count == 1))
            {
                var line = region.Lines[0];
                var key = FlowText.FurnitureKey(line.Text);
                var fromTop = 1 - ((((line.Bottom + line.Top) / 2) - page.Bottom) / page.Height);
                var pager = key.Length >= 5 && key.All(c => c is '#' or ' ') && (InFooter(page, line) || fromTop <= 0.08);
                if (!line.Furniture && (pager || (InFooter(page, line) && FlowText.IsPageNumberKey(key))))
                {
                    line.Furniture = true;
                }
            }
        }
    }

    private static bool InFooter(PageText page, Line line) =>
        (((line.Bottom + line.Top) / 2) - page.Bottom) / page.Height <= FooterBand;
}
