// Licensed under the MIT License. See LICENSE in the repository root.

using System.Globalization;
using WireCopy.Application.DTOs.Browser;
using WireCopy.Domain.Entities.Collections;
using WireCopy.Domain.Enums.Browser;

namespace WireCopy.Infrastructure.Browser.UI.Renderers;

/// <summary>
/// The reading list, and the list of collections, as the story pane draws them
/// (workspace-knw9x.3): one column of the same rows a site's stories are, under the same
/// masthead and footer. The terminal's own drawing (<see cref="CollectionRenderer"/>) is what a
/// plain terminal shows; in the shell this state is what the person sees.
/// </summary>
/// <remarks>
/// Selection and scrolling stay where they were (the navigation service's indexes): this only
/// says which rows are on the page. In a reading list, index -1 is the podcast row, which is
/// always the first row of the page; the saved stories follow, then the two set-up rows.
/// </remarks>
internal static class ReadingListPane
{
    private const string Saved = "saved";
    private const string Collections = "collections";

    /// <summary>
    /// How many rows of the list one page of the pane holds, for scrolling: the page's rows
    /// less the podcast row above them.
    /// </summary>
    /// <param name="collection">The list on screen.</param>
    /// <param name="options">The render options (terminal size).</param>
    /// <returns>The number of list rows, at least one.</returns>
    internal static int VisibleItems(Collection collection, RenderOptions options)
    {
        var lead = collection.Items.Count > 0 ? 1 : 0;
        return Math.Max(1, PageRows(ItemsKey(collection), ReadingListSetupRow.LastIndex(collection) + 1 + lead, options) - lead);
    }

    /// <summary>How many collections one page of the pane holds.</summary>
    /// <param name="count">How many collections there are.</param>
    /// <param name="options">The render options (terminal size).</param>
    /// <returns>The number of rows, at least one.</returns>
    internal static int VisibleCollections(int count, RenderOptions options) => PageRows(Collections, count, options);

    /// <summary>The reading list's page.</summary>
    /// <param name="collection">The list.</param>
    /// <param name="selectedIndex">The selected row: -1 the podcast row, then the stories, then the set-up rows.</param>
    /// <param name="scrollOffset">The first list row wanted on the page.</param>
    /// <param name="options">The render options.</param>
    /// <returns>The state to send to the pane.</returns>
    internal static LinkTreeViewState BuildItems(Collection collection, int selectedIndex, int scrollOffset, RenderOptions options)
    {
        var stories = collection.Items.Count;
        var total = ReadingListSetupRow.LastIndex(collection) + 1;
        var window = VisibleItems(collection, options);
        var start = Math.Max(0, Math.Min(scrollOffset, total - window));
        var end = Math.Min(total, start + window);

        var items = new List<LinkTreeItem>();
        var selected = -1;
        if (stories > 0)
        {
            selected = selectedIndex == -1 ? 0 : -1;
            items.Add(PodcastRow(stories, options));
        }

        for (var i = start; i < end; i++)
        {
            if (i == selectedIndex)
            {
                selected = items.Count;
            }

            items.Add(RowAt(collection, i, options));
        }

        var read = collection.Items.Count(i => i.IsRead);
        var count = stories switch
        {
            0 => "no saved stories",
            1 => "1 saved story",
            _ => $"{stories} saved stories",
        };
        return Page(ItemsKey(collection), options) with
        {
            Eyebrow = ReadingListSetupRow.Shows(collection) ? "Saved" : "Collection",
            Title = collection.Name,
            MetaLine = read > 0 ? $"{count} · {read} read" : count,
            Note = stories == 0 ? CollectionRenderer.NothingSaved : null,
            AppLabel = "Reading List",
            Hints = Hints(
                (Key(CommandType.ActivateLink), "open"),
                (Key(CommandType.GeneratePodcast), "send to audio"),
                ("e", "save from browser"),
                ("J/K", "reorder"),
                (Key(CommandType.DeleteItem), "remove"),
                (Key(CommandType.GoBack), "back"),
                (Key(CommandType.ShowHelp), "help")),
            Items = items,
            SelectedIndex = selected,
            MoreAbove = start,
            MoreBelow = total - end,
            ShownStories = Math.Max(0, Math.Min(end, stories) - Math.Min(start, stories)),
            TotalStories = stories,
        };
    }

    /// <summary>The list of collections.</summary>
    /// <param name="collections">Every collection.</param>
    /// <param name="selectedIndex">The selected one.</param>
    /// <param name="defaultCollectionId">The one <c>s</c> saves to.</param>
    /// <param name="scrollOffset">The first one wanted on the page.</param>
    /// <param name="options">The render options.</param>
    /// <returns>The state to send to the pane.</returns>
    internal static LinkTreeViewState BuildCollections(
        IReadOnlyList<Collection> collections, int selectedIndex, Guid? defaultCollectionId, int scrollOffset, RenderOptions options)
    {
        var window = VisibleCollections(collections.Count, options);
        var start = Math.Max(0, Math.Min(scrollOffset, collections.Count - window));
        var end = Math.Min(collections.Count, start + window);
        var items = new List<LinkTreeItem>();
        for (var i = start; i < end; i++)
        {
            var c = collections[i];
            var saved = c.Items.Count == 1 ? "1 saved story" : $"{c.Items.Count} saved stories";
            items.Add(new LinkTreeItem
            {
                Kind = "story",
                Title = c.Name,
                Meta = c.Id == defaultCollectionId ? $"{saved} · ★ s saves here" : saved,
                LinkType = "content",
            });
        }

        return Page(Collections, options) with
        {
            Eyebrow = "Saved",
            Title = "Collections",
            MetaLine = collections.Count == 1 ? "1 collection" : $"{collections.Count} collections",
            Note = collections.Count == 0 ? "No collections yet. Use :new <name> to create one." : null,
            AppLabel = "Collections",
            Hints = Hints(
                (Key(CommandType.ActivateLink), "open"),
                (Key(CommandType.SaveToCollection), "set default"),
                (Key(CommandType.DeleteItem), "delete"),
                (Key(CommandType.GoBack), "back"),
                (Key(CommandType.ShowHelp), "help")),
            Items = items,
            SelectedIndex = selectedIndex >= start && selectedIndex < end ? selectedIndex - start : -1,
            MoreAbove = start,
            MoreBelow = collections.Count - end,
            ShownStories = end - start,
            TotalStories = collections.Count,
        };
    }

    /// <summary>What both pages share: one column, the mode, and what the footer and masthead carry from the app.</summary>
    private static LinkTreeViewState Page(string key, RenderOptions options) => new()
    {
        Geometry = new PaneGeometryEcho { Key = key, Cols = options.TerminalWidth, Rows = options.TerminalHeight },
        Mode = options.UiMode,
        ModeVariant = options.UiModeVariant,
        Title = string.Empty,
        Columns = 1,
        HeadLines = 1,
        Items = [],
        Docked = options.BrowserDocked,
        Cue = options.KeyCue,
        Audio = options.AudioIndicator,

        // The pane covers the terminal's status bar, so what the app just said shows in the pane's footer.
        FooterHint = string.IsNullOrWhiteSpace(options.StatusMessage) ? null : options.StatusMessage,
    };

    /// <summary>A page with the empty list's note above its rows has less room for them, so it is measured apart.</summary>
    private static string ItemsKey(Collection collection) => collection.Items.Count == 0 ? Saved + "|note" : Saved;

    /// <summary>
    /// How many rows one page holds when the list has <paramref name="total"/> in all: as many as
    /// the pane's grid holds at the row's natural height; a list longer than that pays for both
    /// "more" marks on every page, so scrolling never changes the count.
    /// </summary>
    private static int PageRows(string key, int total, RenderOptions options)
    {
        var m = PaneGeometry.For(PaneGeometry.LinkTree, key, options.TerminalWidth, options.TerminalHeight);
        double grid;
        double marks;
        double min;
        double max;
        if (m is not null)
        {
            (grid, marks, min, max) = (m.GridPx, m.MarkTopPx + m.MarkBottomPx, m.RowMinPx, m.RowMaxPx);
        }
        else
        {
            // Not measured yet: a site's story list has the same frame around its grid.
            var stories = LinkTreeRenderer.ShellPane(options.TerminalWidth, options.TerminalHeight);
            (grid, marks, min, max) = (stories.GridPx + LinkTreeRenderer.ShellPaneMarkPx, stories.MarkTopPx + LinkTreeRenderer.ShellPaneMarkPx, stories.MinPx, stories.MaxPx);
        }

        var rows = PanePxModel.RowsForGridPx(grid, min, min, max);
        return total <= rows ? rows : PanePxModel.RowsForGridPx(grid - marks, min, min, max);
    }

    /// <summary>The podcast row: what Enter on it (or the podcast key anywhere in the list) does, and how that is going.</summary>
    private static LinkTreeItem PodcastRow(int stories, RenderOptions options)
    {
        var state = (PodcastCtaState)options.PodcastButtonState;
        var minutes = Math.Max(1, (int)Math.Round(stories * PodcastCtaRenderer.MinutesPerArticle));
        var size = stories == 1 ? "1 article" : $"{stories} articles";
        string title;
        string meta;
        if (state == PodcastCtaState.Generating)
        {
            var percent = (int)Math.Round(Math.Clamp(options.PodcastProgressFraction, 0, 1) * 100);
            title = $"▶▶ Generating… {percent}%";
            meta = "Keep reading — it is narrated behind the page. Shift+P shows it.";
            if (!string.IsNullOrWhiteSpace(options.PodcastNotPublishedWhy))
            {
                meta = $"⚠ Not published: {options.PodcastNotPublishedWhy.Trim().TrimEnd('.')} · {meta}";
            }
            else if (!string.IsNullOrWhiteSpace(options.PodcastFeedUrl))
            {
                meta = $"Subscribe: {options.PodcastFeedUrl} · {meta}";
            }
        }
        else
        {
            title = "▶▶ Generate podcast";
            var key = state == PodcastCtaState.Selected ? Key(CommandType.ActivateLink) : Key(CommandType.GeneratePodcast);
            var how = state == PodcastCtaState.Unconfigured ? "setup required" : $"press {key}";
            meta = $"{PodcastCtaRenderer.HeroSubtitle} · {size} · ~{minutes} min · {how}";
        }

        return new LinkTreeItem { Kind = "story", Title = title, Meta = meta, LinkType = "navigation" };
    }

    /// <summary>The list row at <paramref name="index"/>: a saved story, or one of the two set-up rows after the last.</summary>
    private static LinkTreeItem RowAt(Collection collection, int index, RenderOptions options)
    {
        if (index == collection.Items.Count)
        {
            var (title, sub, _) = CollectionRenderer.BrowserRowText();
            return new LinkTreeItem { Kind = "story", Title = title, Meta = sub, LinkType = "external" };
        }

        if (index > collection.Items.Count)
        {
            return new LinkTreeItem { Kind = "story", Title = CollectionRenderer.PhoneRowTitle, Meta = CollectionRenderer.PhoneRowSub, LinkType = "external" };
        }

        var item = collection.Items[index];
        var host = Uri.TryCreate(item.Url, UriKind.Absolute, out var uri) ? uri.Host : item.Url;
        var meta = $"{host} · saved {item.SavedAt.ToLocalTime().ToString("MMM d", CultureInfo.InvariantCulture)}";
        return new LinkTreeItem
        {
            Kind = "story",
            Title = item.Title,
            Url = item.Url,
            Meta = options.CachedUrls?.Contains(item.Url) == true ? meta + " · cached" : meta,
            LinkType = "content",
            Read = item.IsRead,
        };
    }

    private static List<LauncherHint> Hints(params (string Key, string Label)[] hints) =>
        hints.Select(h => new LauncherHint { Key = h.Key, Label = h.Label }).ToList();

    private static string Key(CommandType command) => KeyRegistry.KeyFor(command);
}
