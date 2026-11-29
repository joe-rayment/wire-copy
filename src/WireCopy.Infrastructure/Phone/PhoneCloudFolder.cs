// <copyright file="PhoneCloudFolder.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

namespace WireCopy.Infrastructure.Phone;

/// <summary>
/// The one folder a computer and the user's phone both see without anyone pairing them
/// (workspace-20vcl.5): the Shortcuts folder of iCloud Drive. The phone's Save shortcut
/// reads the page script from it; each computer writes its card into that script. Only
/// names and public keys ever go there - never a page.
/// </summary>
public static class PhoneCloudFolder
{
    /// <summary>Environment variable naming a folder to use instead of looking for iCloud Drive.</summary>
    public const string OverrideVariable = "WIRECOPY_PHONE_ICLOUD";

    /// <summary>The folder inside it that holds Wire Copy's file.</summary>
    public const string Subfolder = "Wire Copy";

    /// <summary>The file the Save shortcut reads and runs.</summary>
    public const string ScriptFileName = "save-script.txt";

    /// <summary>What a person types into the shortcut to reach the file (the Shortcuts app's own notation).</summary>
    public const string ShortcutPath = "Wire Copy/save-script.txt";

    /// <summary>The folder the phone's Shortcuts app sees, or null when this computer has none.</summary>
    /// <returns>An existing folder, or null.</returns>
    public static string? Find()
    {
        var pinned = Environment.GetEnvironmentVariable(OverrideVariable);
        if (!string.IsNullOrWhiteSpace(pinned))
        {
            return Directory.Exists(pinned) ? pinned : null;
        }

        if (!OperatingSystem.IsMacOS())
        {
            return null;
        }

        // The Shortcuts app's iCloud Drive container, where "Get File from Folder: Shortcuts"
        // looks. It exists once iCloud Drive is on and Shortcuts has been opened.
        var folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library",
            "Mobile Documents",
            "iCloud~is~workflow~my~workflows",
            "Documents");
        return Directory.Exists(folder) ? folder : null;
    }
}
