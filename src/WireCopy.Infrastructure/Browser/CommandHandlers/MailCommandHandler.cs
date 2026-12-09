// Licensed under the MIT License. See LICENSE in the repository root.

using Microsoft.Extensions.DependencyInjection;
using WireCopy.Application.DTOs.Browser;
using WireCopy.Application.Interfaces;
using WireCopy.Infrastructure.Browser.Themes;
using WireCopy.Infrastructure.Browser.UI.Components;
using WireCopy.Infrastructure.Mail;

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>
/// workspace-ja1oc — the Mail page's keys. <c>g m</c> (and <c>:mail</c>) opens it; <c>s</c>
/// takes the mail account in a form whose password field shows nothing; <c>c</c> looks at the
/// mailbox now. The page redraws by itself while it is up: a message that arrives, or a look
/// that fails, shows without a key being pressed.
/// </summary>
internal static class MailCommandHandler
{
    private const string AddressField = "Mail address";
    private const string PasswordField = "Password";
    private const string ServerField = "Mail server";
    private const string FolderField = "Folder";
    private const string OnlyFromField = "Only from";

    /// <summary>How often an idle page redraws, so "looked 3 min ago" stays true.</summary>
    private static readonly TimeSpan IdleRedraw = TimeSpan.FromSeconds(30);

    /// <summary>How long a line about what the user just did stays up when nothing else is pressed.</summary>
    private static readonly TimeSpan NoteStays = TimeSpan.FromSeconds(8);

    /// <summary>Opens the Mail page. Returns when the user leaves it; the caller repaints its own view.</summary>
    /// <param name="ctx">The command context.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public static async Task OpenPageAsync(CommandContext ctx, CancellationToken ct)
    {
        using var scope = ctx.ScopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<MailStore>();
        var collector = scope.ServiceProvider.GetRequiredService<MailCollector>();
        var settings = scope.ServiceProvider.GetRequiredService<IUserSettingsStore>();
        var signal = new Signal();
        void OnChanged(object? sender, EventArgs e) => signal.Current.TrySetResult();
        store.Changed += OnChanged;
        collector.Changed += OnChanged;
        try
        {
            await PageLoopAsync(ctx, scope.ServiceProvider, store, collector, settings, signal, ct).ConfigureAwait(false);
        }
        finally
        {
            ctx.NavigationService.TilePageUp = false;
            store.Changed -= OnChanged;
            collector.Changed -= OnChanged;
            store.MarkAllSeen();
        }
    }

    private static async Task PageLoopAsync(
        CommandContext ctx,
        IServiceProvider services,
        MailStore store,
        MailCollector collector,
        IUserSettingsStore settings,
        Signal signal,
        CancellationToken ct)
    {
        Task<NavigationCommand>? inputTask = null;
        string? note = null;
        MailStatus? lookNoteFrom = null; // the status when a note about a look was put up; the note goes when that look is over
        string? noteShown = null;
        var noteSince = DateTimeOffset.MinValue;
        string? selId = null;

        // Draws the page as it stands now and returns what was drawn.
        (TileScreen Screen, MailStatus Status) Paint()
        {
            var status = StatusOf(collector, settings);
            var options = ctx.GetCurrentRenderOptions();
            var screen = MailPage.For(store.Items(), status, note, DateTimeOffset.Now, options);
            screen = screen with { Selected = TileGrid.IndexOfId(screen, selId, Math.Clamp(screen.Selected, 0, Math.Max(0, screen.Cells.Count - 1))) };

            // At the top of the list the cursor stays at the top, so mail that arrives is lit and
            // in view. Anywhere else it stays on the mail the user chose, wherever that moves to.
            selId = screen.Selected == 0 ? null : TileGrid.ItemAt(screen, screen.Selected)?.Id;
            ctx.Renderer.RenderTileScreen(screen, options);
            return (screen, status);
        }

        while (!ct.IsCancellationRequested)
        {
            var wakeUp = signal.Reset();
            if (lookNoteFrom is not null && !ReferenceEquals(collector.Status, lookNoteFrom) && !collector.Status.Checking)
            {
                // The look the note announced is over: the line under the title now says how it went.
                note = null;
                lookNoteFrom = null;
            }

            // A line about what was just done is not left standing for the rest of the session.
            if (!ReferenceEquals(note, noteShown))
            {
                noteShown = note;
                noteSince = DateTimeOffset.Now;
            }
            else if (note is not null && lookNoteFrom is null && DateTimeOffset.Now - noteSince >= NoteStays)
            {
                note = null;
                noteShown = null;
            }

            var (screen, status) = Paint();

            // The page may be up over a site or the reader, where a digit starts a count: here it jumps to a tile.
            ctx.NavigationService.TilePageUp = true;

            inputTask ??= RoutineEditorHandler.TakeParked(ctx) ?? ctx.InputHandler.WaitForInputAsync(ct);
            using (var tick = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                try
                {
                    var redrawIn = note is not null ? NoteStays : IdleRedraw;
                    if (status.Checking)
                    {
                        redrawIn = TimeSpan.FromSeconds(1);
                    }

                    await Task.WhenAny(inputTask, wakeUp, Task.Delay(redrawIn, tick.Token)).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                finally
                {
                    await tick.CancelAsync().ConfigureAwait(false);
                }
            }

            if (!inputTask.IsCompleted)
            {
                continue; // something arrived, a look ended, or the clock moved on: redraw
            }

            var command = await inputTask.ConfigureAwait(false);
            inputTask = null;
            note = null;
            lookNoteFrom = null;
            ctx.NavigationService.TilePageUp = false;
            var key = command.RawKeyChar;

            if (command.Type == CommandType.ShowHelp)
            {
                await TileHelp.ShowAsync(ctx, "Mail", MailPage.HelpKeys(), ct).ConfigureAwait(false);
                continue;
            }

            if (command.Type is CommandType.GoBack or CommandType.Quit or CommandType.OpenMail)
            {
                return;
            }

            if (command.Type == CommandType.RestorePodcastModal)
            {
                // Shift+P: mail sent to audio is in the same line as everything else, and that page shows the line.
                await AudioCommandHandler.OpenPageAsync(ctx, ctx.GetCurrentRenderOptions(), ct).ConfigureAwait(false);
                continue;
            }

            if (command.Type == CommandType.GeneratePodcast || key is 'p')
            {
                var lit = TileGrid.ItemAt(screen, screen.Selected)?.Id is { } litId ? store.Find(litId) : null;
                note = await SendToAudioAsync(
                    ctx,
                    services,
                    lit,
                    say =>
                    {
                        note = say;
                        Paint();
                    },
                    ct).ConfigureAwait(false);
                continue;
            }

            if (command.Type == CommandType.TerminalResized)
            {
                continue; // the next pass draws at the new size
            }

            if (key is 's' or 'S')
            {
                ctx.Renderer.HideLauncherPane();
                if (await SetUpAsync(ctx, settings, ct).ConfigureAwait(false))
                {
                    lookNoteFrom = collector.Status;
                    collector.CheckNow();
                    note = "Saved. Signing in…";
                }

                Console.Write("\x1b[2J\x1b[H");
                continue;
            }

            if (key is 'c' or 'C')
            {
                if (status.SetUp)
                {
                    lookNoteFrom = collector.Status;
                    collector.CheckNow();
                    note = "Looking at the mailbox…";
                }
                else
                {
                    note = "There is no mail account yet: press s";
                }

                continue;
            }

            if (key is >= '1' and <= '9' && command.Type != CommandType.JumpToIndex)
            {
                selId = TileGrid.ItemAt(screen, TileGrid.Jump(screen, key.Value - '0'))?.Id;
                continue;
            }

            switch (command.Type)
            {
                case CommandType.JumpToIndex:
                    selId = TileGrid.ItemAt(screen, TileGrid.Jump(screen, command.Count))?.Id;
                    break;
                case CommandType.MoveUp or CommandType.MoveDown:
                    selId = TileGrid.ItemAt(screen, TileGrid.Move(screen, command.Type))?.Id;
                    break;
                default:
                    break;
            }
        }
    }

    /// <summary>
    /// What the page says about reading mail. The collector only learns of an account when it
    /// next looks, so "is one set up" is always asked of the settings themselves.
    /// </summary>
    private static MailStatus StatusOf(MailCollector collector, IUserSettingsStore settings)
    {
        var status = collector.Status;
        var account = MailAccount.Load(settings);
        if (account is null)
        {
            return new MailStatus();
        }

        return status.SetUp ? status : status with { SetUp = true, Watching = $"{account.Address} · {account.Folder}" };
    }

    /// <summary>
    /// <c>p</c> on a mail: sends it to audio again, through the same cost question as every other
    /// <c>p</c>. Returns the line the page says about it.
    /// </summary>
    private static async Task<string> SendToAudioAsync(CommandContext ctx, IServiceProvider services, MailItem? item, Action<string> say, CancellationToken ct)
    {
        if (item is null)
        {
            return "There is no mail here to send to audio yet";
        }

        if (item.Audio == MailAudioState.NotTaken)
        {
            return "This mail was left alone: none of its words were kept, so there is nothing to narrate";
        }

        var audio = services.GetRequiredService<MailAudio>();
        var words = audio.WordsToRead(item);
        if (words < audio.MinimumWords)
        {
            return $"Too short to read aloud: {words} words, and the least is {audio.MinimumWords}";
        }

        var list = MailAudio.ListFor(item);
        if (services.GetRequiredService<AudioSends>().Pending(list) is { } pending)
        {
            return pending.IsLive ? $"Already being narrated · {AudioText.PageKey} shows it" : $"Already in line to be narrated · {AudioText.PageKey} shows it";
        }

        if (AudioCommandHandler.CostMayMatter(services, list))
        {
            say("Working out what it will cost…");
            var question = await AudioCommandHandler.CostQuestionAsync(services, list, ctx.Logger, ct).ConfigureAwait(false);
            if (question is not null)
            {
                say(question);
                if (!await AudioCommandHandler.AnsweredYesAsync(ctx, ct).ConfigureAwait(false))
                {
                    return "Not sent to audio";
                }
            }
        }

        return audio.Send(item) is null
            ? "Not sent to audio"
            : $"♫ Sent to audio · {AudioText.PageKey} shows it";
    }

    /// <summary>The account form. Returns true when an account was saved.</summary>
    private static async Task<bool> SetUpAsync(CommandContext ctx, IUserSettingsStore settings, CancellationToken ct)
    {
        var current = MailAccount.Load(settings);
        var hasPassword = !string.IsNullOrEmpty(settings.Get(MailAccount.PasswordKey));

        // The form is drawn at most 60 columns wide. A description has 56 of them and a subtitle
        // has 60. Longer explanations go in the help line under the field, which wraps.
        var steps = new List<WizardStep>
        {
            new()
            {
                Title = "Mail account",
                Description = "Wire Copy reads this mailbox. It never changes mail.",
                Fields =
                [
                    new FormFieldConfig
                    {
                        Label = AddressField,
                        Subtitle = "The address you will forward newsletters to",
                        Placeholder = "you@gmail.com",
                        InitialValue = current?.Address ?? settings.Get(MailAccount.AddressKey),
                        Validate = v => v.Trim().Length < 3 || !v.Contains('@', StringComparison.Ordinal) ? "Type the whole mail address" : null,
                    },
                    new FormFieldConfig
                    {
                        Label = PasswordField,
                        Subtitle = "Gmail and iCloud: an app password, not your normal one",
                        HelpText = (hasPassword ? "Enter keeps the saved one. " : string.Empty)
                            + "An app password is made at Google Account, Security, App passwords; for iCloud at account.apple.com, Sign-In and Security.",
                        IsSecret = true,
                        AllowEmpty = hasPassword,
                        Validate = v => v.Length == 0 && !hasPassword ? "Type the password" : null,
                    },
                    new FormFieldConfig
                    {
                        Label = ServerField,
                        Subtitle = "Leave empty for Gmail, iCloud, Fastmail, Yahoo and AOL",
                        Placeholder = "imap.example.com",
                        HelpText = "Any other provider: the name its help pages give as the IMAP server.",
                        AllowEmpty = true,
                        InitialValue = current is null || MailAccount.ServerFor(current.Address) == current.ServerText() ? null : current.ServerText(),
                    },
                ],
                OnValidateAsync = values => Task.FromResult(
                    values[ServerField].Trim().Length == 0 && MailAccount.ServerFor(values[AddressField]) is null
                        ? "Wire Copy does not know this provider's mail server: type its name (the provider's help calls it the IMAP server)"
                        : null),
            },
            new()
            {
                Title = "What to take",
                Description = "New mail is taken. What is already there is left alone.",
                Fields =
                [
                    new FormFieldConfig
                    {
                        Label = FolderField,
                        Subtitle = "A Gmail label is a folder: name one to take only its mail",
                        InitialValue = current?.Folder ?? MailAccount.DefaultFolder,
                    },
                    new FormFieldConfig
                    {
                        Label = OnlyFromField,
                        Subtitle = "Take mail from these senders only; empty takes anyone's",
                        Placeholder = "you@gmail.com",
                        HelpText = "Commas between addresses. Left empty in an everyday inbox, every new message is taken: name a label above, or your own address here.",
                        AllowEmpty = true,
                        InitialValue = current is { OnlyFrom.Count: > 0 } ? string.Join(", ", current.OnlyFrom) : null,
                        MaxLength = 400,
                    },
                ],
            },
        };

        var palette = BuiltInThemes.Get(ctx.ThemeProvider.CurrentTheme);
        var values = await WizardRunner.RunAsync(ctx.InputHandler, steps, palette, ct).ConfigureAwait(false);
        if (values is null)
        {
            return false;
        }

        MailAccount.Save(
            settings,
            values[AddressField],
            values[PasswordField],
            values[ServerField],
            values[FolderField],
            values[OnlyFromField]);
        return MailAccount.Load(settings) is not null;
    }

    private sealed class Signal
    {
        private TaskCompletionSource _current = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Current => Volatile.Read(ref _current);

        /// <summary>Arms a fresh signal and returns the task that completes when mail next changes.</summary>
        public Task Reset()
        {
            var fresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _current, fresh);
            return fresh.Task;
        }
    }
}
