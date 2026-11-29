// <copyright file="PhoneSetupSteps.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using WireCopy.Infrastructure.Phone;

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>
/// The words of the phone set-up (workspace-20vcl.5.3), read on the computer while the two
/// shortcuts are built on the phone. Plain lines with three marks the screen colours:
/// a line starting with "# " is a heading, "! " a line to act on, anything else is prose.
/// Every action is named as the Shortcuts app names it. None of this has been run on an
/// iPhone: it is written from Apple's documentation of those actions.
/// </summary>
internal static class PhoneSetupSteps
{
    /// <summary>The name the Save shortcut gives the folder it keeps sealed pages in.</summary>
    public const string CartFolder = "Wire Copy Cart";

    /// <summary>The steps, one entry per screen line.</summary>
    /// <returns>The lines.</returns>
    public static IReadOnlyList<string> Lines() =>
    [
        "Read this here and build on the phone. Nothing to scan and nothing to paste:",
        "the script the phone runs reaches it through iCloud Drive.",
        string.Empty,
        "# Before you start",
        "! Settings > Apps > Shortcuts > Advanced: turn on Allow Running Scripts",
        "! and Allow Deleting Without Confirmation.",
        string.Empty,
        "# 1 · Save to Wire Copy",
        "In Shortcuts tap +, name it Save to Wire Copy. In its info (i): Show in",
        "Share Sheet on, and under Share Sheet Types keep only Safari web pages.",
        $"! 1  Get File from Folder — File Path: {PhoneCloudFolder.ShortcutPath}",
        "! 2  Run JavaScript on Web Page — Web Page: Shortcut Input. Delete the",
        "!    sample script and put the File from step 1 there, on its own.",
        "! 3  If — JavaScript Result · begins with · {",
        $"! 4    Set Name — the JavaScript Result, to: {PhoneInbox.Prefix} then Current Date",
        "!      (Date Format: Custom, yyyyMMdd-HHmmss)",
        "! 5    Save File — the renamed item. Ask Where to Save off. Tap the folder,",
        $"!      choose On My iPhone, and make a new folder: {CartFolder}",
        "! 6    Show Notification — Sealed for Wire Copy",
        "! 7  Otherwise: Show Alert — JavaScript Result (it says why nothing was saved)",
        string.Empty,
        "# 2 · Wire Copy Checkout",
        "Tap +, name it Wire Copy Checkout, add it to your Home Screen.",
        $"! 1  Get Contents of Folder — Folder: On My iPhone > {CartFolder}",
        "! 2  AirDrop — Contents of Folder",
        "! 3  Show Alert — Sent to your computer? OK deletes these pages from this",
        "!    phone.  (Show Cancel Button on)",
        "! 4  Delete Files — Contents of Folder. Delete Immediately on.",
        string.Empty,
        "# Using it",
        "In Safari: Share > Save to Wire Copy. The page is sealed and kept on the phone.",
        "At a computer: run Wire Copy Checkout, tap the computer in the AirDrop list,",
        "then OK. Wire Copy files the pages in the Reading List.",
        string.Empty,
        "# Why the cart is On My iPhone",
        "A folder in iCloud Drive would send the sealed pages through iCloud. On My",
        "iPhone keeps them on the phone until you hand them over.",
        string.Empty,
        "# If step 1 of Save finds no file",
        "Open Wire Copy on a computer, press g p, and give iCloud Drive a minute.",
    ];
}
