// <copyright file="PhoneInbox.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using Microsoft.Extensions.Logging;
using WireCopy.Application.Interfaces;
using WireCopy.Infrastructure.Browser;
using WireCopy.Infrastructure.BrowserExtension;

namespace WireCopy.Infrastructure.Phone;

/// <summary>
/// The inbox (workspace-20vcl.5): what AirDrop leaves in the Downloads folder is
/// collected. A file named <c>wirecopy-…</c> that holds a page sealed for this computer is
/// opened, filed in the Reading List exactly as a page saved from the browser button is,
/// and removed. A file sealed only for another computer is left where it is. Nothing else
/// in the folder is ever opened, and nothing here listens on a network.
/// </summary>
internal sealed class PhoneInbox : IDisposable
{
    /// <summary>Environment variable naming the folder to watch instead of Downloads.</summary>
    public const string OverrideVariable = "WIRECOPY_PHONE_INBOX";

    /// <summary>What the phone's Save shortcut names its files.</summary>
    public const string Prefix = "wirecopy-";

    private const long MaxFileBytes = 32L * 1024 * 1024;
    private static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(1);

    private readonly IReadingListCapture _capture;
    private readonly DatabaseReadySignal _databaseReady;
    private readonly NavigationService _navigation;
    private readonly ILogger<PhoneInbox> _logger;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly object _gate = new();
    private readonly List<Arrival> _arrivals = [];
    private readonly HashSet<string> _judged = new(StringComparer.Ordinal);
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TillIdentity? _identity;
    private FileSystemWatcher? _watcher;
    private Task? _loop;
    private int _leftForAnother;
    private int _discarded;
    private int _version;
    private string? _problem;

    /// <summary>Initializes a new instance of the <see cref="PhoneInbox"/> class.</summary>
    /// <param name="capture">Where an opened page is saved: the Reading List.</param>
    /// <param name="databaseReady">Released once the database can be written.</param>
    /// <param name="navigation">The status line.</param>
    /// <param name="logger">Log.</param>
    public PhoneInbox(
        IReadingListCapture capture,
        DatabaseReadySignal databaseReady,
        NavigationService navigation,
        ILogger<PhoneInbox> logger)
    {
        _capture = capture;
        _databaseReady = databaseReady;
        _navigation = navigation;
        _logger = logger;
        var pinned = Environment.GetEnvironmentVariable(OverrideVariable);
        Folder = !string.IsNullOrWhiteSpace(pinned)
            ? pinned
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    private enum Verdict
    {
        Passed,
        Collected,
        Left,
    }

    /// <summary>Gets the folder watched.</summary>
    public string Folder { get; }

    /// <summary>Gets the folder's name as a person says it.</summary>
    public string FolderName => Path.GetFileName(Folder.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } name ? name : Folder;

    /// <summary>
    /// Gets a number that changes whenever a page was filed, left or dropped, or a line was
    /// put in the status bar: what the screen behind should redraw for.
    /// </summary>
    public int Version => Volatile.Read(ref _version);

    /// <summary>Gets a task that completes the next time something arrives or changes.</summary>
    public Task Changed
    {
        get
        {
            lock (_gate)
            {
                return _changed.Task;
            }
        }
    }

    /// <summary>Starts watching, when this computer has already been used with a phone.</summary>
    /// <returns>True when the inbox is running.</returns>
    public bool StartIfInUse() => File.Exists(TillIdentity.DefaultPath()) && Start();

    /// <summary>Starts watching the folder. Safe to call again: the second call looks once more.</summary>
    /// <returns>True when the inbox is running.</returns>
    public bool Start()
    {
        lock (_gate)
        {
            if (_loop is not null)
            {
                Poke();
                return true;
            }

            try
            {
                _identity = TillIdentity.LoadOrCreate(TillIdentity.DefaultPath(), Environment.MachineName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _problem = "Could not read this computer's key for the phone";
                return false;
            }

            _watcher = TryWatch();
            _loop = Task.Run(RunAsync);
            return true;
        }
    }

    /// <summary>What has happened since the app started.</summary>
    /// <returns>A snapshot.</returns>
    public Snapshot Read()
    {
        lock (_gate)
        {
            return new Snapshot([.. _arrivals], _leftForAnother, _discarded, _problem);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_stop.IsCancellationRequested)
        {
            return;
        }

        _stop.Cancel();
        _watcher?.Dispose();
        _identity?.Dispose();
        _wake.Dispose();
        _stop.Dispose();
    }

    private FileSystemWatcher? TryWatch()
    {
        try
        {
            if (!Directory.Exists(Folder))
            {
                return null;
            }

            var watcher = new FileSystemWatcher(Folder)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                IncludeSubdirectories = false,
            };
            watcher.Created += (_, _) => Poke();
            watcher.Changed += (_, _) => Poke();
            watcher.Renamed += (_, _) => Poke();
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
        {
            // No watcher: the poll below still finds what arrives, a few seconds later.
            return null;
        }
    }

    private void Poke()
    {
        try
        {
            if (_wake.CurrentCount == 0)
            {
                _wake.Release();
            }
        }
        catch (Exception ex) when (ex is SemaphoreFullException or ObjectDisposedException)
        {
            // Already awake, or shutting down.
        }
    }

    private async Task RunAsync()
    {
        var ct = _stop.Token;
        try
        {
            await _databaseReady.WaitAsync(ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                await SweepAsync(ct).ConfigureAwait(false);
                if (await _wake.WaitAsync(PollEvery, ct).ConfigureAwait(false))
                {
                    // Something landed: give the sender a moment to finish writing it.
                    await Task.Delay(Settle, ct).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // The app is closing.
        }
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        List<FileInfo> files;
        try
        {
            if (!Directory.Exists(Folder))
            {
                return;
            }

            files = new DirectoryInfo(Folder)
                .EnumerateFiles()
                .Where(file => file.Name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(file => file.Name, StringComparer.Ordinal)
                .ToList();
            SetProblem(null);
        }
        catch (UnauthorizedAccessException)
        {
            SetProblem($"Wire Copy is not allowed to read {FolderName}: pages from your phone stay there");
            return;
        }
        catch (IOException)
        {
            return;
        }

        var collected = 0;
        var left = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var verdict = await TakeAsync(file, ct).ConfigureAwait(false);
            collected += verdict == Verdict.Collected ? 1 : 0;
            left += verdict == Verdict.Left ? 1 : 0;
        }

        if (collected > 0)
        {
            _logger.LogInformation("Phone inbox: {Count} page(s) collected", collected);
            _navigation.SetStatusMessage(
                $"{collected} {(collected == 1 ? "page" : "pages")} collected from your phone — in the Reading List",
                TimeSpan.FromSeconds(8));
            Interlocked.Increment(ref _version);
        }
        else if (left > 0)
        {
            _navigation.SetStatusMessage(
                $"{left} {(left == 1 ? "page" : "pages")} from your phone {(left == 1 ? "is" : "are")} sealed for another computer — left in {FolderName}",
                TimeSpan.FromSeconds(8));
            Interlocked.Increment(ref _version);
        }
    }

    /// <summary>
    /// One file: collected and removed, dropped and removed, left for another computer, or
    /// passed over (not ours to judge yet, or already judged).
    /// </summary>
    private async Task<Verdict> TakeAsync(FileInfo file, CancellationToken ct)
    {
        byte[] body;
        string stamp;
        try
        {
            file.Refresh();
            if (!file.Exists || file.Length == 0 || file.Length > MaxFileBytes
                || DateTime.UtcNow - file.LastWriteTimeUtc < Settle)
            {
                return Verdict.Passed; // still arriving, or not something the phone made
            }

            stamp = $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
            lock (_gate)
            {
                if (_judged.Contains(stamp))
                {
                    return Verdict.Passed;
                }
            }

            body = await File.ReadAllBytesAsync(file.FullName, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Verdict.Passed; // looked at again on the next sweep
        }

        var opened = PhoneEnvelope.TryOpen(body, _identity!);
        switch (opened.Outcome)
        {
            case PhoneEnvelope.Outcome.Malformed:
                Judged(stamp); // not a sealed page (or not all of one): left alone until it changes
                return Verdict.Passed;

            case PhoneEnvelope.Outcome.NotForThisComputer:
                Judged(stamp);
                lock (_gate)
                {
                    _leftForAnother++;
                    Signal();
                }

                return Verdict.Left;

            case PhoneEnvelope.Outcome.Unusable:
                Remove(file, stamp);
                lock (_gate)
                {
                    _discarded++;
                    Signal();
                }

                return Verdict.Passed;
        }

        var page = opened.Page!;
        try
        {
            var saved = await _capture.SaveAsync(page.Url, page.Title, page.Html, ct).ConfigureAwait(false);
            Remove(file, stamp);
            lock (_gate)
            {
                _arrivals.Add(new Arrival(saved.Title, saved.AlreadySaved));
                Signal();
            }

            return Verdict.Collected;
        }
        catch (ArgumentException)
        {
            // Not a web address: no computer can file it.
            Remove(file, stamp);
            lock (_gate)
            {
                _discarded++;
                Signal();
            }

            return Verdict.Passed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Phone inbox: a page could not be saved ({Kind}); it stays in the folder", ex.GetType().Name);
            return Verdict.Passed;
        }
    }

    private void Remove(FileInfo file, string stamp)
    {
        try
        {
            file.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Filed, but the file would not go: do not file it again on every sweep.
            Judged(stamp);
            SetProblem($"Wire Copy could not remove a collected file from {FolderName}");
        }
    }

    private void Judged(string stamp)
    {
        lock (_gate)
        {
            _judged.Add(stamp);
        }
    }

    private void SetProblem(string? problem)
    {
        lock (_gate)
        {
            if (string.Equals(_problem, problem, StringComparison.Ordinal))
            {
                return;
            }

            _problem = problem;
            Signal();
        }

        if (problem is not null)
        {
            _logger.LogWarning("Phone inbox: the folder could not be used");
            _navigation.SetStatusMessage(problem, TimeSpan.FromSeconds(10));
            Interlocked.Increment(ref _version);
        }
    }

    private void Signal()
    {
        var done = _changed;
        _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Increment(ref _version);
        done.TrySetResult();
    }

    /// <summary>One page that arrived.</summary>
    /// <param name="Title">Its title as filed.</param>
    /// <param name="AlreadySaved">True when the Reading List already had this address.</param>
    public sealed record Arrival(string Title, bool AlreadySaved);

    /// <summary>The inbox's state at one moment.</summary>
    /// <param name="Arrivals">Pages collected since the app started, in order.</param>
    /// <param name="LeftForAnother">Files sealed only for another computer, left in the folder.</param>
    /// <param name="Discarded">Files sealed for this computer that could not be read, removed.</param>
    /// <param name="Problem">One line saying why the folder cannot be used, when it cannot.</param>
    public sealed record Snapshot(IReadOnlyList<Arrival> Arrivals, int LeftForAnother, int Discarded, string? Problem);
}
