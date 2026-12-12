// <copyright file="PowerPointDocumentReader.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using System.IO.Compression;
using System.Xml.Linq;
using WireCopy.Application.DTOs.Documents;

namespace WireCopy.Infrastructure.Documents;

/// <summary>
/// Reads a PowerPoint (.pptx) file slide by slide, for someone listening while they page
/// through the same deck (workspace-a0oig). Every slide opens with a heading that says
/// which slide it is; then its text in the order a person reads it — worked out from where
/// each box sits and how big it is (see <see cref="ReadingOrder"/>), with a group kept
/// together, bullets keeping their depth and numbers, a SmartArt diagram read in its own
/// hierarchy, a table row by row — then the speaker notes. Pictures are not described.
/// Slide numbers, footers, dates and a box that repeats in the same spot on most slides
/// (a "Confidential" stamp) are slide furniture and are left out.
/// </summary>
internal sealed class PowerPointDocumentReader : IDocumentFormatReader
{
    private const string CellSeparator = " · ";

    /// <summary>Boxes whose top edges are this close (about a third of an inch, in EMU) read as one row, left to right.</summary>
    private const long SameRowTolerance = 300_000;

    /// <summary>Frames this far into each other (a twelfth of an inch) still count as apart: a frame is looser than its text.</summary>
    private const long OverlapTolerance = 76_200;

    /// <summary>The height of a slide when the file does not state it (7.5 inches, in EMU).</summary>
    private const long DefaultSlideHeight = 6_858_000;

    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";
    private static readonly XNamespace P14 = "http://schemas.microsoft.com/office/powerpoint/2010/main";
    private static readonly XNamespace Dgm = "http://schemas.openxmlformats.org/drawingml/2006/diagram";
    private static readonly XNamespace C = "http://schemas.openxmlformats.org/drawingml/2006/chart";

    public DocumentKind Kind => DocumentKind.PowerPoint;

    public ParsedDocument Read(Stream file, string fallbackTitle, CancellationToken cancellationToken)
    {
        using var zip = WordDocumentReader.OpcPackage.Open(file);
        var presentation = WordDocumentReader.OpcPackage.Load(zip, "ppt/presentation.xml")?.Root
            ?? throw new DocumentReadException(DocumentParseFailure.Unreadable);
        var relationships = WordDocumentReader.OpcPackage.Relationships(zip, "ppt/presentation.xml");
        var sections = SectionStarts(presentation);
        var layouts = new Dictionary<string, Inherited>(StringComparer.Ordinal);
        var slideHeight = presentation.Element(P + "sldSz") is { } size && Number(size, "cy") > 0 ? Number(size, "cy") : DefaultSlideHeight;

        var slides = new List<Slide>();
        foreach (var id in presentation.Element(P + "sldIdLst")?.Elements(P + "sldId") ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relationship = (string?)id.Attribute(R + "id");
            if (relationship != null && relationships.TryGetValue(relationship, out var rel))
            {
                var slide = ReadSlide(zip, rel.Target, layouts, slideHeight);
                if (slide != null)
                {
                    slides.Add(slide with { Section = sections.GetValueOrDefault((string?)id.Attribute("id") ?? string.Empty) });
                }
            }
        }

        var furniture = FindFurniture(slides);
        var title = slides.Count > 0 && slides[0].Title.Length > 0
            ? slides[0].Title
            : WordDocumentReader.OpcPackage.CoreTitle(zip);
        var blocks = new List<DocumentBlock>();
        var anyText = false;
        for (var i = 0; i < slides.Count; i++)
        {
            var slide = slides[i];
            if (slide.Section != null)
            {
                blocks.Add(new DocumentBlock("Section: " + slide.Section, DocumentBlockKind.Heading));
            }

            // The reader shows the document's title on top: the first slide need not say it twice.
            var named = i == 0 && string.Equals(slide.Title, title, StringComparison.Ordinal) ? string.Empty : slide.Title;
            blocks.Add(new DocumentBlock(FlowText.SlideHeading(i + 1, named, slide.Hidden), DocumentBlockKind.Heading));

            var texts = slide.Items.Where(item => !furniture.Contains(item.Key)).SelectMany(item => item.Lines).ToList();
            blocks.AddRange(texts.Select(t => new DocumentBlock(t, DocumentBlockKind.Paragraph)));
            if (slide.Notes.Length > 0)
            {
                blocks.Add(new DocumentBlock("Notes: " + slide.Notes, DocumentBlockKind.Paragraph));
            }

            anyText |= slide.Title.Length > 0 || texts.Count > 0 || slide.Notes.Length > 0;
        }

        if (!anyText)
        {
            throw new DocumentReadException(DocumentParseFailure.NoText);
        }

        return new ParsedDocument(string.IsNullOrEmpty(title) ? fallbackTitle : title, DocumentKind.PowerPoint, slides.Count, blocks, Slides: true);
    }

    /// <summary>
    /// The deck's sections (PowerPoint's own grouping of slides, shown in its slide list):
    /// the id of each section's first slide and the section's name. A deck with a single
    /// section has no grouping worth announcing.
    /// </summary>
    private static Dictionary<string, string> SectionStarts(XElement presentation)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var sections = presentation.Descendants(P14 + "section").ToList();
        if (sections.Count < 2)
        {
            return result;
        }

        foreach (var section in sections)
        {
            var name = FlowText.Clean((string?)section.Attribute("name"));
            var first = (string?)section.Element(P14 + "sldIdLst")?.Element(P14 + "sldId")?.Attribute("id");
            if (name.Length > 0 && first != null)
            {
                result[first] = name;
            }
        }

        return result;
    }

    private static Slide? ReadSlide(ZipArchive zip, string part, Dictionary<string, Inherited> layouts, long slideHeight)
    {
        var root = WordDocumentReader.OpcPackage.Load(zip, part)?.Root;
        var tree = root?.Element(P + "cSld")?.Element(P + "spTree");
        if (tree == null)
        {
            return null;
        }

        var relationships = WordDocumentReader.OpcPackage.Relationships(zip, part);
        var context = new SlideContext(zip, relationships, InheritedFor(zip, relationships, layouts));
        var items = new List<Item>();
        var title = string.Empty;
        Collect(tree, context, items, ref title, topLevel: true);

        var ordered = InOrder(WithoutDrawingMarks(items));
        if (title.Length == 0 && ordered.Count > 0 && IsTitleInAllButName(ordered[0], slideHeight))
        {
            title = ordered[0].Lines[0];
            ordered.RemoveAt(0);
        }

        var hidden = (string?)root!.Attribute("show") is "0" or "false";
        return new Slide(title, ordered, ReadNotes(zip, relationships), hidden, null);
    }

    /// <summary>
    /// Many decks (anything that passed through another program on its way to .pptx) draw
    /// their titles as plain text boxes. A single short unmarked line that reads first and
    /// sits at the top of the slide is the slide's title whatever the file calls it.
    /// </summary>
    private static bool IsTitleInAllButName(Item first, long slideHeight) =>
        first.Lines.Count == 1
        && first.Lines[0].Length <= 100
        && !FlowText.StartsWithListMarker(first.Lines[0])
        && first.Box is { } box
        && box.Top < slideHeight * 0.3;

    /// <summary>
    /// A drawing is often lettered with the same mark many times over (a row of little
    /// "R" tokens, a grid of ticks). One or two characters that stand alone in four or
    /// more boxes of one slide are part of a picture, not something to read out.
    /// </summary>
    private static List<Item> WithoutDrawingMarks(List<Item> items)
    {
        var marks = items.SelectMany(i => i.Lines)
            .Where(l => l.Length <= 2)
            .GroupBy(l => l, StringComparer.Ordinal)
            .Where(g => g.Count() >= 4)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);
        if (marks.Count == 0)
        {
            return items;
        }

        return items
            .Select(i => NewItem(i.Box, i.Lines.Where(l => !marks.Contains(l)).ToList()))
            .Where(i => i.Lines.Count > 0)
            .ToList();
    }

    /// <summary>What a slide takes from its layout and master: where placeholders sit and how their lists are marked.</summary>
    private static Inherited InheritedFor(ZipArchive zip, Dictionary<string, (string Type, string Target)> slideRelationships, Dictionary<string, Inherited> cache)
    {
        var layoutPart = slideRelationships.Values.FirstOrDefault(r => r.Type.EndsWith("/slideLayout", StringComparison.Ordinal)).Target;
        if (layoutPart == null)
        {
            return new Inherited([], [], null);
        }

        if (cache.TryGetValue(layoutPart, out var known))
        {
            return known;
        }

        var masterPart = WordDocumentReader.OpcPackage.Relationships(zip, layoutPart).Values
            .FirstOrDefault(r => r.Type.EndsWith("/slideMaster", StringComparison.Ordinal)).Target;
        var master = masterPart == null ? null : WordDocumentReader.OpcPackage.Load(zip, masterPart)?.Root;
        var inherited = new Inherited(
            Placeholders(WordDocumentReader.OpcPackage.Load(zip, layoutPart)?.Root),
            Placeholders(master),
            master?.Element(P + "txStyles")?.Element(P + "bodyStyle"));
        cache[layoutPart] = inherited;
        return inherited;
    }

    private static List<Placeholder> Placeholders(XElement? root)
    {
        var result = new List<Placeholder>();
        foreach (var shape in root?.Element(P + "cSld")?.Element(P + "spTree")?.Elements(P + "sp") ?? [])
        {
            var placeholder = shape.Element(P + "nvSpPr")?.Element(P + "nvPr")?.Element(P + "ph");
            if (placeholder != null)
            {
                result.Add(new Placeholder(
                    (string?)placeholder.Attribute("type"),
                    (string?)placeholder.Attribute("idx"),
                    BoxOf(shape.Element(P + "spPr")?.Element(A + "xfrm")),
                    shape.Element(P + "txBody")?.Element(A + "lstStyle")));
            }
        }

        return result;
    }

    private static string ReadNotes(ZipArchive zip, Dictionary<string, (string Type, string Target)> relationships)
    {
        var notes = relationships.Values.FirstOrDefault(r => r.Type.EndsWith("/notesSlide", StringComparison.Ordinal));
        var tree = notes.Target == null ? null : WordDocumentReader.OpcPackage.Load(zip, notes.Target)?.Root?.Element(P + "cSld")?.Element(P + "spTree");
        var lines = new List<string>();
        foreach (var shape in (tree?.Descendants(P + "sp") ?? []).Where(sp => (string?)sp.Element(P + "nvSpPr")?.Element(P + "nvPr")?.Element(P + "ph")?.Attribute("type") == "body"))
        {
            lines.AddRange(PlainParagraphs(shape));
        }

        return FlowText.Clean(string.Join(' ', lines));
    }

    /// <summary>
    /// A box whose whole text sits in the same spot on at least half the slides (three or
    /// more) is furniture. Judged box by box, never line by line: the same bullet on many
    /// slides is the deck repeating a point, not a stamp.
    /// </summary>
    private static HashSet<string> FindFurniture(List<Slide> slides)
    {
        if (slides.Count < 3)
        {
            return [];
        }

        var needed = (slides.Count + 1) / 2;
        return slides.SelectMany(s => s.Items.Select(p => p.Key).Distinct(StringComparer.Ordinal))
            .GroupBy(k => k, StringComparer.Ordinal)
            .Where(g => g.Count() >= needed)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Gathers a shape tree's text items in file order, picking out the slide's title.</summary>
    private static void Collect(XElement tree, SlideContext context, List<Item> items, ref string title, bool topLevel)
    {
        foreach (var node in tree.Elements())
        {
            if (node.Name == Mc + "AlternateContent")
            {
                var alternative = node.Element(Mc + "Choice") ?? node.Element(Mc + "Fallback");
                if (alternative != null)
                {
                    Collect(alternative, context, items, ref title, topLevel);
                }
            }
            else if (node.Name == P + "grpSp")
            {
                // A group is one piece of the slide: its parts are ordered among themselves
                // (in the group's own coordinates) and never interleaved with what is outside.
                var inner = new List<Item>();
                var ignored = string.Empty;
                Collect(node, context, inner, ref ignored, topLevel: false);
                var lines = InOrder(inner).SelectMany(i => i.Lines).ToList();
                if (lines.Count > 0)
                {
                    items.Add(NewItem(BoxOf(node.Element(P + "grpSpPr")?.Element(A + "xfrm")), lines));
                }
            }
            else if (node.Name == P + "sp")
            {
                CollectShape(node, context, items, ref title, topLevel);
            }
            else if (node.Name == P + "graphicFrame")
            {
                var lines = GraphicLines(node, context);
                if (lines.Count > 0)
                {
                    items.Add(NewItem(BoxOf(node.Element(P + "xfrm")), lines));
                }
            }
        }
    }

    private static void CollectShape(XElement shape, SlideContext context, List<Item> items, ref string title, bool topLevel)
    {
        var placeholder = shape.Element(P + "nvSpPr")?.Element(P + "nvPr")?.Element(P + "ph");
        var type = (string?)placeholder?.Attribute("type");
        if (type is "sldNum" or "ftr" or "dt" or "hdr")
        {
            return;
        }

        if (topLevel && type is "title" or "ctrTitle" && title.Length == 0)
        {
            title = FlowText.Clean(string.Join(' ', PlainParagraphs(shape)));
            if (title.Length > 0)
            {
                return;
            }
        }

        // Where the shape sits and how its lists are marked: its own word first, then the
        // layout's placeholder it fills, then the master's.
        var index = (string?)placeholder?.Attribute("idx");
        var fromLayout = placeholder == null ? null : context.Inherited.Layout.Find(l => index != null ? l.Index == index : l.Type == type);
        var masterType = (fromLayout?.Type ?? type) switch
        {
            "title" or "ctrTitle" => "title",
            _ => "body",
        };
        var fromMaster = placeholder == null ? null : context.Inherited.Master.Find(m => m.Type == masterType);
        var styles = new[]
        {
            shape.Element(P + "txBody")?.Element(A + "lstStyle"),
            fromLayout?.ListStyle,
            fromMaster?.ListStyle,
            placeholder != null && masterType == "body" ? context.Inherited.BodyStyle : null,
        };

        var lines = ListParagraphs(shape.Element(P + "txBody"), styles);
        if (lines.Count == 0)
        {
            return;
        }

        var box = BoxOf(shape.Element(P + "spPr")?.Element(A + "xfrm")) ?? fromLayout?.Box ?? fromMaster?.Box;
        items.Add(NewItem(box, lines));
    }

    /// <summary>The text of a table, a SmartArt diagram or a chart's title.</summary>
    private static List<string> GraphicLines(XElement frame, SlideContext context)
    {
        var data = frame.Element(A + "graphic")?.Element(A + "graphicData");
        var table = data?.Element(A + "tbl");
        if (table != null)
        {
            return TableRows(table).ToList();
        }

        var diagram = (string?)data?.Element(Dgm + "relIds")?.Attribute(R + "dm");
        if (diagram != null && context.Relationships.TryGetValue(diagram, out var diagramPart))
        {
            return DiagramLines(WordDocumentReader.OpcPackage.Load(context.Zip, diagramPart.Target)?.Root);
        }

        var chart = (string?)data?.Element(C + "chart")?.Attribute(R + "id");
        if (chart != null && context.Relationships.TryGetValue(chart, out var chartPart))
        {
            return ChartTitle(WordDocumentReader.OpcPackage.Load(context.Zip, chartPart.Target)?.Root?.Element(C + "chart"));
        }

        return [];
    }

    /// <summary>
    /// A chart is a picture, but its title is text on the slide. A title left to PowerPoint
    /// shows the name of the chart's only series, so that is read too.
    /// </summary>
    private static List<string> ChartTitle(XElement? chart)
    {
        var heading = chart?.Element(C + "title");
        var text = FlowText.Clean(string.Join(' ', heading?.Descendants(A + "p").Select(ParagraphText) ?? []));
        if (text.Length == 0 && heading != null)
        {
            var series = chart!.Element(C + "plotArea")?.Descendants(C + "ser").ToList() ?? [];
            text = series.Count == 1 ? FlowText.Clean(series[0].Element(C + "tx")?.Descendants(C + "v").FirstOrDefault()?.Value) : string.Empty;
        }

        return text.Length > 0 ? ["Chart: " + text] : [];
    }

    /// <summary>
    /// A SmartArt diagram's text, in the diagram's own hierarchy: each top-level entry and,
    /// under it, its children. (The picture of the diagram is a rendering of this list;
    /// reading the list itself is the one order that is certainly right.)
    /// </summary>
    private static List<string> DiagramLines(XElement? model)
    {
        var lines = new List<string>();
        if (model == null)
        {
            return lines;
        }

        var points = model.Element(Dgm + "ptLst")?.Elements(Dgm + "pt")
            .Where(pt => (string?)pt.Attribute("modelId") != null)
            .GroupBy(pt => (string)pt.Attribute("modelId")!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal) ?? [];
        var children = (model.Element(Dgm + "cxnLst")?.Elements(Dgm + "cxn") ?? [])
            .Where(c => ((string?)c.Attribute("type") ?? "parOf") == "parOf")
            .GroupBy(c => (string?)c.Attribute("srcId") ?? string.Empty, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(c => int.TryParse((string?)c.Attribute("srcOrd"), out var order) ? order : 0)
                    .Select(c => (string?)c.Attribute("destId") ?? string.Empty)
                    .ToList(),
                StringComparer.Ordinal);

        var root = points.Values.FirstOrDefault(pt => (string?)pt.Attribute("type") == "doc");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (root != null)
        {
            Walk((string)root.Attribute("modelId")!, -1);
        }

        return lines;

        void Walk(string id, int depth)
        {
            if (!seen.Add(id) || !points.TryGetValue(id, out var point) || depth > 8)
            {
                return;
            }

            var kind = (string?)point.Attribute("type") ?? "node";
            if (depth >= 0 && kind is "node" or "asst")
            {
                var text = FlowText.Clean(string.Join(' ', point.Element(Dgm + "t")?.Elements(A + "p").Select(ParagraphText) ?? []));
                if (text.Length > 0)
                {
                    lines.Add(FlowText.Bullet(depth) + text);
                }
            }

            foreach (var child in children.GetValueOrDefault(id) ?? [])
            {
                Walk(child, depth + 1);
            }
        }
    }

    private static Item NewItem(ReadingOrder.Box? box, List<string> lines)
    {
        // Text and place, to a tenth of an inch: what makes a box "the same box" on another slide.
        var place = box is { } b ? $"{Math.Round(b.Left / 91_440)}:{Math.Round(b.Top / 91_440)}" : "-";
        return new Item(box, lines, place + "|" + string.Join('\n', lines));
    }

    private static ReadingOrder.Box? BoxOf(XElement? transform)
    {
        var offset = transform?.Element(A + "off");
        if (offset == null)
        {
            return null;
        }

        var extent = transform!.Element(A + "ext");
        var x = Number(offset, "x");
        var y = Number(offset, "y");
        return new ReadingOrder.Box(x, y, x + (extent == null ? 0 : Number(extent, "cx")), y + (extent == null ? 0 : Number(extent, "cy")));
    }

    private static long Number(XElement element, string attribute) =>
        long.TryParse((string?)element.Attribute(attribute), out var value) ? value : 0;

    private static List<Item> InOrder(List<Item> items) =>
        ReadingOrder.Sort(items, i => i.Box, OverlapTolerance, SameRowTolerance);

    private static IEnumerable<string> TableRows(XElement table)
    {
        foreach (var row in table.Elements(A + "tr"))
        {
            var cells = row.Elements(A + "tc")
                .Where(c => (string?)c.Attribute("hMerge") != "1" && (string?)c.Attribute("vMerge") != "1")
                .Select(c => FlowText.Clean(string.Join(' ', PlainParagraphs(c))))
                .Where(t => t.Length > 0)
                .ToList();
            if (cells.Count > 0)
            {
                yield return string.Join(CellSeparator, cells);
            }
        }
    }

    /// <summary>The paragraphs of a shape's (or table cell's) text body as bare text, empty ones dropped.</summary>
    private static IEnumerable<string> PlainParagraphs(XElement owner) =>
        (owner.Element(P + "txBody") ?? owner.Element(A + "txBody"))?.Elements(A + "p")
            .Select(p => FlowText.Clean(ParagraphText(p)))
            .Where(t => t.Length > 0) ?? [];

    /// <summary>
    /// A text body's paragraphs as the slide shows them: a bullet for each bulleted
    /// paragraph, different at each depth, and the running number for a numbered one.
    /// Whether a paragraph is bulleted is its own word first, then each style it inherits.
    /// </summary>
    private static List<string> ListParagraphs(XElement? body, XElement?[] styles)
    {
        var lines = new List<string>();
        var counters = new int[9];
        var paragraphs = (body?.Elements(A + "p") ?? [])
            .Select(p => (Text: FlowText.Clean(ParagraphText(p)), Properties: p.Element(A + "pPr")))
            .Where(p => p.Text.Length > 0)
            .Select(p => (p.Text, p.Properties, Depth: Math.Clamp(int.TryParse((string?)p.Properties?.Attribute("lvl"), out var level) ? level : 0, 0, 8)))
            .ToList();

        // Depth is counted from the shallowest paragraph in the box: a list its author
        // indented one step throughout is still a top-level list to the eye.
        var shallowest = paragraphs.Count == 0 ? 0 : paragraphs.Min(p => p.Depth);
        foreach (var (text, properties, level) in paragraphs)
        {
            var mark = MarkOf(properties) ?? styles.Select(s => MarkOf(s?.Element(A + $"lvl{level + 1}pPr"))).FirstOrDefault(m => m != null);
            var depth = level - shallowest;
            Array.Clear(counters, depth + 1, counters.Length - depth - 1);
            if (mark?.Name == A + "buAutoNum")
            {
                var start = int.TryParse((string?)mark.Attribute("startAt"), out var from) ? from : 1;
                counters[depth] = counters[depth] == 0 ? start : counters[depth] + 1;
                lines.Add(NumberLabel(counters[depth], (string?)mark.Attribute("type")) + " " + text);
                continue;
            }

            counters[depth] = 0;
            lines.Add(mark == null || mark.Name == A + "buNone" ? text : FlowText.Bullet(depth) + text);
        }

        return lines;
    }

    /// <summary>What a paragraph's (or a style level's) properties say about its list mark, or null when they say nothing.</summary>
    private static XElement? MarkOf(XElement? properties) =>
        properties?.Element(A + "buNone") ?? properties?.Element(A + "buAutoNum") ?? properties?.Element(A + "buChar") ?? properties?.Element(A + "buBlip");

    private static string NumberLabel(int number, string? type)
    {
        type ??= "arabicPeriod";
        string label;
        if (type.StartsWith("alpha", StringComparison.Ordinal))
        {
            var letter = ((char)('a' + ((number - 1) % 26))).ToString();
            label = type.StartsWith("alphaUc", StringComparison.Ordinal) ? letter.ToUpperInvariant() : letter;
        }
        else if (type.StartsWith("roman", StringComparison.Ordinal))
        {
            label = Roman(number);
            label = type.StartsWith("romanUc", StringComparison.Ordinal) ? label : label.ToLowerInvariant();
        }
        else
        {
            label = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return type.Contains("Paren", StringComparison.Ordinal) ? label + ")" : label + ".";
    }

    private static string Roman(int number)
    {
        (int Value, string Numeral)[] steps = [(1000, "M"), (900, "CM"), (500, "D"), (400, "CD"), (100, "C"), (90, "XC"), (50, "L"), (40, "XL"), (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I")];
        var sb = new System.Text.StringBuilder();
        foreach (var (value, numeral) in steps)
        {
            while (number >= value && sb.Length < 16)
            {
                sb.Append(numeral);
                number -= value;
            }
        }

        return sb.ToString();
    }

    private static string ParagraphText(XElement paragraph)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var node in paragraph.Elements())
        {
            if (node.Name == A + "r")
            {
                sb.Append(node.Element(A + "t")?.Value);
            }
            else if (node.Name == A + "br")
            {
                sb.Append(' ');
            }
            else if (node.Name == A + "fld")
            {
                var kind = (string?)node.Attribute("type") ?? string.Empty;
                if (!kind.StartsWith("slidenum", StringComparison.OrdinalIgnoreCase) && !kind.StartsWith("datetime", StringComparison.OrdinalIgnoreCase))
                {
                    sb.Append(node.Element(A + "t")?.Value);
                }
            }
        }

        return sb.ToString();
    }

    /// <summary>One piece of a slide: a text box, a table, a diagram, or a whole group.</summary>
    private sealed record Item(ReadingOrder.Box? Box, List<string> Lines, string Key);

    private sealed record Slide(string Title, List<Item> Items, string Notes, bool Hidden, string? Section);

    private sealed record Placeholder(string? Type, string? Index, ReadingOrder.Box? Box, XElement? ListStyle);

    private sealed record Inherited(List<Placeholder> Layout, List<Placeholder> Master, XElement? BodyStyle);

    private sealed record SlideContext(ZipArchive Zip, Dictionary<string, (string Type, string Target)> Relationships, Inherited Inherited);
}
