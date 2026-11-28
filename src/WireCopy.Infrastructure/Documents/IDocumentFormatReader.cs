// <copyright file="IDocumentFormatReader.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using WireCopy.Application.DTOs.Documents;

namespace WireCopy.Infrastructure.Documents;

/// <summary>
/// Reads one file format into a <see cref="ParsedDocument"/>. A reader may throw
/// <see cref="DocumentReadException"/> to name the failure; anything else it throws is
/// reported as <see cref="DocumentParseFailure.Unreadable"/> by <see cref="DocumentParser"/>.
/// A reader never logs: the stream may hold sensitive text.
/// </summary>
internal interface IDocumentFormatReader
{
    DocumentKind Kind { get; }

    /// <param name="file">The file, seekable, positioned at its start.</param>
    /// <param name="fallbackTitle">The file's name without its extension, for a document that states no title.</param>
    /// <param name="cancellationToken">Stops a long read.</param>
    ParsedDocument Read(Stream file, string fallbackTitle, CancellationToken cancellationToken);
}
