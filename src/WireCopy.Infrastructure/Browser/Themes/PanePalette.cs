// Licensed under the MIT License. See LICENSE in the repository root.

using System.Globalization;
using WireCopy.Domain.Enums.Browser;
using WireCopy.Domain.ValueObjects.Browser;

namespace WireCopy.Infrastructure.Browser.Themes;

/// <summary>
/// The colours of the theme the person picked (Ctrl+P), as the shell's own variables
/// (workspace-knw9x.6): the name of each colour in <c>shell/theme/tokens.css</c> without its
/// <c>--tr-</c>, and its value. The panes, the rail and the terminal's ground are set from
/// this, so a theme is one palette (<see cref="BuiltInThemes"/>) for everything on screen.
/// </summary>
internal static class PanePalette
{
    // The six steps of a 256-colour cube's channels.
    private static readonly int[] CubeSteps = [0, 95, 135, 175, 215, 255];

    // ANSI 0-15, as the shell's terminal is given them (classic xterm).
    private static readonly string[] Basic =
    [
        "#000000", "#cd0000", "#00cd00", "#cdcd00", "#0000ee", "#cd00cd", "#00cdcd", "#e5e5e5",
        "#7f7f7f", "#ff0000", "#00ff00", "#ffff00", "#5c5cff", "#ff00ff", "#00ffff", "#ffffff",
    ];

    /// <summary>The palette for a theme.</summary>
    /// <param name="theme">The theme on screen.</param>
    /// <returns>
    /// Each colour by its name, or null for the theme the stylesheet is written in (Phosphor)
    /// and for the routine themes, which the stylesheet colours itself from the mode.
    /// </returns>
    internal static IReadOnlyDictionary<string, string>? For(ThemeName theme)
    {
        if (theme is ThemeName.Phosphor or ThemeName.RoutineAmber or ThemeName.RoutineCyan)
        {
            return null;
        }

        var p = BuiltInThemes.Get(theme);
        var ground = theme == ThemeName.Light ? "#eeeeee" : "#000000";
        var colours = new Dictionary<string, string>
        {
            ["green"] = Hex(p.PrimaryText),
            ["med"] = Hex(p.SecondaryText),
            ["bright"] = Hex(p.HeaderTitleFg),
            ["muted"] = Hex(p.GetMutedFg()),
            ["dim"] = Hex(p.GetDimFg()),
            ["cyan"] = Hex(p.GetAccentFg()),
            ["white"] = Hex(p.SelectedItemFg),
            ["sel-bg"] = Hex(p.SelectedItemBg),
            ["success"] = Hex(p.GetSuccessFg()),
            ["amber"] = Hex(p.GetWarningFg()),
            ["red"] = Hex(p.ErrorFg),
            ["hi-bg"] = Hex(p.SearchHighlightBg),
            ["hi-fg"] = Hex(p.SearchHighlightFg),
            ["bg"] = ground,
            ["bg-pure"] = ground,
        };

        // The glow is the text's own colour on a dark ground; on a light one there is none.
        colours["glow-rgb"] = Rgb(theme == ThemeName.Light ? ground : colours["green"]);
        return colours;
    }

    /// <summary>A 256-colour code as the hex colour a terminal draws for it.</summary>
    /// <param name="colour">The colour.</param>
    /// <returns>"#rrggbb".</returns>
    internal static string Hex(ThemeColor colour)
    {
        int code = colour.AnsiCode;
        if (code < 16)
        {
            return Basic[code];
        }

        if (code >= 232)
        {
            var grey = 8 + (10 * (code - 232));
            return string.Create(CultureInfo.InvariantCulture, $"#{grey:x2}{grey:x2}{grey:x2}");
        }

        code -= 16;
        return string.Create(
            CultureInfo.InvariantCulture, $"#{CubeSteps[code / 36]:x2}{CubeSteps[(code / 6) % 6]:x2}{CubeSteps[code % 6]:x2}");
    }

    // "#rrggbb" as "r, g, b", for the variables that go inside rgba().
    private static string Rgb(string hex) => string.Create(
        CultureInfo.InvariantCulture,
        $"{Convert.ToInt32(hex[1..3], 16)}, {Convert.ToInt32(hex[3..5], 16)}, {Convert.ToInt32(hex[5..7], 16)}");
}
