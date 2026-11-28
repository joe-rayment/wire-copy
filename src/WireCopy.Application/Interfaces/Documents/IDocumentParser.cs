using WireCopy.Application.DTOs.Documents;

namespace WireCopy.Application.Interfaces.Documents;

/// <summary>
/// Reads a PDF, Word or PowerPoint file where it lies and returns its text as one flow.
/// Works offline. Never throws for a bad file and never logs the path, the name or any
/// of the text: documents dropped on the app may be sensitive.
/// </summary>
public interface IDocumentParser
{
    DocumentParseResult Parse(string path, CancellationToken cancellationToken);
}
