// Licensed under the MIT License. See LICENSE in the repository root.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WireCopy.Application.DTOs.Browser;
using WireCopy.Application.DTOs.Podcast;
using WireCopy.Application.Interfaces;
using WireCopy.Application.Interfaces.Podcast;
using WireCopy.Domain.Entities.Browser;
using WireCopy.Domain.Entities.Collections;
using WireCopy.Domain.Enums.Browser;

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>
/// workspace-ifd19 — <c>p</c> sends what the user is looking at to audio and leaves them where
/// they are; Shift+P opens the audio page. The narration itself belongs to <see cref="AudioSends"/>:
/// no screen owns it, so there is nothing to wait on and nothing to back out of.
/// </summary>
internal static class AudioCommandHandler
{
    /// <summary>How long the "will this cost too much?" question stays up before it counts as a no.</summary>
    private static readonly TimeSpan QuestionPatience = TimeSpan.FromMinutes(2);

    /// <summary>
    /// <c>p</c>: sends the marked stories (or the lit one) on a page, the article being read, or the
    /// whole list that is open, and says so in one line. The view does not change.
    /// </summary>
    /// <param name="ctx">The command context.</param>
    /// <param name="options">Render options for the view the user is on.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public static async Task SendAsync(CommandContext ctx, RenderOptions options, CancellationToken ct)
    {
        try
        {
            var nav = ctx.NavigationService;
            if (nav.CurrentContext.ViewMode == ViewMode.Readable && Mail.MailItem.IdOf(nav.CurrentPage?.Url) is { } mailId)
            {
                // workspace-ja1oc: a kept mail has one episode. p here is p on its tile, not a second job.
                await MailCommandHandler.SendFromReaderAsync(ctx, mailId, ct).ConfigureAwait(false);
                return;
            }

            var (collection, clearMarks) = WhatToSend(ctx);
            if (collection is null)
            {
                await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
                return;
            }

            using var scope = ctx.ScopeFactory.CreateScope();
            var sends = scope.ServiceProvider.GetRequiredService<AudioSends>();
            if (sends.Pending(collection) is { } pending)
            {
                nav.Announce(
                    null,
                    $"♫ {AudioText.Short(pending.Title)} is already {(pending.IsLive ? "being narrated" : "in line")} · {AudioText.PageKey} shows it",
                    shortText: pending.IsLive ? "♫ already narrating" : "♫ already in line");
                await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
                return;
            }

            if (!await CostIsAcceptedAsync(ctx, options, scope.ServiceProvider, collection, ct).ConfigureAwait(false))
            {
                nav.Announce(null, "Not sent to audio");
                await ctx.RenderCurrentPageAsync(ctx.GetCurrentRenderOptions(), ct).ConfigureAwait(false);
                return;
            }

            var send = sends.Enqueue(collection, collection.Name);
            clearMarks?.Invoke();
            nav.Announce(null, AudioText.Sent(send, sends.Ahead(send)), ttl: TimeSpan.FromSeconds(6), shortText: AudioText.SentShort);
            await ctx.RenderCurrentPageAsync(ctx.GetCurrentRenderOptions(), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            ctx.Logger.LogError(ex, "Sending to audio failed");
            ctx.NavigationService.SetStatusMessage($"Couldn't send to audio: {ex.Message}", StatusSeverity.Error);
            await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Shift+P (and <c>:podcast</c>): the audio page. Returns when the user leaves it; the caller repaints its own view.</summary>
    /// <param name="ctx">The command context.</param>
    /// <param name="options">Render options.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public static async Task OpenPageAsync(CommandContext ctx, RenderOptions options, CancellationToken ct)
    {
        using var scope = ctx.ScopeFactory.CreateScope();
        var sends = scope.ServiceProvider.GetRequiredService<AudioSends>();
        var signal = new Signal();
        void OnChanged(object? sender, EventArgs e) => signal.Current.TrySetResult();
        sends.Changed += OnChanged;
        try
        {
            await PageLoopAsync(ctx, options, sends, signal, ct).ConfigureAwait(false);
        }
        finally
        {
            ctx.NavigationService.TilePageUp = false;
            sends.Changed -= OnChanged;
            sends.MarkSeen();
        }
    }

    /// <summary>
    /// Whether the cost of a send could be worth a question at all (a long list, or the "always
    /// ask" setting). When it is, <see cref="CostQuestionAsync"/> works out whether to ask.
    /// </summary>
    /// <param name="services">The services of the open scope.</param>
    /// <param name="collection">What is about to be sent.</param>
    /// <returns>True when the cost should be worked out before sending.</returns>
    internal static bool CostMayMatter(IServiceProvider services, Collection collection)
    {
        var gate = PodcastCommandHandler.LoadCostGateConfig(services.GetRequiredService<IUserSettingsStore>());
        return gate.AlwaysShow || collection.Items.Count > gate.ArticleThreshold;
    }

    /// <summary>
    /// Works out what a send will cost and words the question about it. The same question for
    /// every <c>p</c>: on a page it is said in the status line, the Mail page (workspace-ja1oc)
    /// says it on its own line.
    /// </summary>
    /// <param name="services">The services of the open scope.</param>
    /// <param name="collection">What is about to be sent.</param>
    /// <param name="logger">Where a failure to work out the cost is logged.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The question, ending in what y does; null when there is nothing to ask.</returns>
    internal static async Task<string?> CostQuestionAsync(IServiceProvider services, Collection collection, ILogger logger, CancellationToken ct)
    {
        var gate = PodcastCommandHandler.LoadCostGateConfig(services.GetRequiredService<IUserSettingsStore>());
        CacheAnalysis analysis;
        try
        {
            analysis = await services.GetRequiredService<IPodcastOrchestrator>()
                .AnalyzeCacheStatusAsync(collection, null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The price could not be worked out; the send itself will say what is wrong.
            logger.LogWarning(ex, "Could not work out the cost before sending to audio");
            return null;
        }

        if (!gate.ShouldShowGate(analysis))
        {
            return null;
        }

        var summary = PodcastCostGateModal.BuildSummaryLine(analysis, analysis.EngineIsLocal);
        if (summary.StartsWith("Generate ", StringComparison.Ordinal))
        {
            summary = "Send " + summary["Generate ".Length..];
        }

        return $"{summary} · y sends it, any other key doesn't";
    }

    /// <summary>Waits for the answer to the cost question: y sends, any other key (or no key for a while) does not.</summary>
    /// <param name="ctx">The command context.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>True for y.</returns>
    internal static async Task<bool> AnsweredYesAsync(CommandContext ctx, CancellationToken ct)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(QuestionPatience);
        try
        {
            while (true)
            {
                var command = await ctx.InputHandler.WaitForInputAsync(patience.Token).ConfigureAwait(false);
                if (command.Type is CommandType.AnimationTick or CommandType.TerminalResized or CommandType.NoOp)
                {
                    continue;
                }

                return command.RawKeyChar is 'y' or 'Y';
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Works out what <c>p</c> means on the view the user is on; says why when it means nothing.</summary>
    private static (Collection? Collection, Action? ClearMarks) WhatToSend(CommandContext ctx)
    {
        var nav = ctx.NavigationService;
        switch (nav.CurrentContext.ViewMode)
        {
            case ViewMode.CollectionItems:
            {
                var list = nav.ActiveCollection;
                if (list is null || list.Items.Count == 0)
                {
                    nav.Announce(null, "Nothing in this list to send to audio");
                    return (null, null);
                }

                return (list, null);
            }

            case ViewMode.Hierarchical:
            {
                var tree = nav.CurrentPage?.LinkTree;
                if (tree is null || tree.TotalLinks == 0)
                {
                    // A page with no stories on it is itself the thing being read (an article
                    // shown beside the live page): p sends the page.
                    return (ThisPage(nav.CurrentPage), null);
                }

                var marked = tree.SelectionCount > 0;
                IReadOnlyList<LinkNode> nodes;
                if (marked)
                {
                    nodes = tree.GetSelectedNodes();
                }
                else
                {
                    nodes = tree.GetSelectedNode() is { } lit ? new[] { lit } : Array.Empty<LinkNode>();
                }

                var stories = nodes
                    .Where(n => !n.IsGroupHeader && !string.IsNullOrWhiteSpace(n.Link.Url) && !string.IsNullOrWhiteSpace(n.Link.DisplayText))
                    .Select(n => (n.Link.Url, Title: n.Link.DisplayText.Trim()))
                    .ToList();
                if (stories.Count == 0)
                {
                    nav.Announce(null, "p sends a story to audio: light one, or mark several with Space", shortText: "p: light a story first");
                    return (null, null);
                }

                return (Made(stories), marked ? tree.ClearSelection : null);
            }

            case ViewMode.Readable:
                return (ThisPage(nav.CurrentPage), null);
        }

        nav.Announce(null, AudioText.NothingToSend, shortText: AudioText.NothingToSendShort);
        return (null, null);

        Collection? ThisPage(Page? page)
        {
            if (page is null || string.IsNullOrWhiteSpace(page.Url))
            {
                nav.Announce(null, AudioText.NothingToSend, shortText: AudioText.NothingToSendShort);
                return null;
            }

            var title = string.IsNullOrWhiteSpace(page.Metadata?.Title) ? "Untitled" : page.Metadata.Title.Trim();
            return Made([(page.Url, title)]);
        }
    }

    /// <summary>A list made up for one send: it is never saved, and its name is the episode's name.</summary>
    private static Collection Made(IReadOnlyList<(string Url, string Title)> stories)
    {
        var made = Collection.Create(AudioText.EpisodeName(stories.Select(s => s.Title).ToList()));
        foreach (var (url, title) in stories)
        {
            if (!made.ContainsUrl(url))
            {
                made.AddItem(url, title);
            }
        }

        return made;
    }

    /// <summary>
    /// The cost question, asked where the user is and only when it can matter (a long list, or
    /// the "always ask" setting): one line, y sends, anything else does not.
    /// </summary>
    private static async Task<bool> CostIsAcceptedAsync(
        CommandContext ctx, RenderOptions options, IServiceProvider services, Collection collection, CancellationToken ct)
    {
        if (!CostMayMatter(services, collection))
        {
            return true;
        }

        var nav = ctx.NavigationService;
        nav.Announce(null, $"Working out what {AudioText.Stories(collection.Items.Count)} will cost…", ttl: QuestionPatience, shortText: "working out the cost…");
        await ctx.RenderCurrentPageAsync(options, ct).ConfigureAwait(false);
        var question = await CostQuestionAsync(services, collection, ctx.Logger, ct).ConfigureAwait(false);
        if (question is null)
        {
            return true;
        }

        nav.Announce(null, question, ttl: QuestionPatience, shortText: "send to audio? y sends it");
        await ctx.RenderCurrentPageAsync(ctx.GetCurrentRenderOptions(), ct).ConfigureAwait(false);
        return await AnsweredYesAsync(ctx, ct).ConfigureAwait(false);
    }

    private static async Task PageLoopAsync(CommandContext ctx, RenderOptions options, AudioSends sends, Signal signal, CancellationToken ct)
    {
        Task<NavigationCommand>? inputTask = null;
        string? status = null;
        string? selId = null;
        Guid? viewId = null;

        while (!ct.IsCancellationRequested)
        {
            var wakeUp = signal.Reset();
            sends.MarkSeen();
            var all = sends.All();
            var view = all.FirstOrDefault(s => s.Id == viewId) ?? all.FirstOrDefault(s => s.IsLive) ?? all.FirstOrDefault();
            var screen = AudioPage.For(view, all, view is null ? 0 : sends.Ahead(view), DateTimeOffset.Now, status);
            if (selId is not null)
            {
                screen = screen with { Selected = TileGrid.IndexOfId(screen, selId, screen.Selected) };
            }

            selId = TileGrid.ItemAt(screen, screen.Selected)?.Id;
            ctx.Renderer.RenderTileScreen(screen, ctx.GetCurrentRenderOptions());

            // The page may be up over a site or the reader, where a digit starts a count: here
            // it jumps to a tile. Screens opened from the page (log, settings, help) take it back.
            ctx.NavigationService.TilePageUp = true;

            inputTask ??= RoutineEditorHandler.TakeParked(ctx) ?? ctx.InputHandler.WaitForInputAsync(ct);
            var wake = new List<Task> { inputTask, wakeUp };
            if (all.Any(s => !s.IsFinished))
            {
                wake.Add(Task.Delay(TimeSpan.FromSeconds(1), ct));
            }

            try
            {
                await Task.WhenAny(wake).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (!inputTask.IsCompleted)
            {
                // The page repaints as the narration moves on; a live page follows its stage.
                if (view is { IsFinished: false } && selId is not null && selId.StartsWith("stage:", StringComparison.Ordinal))
                {
                    selId = null;
                }

                continue;
            }

            var command = await inputTask.ConfigureAwait(false);
            inputTask = null;
            status = null;
            ctx.NavigationService.TilePageUp = false;
            var key = command.RawKeyChar;
            var activate = command.Type == CommandType.ActivateLink;

            if (command.Type == CommandType.ShowHelp)
            {
                await TileHelp.ShowAsync(ctx, "Audio", HelpKeys(view), ct).ConfigureAwait(false);
                continue;
            }

            if (command.Type is CommandType.GoBack or CommandType.Quit || command.Type == CommandType.RestorePodcastModal)
            {
                var own = all.FirstOrDefault(s => s.IsLive) ?? all.FirstOrDefault();
                if (viewId is not null && view?.Id != own?.Id && command.Type != CommandType.RestorePodcastModal)
                {
                    // Back from one of the other sends to the page's own choice.
                    viewId = null;
                    selId = null;
                    continue;
                }

                return;
            }

            if (command.Type == CommandType.TerminalResized)
            {
                options = ctx.GetCurrentRenderOptions();
                continue;
            }

            if (key == 'l' || (activate && selId == "log"))
            {
                ctx.Renderer.HideLauncherPane();
                await LogViewerCommandHandler.HandleAsync(ctx, options, ct).ConfigureAwait(false);
                continue;
            }

            if (key is >= '1' and <= '9' && command.Type != CommandType.JumpToIndex)
            {
                selId = TileGrid.ItemAt(screen, TileGrid.Jump(screen, key.Value - '0'))?.Id;
                continue;
            }

            if (command.Type == CommandType.JumpToIndex)
            {
                selId = TileGrid.ItemAt(screen, TileGrid.Jump(screen, command.Count))?.Id;
                continue;
            }

            if (command.Type is CommandType.MoveLeft or CommandType.CollapseNode
                or CommandType.MoveRight or CommandType.ExpandNode
                or CommandType.MoveUp or CommandType.MoveDown)
            {
                var moveType = command.Type switch
                {
                    CommandType.CollapseNode => CommandType.MoveLeft,
                    CommandType.ExpandNode => CommandType.MoveRight,
                    _ => command.Type,
                };
                selId = TileGrid.ItemAt(screen, TileGrid.Move(screen, moveType))?.Id;
                continue;
            }

            if (view is null)
            {
                continue;
            }

            if (activate && selId is not null && selId.StartsWith("send:", StringComparison.Ordinal)
                && Guid.TryParse(selId.AsSpan(5), out var otherId))
            {
                viewId = otherId;
                selId = null;
                continue;
            }

            if (!view.IsFinished)
            {
                var question = view.State == AudioSendState.Queued ? "Take it out of the line?" : "Stop narrating this?";
                if ((key == 'x' || command.Type == CommandType.CancelRun)
                    && await TileConfirm.AskAsync(ctx, screen, question, ct).ConfigureAwait(false))
                {
                    sends.Cancel(view.Id);
                    viewId = view.Id;
                    selId = null;
                }

                continue;
            }

            if (key == 'r' || (activate && selId == "again"))
            {
                var again = sends.Enqueue(view.Collection, view.Title);
                viewId = again.Id;
                selId = null;
            }
            else if (activate && selId == "fix" && AudioPage.Classify(view).RelevantSetupRow is { } row)
            {
                ctx.Renderer.HideLauncherPane();
                await SettingsCommandHandler.DispatchRowAsync(ctx, options, row, ct).ConfigureAwait(false);
                status = "Then send it again: r";
                selId = "again";
            }
            else if (activate && selId == "publishing")
            {
                var shown = view;
                var others = all;
                void Paint(string interim)
                {
                    var page = AudioPage.For(shown, others, 0, DateTimeOffset.Now, interim);
                    ctx.Renderer.RenderTileScreen(page with { Selected = TileGrid.IndexOfId(page, "publishing", 0) }, ctx.GetCurrentRenderOptions());
                }

                status = await PublishingSetup.OpenAsync(ctx, Paint, ct).ConfigureAwait(false) + " Then send it again: r";
            }
            else if (activate && selId is not null)
            {
                status = Activate(ctx, selId, view);
            }
        }
    }

    /// <summary>Enter on one of a finished episode's tiles; returns the line to show under the title, if any.</summary>
    private static string? Activate(CommandContext ctx, string id, AudioSend send)
    {
        var path = send.Result?.LocalFilePath;
        var feed = send.Result?.FeedUrl;
        switch (id)
        {
            case "play" when !string.IsNullOrWhiteSpace(path):
                SettingsCommandHandler.OpenExternal(path, ctx.Logger);
                return "Opening the episode…";
            case "copyFeed" when !string.IsNullOrWhiteSpace(feed):
                Osc52Clipboard.Copy(feed);
                return "Feed address copied";
            case "showFile" when !string.IsNullOrWhiteSpace(path):
                SettingsCommandHandler.OpenExternal(Path.GetDirectoryName(path) ?? path, ctx.Logger);
                return path;
            default:
                return null;
        }
    }

    private static IReadOnlyList<(string Key, string What)> HelpKeys(AudioSend? view)
    {
        if (view is { IsFinished: false })
        {
            return
            [
                ("X", view.State == AudioSendState.Queued ? "Take it out of the line" : "Stop narrating it"),
                ("ESC", "Back: it keeps going"),
                ("ENTER", "Open another send"),
                ("L", "Open the log"),
            ];
        }

        return
        [
            ("ENTER", "Do what is lit"),
            ("1-9", "Jump to a tile"),
            ("R", "Send it again"),
            ("L", "Open the log"),
            ("← ↑ ↓ →", "Move"),
            ("ESC", "Back"),
        ];
    }

    private sealed class Signal
    {
        private TaskCompletionSource _current = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Current => Volatile.Read(ref _current);

        /// <summary>Arms a fresh signal and returns the task that completes when a send next changes.</summary>
        public Task Reset()
        {
            var fresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _current, fresh);
            return fresh.Task;
        }
    }
}
