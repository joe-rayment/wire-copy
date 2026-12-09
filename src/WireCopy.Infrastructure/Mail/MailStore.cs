// Licensed under the MIT License. See LICENSE in the repository root.

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace WireCopy.Infrastructure.Mail;

/// <summary>
/// workspace-ja1oc — the mail Wire Copy has kept, on disk beside the other settings:
/// <c>mail/index.json</c> lists the items and remembers how far the mailbox has been read,
/// and each item's words are in <c>mail/&lt;id&gt;.txt</c>. Only text is kept: no HTML, no
/// attachments, no password.
/// </summary>
internal sealed class MailStore
{
    /// <summary>How many items are kept; the oldest go first.</summary>
    public const int Kept = 200;

    /// <summary>How many Message-IDs are remembered, so a removed or aged-out item is not taken again.</summary>
    private const int TakenKept = 2000;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _directory;
    private readonly ILogger<MailStore> _logger;
    private readonly object _lock = new();
    private State? _state;

    public MailStore(ILogger<MailStore> logger)
        : this(logger, DefaultDirectory())
    {
    }

    internal MailStore(ILogger<MailStore> logger, string directory)
    {
        _logger = logger;
        _directory = directory;
    }

    /// <summary>Raised, on whatever thread made the change, when an item is added, changed or removed.</summary>
    public event EventHandler? Changed;

    /// <summary>Where kept mail lives.</summary>
    /// <returns>The folder's path.</returns>
    public static string DefaultDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WireCopy", "mail");

    /// <summary>Everything kept, newest first.</summary>
    /// <returns>A copy of the list.</returns>
    public IReadOnlyList<MailItem> Items()
    {
        lock (_lock)
        {
            return Load().Items.OrderByDescending(i => i.ReceivedAt).ThenByDescending(i => i.Uid).ToList();
        }
    }

    /// <summary>One item by id.</summary>
    /// <param name="id">The item id.</param>
    /// <returns>The item, or null.</returns>
    public MailItem? Find(string? id)
    {
        if (!MailItem.IsId(id))
        {
            return null;
        }

        lock (_lock)
        {
            return Load().Items.Find(i => i.Id == id);
        }
    }

    /// <summary>How far the watched folder has been read; null before the first sign-in.</summary>
    /// <returns>The mark.</returns>
    public MailboxMark? GetMark()
    {
        lock (_lock)
        {
            return Load().Mark;
        }
    }

    /// <summary>Remembers how far the watched folder has been read.</summary>
    /// <param name="mark">The new mark.</param>
    public void SetMark(MailboxMark mark)
    {
        lock (_lock)
        {
            Load().Mark = mark;
            Save();
        }
    }

    /// <summary>Whether a message with this Message-ID was taken before.</summary>
    /// <param name="messageId">The Message-ID.</param>
    /// <returns>True when it was.</returns>
    public bool HasTaken(string messageId)
    {
        lock (_lock)
        {
            return Load().Taken.Contains(messageId, StringComparer.Ordinal);
        }
    }

    /// <summary>Keeps a new item and its words.</summary>
    /// <param name="item">The item.</param>
    /// <param name="text">Its words; empty for a message that was left alone.</param>
    public void Add(MailItem item, string text)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!MailItem.IsId(item.Id))
        {
            throw new ArgumentException("Not a mail item id.", nameof(item));
        }

        lock (_lock)
        {
            var state = Load();
            Directory.CreateDirectory(_directory);
            if (!string.IsNullOrEmpty(text))
            {
                WriteWhole(TextPath(item.Id), text);
            }

            state.Items.Add(item);
            if (item.MessageId.Length > 0)
            {
                state.Taken.Add(item.MessageId);
                if (state.Taken.Count > TakenKept)
                {
                    state.Taken.RemoveRange(0, state.Taken.Count - TakenKept);
                }
            }

            foreach (var old in state.Items.OrderByDescending(i => i.ReceivedAt).Skip(Kept).ToList())
            {
                state.Items.Remove(old);
                DeleteText(old.Id);
            }

            Save();
        }

        Raise();
    }

    /// <summary>Changes one item.</summary>
    /// <param name="id">The item id.</param>
    /// <param name="change">Returns the item as it should now be.</param>
    /// <returns>The changed item; null when there is no such item.</returns>
    public MailItem? Update(string id, Func<MailItem, MailItem> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        MailItem? after;
        lock (_lock)
        {
            var state = Load();
            var at = state.Items.FindIndex(i => i.Id == id);
            if (at < 0)
            {
                return null;
            }

            var before = state.Items[at];
            after = change(before) with { Id = before.Id };
            if (after == before)
            {
                return after;
            }

            state.Items[at] = after;
            Save();
        }

        Raise();
        return after;
    }

    /// <summary>The Mail page has been looked at: nothing on it is new any more.</summary>
    /// <returns>True when something was new.</returns>
    public bool MarkAllSeen()
    {
        lock (_lock)
        {
            var state = Load();
            if (state.Items.TrueForAll(i => i.Seen))
            {
                return false;
            }

            state.Items = state.Items.Select(i => i with { Seen = true }).ToList();
            Save();
        }

        Raise();
        return true;
    }

    /// <summary>Removes an item and its words. The message in the mailbox is not touched.</summary>
    /// <param name="id">The item id.</param>
    /// <returns>True when there was such an item.</returns>
    public bool Remove(string id)
    {
        lock (_lock)
        {
            var state = Load();
            if (state.Items.RemoveAll(i => i.Id == id) == 0)
            {
                return false;
            }

            DeleteText(id);
            Save();
        }

        Raise();
        return true;
    }

    /// <summary>An item's words.</summary>
    /// <param name="id">The item id.</param>
    /// <returns>The text, paragraphs separated by a blank line; null when there is none.</returns>
    public string? TextOf(string? id)
    {
        if (!MailItem.IsId(id))
        {
            return null;
        }

        try
        {
            var path = TextPath(id!);
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Could not read the words of kept mail {Id} ({Kind})", id, ex.GetType().Name);
            return null;
        }
    }

    private static void WriteWhole(string path, string content)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, content);
        File.Move(temp, path, overwrite: true);
    }

    private string TextPath(string id) => Path.Combine(_directory, id + ".txt");

    private string IndexPath() => Path.Combine(_directory, "index.json");

    private void DeleteText(string id)
    {
        try
        {
            File.Delete(TextPath(id));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Could not delete the words of kept mail {Id} ({Kind})", id, ex.GetType().Name);
        }
    }

    private State Load()
    {
        if (_state is not null)
        {
            return _state;
        }

        var path = IndexPath();
        try
        {
            if (File.Exists(path))
            {
                _state = JsonSerializer.Deserialize<State>(File.ReadAllText(path), Json);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // The list is unreadable: start an empty one rather than stop reading mail, and keep
            // the broken file beside it so nothing is lost without a trace.
            _logger.LogError("The kept-mail list could not be read ({Kind}); starting an empty one. The old file is kept as index.json.broken", ex.GetType().Name);
            try
            {
                File.Move(path, path + ".broken", overwrite: true);
            }
            catch (Exception moveEx) when (moveEx is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Could not set the unreadable kept-mail list aside ({Kind})", moveEx.GetType().Name);
            }
        }

        _state ??= new State();
        _state.Items ??= [];
        _state.Taken ??= [];
        return _state;
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(_directory);
            WriteWhole(IndexPath(), JsonSerializer.Serialize(_state, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError("The kept-mail list could not be saved ({Kind}): what arrived this session may be taken again after a restart", ex.GetType().Name);
        }
    }

    private void Raise()
    {
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "A kept-mail listener threw");
        }
    }

    private sealed class State
    {
        public int Version { get; set; } = 1;

        public MailboxMark? Mark { get; set; }

        public List<MailItem> Items { get; set; } = [];

        public List<string> Taken { get; set; } = [];
    }
}
