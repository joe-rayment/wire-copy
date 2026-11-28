// <copyright file="WordDocumentReader.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using WireCopy.Application.DTOs.Documents;

namespace WireCopy.Infrastructure.Documents;

/// <summary>
/// Reads a Word (.docx) file as one flow of text, straight from the zip and its XML.
/// Unlike a PDF, a .docx says what each paragraph IS (a heading, a list item, a table
/// row), so nothing has to be guessed: headings come from the paragraph style (resolved
/// through styles.xml, whose ids are localised), tracked deletions, field codes and
/// comment marks are skipped, and the running header, footer and page numbers live in
/// other parts of the package that are never opened.
/// </summary>
internal sealed partial class WordDocumentReader : IDocumentFormatReader
{
    private const string Bullet = "• ";
    private const string CellSeparator = " · ";

    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace Mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";

    private enum ParagraphRole
    {
        Body,
        Title,
        Heading,
        Contents,
    }

    public DocumentKind Kind => DocumentKind.Word;

    public ParsedDocument Read(Stream file, string fallbackTitle, CancellationToken cancellationToken)
    {
        using var zip = OpcPackage.Open(file);
        var body = OpcPackage.Load(zip, "word/document.xml")?.Root?.Element(W + "body")
            ?? throw new DocumentReadException(DocumentParseFailure.Unreadable);

        var state = new State(LoadStyles(zip), cancellationToken);
        WalkBlocks(body, state, inToc: false);
        AppendNotes(zip, state);

        var title = state.TitleParagraph ?? state.FirstHeadingOne ?? OpcPackage.CoreTitle(zip);
        if (string.IsNullOrEmpty(title))
        {
            title = fallbackTitle;
        }

        var pages = int.TryParse(OpcPackage.AppValue(zip, "Pages"), out var count) && count > 0 ? count : 0;
        return new ParsedDocument(title, DocumentKind.Word, pages, state.Blocks);
    }

    private static Dictionary<string, StyleInfo> LoadStyles(ZipArchive zip)
    {
        var styles = new Dictionary<string, StyleInfo>(StringComparer.Ordinal);
        var root = OpcPackage.Load(zip, "word/styles.xml")?.Root;
        if (root == null)
        {
            return styles;
        }

        foreach (var style in root.Elements(W + "style"))
        {
            var id = (string?)style.Attribute(W + "styleId");
            if (id == null)
            {
                continue;
            }

            styles[id] = new StyleInfo(
                ((string?)style.Element(W + "name")?.Attribute(W + "val") ?? string.Empty).ToLowerInvariant(),
                (string?)style.Element(W + "basedOn")?.Attribute(W + "val"),
                HasNumbering(style.Element(W + "pPr")));
        }

        return styles;
    }

    private static bool HasNumbering(XElement? paragraphProperties)
    {
        var numId = paragraphProperties?.Element(W + "numPr")?.Element(W + "numId");
        return numId != null && (string?)numId.Attribute(W + "val") != "0";
    }

    /// <summary>What a paragraph is, from its style name or the name of the style it is based on.</summary>
    private static (ParagraphRole Role, int Level, bool Numbered) Classify(string? styleId, Dictionary<string, StyleInfo> styles)
    {
        var numbered = false;
        for (var depth = 0; styleId != null && depth < 8 && styles.TryGetValue(styleId, out var style); depth++)
        {
            numbered |= style.Numbered;
            var name = style.Name;
            if (name == "title")
            {
                return (ParagraphRole.Title, 0, numbered);
            }

            var heading = HeadingStyle().Match(name);
            if (heading.Success)
            {
                return (ParagraphRole.Heading, int.Parse(heading.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), numbered);
            }

            if (name == "toc heading" || TocStyle().IsMatch(name))
            {
                return (ParagraphRole.Contents, 0, numbered);
            }

            styleId = style.BasedOn;
        }

        return (ParagraphRole.Body, 0, numbered);
    }

    private static string RemoveContentsPageNumber(string raw)
    {
        var text = raw.TrimEnd();
        var leader = FlowText.StripContentsLeader(text.Replace('\t', ' '));
        if (leader != null)
        {
            return leader;
        }

        var tab = text.LastIndexOf('\t');
        if (tab > 0)
        {
            var tail = text[(tab + 1)..].Trim();
            if (tail.Length > 0 && tail.All(c => char.IsDigit(c) || "ivxlcIVXLC".Contains(c, StringComparison.Ordinal)))
            {
                return text[..tab];
            }
        }

        return text;
    }

    private static bool IsDroppedField(string instruction)
    {
        var code = instruction.TrimStart().Split(' ', 2)[0].ToUpperInvariant();
        return code is "PAGE" or "NUMPAGES" or "SECTIONPAGES" or "PAGEREF" or "NUMWORDS" or "NUMCHARS";
    }

    private static bool IsContentsField(string instruction) =>
        instruction.TrimStart().StartsWith("TOC", StringComparison.OrdinalIgnoreCase);

    private static XElement? Alternative(XElement alternateContent) =>
        alternateContent.Element(Mc + "Choice") ?? alternateContent.Element(Mc + "Fallback");

    private static void AppendNotes(ZipArchive zip, State state)
    {
        var notes = new List<(string Id, string Text)>();
        foreach (var (part, kind) in new[] { ("word/footnotes.xml", "footnote"), ("word/endnotes.xml", "endnote") })
        {
            var root = OpcPackage.Load(zip, part)?.Root;
            if (root == null)
            {
                continue;
            }

            foreach (var note in root.Elements(W + kind))
            {
                var type = (string?)note.Attribute(W + "type");
                if (type is "separator" or "continuationSeparator" or "continuationNotice")
                {
                    continue;
                }

                var id = kind + ":" + (string?)note.Attribute(W + "id");
                var scratch = new State(state.Styles, state.CancellationToken);
                WalkBlocks(note, scratch, inToc: false);
                var text = string.Join(' ', scratch.Blocks.Select(b => b.Text));
                if (text.Length > 0)
                {
                    notes.Add((id, text));
                }
            }
        }

        if (notes.Count == 0)
        {
            return;
        }

        var ordered = state.NoteReferences.Where(r => notes.Any(n => n.Id == r)).Distinct()
            .Concat(notes.Select(n => n.Id).Except(state.NoteReferences))
            .ToList();
        state.Blocks.Add(new DocumentBlock("Notes", DocumentBlockKind.Heading));
        for (var i = 0; i < ordered.Count; i++)
        {
            var text = notes.First(n => n.Id == ordered[i]).Text;
            state.Blocks.Add(new DocumentBlock($"{i + 1}. {text}", DocumentBlockKind.Paragraph));
        }
    }

    private static string Collapse(string text) => FlowText.Clean(text);

    [GeneratedRegex(@"^heading\s*([1-9])$", RegexOptions.CultureInvariant)]
    private static partial Regex HeadingStyle();

    [GeneratedRegex(@"^toc\s*[1-9]$", RegexOptions.CultureInvariant)]
    private static partial Regex TocStyle();

    /// <summary>Walks the children of a body, table cell, text box or note, in order.</summary>
    private static void WalkBlocks(XElement container, State state, bool inToc)
    {
        foreach (var child in container.Elements())
        {
            state.CancellationToken.ThrowIfCancellationRequested();
            if (child.Name == W + "p")
            {
                ReadParagraph(child, state, inToc);
            }
            else if (child.Name == W + "tbl")
            {
                ReadTable(child, state);
            }
            else if (child.Name == W + "sdt")
            {
                var gallery = child.Element(W + "sdtPr")?.Descendants(W + "docPartGallery").Select(g => (string?)g.Attribute(W + "val")).FirstOrDefault();
                var content = child.Element(W + "sdtContent");
                if (content != null)
                {
                    WalkBlocks(content, state, inToc || (gallery?.Contains("Table of Contents", StringComparison.OrdinalIgnoreCase) ?? false));
                }
            }
            else if (child.Name == Mc + "AlternateContent")
            {
                var alternative = Alternative(child);
                if (alternative != null)
                {
                    WalkBlocks(alternative, state, inToc);
                }
            }
            else if (child.Name == W + "customXml" || child.Name == W + "ins" || child.Name == W + "moveTo" || child.Name == W + "smartTag")
            {
                WalkBlocks(child, state, inToc);
            }
        }
    }

    private static void ReadTable(XElement table, State state)
    {
        foreach (var line in TableRows(table, state))
        {
            state.Blocks.Add(new DocumentBlock(line, DocumentBlockKind.Paragraph));
        }
    }

    /// <summary>One line per row, cells joined; a table nested in a cell reads into that cell.</summary>
    private static IEnumerable<string> TableRows(XElement table, State state)
    {
        foreach (var row in table.Elements(W + "tr"))
        {
            var cells = new List<string>();
            foreach (var cell in row.Descendants(W + "tc").Where(tc => tc.Ancestors(W + "tr").First() == row))
            {
                var scratch = new State(state.Styles, state.CancellationToken, state.Fields);
                WalkBlocks(cell, scratch, inToc: false);
                var text = Collapse(string.Join(' ', scratch.Blocks.Select(b => b.Text)));
                if (text.Length > 0)
                {
                    cells.Add(text);
                }
            }

            if (cells.Count > 0)
            {
                yield return string.Join(CellSeparator, cells);
            }
        }
    }

    private static void ReadParagraph(XElement paragraph, State state, bool inToc)
    {
        var properties = paragraph.Element(W + "pPr");
        var (role, level, styleNumbered) = Classify((string?)properties?.Element(W + "pStyle")?.Attribute(W + "val"), state.Styles);
        var numbered = styleNumbered || HasNumbering(properties);
        var sb = new StringBuilder();
        var boxes = new List<XElement>();
        var sawContentsField = state.Fields.Any(f => f.Contents);
        Walk(paragraph, state, sb, boxes, ref sawContentsField);

        var raw = sb.ToString();
        var isContents = role == ParagraphRole.Contents || inToc || sawContentsField;
        if (isContents)
        {
            raw = RemoveContentsPageNumber(raw);
        }

        var text = Collapse(raw);
        if (text.Length > 0)
        {
            AddParagraph(text, role, level, numbered, isContents, state);
        }

        foreach (var box in boxes)
        {
            WalkBlocks(box, state, inToc: false);
        }
    }

    private static void AddParagraph(string text, ParagraphRole role, int level, bool numbered, bool isContents, State state)
    {
        if (role == ParagraphRole.Title && !isContents)
        {
            state.TitleParagraph ??= text;
            state.Blocks.Add(new DocumentBlock(text, DocumentBlockKind.Heading));
        }
        else if (role == ParagraphRole.Heading && !isContents)
        {
            if (level == 1)
            {
                state.FirstHeadingOne ??= text;
            }

            state.Blocks.Add(new DocumentBlock(text, DocumentBlockKind.Heading));
        }
        else
        {
            state.Blocks.Add(new DocumentBlock(numbered && !isContents ? Bullet + text : text, DocumentBlockKind.Paragraph));
        }
    }

    /// <summary>Appends a paragraph's visible text, in document order, to <paramref name="sb"/>.</summary>
    private static void Walk(XElement element, State state, StringBuilder sb, List<XElement> boxes, ref bool sawContentsField)
    {
        foreach (var node in element.Elements())
        {
            var name = node.Name;
            if (name == W + "pPr" || name == W + "rPr" || name == W + "del" || name == W + "moveFrom"
                || name == W + "delText" || name == W + "sdtPr" || name == W + "sdtEndPr" || name == W + "sym")
            {
                continue;
            }

            if (name == W + "t")
            {
                if (!state.Fields.Any(f => f.Dropped))
                {
                    sb.Append(node.Value);
                }
            }
            else if (name == W + "tab" || name == W + "ptab")
            {
                sb.Append('\t');
            }
            else if (name == W + "br" || name == W + "cr")
            {
                sb.Append(' ');
            }
            else if (name == W + "noBreakHyphen")
            {
                sb.Append('-');
            }
            else if (name == W + "instrText")
            {
                state.Fields.TryPeek(out var top);
                top?.Instruction.Append(node.Value);
            }
            else if (name == W + "fldChar")
            {
                FieldCharacter(node, state, ref sawContentsField);
            }
            else if (name == W + "fldSimple")
            {
                var instruction = (string?)node.Attribute(W + "instr") ?? string.Empty;
                if (IsContentsField(instruction))
                {
                    sawContentsField = true;
                }

                if (!IsDroppedField(instruction))
                {
                    Walk(node, state, sb, boxes, ref sawContentsField);
                }
            }
            else if (name == W + "footnoteReference" || name == W + "endnoteReference")
            {
                state.NoteReferences.Add((name.LocalName == "footnoteReference" ? "footnote:" : "endnote:") + (string?)node.Attribute(W + "id"));
            }
            else if (name == W + "txbxContent")
            {
                boxes.Add(node);
            }
            else if (name == Mc + "AlternateContent")
            {
                var alternative = Alternative(node);
                if (alternative != null)
                {
                    Walk(alternative, state, sb, boxes, ref sawContentsField);
                }
            }
            else
            {
                Walk(node, state, sb, boxes, ref sawContentsField);
            }
        }
    }

    private static void FieldCharacter(XElement node, State state, ref bool sawContentsField)
    {
        switch ((string?)node.Attribute(W + "fldCharType"))
        {
            case "begin":
                state.Fields.Push(new Field());
                break;
            case "separate":
                if (state.Fields.TryPeek(out var field))
                {
                    var instruction = field.Instruction.ToString();
                    field.Dropped = IsDroppedField(instruction);
                    field.Contents = IsContentsField(instruction);
                    sawContentsField |= field.Contents;
                }

                break;
            case "end":
                if (state.Fields.Count > 0)
                {
                    state.Fields.Pop();
                }

                break;
            default:
                break;
        }
    }

    /// <summary>The bits of an Office Open XML package (a zip of XML parts) the Word and PowerPoint readers share.</summary>
    internal static class OpcPackage
    {
        /// <summary>The largest XML part read, so a hostile file cannot fill memory.</summary>
        private const long MaxPartBytes = 200L * 1024 * 1024;

        private static readonly XNamespace Core = "http://purl.org/dc/elements/1.1/";
        private static readonly XNamespace Extended = "http://schemas.openxmlformats.org/officeDocument/2006/extended-properties";
        private static readonly XNamespace Rels = "http://schemas.openxmlformats.org/package/2006/relationships";

        public static ZipArchive Open(Stream file)
        {
            Span<byte> head = stackalloc byte[4];
            var read = file.Read(head);
            file.Position = 0;
            if (read == 4 && head.SequenceEqual(new byte[] { 0xD0, 0xCF, 0x11, 0xE0 }))
            {
                throw new DocumentReadException(DocumentParseFailure.PasswordProtected);
            }

            try
            {
                return new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
            }
            catch (InvalidDataException)
            {
                throw new DocumentReadException(DocumentParseFailure.Unreadable);
            }
        }

        /// <summary>The XML part by name (case-insensitive), or null when the package lacks it.</summary>
        public static XDocument? Load(ZipArchive zip, string name)
        {
            var entry = zip.GetEntry(name)
                ?? zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, name, StringComparison.OrdinalIgnoreCase));
            if (entry == null)
            {
                return null;
            }

            if (entry.Length > MaxPartBytes)
            {
                throw new DocumentReadException(DocumentParseFailure.Unreadable);
            }

            try
            {
                using var stream = entry.Open();
                using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
                return XDocument.Load(reader);
            }
            catch (XmlException)
            {
                throw new DocumentReadException(DocumentParseFailure.Unreadable);
            }
            catch (InvalidDataException)
            {
                throw new DocumentReadException(DocumentParseFailure.Unreadable);
            }
        }

        /// <summary>The relationships of a part: id → (type, target part name resolved against the part's folder).</summary>
        public static Dictionary<string, (string Type, string Target)> Relationships(ZipArchive zip, string part)
        {
            var result = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
            var slash = part.LastIndexOf('/');
            var folder = slash < 0 ? string.Empty : part[..slash];
            var relsName = (slash < 0 ? string.Empty : folder + "/") + "_rels/" + part[(slash + 1)..] + ".rels";
            var root = Load(zip, relsName)?.Root;
            if (root == null)
            {
                return result;
            }

            foreach (var rel in root.Elements(Rels + "Relationship"))
            {
                var id = (string?)rel.Attribute("Id");
                var target = (string?)rel.Attribute("Target");
                if (id == null || target == null || string.Equals((string?)rel.Attribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                result[id] = (((string?)rel.Attribute("Type")) ?? string.Empty, Resolve(folder, target));
            }

            return result;
        }

        public static string CoreTitle(ZipArchive zip) =>
            FlowText.Clean(Load(zip, "docProps/core.xml")?.Root?.Element(Core + "title")?.Value);

        public static string? AppValue(ZipArchive zip, string element) =>
            Load(zip, "docProps/app.xml")?.Root?.Element(Extended + element)?.Value;

        private static string Resolve(string folder, string target)
        {
            var parts = new List<string>(target.StartsWith('/') ? [] : folder.Split('/', StringSplitOptions.RemoveEmptyEntries));
            foreach (var segment in target.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment == "..")
                {
                    if (parts.Count > 0)
                    {
                        parts.RemoveAt(parts.Count - 1);
                    }
                }
                else if (segment != ".")
                {
                    parts.Add(segment);
                }
            }

            return string.Join('/', parts);
        }
    }

    private sealed record StyleInfo(string Name, string? BasedOn, bool Numbered);

    /// <summary>A complex field being read: its instruction, and what its result is.</summary>
    private sealed class Field
    {
        public StringBuilder Instruction { get; } = new();

        /// <summary>True once the result starts, when it is a page number or other count.</summary>
        public bool Dropped { get; set; }

        /// <summary>True once the result starts, when the field is a table of contents.</summary>
        public bool Contents { get; set; }
    }

    private sealed class State
    {
        public State(Dictionary<string, StyleInfo> styles, CancellationToken cancellationToken, Stack<Field>? fields = null)
        {
            Styles = styles;
            CancellationToken = cancellationToken;
            Fields = fields ?? new Stack<Field>();
        }

        public Dictionary<string, StyleInfo> Styles { get; }

        public CancellationToken CancellationToken { get; }

        public Stack<Field> Fields { get; }

        public List<DocumentBlock> Blocks { get; } = [];

        public List<string> NoteReferences { get; } = [];

        public string? TitleParagraph { get; set; }

        public string? FirstHeadingOne { get; set; }
    }
}
