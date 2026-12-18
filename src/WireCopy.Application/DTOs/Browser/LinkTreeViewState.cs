// Licensed under the MIT License. See LICENSE in the repository root.

namespace WireCopy.Application.DTOs.Browser;

/// <summary>
/// Serialisable view-model of the link-tree (story list) screen, exported over
/// the shell channel (method <c>linkTreeState</c>) so the desktop shell can
/// render the link list as an HTML pane ("Link Tree.dc.html", workspace-vingi /
/// workspace-h2caq). The items are EXACTLY the grid-row window the TUI render
/// admitted — same <c>LinkTreeGridMapper</c> rows, same scroll offset, same
/// line-budget admission — so the pane can never drift from the terminal grid.
/// <see cref="Columns"/> is the pane's responsive track count, which shell-mode
/// story navigation also uses, so arrow keys always match the visible grid.
/// Field names are camelCase on the wire.
/// </summary>
public sealed record LinkTreeViewState
{
    /// <summary>Echoed back with what the pane measures on itself for this page (workspace-knw9x.1).</summary>
    public PaneGeometryEcho? Geometry { get; init; }

    /// <summary>"normal" | "routine" (S6).</summary>
    public string Mode { get; init; } = "normal";

    /// <summary>"amber" | "cyan" (S6): cyan when the saved base theme is Amber.</summary>
    public string ModeVariant { get; init; } = "amber";

    /// <summary>Header eyebrow; null = pane shows "LINK TREE".</summary>
    public string? Eyebrow { get; init; }

    /// <summary>Replaces the key-hint footer when set.</summary>
    public string? FooterHint { get; init; }

    /// <summary>The footer's name for this screen; null = the pane shows "LinkView".</summary>
    public string? AppLabel { get; init; }

    /// <summary>The footer's keys; null = the pane shows a story list's own.</summary>
    public IReadOnlyList<LauncherHint>? Hints { get; init; }

    /// <summary>The line under the title; null = the pane composes it from the page's host and counts.</summary>
    public string? MetaLine { get; init; }

    /// <summary>A line of guidance above the list (what an empty list says); null for none.</summary>
    public string? Note { get; init; }

    /// <summary>
    /// How many lines a row's headline may take: two in a site's story grid; one in a
    /// one-column list, where a headline has the page's whole width.
    /// </summary>
    public int HeadLines { get; init; } = 2;

    /// <summary>Page title for the CRT-glow header.</summary>
    public required string Title { get; init; }

    /// <summary>Host of the page URL (header meta line); null when unparseable.</summary>
    public string? Domain { get; init; }

    /// <summary>Total links on the page (header meta line).</summary>
    public int LinkCount { get; init; }

    /// <summary>Top-level section count (header meta line; hidden when &lt; 2).</summary>
    public int SectionCount { get; init; }

    /// <summary>True when the current page itself is in the offline cache.</summary>
    public bool Cached { get; init; }

    /// <summary>Responsive grid track count (1..6) — also the arrow-key geometry.</summary>
    public int Columns { get; init; }

    /// <summary>The admitted window: section headers and story cards in grid order.</summary>
    public required IReadOnlyList<LinkTreeItem> Items { get; init; }

    /// <summary>Index into <see cref="Items"/> of the selected node; -1 when none is visible.</summary>
    public int SelectedIndex { get; init; }

    /// <summary>Grid rows scrolled above the window (the ▲ indicator count).</summary>
    public int MoreAbove { get; init; }

    /// <summary>Grid rows below the window (the ▼ indicator count).</summary>
    public int MoreBelow { get; init; }

    /// <summary>Story cards inside the window (the "N of M shown" readout).</summary>
    public int ShownStories { get; init; }

    /// <summary>Story cards in the whole visible tree.</summary>
    public int TotalStories { get; init; }

    /// <summary>Multi-select size (0 = no selection set active).</summary>
    public int SelectedCount { get; init; }

    /// <summary>Pre-load cache meter for the footer; null when no progress to show.</summary>
    public LinkTreeCacheMeter? Cache { get; init; }

    /// <summary>The one line about things sent to audio (workspace-ifd19); null when there is nothing to say.</summary>
    public string? Audio { get; init; }

    /// <summary>True when the browser sidecar is docked (the footer's ⇉ marker).</summary>
    public bool Docked { get; init; }

    /// <summary>
    /// The shortcut the person probably needs right now (e.g. the live page, when a site wants a
    /// login or a robot check); the footer leads with it as a pulsing key cue. Null for none.
    /// </summary>
    public KeyCue? Cue { get; init; }

    /// <summary>True while the page is a loading skeleton: the pane shows a loading block instead of an empty list.</summary>
    public bool Loading { get; init; }

    /// <summary>Current load stage ("Loading via browser...") while <see cref="Loading"/>; null when unknown.</summary>
    public string? LoadingStage { get; init; }

    /// <summary>The ':' / '/' prompt line while one is active over this pane (workspace-up3zx); null otherwise.</summary>
    public PromptLineState? PromptLine { get; init; }

    /// <summary>A choose-one box drawn inside the pane over the stories (e.g. "Which routine?"); null when none.</summary>
    public LinkTreeChooser? Chooser { get; init; }
}

/// <summary>A display-only choose-one box shown inside the link-tree pane; the terminal still owns the keys.</summary>
public sealed record LinkTreeChooser
{
    /// <summary>Box title, one line.</summary>
    public required string Title { get; init; }

    /// <summary>Question under the title.</summary>
    public required string Prompt { get; init; }

    /// <summary>One row per option.</summary>
    public required IReadOnlyList<string> Options { get; init; }

    /// <summary>Index of the highlighted option.</summary>
    public int Selected { get; init; }

    /// <summary>Key hint line at the bottom; null for none.</summary>
    public string? Hint { get; init; }
}

/// <summary>
/// One window entry: a full-width section header (<c>kind = "section"</c>) or a
/// story card (<c>kind = "story"</c>).
/// </summary>
public sealed record LinkTreeItem
{
    /// <summary>"section" or "story".</summary>
    public required string Kind { get; init; }

    /// <summary>Section name or story headline, as the TUI renders it.</summary>
    public required string Title { get; init; }

    /// <summary>Story href (used by gates / never displayed); null for sections.</summary>
    public string? Url { get; init; }

    /// <summary>Story metadata line ("Author · date"); null/empty when unknown.</summary>
    public string? Meta { get; init; }

    /// <summary>Story link type: "content", "navigation", "external", or "footer".</summary>
    public string? LinkType { get; init; }

    /// <summary>True for a saved story that has been opened: it is drawn quieter.</summary>
    public bool Read { get; init; }

    /// <summary>Section child count (the "(n)" suffix).</summary>
    public int Count { get; init; }

    /// <summary>True when a section is collapsed (▶ instead of ▼).</summary>
    public bool Collapsed { get; init; }

    /// <summary>Section multi-select marker: "full" (✓), "partial" (◐), or null.</summary>
    public string? SelectState { get; init; }

    /// <summary>True when a story is in the multi-select set (✓ on the card).</summary>
    public bool Toggled { get; init; }

    /// <summary>Routine inclusion chip on a section header; null otherwise.</summary>
    public string? RoutineChip { get; init; }

    /// <summary>True when the section/story is included in the routine being picked.</summary>
    public bool RoutineIncluded { get; init; }

    /// <summary>Slot badge on a story in pick mode; null otherwise.</summary>
    public string? SlotBadge { get; init; }
}

/// <summary>Footer cache meter: how many eligible links are pre-loaded.</summary>
public sealed record LinkTreeCacheMeter
{
    public int Done { get; init; }

    public int Total { get; init; }
}
