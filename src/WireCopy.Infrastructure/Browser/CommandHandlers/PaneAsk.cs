// Licensed under the MIT License. See LICENSE in the repository root.

using WireCopy.Application.DTOs.Browser;
using WireCopy.Infrastructure.Browser.Themes;
using WireCopy.Infrastructure.Browser.UI;
using WireCopy.Infrastructure.Browser.UI.Components;

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>
/// A question asked on the page the person is looking at (workspace-knw9x.5). In the shell it
/// is asked in the footer row of the pane that is showing, and the page stays where it is: a
/// line to type, a field of a form, a yes or no, a word to type before something is deleted.
/// In a plain terminal each keeps the terminal's own prompt or box.
/// </summary>
internal static class PaneAsk
{
    /// <summary>The keys of a yes/no question, as the footer row shows them.</summary>
    internal const string YesNoKeys = "  [y] yes · [n] no ";

    /// <summary>The word that confirms a deletion that cannot be undone.</summary>
    internal const string DeleteWord = "DELETE";

    /// <summary>One line of text.</summary>
    /// <param name="ctx">The command context.</param>
    /// <param name="prefix">What stands before the typed text, e.g. ":" or "New routine: ".</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="secret">The text is a secret: dots are shown for it.</param>
    /// <param name="initial">Text the line starts with.</param>
    /// <param name="hint">A faint hint after the cursor (terminal only).</param>
    /// <param name="col">The terminal column the prompt starts at.</param>
    /// <returns>The text, or null when the person pressed Esc.</returns>
    public static async Task<string?> LineAsync(
        CommandContext ctx, string prefix, CancellationToken ct, bool secret = false, string? initial = null, string? hint = null, int? col = null)
    {
        if (ctx.InputHandler is not TerminalInputHandler input)
        {
            return await ctx.InputHandler.PromptForInputAsync(prefix, ct, isSecret: secret, col: col, initialInput: initial).ConfigureAwait(false);
        }

        // The terminal's own prompt runs unchanged; a pane that covers it is told what is typed.
        return await PromptLineMirror.RunAsync(
            ctx.ExportPromptLine,
            prefix,
            onChange => input.PromptForInputMirroredAsync(prefix, hint, ct, col, Shown(onChange, secret), secret, initial)).ConfigureAwait(false);
    }

    /// <summary>One field of a form: its label, then what is typed, checked by the field's own rule.</summary>
    /// <param name="ctx">The command context.</param>
    /// <param name="field">The field.</param>
    /// <param name="startRow">The terminal row of the box, in a plain terminal.</param>
    /// <param name="fieldWidth">The width of the box, in a plain terminal.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The value, or null when the person stepped back.</returns>
    public static async Task<string?> FieldAsync(CommandContext ctx, FormFieldConfig field, int startRow, int fieldWidth, CancellationToken ct)
    {
        if (!InPane(ctx))
        {
            var palette = BuiltInThemes.Get(ctx.ThemeProvider.CurrentTheme);
            return await FormField.PromptAsync(ctx.InputHandler, field, palette, startRow, fieldWidth, ct).ConfigureAwait(false);
        }

        return await FooterFieldAsync(ctx, field, field.Label, ct).ConfigureAwait(false);
    }

    /// <summary>A short form: its fields, asked one after the other.</summary>
    /// <param name="ctx">The command context.</param>
    /// <param name="title">What the form is for, e.g. "Add Bookmark".</param>
    /// <param name="fields">The fields.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Each field's value by its label, or null when the person stepped back.</returns>
    public static async Task<IReadOnlyDictionary<string, string>?> FormAsync(
        CommandContext ctx, string title, IReadOnlyList<FormFieldConfig> fields, CancellationToken ct)
    {
        if (!InPane(ctx))
        {
            var palette = BuiltInThemes.Get(ctx.ThemeProvider.CurrentTheme);
            var steps = new List<WizardStep> { new() { Title = title, Fields = [.. fields] } };
            return await WizardRunner.RunAsync(ctx.InputHandler, steps, palette, ct).ConfigureAwait(false);
        }

        var values = new Dictionary<string, string>();
        foreach (var field in fields)
        {
            var value = await FooterFieldAsync(ctx, field, $"{title} · {field.Label}", ct).ConfigureAwait(false);
            if (value is null)
            {
                return null;
            }

            values[field.Label] = value;
        }

        return values;
    }

    /// <summary>A yes or no.</summary>
    /// <param name="ctx">The command context.</param>
    /// <param name="title">The title of the terminal's box.</param>
    /// <param name="question">The question.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="destructive">Yes deletes something: the terminal's box is drawn as a warning.</param>
    /// <returns>True only for y.</returns>
    public static async Task<bool> YesNoAsync(CommandContext ctx, string title, string question, CancellationToken ct, bool destructive = false)
    {
        if (!ctx.Renderer.HtmlPaneShowing || ctx.ExportPromptLine is not { } export)
        {
            var palette = BuiltInThemes.Get(ctx.ThemeProvider.CurrentTheme);
            return await ConfirmationDialog.ConfirmAsync(ctx.InputHandler, title, question, palette, ct, destructive).ConfigureAwait(false);
        }

        await export(new PromptLineState { Prefix = question + YesNoKeys, Buffer = string.Empty, Cursor = 0 }).ConfigureAwait(false);
        try
        {
            var command = await ctx.InputHandler.WaitForInputAsync(ct).ConfigureAwait(false);
            return command.RawKeyChar is 'y' or 'Y';
        }
        finally
        {
            await export(null).ConfigureAwait(false);
        }
    }

    /// <summary>A deletion that cannot be undone: the person types DELETE to go on.</summary>
    /// <param name="ctx">The command context.</param>
    /// <param name="title">The title of the terminal's box.</param>
    /// <param name="warning">What will be lost.</param>
    /// <param name="affected">The things that will be lost, listed in the terminal's box.</param>
    /// <param name="options">The render options (terminal size).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>True only when the word was typed.</returns>
    public static async Task<bool> TypeDeleteAsync(
        CommandContext ctx, string title, string warning, IReadOnlyList<string>? affected, RenderOptions options, CancellationToken ct)
    {
        if (!InPane(ctx))
        {
            var palette = BuiltInThemes.Get(ctx.ThemeProvider.CurrentTheme);
            return await ConfirmationDialog.ConfirmDestructiveAsync(
                ctx.InputHandler, title, warning, affected, palette, options.TerminalHeight, ct).ConfigureAwait(false);
        }

        var typed = await LineAsync(ctx, $"{warning} Type {DeleteWord} to confirm: ", ct).ConfigureAwait(false);
        return string.Equals(typed?.Trim(), DeleteWord, StringComparison.Ordinal);
    }

    // A pane is showing and can be told what is typed: the question goes in its footer row.
    private static bool InPane(CommandContext ctx) => ctx.Renderer.HtmlPaneShowing && PromptLineMirror.CanMirror(ctx, out _);

    // One field in the footer row: asked again, with what is wrong, until its own rule passes.
    private static async Task<string?> FooterFieldAsync(CommandContext ctx, FormFieldConfig field, string label, CancellationToken ct)
    {
        var typed = field.InitialValue;
        string? error = null;
        while (!ct.IsCancellationRequested)
        {
            var prefix = error is null ? $"{label}: " : $"{error} · {label}: ";
            typed = await LineAsync(ctx, prefix, ct, field.IsSecret, typed).ConfigureAwait(false);
            if (typed is null || (typed.Length == 0 && !field.AllowEmpty))
            {
                return null;
            }

            typed = typed.Length > field.MaxLength ? typed[..field.MaxLength] : typed;
            error = field.Validate?.Invoke(typed);
            if (error is null)
            {
                return typed;
            }
        }

        return null;
    }

    // What the pane is told was typed: a secret is shown as dots, never sent.
    private static Action<string, int>? Shown(Action<string, int>? onChange, bool secret)
    {
        if (onChange is null || !secret)
        {
            return onChange;
        }

        return (buffer, cursor) => onChange(new string('•', buffer.Length), cursor);
    }
}
