// Licensed under the MIT License. See LICENSE in the repository root.

using WireCopy.Domain.Enums.Browser;
using WireCopy.Domain.ValueObjects.Browser;

namespace WireCopy.Domain.Entities.Browser;

/// <summary>
/// Represents a loaded web page with all associated data.
/// Aggregate root for browser domain.
/// </summary>
public class Page
{
    /// <summary>
    /// Unique identifier for this page instance.
    /// </summary>
    public Guid Id { get; private set; }

    /// <summary>
    /// URL of the page.
    /// </summary>
    public string Url { get; private set; }

    /// <summary>
    /// workspace-ae265: the URL the user asked for, when known. It differs from <see cref="Url"/>
    /// (the FINAL url) when the load was redirected. The page cache is keyed by the requested
    /// url, so the "cached" header tag must look this one up too. Null when not tracked.
    /// </summary>
    public string? RequestedUrl { get; set; }

    /// <summary>
    /// Page metadata (title, description, etc.).
    /// </summary>
    public PageMetadata Metadata { get; private set; }

    /// <summary>
    /// Raw HTML source of the page.
    /// </summary>
    public string RawHtml { get; private set; }

    /// <summary>
    /// Hierarchical link tree extracted from the page.
    /// </summary>
    public NavigationTree? LinkTree { get; private set; }

    /// <summary>
    /// Clean readable content (only available for article pages).
    /// </summary>
    public ReadableContent? ReadableContent { get; private set; }

    /// <summary>
    /// Classification of this page (Article, LinkList, or Unknown).
    /// </summary>
    public PageClassification Classification { get; private set; } = PageClassification.Unknown;

    /// <summary>
    /// RSS/Atom feeds discovered on this page via &lt;link rel="alternate"&gt;.
    /// Empty if no feeds found.
    /// </summary>
    public IReadOnlyList<FeedInfo> DetectedFeeds { get; private set; } = Array.Empty<FeedInfo>();

    /// <summary>
    /// Timestamp when the page was loaded.
    /// </summary>
    public DateTime LoadedAt { get; private set; }

    /// <summary>
    /// workspace-2ojw1: true for the empty "Loading..." placeholder shown while
    /// a page loads in the background. A skeleton is a stand-in, never a page
    /// the user visited, so navigation history must not keep it: pushing it
    /// onto the forward stack on Esc would make Shift+B land on a blank page
    /// that never loads.
    /// </summary>
    public bool IsSkeleton { get; private set; }

    /// <summary>
    /// Set when this page is a document the user dropped on the app (workspace-80vp3),
    /// held in memory only. See <see cref="IsPrivateDocument"/>.
    /// </summary>
    public DocumentInfo? Document { get; private set; }

    /// <summary>
    /// True for a dropped document. Such a page is PRIVATE: it must never be cached,
    /// saved, logged by title or text, narrated, sent to a model or shown to the live
    /// browser. Every place that stores or sends a page checks this.
    /// </summary>
    public bool IsPrivateDocument => Document != null;

    /// <summary>
    /// What to call this page in a log line: its title, or — for a private document —
    /// nothing that identifies it.
    /// </summary>
    public string LogName => IsPrivateDocument ? "[private document]" : Metadata.Title;

    private Page(string url, string rawHtml, PageMetadata metadata)
    {
        Id = Guid.NewGuid();
        Url = url;
        RawHtml = rawHtml;
        Metadata = metadata;
        LoadedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Creates a new Page instance.
    /// </summary>
    public static Page Create(string url, string rawHtml, PageMetadata metadata)
    {
        if (string.IsNullOrWhiteSpace(url))
            throw new ArgumentException("URL cannot be empty", nameof(url));

        if (metadata == null)
            throw new ArgumentNullException(nameof(metadata));

        return new Page(url, rawHtml ?? string.Empty, metadata);
    }

    /// <summary>
    /// Creates the in-memory page for a dropped document: an article with readable
    /// content, no HTML and no links, marked private.
    /// </summary>
    public static Page CreateDocument(string url, DocumentInfo document, ReadableContent content)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(content);

        var page = Create(url, string.Empty, new PageMetadata { Title = content.Title });
        page.Document = document;
        page.ReadableContent = content;
        page.Classification = PageClassification.Article;
        return page;
    }

    /// <summary>
    /// Sets the navigation tree for this page.
    /// </summary>
    public void SetLinkTree(NavigationTree tree)
    {
        LinkTree = tree ?? throw new ArgumentNullException(nameof(tree));
    }

    /// <summary>
    /// Sets the readable content for this page.
    /// </summary>
    public void SetReadableContent(ReadableContent content)
    {
        ReadableContent = content ?? throw new ArgumentNullException(nameof(content));
    }

    /// <summary>
    /// Marks this page as a loading placeholder (see <see cref="IsSkeleton"/>).
    /// </summary>
    public void MarkAsSkeleton()
    {
        IsSkeleton = true;
    }

    /// <summary>
    /// Sets the page classification.
    /// </summary>
    public void SetClassification(PageClassification classification)
    {
        Classification = classification;
    }

    /// <summary>
    /// Sets discovered RSS/Atom feeds for this page.
    /// </summary>
    public void SetDetectedFeeds(IReadOnlyList<FeedInfo> feeds)
    {
        DetectedFeeds = feeds ?? Array.Empty<FeedInfo>();
    }

    /// <summary>
    /// Checks if this page has readable content available.
    /// </summary>
    public bool HasReadableContent() => ReadableContent != null;

    /// <summary>
    /// Checks if this page has links available.
    /// </summary>
    public bool HasLinks() => LinkTree != null && LinkTree.TotalLinks > 0;

    /// <summary>
    /// Gets a summary string for debugging/logging.
    /// </summary>
    public string GetSummary()
    {
        var linkCount = LinkTree?.TotalLinks ?? 0;
        var hasReadable = ReadableContent != null ? "Yes" : "No";

        return $"Page: {Metadata.Title} | URL: {Url} | Links: {linkCount} | Readable: {hasReadable} | Type: {Classification}";
    }
}
