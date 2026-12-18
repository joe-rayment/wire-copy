// Licensed under the MIT License. See LICENSE in the repository root.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using WireCopy.Application.DTOs.Browser;
using WireCopy.Application.Interfaces.Browser;

namespace WireCopy.Infrastructure.Browser.Shell;

/// <summary>
/// Live connection to the desktop shell over the Unix-domain socket the shell exports via
/// WIRECOPY_SHELL_CHANNEL. One JSON object per line: requests are id-correlated
/// ({id, method, params} → {id, ok, result|error}); shell-pushed events carry {event, params}.
/// Connection loss is terminal for the channel: pending and future requests fail soft
/// (false/null) and the loss is logged once — the app keeps running as a plain terminal app.
/// </summary>
public sealed class ShellChannel : IShellChannel, IAsyncDisposable
{
    /// <summary>Environment variable carrying the shell's socket path.</summary>
    public const string EnvVar = "WIRECOPY_SHELL_CHANNEL";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    private readonly NetworkStream _stream;
    private readonly StreamWriter _writer;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement?>> _pending = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentQueue<string> _documents = new();
    private readonly object _endpointGate = new();
    private Task<string?>? _endpointTask;
    private string? _pageToRead;
    private long _nextId;
    private volatile bool _dead;

    private ShellChannel(Socket socket, ILogger logger)
    {
        _stream = new NetworkStream(socket, ownsSocket: true);
        _writer = new StreamWriter(_stream) { AutoFlush = true };
        _logger = logger;
        _ = Task.Run(() => ReadLoopAsync(_lifetime.Token));
    }

    /// <inheritdoc />
    public event Action<string>? ModeChanged;

    /// <inheritdoc />
    public event Action? DocumentsWaiting;

    /// <inheritdoc />
    public event Action? PageToReadWaiting;

    /// <inheritdoc />
    public event Action<PaneMetricsReport>? PaneMetricsReported;

    /// <inheritdoc />
    public bool IsConnected => !_dead;

    /// <summary>
    /// Connects to the socket named by <see cref="EnvVar"/>. Returns null (never throws) when
    /// the variable is absent — plain terminal mode — or when the connect fails.
    /// </summary>
    public static ShellChannel? TryConnectFromEnvironment(ILogger<ShellChannel> logger)
        => TryConnect(Environment.GetEnvironmentVariable(EnvVar), logger);

    /// <summary>Connects to an explicit socket path; null when the path is empty or unreachable.</summary>
    public static ShellChannel? TryConnect(string? socketPath, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(socketPath))
        {
            return null;
        }

        try
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Connect(new UnixDomainSocketEndPoint(socketPath));
            return new ShellChannel(socket, logger);
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            logger.LogWarning(ex, "Shell channel socket {Path} unreachable; continuing without a shell", socketPath);
            return null;
        }
    }

    /// <inheritdoc />
    public bool TryTakeDocument(out string path)
    {
        if (_documents.TryDequeue(out var next))
        {
            path = next;
            return true;
        }

        path = string.Empty;
        return false;
    }

    /// <inheritdoc />
    public bool TryTakePageToRead(out string url)
    {
        url = Interlocked.Exchange(ref _pageToRead, null) ?? string.Empty;
        return url.Length > 0;
    }

    /// <inheritdoc />
    public Task<string?> GetCdpEndpointAsync(CancellationToken cancellationToken = default)
    {
        lock (_endpointGate)
        {
            _endpointTask ??= HelloAsync();
            return _endpointTask;
        }

        async Task<string?> HelloAsync()
        {
            var result = await RequestAsync("hello", new { }).ConfigureAwait(false);
            return result?.TryGetProperty("cdpEndpoint", out var ep) == true ? ep.GetString() : null;
        }
    }

    /// <inheritdoc />
    public async Task<bool> SetPaneVisibleAsync(bool visible, CancellationToken cancellationToken = default)
        => await RequestAsync("setPane", new { visible }).ConfigureAwait(false) is not null;

    /// <inheritdoc />
    public async Task<bool> SetModeAsync(string mode, CancellationToken cancellationToken = default)
        => await RequestAsync("setMode", new { mode }).ConfigureAwait(false) is not null;

    /// <inheritdoc />
    public async Task<bool> CreatePageAsync(string tag, CancellationToken cancellationToken = default)
        => await RequestAsync("createPage", new { tag }).ConfigureAwait(false) is not null;

    /// <inheritdoc />
    public async Task<bool> NotifyResizeRenderedAsync(int cols, int rows, CancellationToken cancellationToken = default)
        => await RequestAsync("resized", new { cols, rows }).ConfigureAwait(false) is not null;

    /// <inheritdoc />
    public async Task SendUiModeAsync(string mode, string modeVariant, CancellationToken cancellationToken = default)
        => await RequestAsync("uiMode", new { mode, modeVariant }).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task SendThemeAsync(IReadOnlyDictionary<string, string>? palette, CancellationToken cancellationToken = default)
        => await RequestAsync("theme", new { palette }).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task SendLauncherStateAsync(bool visible, LauncherViewState? state, CancellationToken cancellationToken = default)
        => await RequestAsync("launcherState", new { visible, state }).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task SendLinkTreeStateAsync(bool visible, LinkTreeViewState? state, CancellationToken cancellationToken = default)
        => await RequestAsync("linkTreeState", new { visible, state }).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task SendRailStateAsync(bool summonable, KeyCue? cue, CancellationToken cancellationToken = default)
        => await RequestAsync("railState", new { summonable, cue }).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<ShellPickResult?> PickPathAsync(ShellPickRequest request, CancellationToken cancellationToken)
    {
        try
        {
            // The native dialog stays open as long as the person takes: no 5 s cap, only ct.
            var result = await RequestAsync(
                "pickPath",
                new
                {
                    title = request.Title,
                    message = request.Message,
                    buttonLabel = request.ButtonLabel,
                    defaultPath = request.DefaultPath,
                    kind = request.Kind,
                },
                waitIndefinitely: true,
                cancellationToken).ConfigureAwait(false);
            if (result is not { ValueKind: JsonValueKind.Object } r)
            {
                return null;
            }

            var canceled = r.TryGetProperty("canceled", out var c) && c.ValueKind == JsonValueKind.True;
            var path = r.TryGetProperty("path", out var pe) && pe.ValueKind == JsonValueKind.String ? pe.GetString() : null;
            return new ShellPickResult(canceled, path);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Shell pickPath failed");
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<IPAddress>?> LookUpAsync(string host, bool ownLookupOnly, CancellationToken cancellationToken)
    {
        try
        {
            // The browser answers when its lookup ends, which a silent name server stretches to a
            // minute: no 5 s cap, the caller decides how long it listens.
            var result = await RequestAsync("resolveHost", new { host, own = ownLookupOnly }, waitIndefinitely: true, cancellationToken).ConfigureAwait(false);
            if (result is not { ValueKind: JsonValueKind.Object } r || !r.TryGetProperty("resolved", out _))
            {
                return null;
            }

            var addresses = new List<IPAddress>();
            if (r.TryGetProperty("addresses", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in list.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.String && IPAddress.TryParse(entry.GetString(), out var address))
                    {
                        addresses.Add(address);
                    }
                }
            }

            return addresses;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Shell resolveHost failed");
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<bool> UseOtherLookupAsync(bool on, CancellationToken cancellationToken)
    {
        try
        {
            var result = await RequestAsync("otherLookup", new { on }, cancellationToken: cancellationToken).ConfigureAwait(false);
            return result is { ValueKind: JsonValueKind.Object } r
                && r.TryGetProperty("on", out var now)
                && (now.ValueKind == JsonValueKind.True) == on;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Shell otherLookup failed");
            return false;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _dead = true;
        await _lifetime.CancelAsync().ConfigureAwait(false);
        FailAllPending();
        try
        {
            await _writer.DisposeAsync().ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Socket already gone — nothing to flush.
        }

        _lifetime.Dispose();
        _writeLock.Dispose();
    }

    private static bool IsWebAddress(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private async Task<JsonElement?> RequestAsync(
        string method, object payload, bool waitIndefinitely = false, CancellationToken cancellationToken = default)
    {
        if (_dead)
        {
            return null;
        }

        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            var line = JsonSerializer.Serialize(new ShellRequest(id, method, payload), JsonOptions);
            await _writeLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await _writer.WriteLineAsync(line).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }

            var waitSw = System.Diagnostics.Stopwatch.StartNew();
            var timeout = waitIndefinitely ? Task.Delay(Timeout.Infinite, cancellationToken) : Task.Delay(RequestTimeout);
            var done = await Task.WhenAny(tcs.Task, timeout).ConfigureAwait(false);
            if (done != tcs.Task)
            {
                _logger.LogWarning("Shell channel request {Method} timed out", method);
                return null;
            }

            // workspace-7htl: shell round-trips run on the render/command loop — a slow
            // reply stalls resize dispatch, so make anything non-instant visible.
            if (waitSw.ElapsedMilliseconds >= 50)
            {
                _logger.LogInformation(
                    "[shell-timing] {Method} reply took {Ms}ms", method, waitSw.ElapsedMilliseconds);
            }

            return await tcs.Task.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            MarkDead(ex);
            return null;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task ReadLoopAsync(CancellationToken token)
    {
        using var reader = new StreamReader(_stream, leaveOpen: true);
        try
        {
            while (!token.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                if (line is null)
                {
                    break; // EOF: shell closed the socket.
                }

                if (line.Length == 0)
                {
                    continue;
                }

                Dispatch(line);
            }
        }
        catch (OperationCanceledException)
        {
            // Disposal.
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            MarkDead(ex);
            return;
        }

        MarkDead(exception: null);
    }

    private void Dispatch(string line)
    {
        JsonElement msg;
        try
        {
            msg = JsonSerializer.Deserialize<JsonElement>(line);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Shell channel sent an unparseable line");
            return;
        }

        if (msg.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out var id))
        {
            if (!_pending.TryRemove(id, out var tcs))
            {
                return;
            }

            var ok = msg.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
            if (!ok)
            {
                var error = msg.TryGetProperty("error", out var errEl) ? errEl.GetString() : "unknown";
                _logger.LogWarning("Shell channel request failed: {Error}", error);
                tcs.TrySetResult(null);
                return;
            }

            tcs.TrySetResult(msg.TryGetProperty("result", out var result) ? result.Clone() : default(JsonElement));
            return;
        }

        if (!msg.TryGetProperty("event", out var evEl) || !msg.TryGetProperty("params", out var p))
        {
            return;
        }

        var name = evEl.GetString();
        if (name == "mode" && p.TryGetProperty("mode", out var modeEl) && modeEl.GetString() is { } mode)
        {
            ModeChanged?.Invoke(mode);
        }
        else if (name == "openDocument" && p.TryGetProperty("paths", out var paths) && paths.ValueKind == JsonValueKind.Array)
        {
            // workspace-80vp3: files to read as documents. Never logged: a path can be sensitive.
            var any = false;
            foreach (var path in paths.EnumerateArray().Select(e => e.GetString()).Where(e => !string.IsNullOrEmpty(e)))
            {
                _documents.Enqueue(path!);
                any = true;
            }

            if (any)
            {
                DocumentsWaiting?.Invoke();
            }
        }
        else if (name == "paneMetrics")
        {
            try
            {
                if (p.Deserialize<PaneMetricsReport>(JsonOptions) is { Pane.Length: > 0 } report)
                {
                    PaneMetricsReported?.Invoke(report);
                }
            }
            catch (JsonException ex)
            {
                _logger.LogDebug(ex, "A pane's metrics report could not be read");
            }
        }
        else if (name == "readPage" && p.TryGetProperty("url", out var urlEl) && IsWebAddress(urlEl.GetString()))
        {
            // A page to read aloud. Never logged: what someone reads is their business.
            Interlocked.Exchange(ref _pageToRead, urlEl.GetString());
            PageToReadWaiting?.Invoke();
        }
    }

    private void MarkDead(Exception? exception)
    {
        if (_dead)
        {
            return;
        }

        _dead = true;
        _logger.LogWarning(exception, "Shell channel lost; continuing without a shell");
        FailAllPending();
    }

    private void FailAllPending()
    {
        foreach (var key in _pending.Keys)
        {
            if (_pending.TryRemove(key, out var tcs))
            {
                tcs.TrySetResult(null);
            }
        }
    }

    private sealed record ShellRequest(long Id, string Method, object Params);
}
