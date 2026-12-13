// Licensed under the MIT License. See LICENSE in the repository root.

using WireCopy.Domain.ValueObjects.Browser;
using WireCopy.Infrastructure.Browser.Themes;

namespace WireCopy.Infrastructure.Browser.UI.Components;

/// <summary>
/// The terminal's key cue: how a key hint is drawn while its key is the one the person
/// probably needs (<see cref="Application.DTOs.Browser.KeyCue"/>). A solid block in the
/// warning colour with the key in black, one space either side so a one-character key
/// is still a target the eye can find.
///
/// <para>It also carries SGR 53 (overline), which the app draws nowhere else: the shell's
/// terminal pane (shell/term.html) restyles overlined cells as the PULSING cue, in step
/// with the rail and the link-tree footer. The attribute rides in the cells themselves,
/// so the pulse ends the moment the hint is painted over — nothing to switch off. A
/// terminal that does not know the trick shows the steady block.</para>
/// </summary>
internal static class KeyCueMark
{
    private const string Reset = "\x1b[0m";

    private static ThemeColor Ink => new(ConsoleColor.Black, 16);

    /// <summary>The cue as measured text: the key with its one-space margins.</summary>
    public static string Text(string key) => $" {key} ";

    /// <summary>SGR opening the cue block; the caller writes <see cref="Text"/> and resets.</summary>
    public static string Open(ThemePalette p) => $"\x1b[53;1m{p.GetWarningFg().AnsiBg}{Ink.AnsiFg}";

    /// <summary>The whole cue, painted and reset.</summary>
    public static string Paint(string key, ThemePalette p) => $"{Open(p)}{Text(key)}{Reset}";
}
