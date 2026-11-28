// Licensed under the MIT License. See LICENSE in the repository root.

namespace WireCopy.Domain.ValueObjects.Browser;

/// <summary>
/// Marks a page as a document the user dropped on the app (workspace-80vp3): a PDF, Word
/// or PowerPoint file read locally and held in memory only. A page that carries this is
/// PRIVATE — nothing about it (text, title, file name, path) may be written to disk,
/// logged, or sent anywhere, and it is gone when the app quits.
/// </summary>
/// <param name="Format">"PDF", "Word" or "PowerPoint".</param>
/// <param name="Pages">Pages or slides; 0 when the file does not say.</param>
/// <param name="CountsSlides">True when <paramref name="Pages"/> counts slides.</param>
/// <param name="FileName">The file's name, for the screen only.</param>
/// <param name="SourcePath">Where the file lies, so a refresh can read it again.</param>
public sealed record DocumentInfo(string Format, int Pages, bool CountsSlides, string FileName, string SourcePath)
{
    /// <summary>"PDF · 12 pages", "PowerPoint · 9 slides", "Word".</summary>
    public string Describe()
    {
        if (Pages <= 0)
        {
            return Format;
        }

        var unit = CountsSlides ? "slide" : "page";
        return $"{Format} · {Pages} {unit}{(Pages == 1 ? string.Empty : "s")}";
    }
}
