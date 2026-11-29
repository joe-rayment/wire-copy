// <copyright file="PhoneTill.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using WireCopy.Infrastructure.BrowserExtension;

namespace WireCopy.Infrastructure.Phone;

/// <summary>
/// The till (workspace-20vcl): while the Collect screen is open, and only then, this
/// computer listens on its local-network address for the phone that was pointed at the
/// code on screen. The phone POSTs sealed pages one at a time; each one this computer can
/// open goes into the Reading List exactly as a page saved from the browser extension
/// does, and the answer tells the phone whether to delete its copy.
/// <para>
/// What keeps it small: the address is a private-range one, the path carries a token that
/// exists only in the on-screen code and only until the screen closes, the first phone to
/// present it owns the session, and nothing about a phone is ever stored. Answers carry no
/// title, address or text — they travel the local network in the clear.
/// </para>
/// </summary>
internal sealed class PhoneTill : IAsyncDisposable
{
    /// <summary>Largest envelope accepted.</summary>
    public const int MaxBodyBytes = 32 * 1024 * 1024;

    private readonly HttpListener _listener;
    private readonly TillIdentity _identity;
    private readonly IReadingListCapture _capture;
    private readonly ILogger _logger;
    private readonly string _guideHtml;
    private readonly string _token;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly HashSet<string> _takenIds = new(StringComparer.Ordinal);
    private readonly List<Arrival> _arrivals = [];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IPAddress? _owner;
    private Task? _loop;
    private int _notForThisComputer;
    private int _discarded;
    private bool _phoneSeen;

    private PhoneTill(HttpListener listener, TillIdentity identity, IReadingListCapture capture, ILogger logger, string guideHtml, string token, string codeText)
    {
        _listener = listener;
        _identity = identity;
        _capture = capture;
        _logger = logger;
        _guideHtml = guideHtml;
        _token = token;
        CodeText = codeText;
    }

    /// <summary>Gets the text of the on-screen code: where to send, the token, this computer's key and name.</summary>
    public string CodeText { get; }

    /// <summary>Gets this computer's name as the phone shows it.</summary>
    public string Name => _identity.Name;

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

    /// <summary>Opens the till on this computer's local-network address.</summary>
    /// <param name="identity">This computer.</param>
    /// <param name="capture">Where an opened page is saved: the Reading List.</param>
    /// <param name="logger">Log.</param>
    /// <param name="guideHtml">The page a phone's browser gets when its camera, not the shortcut, reads the code.</param>
    /// <param name="whyNot">One line saying why it could not open, when it could not.</param>
    /// <returns>The open till, or null.</returns>
    public static PhoneTill? TryOpen(TillIdentity identity, IReadingListCapture capture, ILogger logger, string guideHtml, out string? whyNot)
    {
        var address = TillAddress.Find();
        if (address is null)
        {
            whyNot = "This computer is not on a local network a phone could reach (no Wi-Fi or cable address)";
            return null;
        }

        var token = TillIdentity.Base32(RandomNumberGenerator.GetBytes(8))[..12];
        for (var attempt = 0; attempt < 5; attempt++)
        {
            int port;
            using (var probe = new TcpListener(address, 0))
            {
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
            }

            var listener = new HttpListener();
            listener.Prefixes.Add($"http://{address}:{port}/");
            try
            {
                listener.Start();
            }
            catch (Exception ex) when (ex is HttpListenerException or SocketException)
            {
                listener.Close();
                continue;
            }

            var code = $"HTTP://{address}:{port}/C/{token}/{identity.PublicKeyText}/{identity.Name}";
            var till = new PhoneTill(listener, identity, capture, logger, guideHtml, token, code);
            till._loop = Task.Run(till.ServeAsync);
            logger.LogInformation("Phone till open on the local network");
            whyNot = null;
            return till;
        }

        whyNot = "Could not open a port for the phone on this computer";
        return null;
    }

    /// <summary>What has happened since the till opened.</summary>
    /// <returns>A snapshot.</returns>
    public Snapshot Read()
    {
        lock (_gate)
        {
            return new Snapshot([.. _arrivals], _notForThisComputer, _discarded, _phoneSeen);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested)
        {
            return;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            _listener.Stop();
            _listener.Close();
        }
        catch (ObjectDisposedException)
        {
            // Already closed.
        }

        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
            {
                // The accept that was waiting ends when the listener stops.
            }
        }

        _stop.Dispose();
        _logger.LogInformation("Phone till closed");
    }

    private static async Task<byte[]?> ReadBodyAsync(HttpListenerRequest request, CancellationToken ct)
    {
        if (request.ContentLength64 > MaxBodyBytes)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await request.InputStream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes)
            {
                return null;
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), ct).ConfigureAwait(false);
        }

        return buffer.ToArray();
    }

    private static async Task ReplyAsync(HttpListenerResponse response, int status, string contentType, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        response.StatusCode = status;
        response.ContentType = contentType;
        response.ContentLength64 = bytes.Length;
        response.Headers["Cache-Control"] = "no-store";
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        response.Close();
    }

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return; // closed
            }

            try
            {
                await HandleAsync(context).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException or OperationCanceledException)
            {
                // The phone went away mid-request: nothing was taken, it will send again.
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Phone till: a request failed ({Kind})", ex.GetType().Name);
                try
                {
                    context.Response.Abort();
                }
                catch (ObjectDisposedException)
                {
                    // Already gone.
                }
            }
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;
        if (!HasToken(request.Url?.AbsolutePath))
        {
            response.StatusCode = 404;
            response.Close();
            return;
        }

        var remote = request.RemoteEndPoint?.Address;
        lock (_gate)
        {
            _owner ??= remote;
            if (remote is null || !remote.Equals(_owner))
            {
                remote = null;
            }
            else if (!_phoneSeen)
            {
                _phoneSeen = true;
                Signal();
            }
        }

        if (remote is null)
        {
            await ReplyAsync(response, 403, "text/plain; charset=utf-8", "ERROR another phone is already checking out here").ConfigureAwait(false);
            return;
        }

        if (request.Url!.AbsolutePath.EndsWith("/DONE", StringComparison.Ordinal))
        {
            await ReplyAsync(response, 200, "text/plain; charset=utf-8", Summary()).ConfigureAwait(false);
            return;
        }

        if (request.HttpMethod == "GET")
        {
            await ReplyAsync(response, 200, "text/html; charset=utf-8", _guideHtml).ConfigureAwait(false);
            return;
        }

        if (request.HttpMethod != "POST")
        {
            response.StatusCode = 405;
            response.Close();
            return;
        }

        var body = await ReadBodyAsync(request, _stop.Token).ConfigureAwait(false);
        if (body is null)
        {
            await ReplyAsync(response, 413, "text/plain; charset=utf-8", "ERROR too large").ConfigureAwait(false);
            return;
        }

        await ReplyAsync(response, 200, "text/plain; charset=utf-8", await TakeAsync(body).ConfigureAwait(false)).ConfigureAwait(false);
    }

    /// <summary>
    /// One envelope in, one line of plain text out — plain, so the shortcut needs no parsing:
    /// it deletes its copy when the answer begins with TAKEN. TAKEN means the page is in the
    /// Reading List, or it is addressed to this computer and can never be used by anyone.
    /// KEPT leaves it on the phone for a computer that can open it. ERROR: try again later.
    /// </summary>
    private async Task<string> TakeAsync(byte[] body)
    {
        var opened = PhoneEnvelope.TryOpen(body, _identity);
        switch (opened.Outcome)
        {
            case PhoneEnvelope.Outcome.Malformed:
                return "KEPT not-an-envelope";

            case PhoneEnvelope.Outcome.NotForThisComputer:
                lock (_gate)
                {
                    _notForThisComputer++;
                    Signal();
                }

                return "KEPT not-for-this-computer";

            case PhoneEnvelope.Outcome.Unusable:
                lock (_gate)
                {
                    _discarded++;
                    Signal();
                }

                return "TAKEN discarded";
        }

        var page = opened.Page!;
        lock (_gate)
        {
            if (_takenIds.Contains(opened.Id!))
            {
                return "TAKEN again"; // the phone missed the first answer
            }
        }

        try
        {
            var saved = await _capture.SaveAsync(page.Url, page.Title, page.Html, _stop.Token).ConfigureAwait(false);
            lock (_gate)
            {
                _takenIds.Add(opened.Id!);
                _arrivals.Add(new Arrival(saved.Title, saved.Words, saved.AlreadySaved));
                Signal();
            }

            _logger.LogInformation("Phone till: one page collected");
            return "TAKEN";
        }
        catch (ArgumentException)
        {
            // Not a web address: no computer can file it.
            lock (_gate)
            {
                _discarded++;
                Signal();
            }

            return "TAKEN discarded";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Phone till: a page could not be saved ({Kind}); it stays on the phone", ex.GetType().Name);
            return "ERROR could not save; kept on the phone";
        }
    }

    /// <summary>The one sentence the phone shows when a checkout ends. Counts only: no titles.</summary>
    private string Summary()
    {
        var now = Read();
        var sb = new StringBuilder();
        var n = now.Arrivals.Count;
        if (n == 0)
        {
            sb.Append("Nothing new was handed over");
        }
        else
        {
            sb.Append(n).Append(n == 1 ? " page" : " pages").Append(" handed to ").Append(Name).Append(" and deleted from this phone");
        }

        sb.Append('.');
        if (now.NotForThisComputer > 0)
        {
            sb.Append($" {now.NotForThisComputer} {(now.NotForThisComputer == 1 ? "stays" : "stay")} on the phone: sealed before this computer was known.");
        }

        if (now.Discarded > 0)
        {
            sb.Append($" {now.Discarded} could not be read and {(now.Discarded == 1 ? "was" : "were")} dropped.");
        }

        return sb.ToString();
    }

    private bool HasToken(string? path)
    {
        const string prefix = "/C/";
        if (path is null || !path.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = path.AsSpan(prefix.Length);
        var slash = rest.IndexOf('/');
        var candidate = slash < 0 ? rest : rest[..slash];
        return candidate.Length == _token.Length
            && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(candidate.ToString()), Encoding.ASCII.GetBytes(_token));
    }

    private void Signal()
    {
        var done = _changed;
        _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        done.TrySetResult();
    }

    /// <summary>One page that arrived.</summary>
    /// <param name="Title">Its title as filed.</param>
    /// <param name="Words">How many words of article were found in it.</param>
    /// <param name="AlreadySaved">True when the Reading List already had this address.</param>
    public sealed record Arrival(string Title, int Words, bool AlreadySaved);

    /// <summary>The till's state at one moment.</summary>
    /// <param name="Arrivals">Pages collected, in order.</param>
    /// <param name="NotForThisComputer">Envelopes sealed before this computer was known to the phone; they stay on the phone.</param>
    /// <param name="Discarded">Envelopes addressed here that could not be used; the phone drops them.</param>
    /// <param name="PhoneSeen">True once a phone has presented the token.</param>
    public sealed record Snapshot(IReadOnlyList<Arrival> Arrivals, int NotForThisComputer, int Discarded, bool PhoneSeen);
}
