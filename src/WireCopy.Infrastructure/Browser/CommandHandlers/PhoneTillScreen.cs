// <copyright file="PhoneTillScreen.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using System.Text;
using Microsoft.Extensions.DependencyInjection;
using WireCopy.Application.DTOs.Browser;
using WireCopy.Infrastructure.Browser.Themes;
using WireCopy.Infrastructure.BrowserExtension;
using WireCopy.Infrastructure.Phone;

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>
/// The Collect screen (g p, workspace-20vcl): the code a phone is pointed at, and what
/// has arrived from it. The till listens for as long as this screen is up and stops the
/// moment it is left. Drawn straight into the terminal — a QR code needs free-form lines
/// in fixed black and white, which a tile screen cannot carry.
/// </summary>
internal static class PhoneTillScreen
{
    private const string Reset = "\x1b[0m";
    private const string Bold = "\x1b[1m";
    private const int TextColumnMin = 34;
    private static readonly TimeSpan NothingYet = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The whole visit, for g p and for the Reading List's iPhone row alike: the Collect screen,
    /// then one line saying what came of it, then the screen that was up before.
    /// </summary>
    /// <param name="ctx">The command context.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task that ends when the screen has been left and the page behind it redrawn.</returns>
    public static async Task OpenAsync(CommandContext ctx, CancellationToken ct)
    {
        var (collected, problem) = await RunAsync(ctx, ct).ConfigureAwait(false);
        if (problem != null)
        {
            ctx.NavigationService.SetStatusMessage(problem, TimeSpan.FromSeconds(8));
        }
        else if (collected > 0)
        {
            ctx.NavigationService.SetStatusMessage(
                $"{collected} {(collected == 1 ? "page" : "pages")} collected from your phone — in the Reading List",
                TimeSpan.FromSeconds(6));
        }

        ctx.LineCacheManager.InvalidateLineCache();
        await ctx.RenderCurrentPageAsync(ctx.GetCurrentRenderOptions(), ct).ConfigureAwait(false);
    }

    /// <summary>Opens the till, shows the screen until it is left, closes the till.</summary>
    /// <param name="ctx">The command context.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>How many pages were collected, and a line to show when the till could not open.</returns>
    public static async Task<(int Collected, string? Problem)> RunAsync(CommandContext ctx, CancellationToken ct)
    {
        using var scope = ctx.ScopeFactory.CreateScope();
        var capture = scope.ServiceProvider.GetService<IReadingListCapture>();
        if (capture is null)
        {
            return (0, "Collecting from a phone is not available in this build");
        }

        TillIdentity identity;
        try
        {
            identity = TillIdentity.LoadOrCreate(TillIdentity.DefaultPath(), Environment.MachineName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (0, "Could not keep this computer's key for the phone (the data folder is not writable)");
        }

        using (identity)
        {
            var till = PhoneTill.TryOpen(identity, capture, ctx.Logger, PhoneResources.GuideHtml(identity.Name), out var whyNot);
            if (till is null)
            {
                return (0, whyNot);
            }

            await using (till.ConfigureAwait(false))
            {
                var (code, codeColumns) = PhoneQr.Render(till.CodeText);
                var opened = DateTime.UtcNow;
                Task<NavigationCommand>? inputTask = null;
                Console.Write("\x1b[2J");

                while (!ct.IsCancellationRequested)
                {
                    // Under the shell the launcher and the link list are HTML panes laid over
                    // the terminal: with either up, this screen would be drawn underneath it.
                    ctx.Renderer.HideLauncherPane();
                    ctx.Renderer.HideLinkTreePane();
                    var options = ctx.GetCurrentRenderOptions();
                    var palette = BuiltInThemes.Get(ctx.ThemeProvider.CurrentTheme);
                    var now = till.Read();
                    Render(options, palette, code, codeColumns, till.Name, now, DateTime.UtcNow - opened > NothingYet);

                    inputTask ??= RoutineEditorHandler.TakeParked(ctx) ?? ctx.InputHandler.WaitForInputAsync(ct);
                    using var tick = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var waited = await Task.WhenAny(inputTask, till.Changed, Task.Delay(TimeSpan.FromSeconds(5), tick.Token)).ConfigureAwait(false);
                    await tick.CancelAsync().ConfigureAwait(false);
                    if (waited != inputTask)
                    {
                        continue; // something arrived, or time passed: draw again
                    }

                    var command = await inputTask.ConfigureAwait(false);
                    inputTask = null;
                    if (command.Type is CommandType.GoBack or CommandType.Quit or CommandType.OpenPhoneTill)
                    {
                        break;
                    }
                }

                var collected = till.Read().Arrivals.Count;
                Console.Write("\x1b[2J\x1b[H");
                return (collected, null);
            }
        }
    }

    private static void Render(
        RenderOptions options,
        ThemePalette palette,
        IReadOnlyList<string> code,
        int codeColumns,
        string name,
        PhoneTill.Snapshot now,
        bool nothingYet)
    {
        var width = Math.Max(20, options.TerminalWidth);
        var height = Math.Max(8, options.TerminalHeight);
        var left = new string(' ', Math.Max(0, options.ContentLeftOffset) + 2);
        var accent = palette.GetAccentFg().AnsiFg;
        var dim = palette.GetDimFg().AnsiFg;
        var text = palette.PrimaryText.AnsiFg;
        var good = palette.GetSuccessFg().AnsiFg;

        var side = new List<string>
        {
            $"{accent}{Bold}Collect from your iPhone{Reset}",
            $"{dim}This computer: {Reset}{text}{name}{Reset}",
            string.Empty,
            $"{text}1  On the phone, open {Bold}Wire Copy Checkout{Reset}",
            $"{text}2  Point it at this code{Reset}",
            string.Empty,
            $"{dim}First time? Point the phone's camera at{Reset}",
            $"{dim}the code: it opens the set-up steps.{Reset}",
            string.Empty,
        };

        if (now.Arrivals.Count == 0 && now.NotForThisComputer == 0 && now.Discarded == 0)
        {
            side.Add(now.PhoneSeen ? $"{good}Phone connected{Reset}{text} — waiting for pages…{Reset}" : $"{text}Waiting for your phone…{Reset}");
            if (nothingYet && !now.PhoneSeen)
            {
                side.Add(string.Empty);
                side.Add($"{dim}Nothing yet? The phone must be on the same{Reset}");
                side.Add($"{dim}Wi-Fi as this computer. macOS may ask to{Reset}");
                side.Add($"{dim}allow incoming connections: allow it.{Reset}");
            }
        }
        else
        {
            var n = now.Arrivals.Count;
            if (n > 0)
            {
                side.Add($"{good}{Bold}{n} {(n == 1 ? "page" : "pages")} collected{Reset}{dim} — in the Reading List{Reset}");
                foreach (var arrival in now.Arrivals.TakeLast(Math.Max(1, height - side.Count - 9)))
                {
                    var mark = arrival.AlreadySaved ? "=" : "+";
                    side.Add($"{dim}{mark} {Reset}{text}{arrival.Title}{Reset}");
                }
            }
            else
            {
                side.Add($"{text}Nothing for this computer yet{Reset}");
            }

            if (now.NotForThisComputer > 0)
            {
                side.Add(string.Empty);
                side.Add($"{dim}{now.NotForThisComputer} sealed before this computer was known:{Reset}");
                side.Add($"{dim}{(now.NotForThisComputer == 1 ? "it stays" : "they stay")} on the phone for another one.{Reset}");
                side.Add($"{dim}Pages saved from now on can be collected here.{Reset}");
            }

            if (now.Discarded > 0)
            {
                side.Add($"{dim}{now.Discarded} could not be read and {(now.Discarded == 1 ? "was" : "were")} dropped.{Reset}");
            }
        }

        var footer = $"{dim}Listening only while this screen is open · Esc closes it{Reset}";
        var sb = new StringBuilder();
        sb.Append("\x1b[H");
        var roomBeside = width - 2 - codeColumns - 3;
        var codeFits = codeColumns + 2 <= width && code.Count + 2 <= height;
        var lines = new List<string>();

        if (!codeFits)
        {
            lines.Add(string.Empty);
            lines.Add($"{left}{accent}{Bold}Collect from your iPhone{Reset}");
            lines.Add(string.Empty);
            lines.Add($"{left}{text}This window is too small to show the code.{Reset}");
            lines.Add($"{left}{dim}Make it at least {codeColumns + 2} columns by {code.Count + 2} rows.{Reset}");
        }
        else if (roomBeside >= TextColumnMin)
        {
            // The code on the left, the words beside it.
            lines.Add(string.Empty);
            var rows = Math.Max(code.Count, side.Count);
            for (var i = 0; i < rows; i++)
            {
                var codeLine = i < code.Count ? code[i] : new string(' ', codeColumns);
                var words = i < side.Count ? Clip(side[i], roomBeside) : string.Empty;
                lines.Add($"{left}{codeLine}   {words}");
            }
        }
        else
        {
            // Narrow window: the code first, as many of the words as still fit under it.
            lines.Add(string.Empty);
            foreach (var codeLine in code)
            {
                lines.Add(left + codeLine);
            }

            foreach (var words in side.Where(s => s.Length > 0).Take(Math.Max(0, height - code.Count - 3)))
            {
                lines.Add(left + Clip(words, width - 4));
            }
        }

        for (var row = 0; row < height - 1; row++)
        {
            if (row < lines.Count)
            {
                sb.Append(lines[row]);
            }

            sb.Append(Reset).Append("\x1b[K\n");
        }

        sb.Append(left).Append(Clip(footer, width - 4)).Append(Reset).Append("\x1b[K");
        Console.Out.Write(sb.ToString());
        Console.Out.Flush();
    }

    /// <summary>Cuts a coloured line to a number of visible columns (escape sequences take no room).</summary>
    private static string Clip(string line, int columns)
    {
        if (columns <= 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(line.Length);
        var visible = 0;
        var i = 0;
        while (i < line.Length)
        {
            if (line[i] == '\x1b')
            {
                var end = line.IndexOf('m', i);
                if (end < 0)
                {
                    break;
                }

                sb.Append(line, i, end - i + 1);
                i = end + 1;
                continue;
            }

            if (visible == columns - 1 && HasMoreVisible(line, i + 1))
            {
                sb.Append('…');
                break;
            }

            sb.Append(line[i]);
            visible++;
            i++;
        }

        return sb.Append(Reset).ToString();
    }

    private static bool HasMoreVisible(string line, int from)
    {
        var i = from;
        while (i < line.Length)
        {
            if (line[i] != '\x1b')
            {
                return true;
            }

            var end = line.IndexOf('m', i);
            if (end < 0)
            {
                return false;
            }

            i = end + 1;
        }

        return false;
    }
}
