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

    /// <summary>Builds the page.</summary>
    /// <param name="items">The kept mail, newest first.</param>
    /// <param name="status">What reading mail last came to.</param>
    /// <param name="note">A line about what the user just did; null shows none.</param>
    /// <param name="now">The time, for "3 min ago".</param>
    /// <param name="options">The render options: the window's size decides how many rows a page holds.</param>
    /// <returns>The screen.</returns>
    public static TileScreen For(IReadOnlyList<MailItem> items, MailStatus status, string? note, DateTimeOffset now, RenderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var count = items.Count == 1 ? "1 kept" : $"{items.Count} kept";
        var cells = items.Count > 0
            ? items.Select(i => new TileCell { Tile = TileFor(i, now) }).ToList()
            : EmptyCells(status);
        var rows = LauncherRenderer.PaneListRowsPerPage(
            note is null ? options : options with { ShowSetupHint = true },
            items.Count,
            threeLines: cells.Exists(c => c.Tile is { Detail: not null } or { Alert: not null }));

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
            Title = status.SetUp || items.Count > 0 ? App : "Mail in",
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
            return "No mail account yet — press s and Wire Copy will read one by itself while it is open";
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

        return status.SetUp || items.Count > 0 ? "mail" : null;
    }

    /// <summary>The keys of the page, for its ? screen.</summary>
    /// <returns>Key and what it does.</returns>
    public static (string Key, string Action)[] HelpKeys() =>
    [
        ("ENTER", "Read the lit mail"),
        ("P", "Send the lit mail to audio again"),
        ("X", "Remove the lit mail from Wire Copy (it stays in your mailbox)"),
        (AudioText.PageKey.ToUpperInvariant(), "The audio page: narrating, in line, ready"),
        ("S", "Set up or change the mail account Wire Copy reads"),
        ("C", "Look at the mailbox now"),
        ("1-9", "Jump to a mail"),
        ("↑ ↓", "Move"),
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

    private static List<TileCell> EmptyCells(MailStatus status)
    {
        if (!status.SetUp)
        {
            return
            [
                new() { Tile = new Tile { Id = "how:setup", Title = "1 · AN ADDRESS", Hint = "press s and type a mail account for Wire Copy to read", Disabled = true } },
                new() { Tile = new Tile { Id = "how:forward", Title = "2 · FORWARD", Hint = "send or forward a newsletter to that address", Disabled = true } },
                new() { Tile = new Tile { Id = "how:listen", Title = "3 · LISTEN", Hint = "it is kept here and becomes an episode in your podcast feed", Disabled = true } },
            ];
        }

        var cells = new List<TileCell>
        {
            new() { Tile = new Tile { Id = "none", Title = "NOTHING YET", Hint = "mail that arrives from now on is kept here", Disabled = true } },
        };
        if (status.LeftAlone > 0)
        {
            var were = status.LeftAlone == 1 ? "1 message was" : $"{status.LeftAlone} messages were";
            cells.Add(new() { Tile = new Tile { Id = "left", Title = "LEFT ALONE", Hint = $"{were} already in the folder; none was taken", Disabled = true } });
        }

        return cells;
    }

    private static List<LauncherHint> Hints(MailStatus status, bool any)
    {
        var hints = new List<LauncherHint>();
        if (any)
        {
            hints.Add(new LauncherHint { Key = "Enter", Label = "read" });
            hints.Add(new LauncherHint { Key = "p", Label = "audio" });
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
