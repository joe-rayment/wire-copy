// <copyright file="PowerPointDocumentReader.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using System.IO.Compression;
using System.Xml.Linq;
using WireCopy.Application.DTOs.Documents;

namespace WireCopy.Infrastructure.Documents;

/// <summary>
/// Reads a PowerPoint (.pptx) file as one flow of text, slide by slide: the slide's title
/// as a heading, then its other shapes top-to-bottom and left-to-right, then its speaker
/// notes. Slide numbers, footers, dates and text that sits on most slides (a company line
/// in a corner, a "Confidential" stamp) are slide furniture and are left out.
/// </summary>
internal sealed class PowerPointDocumentReader : IDocumentFormatReader
{
    private const string Bullet = "• ";
    private const string CellSeparator = " · ";

    /// <summary>Shapes whose top edges are this close (about a third of an inch, in EMU) read as one row, left to right.</summary>
    private const long SameRowTolerance = 300_000;

    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";

    public DocumentKind Kind => DocumentKind.PowerPoint;

    public ParsedDocument Read(Stream file, string fallbackTitle, CancellationToken cancellationToken)
    {
        using var zip = WordDocumentReader.OpcPackage.Open(file);
        var presentation = WordDocumentReader.OpcPackage.Load(zip, "ppt/presentation.xml")?.Root
            ?? throw new DocumentReadException(DocumentParseFailure.Unreadable);
        var relationships = WordDocumentReader.OpcPackage.Relationships(zip, "ppt/presentation.xml");

        var slides = new List<Slide>();
        foreach (var id in presentation.Element(P + "sldIdLst")?.Elements(P + "sldId") ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relationship = (string?)id.Attribute(R + "id");
            if (relationship != null && relationships.TryGetValue(relationship, out var rel))
            {
                var slide = ReadSlide(zip, rel.Target);
                if (slide != null)
                {
                    slides.Add(slide);
                }
            }
        }

        var furniture = FindFurniture(slides);
        var blocks = new List<DocumentBlock>();
        foreach (var slide in slides)
        {
            if (slide.Title.Length > 0)
            {
                blocks.Add(new DocumentBlock(slide.Title, DocumentBlockKind.Heading));
            }

            blocks.AddRange(slide.Texts.Where(p => !furniture.Contains(p.Key)).Select(p => new DocumentBlock(p.Text, DocumentBlockKind.Paragraph)));
            if (slide.Notes.Length > 0)
            {
                blocks.Add(new DocumentBlock("Notes: " + slide.Notes, DocumentBlockKind.Paragraph));
            }
        }

        var title = slides.Count > 0 && slides[0].Title.Length > 0
            ? slides[0].Title
            : WordDocumentReader.OpcPackage.CoreTitle(zip);
        return new ParsedDocument(string.IsNullOrEmpty(title) ? fallbackTitle : title, DocumentKind.PowerPoint, slides.Count, blocks);
    }

    private static Slide? ReadSlide(ZipArchive zip, string part)
    {
        var tree = WordDocumentReader.OpcPackage.Load(zip, part)?.Root?.Element(P + "cSld")?.Element(P + "spTree");
        if (tree == null)
        {
            return null;
        }

        var relationships = WordDocumentReader.OpcPackage.Relationships(zip, part);
        var layoutPlaceholders = LayoutPositions(zip, relationships);
        var items = new List<Item>();
        var title = string.Empty;
        Collect(tree, layoutPlaceholders, items, ref title);

        var paragraphs = Order(items).SelectMany(i => i.Lines).Select(t => new SlideParagraph(t.Replace(Bullet, string.Empty, StringComparison.Ordinal), t)).ToList();
        return new Slide(title, paragraphs, ReadNotes(zip, relationships));
    }

    /// <summary>Where the slide's layout puts each placeholder, for a slide shape that states no position of its own.</summary>
    private static List<(string? Type, string? Index, (long X, long Y) Position)> LayoutPositions(ZipArchive zip, Dictionary<string, (string Type, string Target)> relationships)
    {
        var result = new List<(string?, string?, (long, long))>();
        var layout = relationships.Values.FirstOrDefault(r => r.Type.EndsWith("/slideLayout", StringComparison.Ordinal));
        var tree = layout.Target == null ? null : WordDocumentReader.OpcPackage.Load(zip, layout.Target)?.Root?.Element(P + "cSld")?.Element(P + "spTree");
        foreach (var shape in tree?.Elements(P + "sp") ?? [])
        {
            var placeholder = shape.Element(P + "nvSpPr")?.Element(P + "nvPr")?.Element(P + "ph");
            var offset = shape.Element(P + "spPr")?.Element(A + "xfrm")?.Element(A + "off");
            if (placeholder != null && offset != null)
            {
                result.Add(((string?)placeholder.Attribute("type"), (string?)placeholder.Attribute("idx"), (Coordinate(offset, "x"), Coordinate(offset, "y"))));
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
            lines.AddRange(Paragraphs(shape, bulleted: false));
        }

        return FlowText.Clean(string.Join(' ', lines));
    }

    /// <summary>Text that repeats verbatim on at least half the slides (three or more slides) is furniture.</summary>
    private static HashSet<string> FindFurniture(List<Slide> slides)
    {
        if (slides.Count < 3)
        {
            return [];
        }

        var needed = (slides.Count + 1) / 2;
        return slides.SelectMany(s => s.Texts.Select(p => p.Key).Distinct(StringComparer.Ordinal))
            .GroupBy(k => k, StringComparer.Ordinal)
            .Where(g => g.Count() >= needed)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Gathers a shape tree's text items in document order, picking out the title.</summary>
    private static void Collect(XElement tree, List<(string? Type, string? Index, (long X, long Y) Position)> layout, List<Item> items, ref string title)
    {
        foreach (var node in tree.Elements())
        {
            if (node.Name == Mc + "AlternateContent")
            {
                var alternative = node.Element(Mc + "Choice") ?? node.Element(Mc + "Fallback");
                if (alternative != null)
                {
                    Collect(alternative, layout, items, ref title);
                }
            }
            else if (node.Name == P + "grpSp")
            {
                var inner = new List<Item>();
                var ignored = string.Empty;
                Collect(node, layout, inner, ref ignored);
                var offset = node.Element(P + "grpSpPr")?.Element(A + "xfrm")?.Element(A + "off");
                items.Add(new Item(offset == null ? null : (Coordinate(offset, "x"), Coordinate(offset, "y")), Order(inner).SelectMany(i => i.Lines).ToList()));
            }
            else if (node.Name == P + "sp")
            {
                CollectShape(node, layout, items, ref title);
            }
            else if (node.Name == P + "graphicFrame")
            {
                var table = node.Descendants(A + "tbl").FirstOrDefault();
                var offset = node.Element(P + "xfrm")?.Element(A + "off");
                if (table != null)
                {
                    items.Add(new Item(offset == null ? null : (Coordinate(offset, "x"), Coordinate(offset, "y")), TableRows(table).ToList()));
                }
            }
        }
    }

    private static void CollectShape(XElement shape, List<(string? Type, string? Index, (long X, long Y) Position)> layout, List<Item> items, ref string title)
    {
        var placeholder = shape.Element(P + "nvSpPr")?.Element(P + "nvPr")?.Element(P + "ph");
        var type = (string?)placeholder?.Attribute("type");
        if (type is "sldNum" or "ftr" or "dt" or "hdr")
        {
            return;
        }

        if (type is "title" or "ctrTitle")
        {
            if (title.Length == 0)
            {
                title = FlowText.Clean(string.Join(' ', Paragraphs(shape, bulleted: false)));
            }

            return;
        }

        var bulleted = placeholder != null && type is null or "body" or "obj";
        var lines = Paragraphs(shape, bulleted).ToList();
        if (lines.Count == 0)
        {
            return;
        }

        var offset = shape.Element(P + "spPr")?.Element(A + "xfrm")?.Element(A + "off");
        (long, long)? position = offset == null ? null : (Coordinate(offset, "x"), Coordinate(offset, "y"));
        if (position == null && placeholder != null)
        {
            var index = (string?)placeholder.Attribute("idx");
            var match = layout.FirstOrDefault(l => (index != null && l.Index == index) || (index == null && l.Type == type));
            position = match.Type == null && match.Index == null ? null : match.Position;
        }

        items.Add(new Item(position, lines));
    }

    private static long Coordinate(XElement offset, string axis) =>
        long.TryParse((string?)offset.Attribute(axis), out var value) ? value : 0;

    /// <summary>Top-to-bottom, left-to-right; a shape that states no position keeps its place among the others.</summary>
    private static List<Item> Order(List<Item> items)
    {
        var placed = new List<(Item Item, long X, long Y, int Order)>();
        (long X, long Y) last = (0, 0);
        for (var i = 0; i < items.Count; i++)
        {
            last = items[i].Position ?? last;
            placed.Add((items[i], last.X, last.Y, i));
        }

        var result = new List<Item>();
        var remaining = placed.OrderBy(p => p.Y).ThenBy(p => p.Order).ToList();
        while (remaining.Count > 0)
        {
            var top = remaining[0].Y;
            var row = remaining.Where(p => p.Y - top < SameRowTolerance).OrderBy(p => p.X).ThenBy(p => p.Order).ToList();
            result.AddRange(row.Select(p => p.Item));
            remaining.RemoveAll(row.Contains);
        }

        return result;
    }

    private static IEnumerable<string> TableRows(XElement table)
    {
        foreach (var row in table.Elements(A + "tr"))
        {
            var cells = row.Elements(A + "tc")
                .Where(c => (string?)c.Attribute("hMerge") != "1" && (string?)c.Attribute("vMerge") != "1")
                .Select(c => FlowText.Clean(string.Join(' ', Paragraphs(c, bulleted: false))))
                .Where(t => t.Length > 0)
                .ToList();
            if (cells.Count > 0)
            {
                yield return string.Join(CellSeparator, cells);
            }
        }
    }

    /// <summary>The paragraphs of a shape's (or table cell's) text body, empty ones dropped.</summary>
    private static IEnumerable<string> Paragraphs(XElement owner, bool bulleted)
    {
        foreach (var paragraph in owner.Element(P + "txBody")?.Elements(A + "p") ?? owner.Element(A + "txBody")?.Elements(A + "p") ?? [])
        {
            var text = FlowText.Clean(ParagraphText(paragraph));
            if (text.Length == 0)
            {
                continue;
            }

            var properties = paragraph.Element(A + "pPr");
            var marked = properties?.Element(A + "buChar") != null || properties?.Element(A + "buAutoNum") != null || properties?.Element(A + "buBlip") != null;
            var suppressed = properties?.Element(A + "buNone") != null;
            yield return (marked || (bulleted && !suppressed)) ? Bullet + text : text;
        }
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

    private sealed record Item((long X, long Y)? Position, List<string> Lines);

    private sealed record SlideParagraph(string Key, string Text);

    private sealed record Slide(string Title, List<SlideParagraph> Texts, string Notes);
}
