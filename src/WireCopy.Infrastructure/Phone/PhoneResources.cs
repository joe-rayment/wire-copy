// <copyright file="PhoneResources.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using System.Net;
using System.Reflection;

namespace WireCopy.Infrastructure.Phone;

/// <summary>
/// The two files that go to the phone (workspace-20vcl), shipped inside the app: the
/// script that seals a page, and the guide page that hands that script over.
/// </summary>
public static class PhoneResources
{
    /// <summary>The script the "Save to Wire Copy" shortcut runs in the page.</summary>
    /// <returns>The script text, exactly as the guide's copy button gives it.</returns>
    public static string SealScript() => Read("WireCopy.Phone.seal.js");

    /// <summary>The guide a phone's browser shows when its camera reads the code.</summary>
    /// <param name="computerName">This computer's name.</param>
    /// <returns>One self-contained HTML page.</returns>
    public static string GuideHtml(string computerName) => Read("WireCopy.Phone.guide.html")
        .Replace("{{NAME}}", WebUtility.HtmlEncode(computerName), StringComparison.Ordinal)
        .Replace("{{SCRIPT}}", WebUtility.HtmlEncode(SealScript()), StringComparison.Ordinal);

    private static string Read(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded resource '{name}' is missing from the build");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
