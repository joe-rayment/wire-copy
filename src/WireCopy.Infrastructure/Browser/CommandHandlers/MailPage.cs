// Licensed under the MIT License. See LICENSE in the repository root.

using System.Globalization;
using WireCopy.Application.DTOs.Browser;
using WireCopy.Infrastructure.Browser.UI.Renderers;
using WireCopy.Infrastructure.Mail;

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>
/// workspace-ja1oc — the Mail page (g m) in the tile design: one line saying which mailbox
/// Wire Copy reads and how that is going, then one tile per message it took, newest first.
/// Everything said about mail anywhere in the app is worded here.
/// </summary>
internal static class MailPage
{
    private const string App = "Mail";

    /// <summary>How often the mailbox is looked at when nothing says otherwise.</summary>
    private static readonly TimeSpan UsualEvery = TimeSpan.FromMinutes(5);

    /// <summary>Builds the page.</summary>
    /// <param name="items">The kept mail, newest first.</param>
    /// <param name="status">What reading mail last came to.</param>
    /// <param name="note">A line about what the user just did; null shows none.</param>
    /// <param name="now">The time, for "3 min ago".</param>
    /// <param name="options">The render options: the window's size decides how many rows a page holds.</param>
    /// <param name="every">How often the mailbox is looked at; null for the usual five minutes.</param>
    /// <returns>The screen.</returns>
    public static TileScreen For(IReadOnlyList<MailItem> items, MailStatus status, string? note, DateTimeOffset now, RenderOptions options, TimeSpan? every = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var count = items.Count == 1 ? "1 kept" : $"{items.Count} kept";
        var cells = items.Count > 0
            ? items.Select(i => new TileCell { Tile = TileFor(i, now) }).ToList()
            : EmptyCells(status, every ?? UsualEvery);
        var third = cells.Exists(c => c.Tile is { Detail: not null } or { Alert: not null });
        var rows = LauncherRenderer.PaneRows(
            options,
            new PaneShape("mail", Bar: false, Hint: note is not null, Lines: third ? 3 : 2),
            cells.Count,
            columns: 1);

        // Every page has the same number of rows, blank ones included: the rows share the page's
        // height, so two mails alone would otherwise be drawn far apart.
        while (items.Count > 0 && cells.Count % rows != 0)
        {
            cells.Add(new TileCell());
        }

        return new TileScreen
        {
            Screen = "mail",
            Eyebrow = App,
            Title = App,
            Tagline = StatusLine(status, now),
            CountLabel = items.Count > 0 ? count : string.Empty,
            FooterCount = items.Count > 0 ? count : string.Empty,
            Badge = status.Problem is null ? null : "Mail is not being read",
            BarPlaceholder = null,
            HintRow = note,
            Numbered = items.Count > 0,
            Cells = cells,
            Columns = 1,

            // The list takes as many rows as the window fits, so the last row and the footer are
            // never pushed off the page; the how-to tiles of the empty page never page.
            RowsPerPage = items.Count > 0 ? Math.Max(1, rows) : cells.Count,
            Selected = 0,
            AppLabel = App,
            RoutineTiles = false,
            Hints = Hints(status, items.Count > 0),
        };
    }

    /// <summary>The line under the title: which mailbox is read, and how the last look went.</summary>
    /// <param name="status">What reading mail last came to.</param>
    /// <param name="now">The time.</param>
    /// <returns>One sentence.</returns>
    public static string StatusLine(MailStatus status, DateTimeOffset now)
    {
        if (!status.SetUp)
        {
            return "Forward newsletters to a mail address and hear them in your podcast app · press s to start";
        }

        if (status.Problem is { Length: > 0 } problem)
        {
            return problem;
        }

        if (status.LastChecked is not { } at)
        {
            return $"Signing in to {status.Watching}…";
        }

        var looked = status.Checking ? "looking now" : $"looked {Ago(now - at)}";
        return $"Reading {status.Watching} · {looked}";
    }

    /// <summary>What the home footer says beside g m; null when mail is not set up and nothing is kept.</summary>
    /// <param name="status">What reading mail last came to.</param>
    /// <param name="items">The kept mail.</param>
    /// <returns>A few words.</returns>
    public static string? HomeHint(MailStatus status, IReadOnlyList<MailItem> items)
    {
        if (status.Problem is not null)
        {
            return "mail is not being read";
        }

        var fresh = items.Count(i => !i.Seen && i.Audio != MailAudioState.NotTaken);
        if (fresh > 0)
        {
            return fresh == 1 ? "1 new mail" : $"{fresh} new mail";
        }

        // Shown before anything is set up too: it is how the Mail page, which explains itself, is found.
        return "mail";
    }

    /// <summary>The keys of the page, for its ? screen.</summary>
    /// <param name="every">How often the mailbox is looked at.</param>
    /// <returns>Key and what it does.</returns>
    public static (string Key, string Action)[] HelpKeys(TimeSpan every) =>
    [
        ("ENTER", "Read the lit mail"),
        ("P", "Send it to audio (no second episode)"),
        (AudioText.PageKey.ToUpperInvariant(), "Audio page, with the feed's address"),
        ("X", "Remove it; your mailbox keeps it"),
        ("S", "Set up or change the mailbox"),
        ("C", $"Look now (also every {Span(every)})"),
        ("1-9 ↑ ↓", "Jump to a mail, or move"),
        ("ESC", "Back"),
    ];

    /// <summary>
    /// One mail: its title, then one line of facts. Where it stands comes right after who wrote
    /// it, so a narrow window cuts the time and the length off the end, never the state.
    /// </summary>
    private static Tile TileFor(MailItem item, DateTimeOffset now)
    {
        var left = item.Audio == MailAudioState.NotTaken;
        var facts = new List<string> { item.Sender, StateWords(item), When(item.ReceivedAt, now) };
        if (!left)
        {
            facts.Add(item.Words.ToString("N0", CultureInfo.InvariantCulture) + (item.Words == 1 ? " word" : " words"));
        }

        return new Tile
        {
            Id = item.Id,
            Title = item.Title,
            Hint = string.Join(" · ", facts.Where(f => f.Length > 0)),
            Alert = Trouble(item),
            Disabled = left,
        };
    }

    /// <summary>Where a mail stands on its way to the podcast feed, in a few words for its line of facts.</summary>
    private static string StateWords(MailItem item) => item.Audio switch
    {
        MailAudioState.NotTaken => "left alone: " + (item.AudioDetail ?? "not taken"),
        MailAudioState.Waiting => item.AudioDetail is { Length: > 0 } what ? $"waiting for {what}" : "waiting to be narrated",
        MailAudioState.Narrating => $"being narrated, {item.Percent}%",
        MailAudioState.InFeed => "in your podcast feed",
        MailAudioState.Saved => "narrated, not published",
        MailAudioState.Failed => "no episode",
        MailAudioState.TooShort => "too short to read aloud",
        _ => item.AudioDetail == "stopped" ? "narration stopped" : "not sent to audio",
    };

    /// <summary>The line under a mail's facts when its episode did not reach the feed: why, and what to press.</summary>
    private static string? Trouble(MailItem item) => item.Audio switch
    {
        MailAudioState.Saved => $"Saved on this computer, not published: {item.AudioDetail ?? "audio-engine did not say why"} · {AudioText.PageKey} shows the way",
        MailAudioState.Failed => $"{AudioText.Short(item.AudioDetail ?? "audio-engine gave no reason", 150)} · p tries again",
        _ => null,
    };

    /// <summary>
    /// The page before any mail is kept: what to do next. Before set-up, the three steps of the
    /// whole flow; while sign-in fails, what to press; once mail is being read, where to send
    /// the first newsletter and when it will show.
    /// </summary>
    private static List<TileCell> EmptyCells(MailStatus status, TimeSpan every)
    {
        if (!status.SetUp)
        {
            // Two lines each, so the three always fit the window; what to do comes first in each line.
            return
            [
                new() { Tile = new Tile { Id = "how:setup", Title = "1 · PRESS S: THE MAILBOX YOU FORWARD TO", Hint = "its address and password · a spare address, or a Gmail label, keeps your everyday mail out", Disabled = true } },
                new() { Tile = new Tile { Id = "how:forward", Title = "2 · FORWARD A NEWSLETTER TO IT", Hint = $"Wire Copy looks every {Span(every)} while it is open, and at once when you press c", Disabled = true } },
                new() { Tile = new Tile { Id = "how:listen", Title = "3 · LISTEN IN YOUR PODCAST APP", Hint = $"each mail becomes an episode by itself · the first time, {AudioText.PageKey} then Copy feed URL to subscribe", Disabled = true } },
            ];
        }

        var (address, folder) = Mailbox(status.Watching);
        var cells = new List<TileCell>();
        if (status.Problem is not null)
        {
            cells.Add(new() { Tile = new Tile { Id = "fix", Title = "WHAT TO DO", Hint = "press s to correct the account, then c to try again", Detail = "the line above says what went wrong", Disabled = true } });
        }
        else
        {
            var where = string.Equals(folder, MailAccount.DefaultFolder, StringComparison.OrdinalIgnoreCase) || folder.Length == 0
                ? $"forward a newsletter to {address}"
                : $"forward a newsletter to {address}; it is read from {folder}";
            cells.Add(new() { Tile = new Tile { Id = "none", Title = "WAITING FOR YOUR FIRST MAIL", Hint = where, Detail = $"it shows here within {Span(every)} (c looks now), then goes to your podcast feed by itself", Disabled = true } });
        }

        if (status.LeftAlone > 0)
        {
            var were = status.LeftAlone == 1 ? "1 message was" : $"{status.LeftAlone} messages were";
            var there = folder.Length == 0 ? "the folder" : folder;
            cells.Add(new() { Tile = new Tile { Id = "left", Title = "LEFT ALONE", Hint = $"{were} already in {there} when you set this up; only mail that arrives after that is taken", Disabled = true } });
        }

        return cells;
    }

    /// <summary>The address and the folder out of "address · folder".</summary>
    private static (string Address, string Folder) Mailbox(string? watching)
    {
        var parts = (watching ?? string.Empty).Split(" · ", 2);
        return (parts[0].Trim().Length == 0 ? "the address you typed" : parts[0].Trim(), parts.Length > 1 ? parts[1].Trim() : string.Empty);
    }

    /// <summary>"5 minutes", "1 minute", "6 seconds".</summary>
    private static string Span(TimeSpan every)
    {
        if (every >= TimeSpan.FromMinutes(1))
        {
            var minutes = (int)Math.Round(every.TotalMinutes);
            return minutes == 1 ? "1 minute" : $"{minutes} minutes";
        }

        var seconds = Math.Max(1, (int)Math.Round(every.TotalSeconds));
        return seconds == 1 ? "1 second" : $"{seconds} seconds";
    }

    private static List<LauncherHint> Hints(MailStatus status, bool any)
    {
        var hints = new List<LauncherHint>();
        if (any)
        {
            hints.Add(new LauncherHint { Key = "Enter", Label = "read" });
            hints.Add(new LauncherHint { Key = "p", Label = "send to audio" });
            hints.Add(new LauncherHint { Key = "x", Label = "remove" });
        }

        hints.Add(new LauncherHint { Key = "s", Label = status.SetUp ? "account" : "set up" });
        if (status.SetUp)
        {
            hints.Add(new LauncherHint { Key = "c", Label = "look now" });
        }

        hints.Add(new LauncherHint { Key = "Esc", Label = "back" });
        hints.Add(new LauncherHint { Key = "?", Label = "all keys" });
        return hints;
    }

    private static string Ago(TimeSpan span)
    {
        if (span < TimeSpan.FromSeconds(50))
        {
            return "just now";
        }

        if (span < TimeSpan.FromMinutes(90))
        {
            var minutes = Math.Max(1, (int)Math.Round(span.TotalMinutes));
            return $"{minutes} min ago";
        }

        var hours = (int)Math.Round(span.TotalHours);
        return hours == 1 ? "1 hour ago" : $"{hours} hours ago";
    }

    private static string When(DateTimeOffset at, DateTimeOffset now)
    {
        var local = at.ToOffset(now.Offset);
        if (local.Date == now.Date)
        {
            return local.ToString("HH:mm", CultureInfo.InvariantCulture);
        }

        return local.Date == now.Date.AddDays(-1)
            ? "yesterday " + local.ToString("HH:mm", CultureInfo.InvariantCulture)
            : local.ToString("ddd d MMM", CultureInfo.InvariantCulture);
    }
}
