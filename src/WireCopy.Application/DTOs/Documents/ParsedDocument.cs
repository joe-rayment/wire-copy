namespace WireCopy.Application.DTOs.Documents;

/// <summary>The file formats Wire Copy can read as a document.</summary>
public enum DocumentKind
{
    Pdf,
    Word,
    PowerPoint,
}

/// <summary>What one block of a document's flow is.</summary>
public enum DocumentBlockKind
{
    Paragraph,
    Heading,
}

/// <summary>Why a file could not be read as a document.</summary>
public enum DocumentParseFailure
{
    /// <summary>No file at that path.</summary>
    NotFound,

    /// <summary>The system refused to let the app read it.</summary>
    AccessDenied,

    /// <summary>Not a PDF, .docx or .pptx file.</summary>
    Unsupported,

    /// <summary>Damaged, or not what its name says it is.</summary>
    Unreadable,

    /// <summary>Needs a password to open.</summary>
    PasswordProtected,

    /// <summary>Opened, but holds no text (a scan: pictures of pages).</summary>
    NoText,
}

/// <summary>One block of a document's text, in reading order.</summary>
public sealed record DocumentBlock(string Text, DocumentBlockKind Kind);

/// <summary>
/// A document reduced to one uninterrupted flow of text: page numbers, running headers
/// and footers and slide furniture removed, paragraphs split by a page break rejoined.
/// A presentation keeps one thing of its layout: where each slide begins.
/// Lives in memory only — nothing here is ever written to disk.
/// </summary>
/// <param name="Title">The document's title, or its file name when it states none.</param>
/// <param name="Kind">Which format it came from.</param>
/// <param name="PageCount">Pages, or slides when <paramref name="Slides"/> is set; 0 when not known.</param>
/// <param name="Blocks">The flow, in reading order.</param>
/// <param name="Slides">
/// True for a presentation — a PowerPoint file, or a PDF that is a slide deck. It is then
/// read slide by slide: every slide opens with a heading block naming it ("Slide 4: Costs"),
/// and nothing is joined across two slides.
/// </param>
public sealed record ParsedDocument(string Title, DocumentKind Kind, int PageCount, IReadOnlyList<DocumentBlock> Blocks, bool Slides = false);

/// <summary>Either the parsed document or the reason there is none.</summary>
public sealed record DocumentParseResult(ParsedDocument? Document, DocumentParseFailure? Failure)
{
    public static DocumentParseResult Ok(ParsedDocument document) => new(document, null);

    public static DocumentParseResult Failed(DocumentParseFailure failure) => new(null, failure);
}
