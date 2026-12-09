// Licensed under the MIT License. See LICENSE in the repository root.

namespace WireCopy.Domain.Entities.Collections;

/// <summary>
/// Aggregate root for a named collection of saved links.
/// Collections allow users to organize bookmarked pages.
/// </summary>
public class Collection
{
    private readonly List<CollectionItem> _items = new();

    /// <summary>
    /// Unique identifier for this collection.
    /// </summary>
    public Guid Id { get; private set; }

    /// <summary>
    /// Display name of the collection.
    /// </summary>
    public string Name { get; private set; }

    /// <summary>
    /// Sort order for display (lower values appear first).
    /// </summary>
    public int SortOrder { get; private set; }

    /// <summary>
    /// Timestamp when the collection was created.
    /// </summary>
    public DateTime CreatedAt { get; private set; }

    /// <summary>
    /// Timestamp when the collection was last modified.
    /// </summary>
    public DateTime UpdatedAt { get; private set; }

    /// <summary>
    /// Items saved in this collection.
    /// </summary>
    public IReadOnlyList<CollectionItem> Items => _items.AsReadOnly();

    private Collection(string name, int sortOrder)
    {
        Id = Guid.NewGuid();
        Name = name;
        SortOrder = sortOrder;
        CreatedAt = DateTime.UtcNow;
        UpdatedAt = DateTime.UtcNow;
    }

    // EF Core constructor
    private Collection()
    {
        Name = string.Empty;
    }

    /// <summary>
    /// Creates a new collection with the given name.
    /// </summary>
    public static Collection Create(string name, int sortOrder = 0)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Collection name cannot be empty", nameof(name));

        return new Collection(name.Trim(), sortOrder);
    }

    /// <summary>
    /// Creates a collection that is never saved, under an id the caller chose
    /// (workspace-ja1oc). A kept mail is sent to audio under the same id every time: the id is
    /// part of what tells one audio job from another, so sending the same mail again is the
    /// same job and not a second episode.
    /// </summary>
    public static Collection CreateWithId(Guid id, string name)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("Collection id cannot be empty", nameof(id));

        var collection = Create(name);
        collection.Id = id;
        return collection;
    }

    /// <summary>
    /// Renames this collection.
    /// </summary>
    public void Rename(string newName)
    {
        if (string.IsNullOrWhiteSpace(newName))
            throw new ArgumentException("Collection name cannot be empty", nameof(newName));

        Name = newName.Trim();
        UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Adds a new item to the collection. Returns the created item.
    /// </summary>
    public CollectionItem AddItem(string url, string title)
    {
        if (string.IsNullOrWhiteSpace(url))
            throw new ArgumentException("URL cannot be empty", nameof(url));

        if (string.IsNullOrWhiteSpace(title))
            throw new ArgumentException("Title cannot be empty", nameof(title));

        var nextSortOrder = _items.Count > 0 ? _items.Max(i => i.SortOrder) + 1 : 0;
        var item = CollectionItem.Create(Id, url.Trim(), title.Trim(), nextSortOrder);
        _items.Add(item);
        UpdatedAt = DateTime.UtcNow;
        return item;
    }

    /// <summary>
    /// Removes an item from the collection by its ID.
    /// </summary>
    public void RemoveItem(Guid itemId)
    {
        var item = _items.FirstOrDefault(i => i.Id == itemId);
        if (item != null)
        {
            _items.Remove(item);
            UpdatedAt = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Moves an item up in the list (earlier position).
    /// </summary>
    public void MoveItemUp(Guid itemId)
    {
        var index = _items.FindIndex(i => i.Id == itemId);
        if (index > 0)
        {
            // Swap sort orders so EF detects the change
            var currentOrder = _items[index].SortOrder;
            _items[index].SetSortOrder(_items[index - 1].SortOrder);
            _items[index - 1].SetSortOrder(currentOrder);

            (_items[index], _items[index - 1]) = (_items[index - 1], _items[index]);
            UpdatedAt = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Moves an item down in the list (later position).
    /// </summary>
    public void MoveItemDown(Guid itemId)
    {
        var index = _items.FindIndex(i => i.Id == itemId);
        if (index >= 0 && index < _items.Count - 1)
        {
            // Swap sort orders so EF detects the change
            var currentOrder = _items[index].SortOrder;
            _items[index].SetSortOrder(_items[index + 1].SortOrder);
            _items[index + 1].SetSortOrder(currentOrder);

            (_items[index], _items[index + 1]) = (_items[index + 1], _items[index]);
            UpdatedAt = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Removes all items from the collection.
    /// </summary>
    public void Clear()
    {
        _items.Clear();
        UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Checks if the collection contains a URL (case-insensitive, ignoring surrounding whitespace).
    /// </summary>
    public bool ContainsUrl(string url)
    {
        var trimmed = url?.Trim();
        return _items.Any(i => string.Equals(i.Url, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Adds a URL at the top of the collection. If the URL already exists,
    /// removes the old item and re-adds at position 0 with a fresh SavedAt timestamp.
    /// All existing items are shifted down by incrementing their SortOrder.
    /// </summary>
    public CollectionItem AddOrMoveToTop(string url, string title)
    {
        if (string.IsNullOrWhiteSpace(url))
            throw new ArgumentException("URL cannot be empty", nameof(url));

        if (string.IsNullOrWhiteSpace(title))
            throw new ArgumentException("Title cannot be empty", nameof(title));

        // Remove existing item with same URL if present
        var existing = _items.FirstOrDefault(i => string.Equals(i.Url, url, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            _items.Remove(existing);
        }

        // Shift all existing items down
        foreach (var item in _items)
        {
            item.SetSortOrder(item.SortOrder + 1);
        }

        // Add new item at top (SortOrder 0)
        var newItem = CollectionItem.Create(Id, url.Trim(), title.Trim(), 0);
        _items.Insert(0, newItem);
        UpdatedAt = DateTime.UtcNow;
        return newItem;
    }

    /// <summary>
    /// Removes items older than the specified max age based on SavedAt timestamp.
    /// Returns the count of removed items.
    /// </summary>
    public int RemoveExpiredItems(TimeSpan maxAge)
    {
        var cutoff = DateTime.UtcNow - maxAge;
        var expired = _items.Where(i => i.SavedAt < cutoff).ToList();

        foreach (var item in expired)
        {
            _items.Remove(item);
        }

        if (expired.Count > 0)
        {
            UpdatedAt = DateTime.UtcNow;
        }

        return expired.Count;
    }

    /// <summary>
    /// Adds multiple items at the end of the collection with sequential SortOrder values.
    /// URLs already in the collection, or repeated earlier in the same batch, are skipped
    /// (same case-insensitive, trimmed comparison as <see cref="ContainsUrl"/>).
    /// Returns the number of items actually added.
    /// </summary>
    public int AddItemsAtEnd(IEnumerable<(string Url, string Title)> items)
    {
        var nextSortOrder = _items.Count > 0 ? _items.Max(i => i.SortOrder) + 1 : 0;
        var added = 0;

        foreach (var (url, title) in items)
        {
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            var trimmedUrl = url.Trim();
            if (ContainsUrl(trimmedUrl))
            {
                continue;
            }

            var item = CollectionItem.Create(Id, trimmedUrl, title.Trim(), nextSortOrder);
            _items.Add(item);
            nextSortOrder++;
            added++;
        }

        if (added > 0)
        {
            UpdatedAt = DateTime.UtcNow;
        }

        return added;
    }
}
