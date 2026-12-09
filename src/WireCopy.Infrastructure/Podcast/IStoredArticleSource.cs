// Licensed under the MIT License. See LICENSE in the repository root.

namespace WireCopy.Infrastructure.Podcast;

/// <summary>
/// workspace-ja1oc — something that already holds an article's words under an address of its
/// own (kept mail: <c>mail:…</c>). <see cref="ReadingListContentProvider"/> asks every source
/// before it looks in a cache or loads a page, so such an address is narrated from what is
/// kept and is never handed to the page loader or the browser.
/// </summary>
internal interface IStoredArticleSource
{
    /// <summary>Whether addresses like this one belong to this source.</summary>
    /// <param name="url">An item's address.</param>
    /// <returns>True when this source, and nothing else, answers for it.</returns>
    bool Owns(string url);

    /// <summary>The article kept under an address.</summary>
    /// <param name="url">An address this source owns.</param>
    /// <returns>The article; null when it is no longer kept.</returns>
    ExtractedArticle? Find(string url);
}
