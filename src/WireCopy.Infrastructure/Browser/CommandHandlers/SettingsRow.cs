// Licensed under the MIT License. See LICENSE in the repository root.

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>
/// One row of the Setup screen: what it is, what it is set to now, and what Enter does to it.
/// The terminal's lines and the shell's page are both drawn from these (workspace-knw9x.5).
/// </summary>
/// <param name="Id">Which setting.</param>
/// <param name="Section">The group it belongs to, e.g. "Credentials".</param>
/// <param name="Label">Its name.</param>
/// <param name="Value">What it is set to, in words.</param>
/// <param name="Action">What Enter does: "Change", "Set up", "Toggle", "Open", "Next".</param>
internal sealed record SettingsRow(SettingsCommandHandler.SetupRow Id, string Section, string Label, string Value, string Action)
{
    /// <summary>Gets a value indicating whether the setting is in place: a filled dot.</summary>
    public bool Set { get; init; } = true;

    /// <summary>Gets whether the value reads as on; null follows <see cref="Set"/>.</summary>
    public bool? ValueSet { get; init; }

    /// <summary>Gets a dot of its own, for a setting that is in place in a second way (◐).</summary>
    public string? Dot { get; init; }

    /// <summary>Gets the line of explanation under the row.</summary>
    public string? Helper { get; init; }

    /// <summary>Gets a value indicating whether the row needs attention.</summary>
    public bool Warning { get; init; }

    /// <summary>Gets a value indicating whether the value is a path, cut in its middle when long.</summary>
    public bool IsPath { get; init; }

    /// <summary>Gets what Enter on the row last said.</summary>
    public string? Said { get; init; }

    /// <summary>Gets the dot drawn before the value.</summary>
    public string DotGlyph => Dot ?? (Set ? "●" : "○");
}
