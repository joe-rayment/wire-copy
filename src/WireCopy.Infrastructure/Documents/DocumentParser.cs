// <copyright file="DocumentParser.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using System.IO.Compression;
using WireCopy.Application.DTOs.Documents;
using WireCopy.Application.Interfaces.Documents;

namespace WireCopy.Infrastructure.Documents;

/// <summary>
/// Reads a dropped file where it lies — no copy is made — and hands it to the reader for
/// its format. The format is decided by what the file IS (its first bytes, and for a zip
/// the part it holds), with the name only as a tie-breaker. Deliberately has no logger:
/// a path, a file name or an exception message from a parser can each carry something
/// the user would not want written down.
/// </summary>
public sealed class DocumentParser : IDocumentParser
{
    private static readonly byte[] PdfSignature = "%PDF"u8.ToArray();
    private static readonly byte[] ZipSignature = [0x50, 0x4B, 0x03, 0x04];
    private static readonly byte[] OleSignature = [0xD0, 0xCF, 0x11, 0xE0];

    private readonly Dictionary<DocumentKind, IDocumentFormatReader> _readers;

    public DocumentParser()
        : this([new PdfDocumentReader(), new WordDocumentReader(), new PowerPointDocumentReader()])
    {
    }

    internal DocumentParser(IEnumerable<IDocumentFormatReader> readers)
    {
        _readers = readers.ToDictionary(r => r.Kind);
    }

    /// <summary>The extensions offered to the user as readable, lower-case with the dot.</summary>
    public static IReadOnlyList<string> SupportedExtensions { get; } = [".pdf", ".docx", ".pptx"];

    public DocumentParseResult Parse(string path, CancellationToken cancellationToken)
    {
        // Marked BEFORE anything is read or shown, so no outlet can carry the file's name
        // or its text from this moment on — whoever asked for the parse.
        PrivateDocuments.MarkFile(path);
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
            {
                return DocumentParseResult.Failed(DocumentParseFailure.Unsupported); // a folder
            }

            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return DocumentParseResult.Failed(DocumentParseFailure.NotFound);
            }

            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var kind = Identify(file, Path.GetExtension(path));
            if (kind is not { } known || !_readers.TryGetValue(known, out var reader))
            {
                return DocumentParseResult.Failed(DocumentParseFailure.Unsupported);
            }

            file.Position = 0;
            var document = reader.Read(file, Path.GetFileNameWithoutExtension(path), cancellationToken);
            document = document with { Blocks = FlowText.WithoutContentsList(WithoutTitle(document)) };
            PrivateDocuments.MarkText(document.Title, document.Blocks.Select(b => b.Text));
            return document.Blocks.Count == 0
                ? DocumentParseResult.Failed(DocumentParseFailure.NoText)
                : DocumentParseResult.Ok(document);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DocumentReadException ex)
        {
            return DocumentParseResult.Failed(ex.Failure);
        }
        catch (UnauthorizedAccessException)
        {
            return DocumentParseResult.Failed(DocumentParseFailure.AccessDenied);
        }
        catch (FileNotFoundException)
        {
            return DocumentParseResult.Failed(DocumentParseFailure.NotFound);
        }
        catch (DirectoryNotFoundException)
        {
            return DocumentParseResult.Failed(DocumentParseFailure.NotFound);
        }
#pragma warning disable CA1031 // Any other failure is "could not read it"; its message may quote the file, so it is not kept.
        catch (Exception)
#pragma warning restore CA1031
        {
            return DocumentParseResult.Failed(DocumentParseFailure.Unreadable);
        }
    }

    /// <summary>The reader shows the title on top; a first heading that repeats it would say it twice.</summary>
    private static IReadOnlyList<DocumentBlock> WithoutTitle(ParsedDocument document)
    {
        var blocks = document.Blocks;
        return blocks.Count > 1
            && blocks[0].Kind == DocumentBlockKind.Heading
            && string.Equals(blocks[0].Text.Trim(), document.Title.Trim(), StringComparison.OrdinalIgnoreCase)
            ? [.. blocks.Skip(1)]
            : blocks;
    }

    /// <summary>
    /// What the file is, from its content. A zip is Word or PowerPoint by the main part it
    /// holds. An OLE container named .docx/.pptx is an encrypted Office file; any other OLE
    /// file (legacy .doc/.ppt) is not supported.
    /// </summary>
    private static DocumentKind? Identify(FileStream file, string extension)
    {
        Span<byte> head = stackalloc byte[4];
        var read = file.Read(head);
        head = head[..read];

        if (head.SequenceEqual(PdfSignature))
        {
            return DocumentKind.Pdf;
        }

        if (head.SequenceEqual(ZipSignature))
        {
            file.Position = 0;
            using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.GetEntry("word/document.xml") != null)
            {
                return DocumentKind.Word;
            }

            return zip.GetEntry("ppt/presentation.xml") != null ? DocumentKind.PowerPoint : null;
        }

        if (head.SequenceEqual(OleSignature)
            && (extension.Equals(".docx", StringComparison.OrdinalIgnoreCase) || extension.Equals(".pptx", StringComparison.OrdinalIgnoreCase)))
        {
            throw new DocumentReadException(DocumentParseFailure.PasswordProtected);
        }

        // A PDF may start with a few junk bytes before its header; trust the name then.
        return extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase) ? DocumentKind.Pdf : null;
    }
}
