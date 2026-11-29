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
/// The Collect screen (g p, workspace-20vcl): how the phone hands over what it saved, and
/// what has arrived. On a computer the phone can see through iCloud Drive there is
/// nothing to scan and nothing listening: the phone AirDrops its sealed pages, the inbox
/// collects them from Downloads, and this screen says what to do and shows them landing
/// (workspace-20vcl.5). A computer with no iCloud Drive folder gets the older screen: a
/// code the phone is pointed at, and a till that listens only while the screen is up.
/// Drawn straight into the terminal — free-form lines a tile screen cannot carry.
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

            // The Reading List may be the screen behind this one: it shows them at once.
            await ctx.RefreshCollectionsAsync(ct).ConfigureAwait(false);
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
            // The phone learns this computer through iCloud Drive, and the inbox takes what
            // AirDrop brings. Both are refreshed on every visit.
            var inbox = scope.ServiceProvider.GetService<PhoneInbox>();
            var published = PhonePublisher.Publish(identity, PhoneCloudFolder.Find());
            if (inbox is not null && inbox.Start() && published.Outcome == PhonePublisher.Outcome.Published)
            {
                return await RunAirDropAsync(ctx, identity.Name, published.Computers, inbox, ct).ConfigureAwait(false);
            }

            // No folder the phone can see (or it could not be written): the code screen.
            var why = published.Outcome == PhonePublisher.Outcome.Failed
                ? published.Problem!
                : "No iCloud Drive folder on this computer: the phone scans this code instead.";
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
                    Render(options, palette, code, codeColumns, till.Name, now, DateTime.UtcNow - opened > NothingYet, why);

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

    /// <summary>
    /// The AirDrop route: no code, no listener. Shows the two steps and what the inbox
    /// collects while the screen is up; Enter opens the set-up steps, read here while the
    /// shortcuts are built on the phone.
    /// </summary>
    private static async Task<(int Collected, string? Problem)> RunAirDropAsync(
        CommandContext ctx,
        string name,
        int computers,
        PhoneInbox inbox,
        CancellationToken ct)
    {
        var baseline = inbox.Read().Arrivals.Count;
        var steps = PhoneSetupSteps.Lines();
        var showSteps = false;
        var top = 0;
        Task<NavigationCommand>? inputTask = null;
        Console.Write("\x1b[2J");

        while (!ct.IsCancellationRequested)
        {
            ctx.Renderer.HideLauncherPane();
            ctx.Renderer.HideLinkTreePane();
            var options = ctx.GetCurrentRenderOptions();
            var palette = BuiltInThemes.Get(ctx.ThemeProvider.CurrentTheme);
            var page = Math.Max(4, options.TerminalHeight - 5);
            top = Math.Clamp(top, 0, Math.Max(0, steps.Count - page));
            if (showSteps)
            {
                RenderSteps(options, palette, steps, top, page);
            }
            else
            {
                RenderAirDrop(options, palette, name, computers, inbox.FolderName, inbox.Read(), baseline);
            }

            inputTask ??= RoutineEditorHandler.TakeParked(ctx) ?? ctx.InputHandler.WaitForInputAsync(ct);
            using var tick = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var waited = await Task.WhenAny(inputTask, inbox.Changed, Task.Delay(TimeSpan.FromSeconds(5), tick.Token)).ConfigureAwait(false);
            await tick.CancelAsync().ConfigureAwait(false);
            if (waited != inputTask)
            {
                continue; // something arrived, or time passed: draw again
            }

            var command = await inputTask.ConfigureAwait(false);
            inputTask = null;
            if (command.Type is CommandType.Quit or CommandType.OpenPhoneTill
                || (command.Type == CommandType.GoBack && !showSteps))
            {
                break;
            }

            switch (command.Type)
            {
                case CommandType.ActivateLink:
                case CommandType.GoBack:
                    showSteps = !showSteps;
                    Console.Write("\x1b[2J");
                    break;
                case CommandType.MoveDown when showSteps:
                    top++;
                    break;
                case CommandType.MoveUp when showSteps:
                    top--;
                    break;
                case CommandType.PageDown when showSteps:
                    top += page;
                    break;
                case CommandType.PageUp when showSteps:
                    top -= page;
                    break;
                case CommandType.GoToTop when showSteps:
                    top = 0;
                    break;
                case CommandType.GoToBottom when showSteps:
                    top = steps.Count;
                    break;
                default:
                    break;
            }
        }

        var collected = Math.Max(0, inbox.Read().Arrivals.Count - baseline);
        Console.Write("\x1b[2J\x1b[H");
        return (collected, null);
    }

    private static void RenderAirDrop(
        RenderOptions options,
        ThemePalette palette,
        string name,
        int computers,
        string folderName,
        PhoneInbox.Snapshot now,
        int baseline)
    {
        var width = Math.Max(20, options.TerminalWidth);
        var height = Math.Max(8, options.TerminalHeight);
        var left = new string(' ', Math.Max(0, options.ContentLeftOffset) + 2);
        var accent = palette.GetAccentFg().AnsiFg;
        var dim = palette.GetDimFg().AnsiFg;
        var text = palette.PrimaryText.AnsiFg;
        var good = palette.GetSuccessFg().AnsiFg;
        var warn = palette.GetWarningFg().AnsiFg;

        var lines = new List<string>
        {
            string.Empty,
            $"{accent}{Bold}Collect from your iPhone{Reset}",
            $"{dim}This computer: {Reset}{text}{name}{Reset}",
            string.Empty,
            $"{text}1  On the phone, run {Bold}Wire Copy Checkout{Reset}",
            $"{text}2  Tap this computer in the AirDrop list, then OK{Reset}",
            string.Empty,
            $"{dim}Your phone knows this computer through iCloud Drive{(computers > 1 ? $" ({computers} computers in all)" : string.Empty)}.{Reset}",
            string.Empty,
        };

        var arrivals = now.Arrivals.Skip(baseline).ToList();
        if (arrivals.Count == 0)
        {
            lines.Add($"{text}Watching {folderName} for pages from your phone…{Reset}");
        }
        else
        {
            lines.Add($"{good}{Bold}{arrivals.Count} {(arrivals.Count == 1 ? "page" : "pages")} collected{Reset}{dim} — in the Reading List{Reset}");
            foreach (var arrival in arrivals.TakeLast(Math.Max(1, height - 20)))
            {
                lines.Add($"{dim}{(arrival.AlreadySaved ? "=" : "+")} {Reset}{text}{arrival.Title}{Reset}");
            }
        }

        if (now.LeftForAnother > 0)
        {
            lines.Add(string.Empty);
            lines.Add($"{dim}{now.LeftForAnother} sealed for another computer {(now.LeftForAnother == 1 ? "was" : "were")} left in {folderName}:{Reset}");
            lines.Add($"{dim}AirDrop {(now.LeftForAnother == 1 ? "it" : "them")} on to that computer from the Finder.{Reset}");
        }

        if (now.Discarded > 0)
        {
            lines.Add($"{dim}{now.Discarded} could not be read and {(now.Discarded == 1 ? "was" : "were")} dropped.{Reset}");
        }

        if (now.Problem is not null)
        {
            lines.Add(string.Empty);
            lines.Add($"{warn}{now.Problem}{Reset}");
        }

        lines.Add(string.Empty);
        lines.Add($"{dim}First time? {Reset}{text}Enter{Reset}{dim} shows the set-up steps.{Reset}");

        Paint(
            lines.Select(line => line.Length == 0 ? line : left + Clip(line, width - 4)).ToList(),
            $"{dim}Nothing listens on the network · Esc closes this screen{Reset}",
            width,
            height,
            left);
    }

    /// <summary>The set-up steps, a window of them at a time.</summary>
    private static void RenderSteps(RenderOptions options, ThemePalette palette, IReadOnlyList<string> steps, int top, int page)
    {
        var width = Math.Max(20, options.TerminalWidth);
        var height = Math.Max(8, options.TerminalHeight);
        var left = new string(' ', Math.Max(0, options.ContentLeftOffset) + 2);
        var accent = palette.GetAccentFg().AnsiFg;
        var dim = palette.GetDimFg().AnsiFg;
        var text = palette.PrimaryText.AnsiFg;
        var heading = palette.HeaderTitleFg.AnsiFg;

        var lines = new List<string>
        {
            string.Empty,
            $"{left}{accent}{Bold}Set up your iPhone{Reset}{dim} — once{Reset}",
            string.Empty,
        };
        foreach (var step in steps.Skip(top).Take(page))
        {
            var coloured = step switch
            {
                _ when step.StartsWith("# ", StringComparison.Ordinal) => $"{heading}{Bold}{step[2..]}{Reset}",
                _ when step.StartsWith("! ", StringComparison.Ordinal) => $"{text}{step[2..]}{Reset}",
                _ => $"{dim}{step}{Reset}",
            };
            lines.Add(step.Length == 0 ? string.Empty : left + Clip(coloured, width - 4));
        }

        var last = Math.Min(steps.Count, top + page);
        var more = string.Empty;
        if (last < steps.Count)
        {
            more = "j / k scroll · ";
        }
        else if (top > 0)
        {
            more = "k scrolls back · ";
        }

        Paint(lines, $"{dim}{more}lines {top + 1}–{last} of {steps.Count} · Esc goes back{Reset}", width, height, left);
    }

    /// <summary>Writes a screen: the lines from the top, the footer on the last row.</summary>
    private static void Paint(IReadOnlyList<string> lines, string footer, int width, int height, string left)
    {
        var sb = new StringBuilder();
        sb.Append("\x1b[H");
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

    private static void Render(
        RenderOptions options,
        ThemePalette palette,
        IReadOnlyList<string> code,
        int codeColumns,
        string name,
        PhoneTill.Snapshot now,
        bool nothingYet,
        string why)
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
        side.AddRange(Wrap(why, 44).Select(line => $"{dim}{line}{Reset}"));
        side.Add(string.Empty);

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

        Paint(lines, footer, width, height, left);
    }

    /// <summary>Breaks a sentence into lines of at most a number of columns, at spaces.</summary>
    private static IEnumerable<string> Wrap(string sentence, int columns)
    {
        var line = new StringBuilder();
        foreach (var word in sentence.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Length > 0 && line.Length + 1 + word.Length > columns)
            {
                yield return line.ToString();
                line.Clear();
            }

            line.Append(line.Length > 0 ? " " : string.Empty).Append(word);
        }

        if (line.Length > 0)
        {
            yield return line.ToString();
        }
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
