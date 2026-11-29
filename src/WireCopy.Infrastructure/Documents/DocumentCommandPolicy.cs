// <copyright file="DocumentCommandPolicy.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using WireCopy.Application.DTOs.Browser;

namespace WireCopy.Infrastructure.Documents;

/// <summary>
/// What may be done while a dropped document is on screen (workspace-80vp3). It is an
/// ALLOWLIST: reading and leaving are allowed; everything else — saving, narrating, the
/// live browser, AI layout, routines, dumps — is refused with one line saying why. A
/// command added to the app later is refused until someone decides it is safe here, so a
/// new feature cannot quietly start storing or sending a private document.
/// </summary>
public static class DocumentCommandPolicy
{
    private static readonly HashSet<CommandType> Allowed =
    [

        // Reading.
        CommandType.MoveUp, CommandType.MoveDown, CommandType.MoveLeft, CommandType.MoveRight,
        CommandType.PageDown, CommandType.PageUp, CommandType.ParagraphDown, CommandType.ParagraphUp,
        CommandType.GoToTop, CommandType.GoToBottom,
        CommandType.Search, CommandType.SearchNext, CommandType.SearchPrevious,
        CommandType.ToggleSpeedRead, CommandType.SpeedReadFaster, CommandType.SpeedReadSlower,
        CommandType.ToggleSelection, // Space: speed-read in the reader

        // Reading aloud (workspace-76pwr) is reading: the text goes to the computer's own
        // speech program on its standard input - not on its command line, where another
        // program could see it - and nothing is written or sent.
        CommandType.ToggleReadAloud,
        CommandType.IncreaseWidth, CommandType.DecreaseWidth, CommandType.ResetWidth, CommandType.CycleTheme,
        CommandType.SwitchToReadable,

        // Leaving (the document stays on the shelf, in memory).
        CommandType.GoBack, CommandType.GoForward, CommandType.Navigate, CommandType.GoToUrl,
        CommandType.OpenLauncher, CommandType.OpenCollections, CommandType.OpenDocuments, CommandType.Quit,

        // The app itself.
        CommandType.NoOp, CommandType.ShowHelp, CommandType.OpenCommandLine, CommandType.TerminalResized,
        CommandType.AnimationTick, CommandType.Undo, CommandType.TogglePreloadDetail,
        CommandType.RestorePodcastModal, CommandType.CancelRun,
    ];

    /// <summary>True when the command may run with a document on screen.</summary>
    public static bool IsAllowed(CommandType command) => Allowed.Contains(command);

    /// <summary>True for the commands that mean "load this page again": a document re-reads its file.</summary>
    public static bool IsRefresh(CommandType command) =>
        command is CommandType.Refresh or CommandType.ForceRefresh or CommandType.InteractiveRefresh;

    /// <summary>The one line shown instead of running a refused command.</summary>
    public static string Refusal(CommandType command) => command switch
    {
        CommandType.SaveToCollection or CommandType.SaveToSpecific or CommandType.SaveAllToReadingList or CommandType.AddBookmark
            => "Not saved — documents stay in memory only and are gone when you quit",
        CommandType.GeneratePodcast
            => "No podcast — a document stays in memory only and never leaves this computer",
        CommandType.OpenInBrowser or CommandType.ToggleBrowserDock or CommandType.AdoptLensPage
            => "No live page — a document exists only here, in memory",
        CommandType.SwitchView or CommandType.SwitchToHierarchical
            => "A document has no link list",
        _ => "Not for documents — they stay in memory only and never leave this computer",
    };

    /// <summary>
    /// The <c>:</c> commands that may run with a document on screen: the ones that leave it
    /// or concern the app, never the ones that store, send or re-analyse the current page.
    /// </summary>
    public static bool IsAllowedCommandLine(string verb) => verb is
        "q" or "quit" or "back" or "b" or "forward" or "f" or "help" or "h" or "logs" or "log"
        or "open" or "go" or "o" or "home" or "collections" or "readlater" or "settings" or "config" or "set";
}
