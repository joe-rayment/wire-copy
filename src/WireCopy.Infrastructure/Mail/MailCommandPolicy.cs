// Licensed under the MIT License. See LICENSE in the repository root.

using WireCopy.Application.DTOs.Browser;
using WireCopy.Infrastructure.Documents;

namespace WireCopy.Infrastructure.Mail;

/// <summary>
/// workspace-ja1oc — what may be done while a kept mail is on screen in the reader. A kept
/// mail has no web address: anything that would hand its address to the page loader, the
/// browser pane, a bookmark or a saved list is refused with one line saying so. It is an
/// allow-list built on the one for dropped documents (reading and leaving), so a command
/// added to the app later is refused here until someone decides it makes sense. Unlike a
/// private document, a kept mail may be sent to audio.
/// </summary>
internal static class MailCommandPolicy
{
    /// <summary>True when the command may run with a kept mail on screen.</summary>
    /// <param name="command">The command.</param>
    /// <returns>Whether it runs.</returns>
    public static bool IsAllowed(CommandType command) =>
        DocumentCommandPolicy.IsAllowed(command)
        || command is CommandType.GeneratePodcast or CommandType.OpenMail or CommandType.OpenPhoneTill;

    /// <summary>The one line shown instead of running a refused command.</summary>
    /// <param name="command">The refused command.</param>
    /// <returns>The line.</returns>
    public static string Refusal(CommandType command) => command switch
    {
        CommandType.Refresh or CommandType.ForceRefresh or CommandType.InteractiveRefresh
            => "This is a kept mail — there is no page to load again; it is shown from what Wire Copy kept",
        CommandType.OpenInBrowser or CommandType.ToggleBrowserDock or CommandType.AdoptLensPage
            => "This is a kept mail — it has no web page to show beside it",
        CommandType.SaveToCollection or CommandType.SaveToSpecific or CommandType.SaveAllToReadingList or CommandType.AddBookmark
            => "This is a kept mail — it stays on the Mail page (g m) and is not saved as a bookmark or in a list",
        CommandType.SwitchView or CommandType.SwitchToHierarchical
            => "This is a kept mail — it has no link list",
        _ => "This is a kept mail — it has no web address, so that does not apply here",
    };

    /// <summary>The <c>:</c> commands that may run with a kept mail on screen: leaving, the app itself, and audio.</summary>
    /// <param name="verb">The command's first word.</param>
    /// <returns>Whether it runs.</returns>
    public static bool IsAllowedCommandLine(string verb) =>
        DocumentCommandPolicy.IsAllowedCommandLine(verb)
        || verb is "mail" or "podcast" or "audio" or "routines" or "schedules" or "schedule" or "theme";
}
