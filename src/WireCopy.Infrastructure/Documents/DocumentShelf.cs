// <copyright file="DocumentShelf.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using WireCopy.Domain.Entities.Browser;

namespace WireCopy.Infrastructure.Documents;

/// <summary>
/// The documents opened this session, in the order they arrived (workspace-80vp3). It is
/// the ONLY place they live: process memory. Nothing here is ever serialised, so quitting
/// the app is the end of them.
/// </summary>
public sealed class DocumentShelf
{
    private readonly object _gate = new();
    private readonly List<Page> _pages = [];

    /// <summary>Raised when a document is put on or taken off the shelf.</summary>
    public event Action? Changed;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _pages.Count;
            }
        }
    }

    public IReadOnlyList<Page> Pages
    {
        get
        {
            lock (_gate)
            {
                return [.. _pages];
            }
        }
    }

    /// <summary>Puts a document on the shelf, replacing an earlier reading of the same file.</summary>
    public void Put(Page page)
    {
        ArgumentNullException.ThrowIfNull(page);
        lock (_gate)
        {
            var path = page.Document?.SourcePath;
            var index = _pages.FindIndex(p => p.Url == page.Url || (path != null && p.Document?.SourcePath == path));
            if (index >= 0)
            {
                _pages[index] = page;
            }
            else
            {
                _pages.Add(page);
            }
        }

        Changed?.Invoke();
    }

    public Page? Find(string url)
    {
        lock (_gate)
        {
            return _pages.Find(p => p.Url == url);
        }
    }

    /// <summary>The document already open for this file, if any: dropping it again re-reads it in place.</summary>
    public Page? FindByPath(string path)
    {
        lock (_gate)
        {
            return _pages.Find(p => p.Document?.SourcePath == path);
        }
    }

    /// <summary>Forgets a document now. True when it was on the shelf.</summary>
    public bool Remove(string url)
    {
        bool removed;
        lock (_gate)
        {
            removed = _pages.RemoveAll(p => p.Url == url) > 0;
        }

        if (removed)
        {
            Changed?.Invoke();
        }

        return removed;
    }
}
