// Licensed under the MIT License. See LICENSE in the repository root.

using WireCopy.Application.DTOs.Browser;
using WireCopy.Domain.Enums.Browser;
using WireCopy.Infrastructure.Browser.Themes;
using WireCopy.Infrastructure.Browser.UI.Components;

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>
/// Where a wizard's card is drawn (workspace-knw9x.5). Over a story list in the shell it is the
/// story pane's own box, and the list stays up under it; anywhere else it is the terminal's
/// box, as before. A card is a question with a few options, or a line saying what is being
/// worked on (<see cref="SetupWizardOverlay.State"/>).
/// </summary>
internal static class WizardCardHost
{
    /// <summary>How many lines of a card the story pane's box shows before it windows the options.</summary>
    private const int PaneCardLines = 12;

    /// <summary>Shows the card from now on, on every render of the page, until <see cref="Clear"/>.</summary>
    /// <param name="ctx">The command context.</param>
    /// <param name="overlay">The card; the wizard changes it as it goes.</param>
    /// <param name="options">The render options.</param>
    public static void Show(CommandContext ctx, SetupWizardOverlay.State overlay, RenderOptions options)
    {
        if (options.ShellPane && ctx.NavigationService.CurrentContext.ViewMode == ViewMode.Hierarchical)
        {
            ctx.SetOverlayPainter(null);
            ctx.SetPaneOverlayPainter(_ => ctx.Renderer.SetLinkTreeChooserAsync(ToChooser(overlay)));
            return;
        }

        var palette = BuiltInThemes.Get(ctx.ThemeProvider.CurrentTheme);
        ctx.SetPaneOverlayPainter(null);
        ctx.SetOverlayPainter(opts => SetupWizardOverlay.Render(overlay, palette, opts.TerminalWidth, opts.TerminalHeight));
    }

    /// <summary>Takes the card away, wherever it was drawn.</summary>
    /// <param name="ctx">The command context.</param>
    public static void Clear(CommandContext ctx)
    {
        ctx.SetOverlayPainter(null);
        ctx.SetPaneOverlayPainter(null);
        _ = ctx.Renderer.SetLinkTreeChooserAsync(null);
    }

    /// <summary>
    /// Up, down and Enter over the options of a card that <see cref="Show"/> is showing.
    /// </summary>
    /// <param name="ctx">The command context.</param>
    /// <param name="overlay">The overlay the card is put on.</param>
    /// <param name="card">The card.</param>
    /// <param name="options">The render options.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The chosen option, or -1 when the person stepped back.</returns>
    public static async Task<int> ChooseAsync(
        CommandContext ctx, SetupWizardOverlay.State overlay, SetupWizardOverlay.WizardCard card, RenderOptions options, CancellationToken ct)
    {
        overlay.Mode = SetupWizardOverlay.Mode.Card;
        overlay.Card = card;
        var count = Math.Max(1, card.Options.Count);
        while (!ct.IsCancellationRequested)
        {
            await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
            var command = await ctx.InputHandler.WaitForInputAsync(ct).ConfigureAwait(false);
            switch (command.Type)
            {
                case CommandType.MoveDown or CommandType.ExpandNode:
                    card.Cursor = (card.Cursor + 1) % count;
                    break;
                case CommandType.MoveUp or CommandType.CollapseNode:
                    card.Cursor = (card.Cursor - 1 + count) % count;
                    break;
                case CommandType.ActivateLink:
                    return card.Cursor;
                case CommandType.GoBack or CommandType.Quit:
                    return -1;
                case CommandType.TerminalResized:
                    options = ctx.GetCurrentRenderOptions();
                    break;
            }
        }

        return -1;
    }

    /// <summary>The card as the story pane's box shows it.</summary>
    /// <param name="overlay">The card.</param>
    /// <returns>The box.</returns>
    internal static LinkTreeChooser ToChooser(SetupWizardOverlay.State overlay)
    {
        if (overlay.Mode == SetupWizardOverlay.Mode.Analyzing || overlay.Card is not { } card)
        {
            var spinner = StrategyChooserOverlay.Spinner[overlay.SpinnerFrame % StrategyChooserOverlay.Spinner.Length];
            var label = string.IsNullOrEmpty(overlay.AnalyzingLabel) ? "Working…" : overlay.AnalyzingLabel;
            return new LinkTreeChooser { Title = "Set up this site with AI", Prompt = $"{spinner} {label}", Options = [], Selected = -1 };
        }

        // A long card shows a window of its options around the chosen one, and says how many
        // more there are, as the terminal's box does.
        var window = SetupWizardOverlay.ComputeCardWindow(card, PaneCardLines);
        var hint = string.IsNullOrEmpty(window.Footnote) ? card.Hint : $"{window.Footnote}\n{card.Hint}";
        return new LinkTreeChooser
        {
            Title = card.Title,
            Prompt = card.Prompt,
            Options = card.Options
                .Skip(window.OptionOffset)
                .Take(window.OptionCount)
                .Select(o => o.Identifier.Length > 0 ? $"{o.Label}   {o.Identifier}" : o.Label)
                .ToList(),
            Selected = card.Cursor - window.OptionOffset,
            Hint = string.IsNullOrEmpty(hint) ? null : hint,
        };
    }
}
