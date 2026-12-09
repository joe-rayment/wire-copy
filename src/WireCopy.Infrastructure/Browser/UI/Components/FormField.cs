// Licensed under the MIT License. See LICENSE in the repository root.

using WireCopy.Application.Interfaces.Browser;
using WireCopy.Infrastructure.Browser.Themes;

namespace WireCopy.Infrastructure.Browser.UI.Components;

/// <summary>
/// Reusable inline form field component that renders a labeled text input
/// with a rounded border, placeholder, validation, and error display.
///
/// Visual layout (5 lines, or 6 with optional Subtitle):
///   Label
///   [Subtitle - optional one-line "where to find this" pointer]
///   top border
///   inner input row
///   bottom border
///   help / error
///
/// workspace-cgnt: <c>inputCol</c> bumped from 2 to 4 so the cursor lands
/// inside the borders rather than overwriting the left side, and the
/// underlying clear is narrowed to the box's inner width via the
/// <c>clearWidth</c> arg on <see cref="IInputHandler.PromptForInputAsync"/>.
/// </summary>
internal static class FormField
{
    /// <summary>
    /// Default number of terminal rows the component occupies (no subtitle).
    /// Use <see cref="HeightFor"/> when the field carries a Subtitle.
    /// </summary>
    public const int Height = 5;

    private const string Reset = "\x1b[0m";
    private const string Dim = "\x1b[2m";
    private const int MaxTextLines = 6;
    private const int MinReservedTextLines = 3;

    /// <summary>
    /// Returns the number of terminal rows the component will occupy for the
    /// given field config — 6 when a Subtitle is present, else <see cref="Height"/>.
    /// </summary>
    public static int HeightFor(FormFieldConfig field)
    {
        ArgumentNullException.ThrowIfNull(field);
        return string.IsNullOrEmpty(field.Subtitle) ? Height : Height + 1;
    }

    /// <summary>
    /// Renders the form field and captures user input. Returns the entered value
    /// or null if the user pressed Escape to cancel.
    /// </summary>
    public static async Task<string?> PromptAsync(
        IInputHandler input,
        FormFieldConfig field,
        ThemePalette palette,
        int startRow,
        int fieldWidth,
        CancellationToken ct)
    {
        var innerWidth = fieldWidth - 4; // 2 border chars + 2 padding spaces
        if (innerWidth < 10)
        {
            innerWidth = 10;
        }

        // workspace-khpe.8: many callers size fieldWidth off a Math.Max(40, …)
        // floor, which overflows the right edge on a narrower terminal. Clamp the
        // box to what the viewport can actually hold (2 indent + 2 border + 2
        // padding) so no row is ever written past the edge.
        var maxInner = Math.Max(1, OverlayViewport.Width - 6);
        if (innerWidth > maxInner)
        {
            innerWidth = maxInner;
        }

        var boxWidth = innerWidth + 4;
        string? errorMessage = null;
        var hasSubtitle = !string.IsNullOrEmpty(field.Subtitle);
        var topBorderOffset = hasSubtitle ? 2 : 1; // label[+subtitle], then top border

        // workspace-o6sel: help/error text wraps to the screen (not the box).
        // Text starts 2 columns in and keeps 2 columns spare on the right.
        var textWidth = Math.Max(10, OverlayViewport.Width - 2 - 2);
        var helpLineCount = WrapText(field.HelpText, textWidth, MaxTextLines).Count;
        var reservedLines = Math.Max(helpLineCount, MinReservedTextLines);

        // Move the prompt up when its rows plus one blank row below would run
        // past the bottom of the screen.
        var needed = HeightFor(field) - 1 + reservedLines + 1;
        try
        {
            var screenHeight = Console.WindowHeight;
            if (screenHeight > 0 && startRow + needed > screenHeight)
            {
                startRow = Math.Max(1, screenHeight - needed);
            }
        }
        catch (IOException)
        {
            // No console to measure (redirected): keep the caller's row.
        }

        var bandBlanked = false;

        // Text the input box starts with: the field's initial value, then whatever was typed before a rejected Enter.
        var seed = field.InitialValue;

        while (!ct.IsCancellationRequested)
        {
            // Render the field chrome (label, optional subtitle, borders, help/error)
            if (!bandBlanked)
            {
                BlankBand(startRow - 1, startRow + HeightFor(field) - 1 + reservedLines);
                bandBlanked = true;
            }

            RenderFieldChrome(palette, field, startRow, boxWidth, innerWidth, errorMessage, textWidth, reservedLines);

            // Position cursor INSIDE the box for input. workspace-cgnt:
            // col 2 = left border, col 3 = padding space, col 4 = first
            // input cell. Bumping inputCol to 4 keeps the left border intact
            // when the input handler clears the row.
            var inputRow = startRow + topBorderOffset + 1; // label[+sub], top border, then input
            var inputCol = OverlayViewport.Left + 4; // workspace-s621: dock-aware origin

            // Wrap the field's optional OnExtraKey so that after the caller
            // handles the keystroke (typically by drawing an overlay) we can
            // restore the FormField chrome — TerminalInputHandler only
            // re-renders the input row itself.
            Func<char, bool>? interceptKey = field.OnExtraKey is null
                ? null
                : c =>
                {
                    var handled = field.OnExtraKey(c);
                    if (handled)
                    {
                        RenderFieldChrome(palette, field, startRow, boxWidth, innerWidth, errorMessage, textWidth, reservedLines);
                    }

                    return handled;
                };

            // workspace-cgnt: When the production TerminalInputHandler is
            // wired up, call its specialised PromptForFieldInputAsync so the
            // input clear stops short of the right border. For substitutes
            // (and any future IInputHandler implementations), fall back to
            // the standard 7-arg PromptForInputAsync — without this fallback
            // we'd break NSubstitute mocks of the interface (see workspace-qi5p
            // tests for CollectionCommandHandler).
            string? value;
            if (input is TerminalInputHandler concrete)
            {
                value = await concrete.PromptForFieldInputAsync(
                    prompt: string.Empty,
                    cancellationToken: ct,
                    isSecret: field.IsSecret,
                    row: inputRow,
                    col: inputCol,
                    initialInput: seed,
                    interceptKey: interceptKey,
                    clearWidth: innerWidth,
                    emptyIsAnswer: field.AllowEmpty).ConfigureAwait(false);
            }
            else
            {
                value = await input.PromptForInputAsync(
                    string.Empty,
                    ct,
                    isSecret: field.IsSecret,
                    row: inputRow,
                    col: inputCol,
                    initialInput: seed,
                    interceptKey: interceptKey).ConfigureAwait(false);
            }

            if (value == null)
            {
                // User pressed Escape — cancel
                ClearFieldArea(startRow, boxWidth, hasSubtitle);
                return null;
            }

            // Enforce max length
            if (value.Length > field.MaxLength)
            {
                value = value[..field.MaxLength];
            }

            // Run validation
            if (field.Validate != null)
            {
                errorMessage = field.Validate(value);
                if (errorMessage != null)
                {
                    // Validation failed — re-render with the error and retry, keeping what was typed.
                    seed = value;
                    continue;
                }
            }

            // Success — show brief confirmation and return. Validation row
            // is the row after the bottom border, which depends on whether
            // the field carries a Subtitle (workspace-cgnt).
            var helpRow = startRow + topBorderOffset + 3; // [label, sub?, top, input, bottom, help]
            RenderValidationMessage(palette, helpRow, textWidth, null, field.HelpText, reservedLines);
            return value;
        }

        return null;
    }

    /// <summary>
    /// Clears the current terminal row across its full width. The
    /// <paramref name="width"/> parameter is ignored — kept for call-site
    /// compatibility. Workspace-ys9b: the overlay must mask the underlying
    /// row content beyond the box, not just the box itself, otherwise
    /// "news anchor" etc. bleeds past the right edge of the FormField at
    /// narrow widths. Workspace-u9cc: switched to the <c>\x1b[2K</c> erase-
    /// in-line escape so the last column (the one writing <c>WindowWidth</c>
    /// spaces would skip to avoid auto-wrap) is also masked — that column
    /// previously preserved a stray tail char (e.g. the <c>h</c> from
    /// <c>[Enter] Change</c> on an overflowed Setup row) at width 80.
    /// Marked <c>internal</c> so the workspace-u9cc regression test can
    /// drive it without going through <see cref="PromptAsync"/> (which
    /// calls <see cref="Console.SetCursorPosition"/> and throws in CI).
    /// </summary>
    internal static void ClearLine(int width)
    {
        _ = width;
        Console.Write("\x1b[2K");
    }

    /// <summary>
    /// Wraps <paramref name="text"/> on word boundaries to <paramref name="width"/>
    /// columns. A newline starts a new line; words longer than the width are split.
    /// At most <paramref name="maxLines"/> lines come back; when text is left over,
    /// the last line ends with an ellipsis.
    /// </summary>
    internal static List<string> WrapText(string? text, int width, int maxLines)
    {
        var lines = new List<string>();
        if (string.IsNullOrEmpty(text))
        {
            return lines;
        }

        width = Math.Max(1, width);
        foreach (var paragraph in text.Replace("\r", string.Empty).Split('\n'))
        {
            var current = string.Empty;
            foreach (var rawWord in paragraph.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var word = rawWord;
                while (word.Length > width)
                {
                    if (current.Length > 0)
                    {
                        lines.Add(current);
                        current = string.Empty;
                    }

                    lines.Add(word[..width]);
                    word = word[width..];
                }

                if (current.Length == 0)
                {
                    current = word;
                }
                else if (current.Length + 1 + word.Length <= width)
                {
                    current = $"{current} {word}";
                }
                else
                {
                    lines.Add(current);
                    current = word;
                }
            }

            lines.Add(current);
        }

        if (lines.Count > maxLines)
        {
            lines = lines.GetRange(0, maxLines);
            var last = lines[maxLines - 1];
            lines[maxLines - 1] = (last.Length >= width ? last[..(width - 1)] : last).TrimEnd() + "…";
        }

        return lines;
    }

    /// <summary>
    /// Renders the static parts of the field: label, optional subtitle, border
    /// box, and status line. Subtitle is the workspace-cgnt addition - when
    /// present, it shifts the box and validation row down by one.
    /// </summary>
    private static void RenderFieldChrome(
        ThemePalette palette,
        FormFieldConfig field,
        int startRow,
        int boxWidth,
        int innerWidth,
        string? errorMessage,
        int textWidth,
        int reservedLines)
    {
        var hasSubtitle = !string.IsNullOrEmpty(field.Subtitle);
        var left = OverlayViewport.Left; // workspace-s621: dock-aware origin

        // Row 0: Label. workspace-khpe.8: truncate to the box width so a long
        // label can't run past the right edge on a narrow terminal.
        Console.SetCursorPosition(left, startRow);
        ClearLine(boxWidth + 2);
        Console.SetCursorPosition(left + 2, startRow);
        var maxLabel = Math.Max(1, OverlayViewport.Width - 4);
        var label = field.Label.Length > maxLabel ? field.Label[..maxLabel] : field.Label;
        Console.Write($"{palette.PrimaryText.AnsiFg}{label}{Reset}");

        var nextRow = startRow + 1;

        // Optional subtitle row - the "where to find this" pointer rendered
        // directly under the label so users see it BEFORE they start typing.
        if (hasSubtitle)
        {
            Console.SetCursorPosition(left, nextRow);
            ClearLine(boxWidth + 2);
            Console.SetCursorPosition(left + 2, nextRow);
            var maxSubLen = Math.Max(1, boxWidth);
            var sub = field.Subtitle!;
            if (sub.Length > maxSubLen)
            {
                sub = sub[..maxSubLen];
            }

            Console.Write($"{palette.SecondaryText.AnsiFg}{Dim}{sub}{Reset}");
            nextRow++;
        }

        // Top border
        Console.SetCursorPosition(left, nextRow);
        ClearLine(boxWidth + 2);
        Console.SetCursorPosition(left + 2, nextRow);
        Console.Write($"{palette.HeaderBorderFg.AnsiFg}╭{new string('─', boxWidth - 2)}╮{Reset}");
        nextRow++;

        // Input row
        Console.SetCursorPosition(left, nextRow);
        ClearLine(boxWidth + 2);
        Console.SetCursorPosition(left + 2, nextRow);
        WriteInputRow(palette, field, innerWidth);
        nextRow++;

        // Bottom border
        Console.SetCursorPosition(left, nextRow);
        ClearLine(boxWidth + 2);
        Console.SetCursorPosition(left + 2, nextRow);
        Console.Write($"{palette.HeaderBorderFg.AnsiFg}╰{new string('─', boxWidth - 2)}╯{Reset}");
        nextRow++;

        // Validation message or help text
        RenderValidationMessage(palette, nextRow, textWidth, errorMessage, field.HelpText, reservedLines);
    }

    private static void WriteInputRow(
        ThemePalette palette, FormFieldConfig field, int innerWidth)
    {
        string displayContent;
        int displayLength;

        if (!string.IsNullOrEmpty(field.InitialValue))
        {
            var truncLen = Math.Min(field.InitialValue.Length, innerWidth);
            displayContent = field.IsSecret
                ? new string('*', truncLen)
                : field.InitialValue[..truncLen];
            displayLength = truncLen;
        }
        else if (!string.IsNullOrEmpty(field.Placeholder))
        {
            var truncLen = Math.Min(field.Placeholder.Length, innerWidth);
            var placeholderText = field.Placeholder[..truncLen];
            displayContent = $"{Dim}{palette.SecondaryText.AnsiFg}{placeholderText}{Reset}";
            displayLength = truncLen;
        }
        else
        {
            displayContent = string.Empty;
            displayLength = 0;
        }

        var padding = new string(' ', Math.Max(0, innerWidth - displayLength));
        Console.Write(
            $"{palette.HeaderBorderFg.AnsiFg}│ " +
            $"{palette.PrimaryText.AnsiFg}{displayContent}{padding}" +
            $" {palette.HeaderBorderFg.AnsiFg}│{Reset}");
    }

    private static void BlankBand(int firstRow, int lastRow)
    {
        for (var row = Math.Max(0, firstRow); row <= lastRow; row++)
        {
            Console.SetCursorPosition(OverlayViewport.Left, row);
            ClearLine(0);
        }
    }

    private static void RenderValidationMessage(
        ThemePalette palette, int row, int textWidth, string? errorMessage, string? helpText, int reservedLines)
    {
        var left = OverlayViewport.Left;
        var isError = errorMessage != null;
        var lines = WrapText(isError ? "✗ " + errorMessage : helpText, textWidth, MaxTextLines);

        // Re-blank every row the text can occupy so switching help <-> error
        // never leaves stale characters behind.
        BlankBand(row, row + Math.Max(reservedLines, lines.Count));

        var color = isError ? palette.ErrorFg.AnsiFg : palette.SecondaryText.AnsiFg;
        var style = isError ? string.Empty : Dim;
        for (var i = 0; i < lines.Count; i++)
        {
            Console.SetCursorPosition(left + 2, row + i);
            Console.Write($"{color}{style}{lines[i]}{Reset}");
        }
    }

    private static void ClearFieldArea(int startRow, int width, bool hasSubtitle = false)
    {
        var height = hasSubtitle ? Height + 1 : Height;
        for (var i = 0; i < height; i++)
        {
            Console.SetCursorPosition(OverlayViewport.Left, startRow + i);
            ClearLine(width + 2);
        }
    }
}
