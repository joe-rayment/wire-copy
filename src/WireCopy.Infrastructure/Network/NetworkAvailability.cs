// Licensed under the MIT License. See LICENSE in the repository root.

using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using WireCopy.Application.Interfaces.Browser;
using WireCopy.Application.Interfaces.Network;

namespace WireCopy.Infrastructure.Network;

/// <summary>
/// workspace-5i3dy — the availability check. On 11 Dec 2026 a VPN's name server stopped answering
/// while its tunnel kept carrying traffic: every page load waited 30 s and then said "Timeout". This
/// asks the same question a page load depends on (a name lookup by the browser the pages load in)
/// with a short patience, and separately whether a connection by address works, so the app can say
/// which it is.
/// <para>workspace-39bia — and it gives the app the second lookup other programs have. When names get
/// no answer but addresses connect, it switches the browser to a public lookup over HTTPS and says
/// so; while that is in use it keeps asking this computer's own lookup, and switches back the
/// moment it answers. Normal lookups are never sent anywhere new.</para>
/// </summary>
internal sealed class NetworkAvailability : INetworkAvailability
{
    /// <summary>A name that always exists, so one misspelt bookmark is not read as "lookups are down".</summary>
    private const string NeutralName = "example.com";

    private const int MaxNames = 3;

    /// <summary>A working lookup answers in milliseconds; a silent name server takes 30 s to give up.</summary>
    private static readonly TimeSpan LookupPatience = TimeSpan.FromSeconds(4);

    /// <summary>How long names are waited for alone before a connection by address is tried too.</summary>
    private static readonly TimeSpan QuietBeforeAddressProbe = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan ConnectPatience = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan RecheckEvery = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How often this computer's own lookup is asked again while the other one is in use. Each
    /// unanswered ask holds one of the browser's lookup threads for 30 s, so no more often than that.
    /// </summary>
    private static readonly TimeSpan OwnLookupAskedEvery = TimeSpan.FromSeconds(30);

    /// <summary>After the public lookup gave nothing although its addresses connect, how long before it is tried again.</summary>
    private static readonly TimeSpan OtherLookupTriedAgainAfter = TimeSpan.FromMinutes(5);

    /// <summary>Well-known addresses that accept connections from anywhere; no request is sent to them.</summary>
    private static readonly IPEndPoint[] AddressProbes =
    [
        new(IPAddress.Parse("1.1.1.1"), 443),
        new(IPAddress.Parse("8.8.8.8"), 443),
    ];

    private readonly ILogger<NetworkAvailability> _logger;
    private readonly IShellChannel? _shell;
    private readonly object _gate = new();
    private NetworkAvailabilityResult? _last;
    private string[] _lastNames = [NeutralName];
    private Task<NetworkAvailabilityResult>? _inFlight;
    private int _watching;
    private volatile bool _otherLookupOn;
    private DateTimeOffset _ownLookupAskedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _otherLookupGaveNothingAt = DateTimeOffset.MinValue;

    public NetworkAvailability(ILogger<NetworkAvailability> logger, IShellChannel? shell = null)
    {
        _logger = logger;
        _shell = shell;
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public NetworkAvailabilityResult? Last
    {
        get
        {
            lock (_gate)
            {
                return _last;
            }
        }
    }

    /// <inheritdoc />
    public Task<NetworkAvailabilityResult> CheckAsync(IEnumerable<string?>? urlsOrHosts = null, CancellationToken cancellationToken = default)
    {
        // One check at a time: a check can switch the browser's lookup, and two must not pull it both ways.
        // A caller that arrives while one runs gets that one's answer, a few seconds old at most.
        Task<NetworkAvailabilityResult> check;
        lock (_gate)
        {
            if (_inFlight is null || _inFlight.IsCompleted)
            {
                _inFlight = CheckOnceAsync(NamesToLookUp(urlsOrHosts));
            }

            check = _inFlight;
        }

        return check.WaitAsync(cancellationToken);
    }

    /// <summary>An address or this computer itself needs no lookup, so it says nothing about lookups.</summary>
    private static bool NeedsLookup(string host) =>
        !IPAddress.TryParse(host.Trim('[', ']'), out _)
        && !host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        && Uri.CheckHostName(host) == UriHostNameType.Dns;

    private static string[] NamesToLookUp(IEnumerable<string?>? urlsOrHosts)
    {
        var names = new List<string>();
        foreach (var entry in urlsOrHosts ?? [])
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            var host = Uri.TryCreate(entry, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host) ? uri.Host : entry.Trim();

            if (!NeedsLookup(host) || names.Contains(host, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            names.Add(host);
            if (names.Count == MaxNames - 1)
            {
                break;
            }
        }

        if (!names.Contains(NeutralName, StringComparer.OrdinalIgnoreCase))
        {
            names.Add(NeutralName);
        }

        return [.. names];
    }

    private static async Task<bool> ConnectsByAddressAsync()
    {
        using var patience = new CancellationTokenSource(ConnectPatience);
        var tries = AddressProbes.Select(endpoint => ConnectsAsync(endpoint, patience.Token)).ToList();
        while (tries.Count > 0)
        {
            var done = await Task.WhenAny(tries).ConfigureAwait(false);
            tries.Remove(done);
            if (await done.ConfigureAwait(false))
            {
                await patience.CancelAsync().ConfigureAwait(false);
                return true;
            }
        }

        return false;
    }

    private static async Task<bool> ConnectsAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
    {
        try
        {
            using var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }
    }

    private async Task<NetworkAvailabilityResult> CheckOnceAsync(string[] names)
    {
        // Off the caller's thread: the first await below may not yield, and the caller holds a lock.
        await Task.Yield();

        var verdict = await ProbeAsync(names).ConfigureAwait(false);
        var result = new NetworkAvailabilityResult(verdict, DateTimeOffset.UtcNow);

        NetworkAvailabilityResult? before;
        lock (_gate)
        {
            before = _last;
            _last = result;
            _lastNames = names;
        }

        if (verdict != NetworkVerdict.Ok)
        {
            KeepCheckingUntilOk();
        }

        if (before?.Verdict == verdict)
        {
            return result;
        }

        if (verdict != NetworkVerdict.Ok)
        {
            _logger.LogWarning("Availability check: {Detail:l}", result.Detail);
        }
        else if (before is null)
        {
            _logger.LogInformation("Availability check: website names resolve");
        }
        else if (before.Verdict == NetworkVerdict.OtherLookup)
        {
            _logger.LogInformation("Availability check: this computer answers website name lookups again; its own lookup is back in use");
        }
        else
        {
            _logger.LogInformation("Availability check: website names resolve again");
        }

        // The first good answer of a session changes nothing anyone is looking at.
        if (before is not null || verdict != NetworkVerdict.Ok)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return result;
    }

    private async Task<NetworkVerdict> ProbeAsync(string[] names)
    {
        if (_otherLookupOn)
        {
            return await ProbeWhileOnOtherLookupAsync(names).ConfigureAwait(false);
        }

        var verdict = await ProbeOwnLookupAsync(names).ConfigureAwait(false);
        if (verdict != NetworkVerdict.NamesNotAnswering
            || DateTimeOffset.UtcNow - _otherLookupGaveNothingAt < OtherLookupTriedAgainAfter
            || !await SwitchLookupAsync(toOther: true).ConfigureAwait(false))
        {
            return verdict;
        }

        // Names get no answer here and addresses connect: the 11 Dec state. The browser now asks the
        // public lookup instead.
        if (await AnswersAsync(names, ownLookupOnly: false).ConfigureAwait(false))
        {
            return NetworkVerdict.OtherLookup;
        }

        await GiveUpOtherLookupAsync().ConfigureAwait(false);
        return NetworkVerdict.NamesNotAnswering;
    }

    /// <summary>
    /// The public lookup gave nothing although its addresses connect: this computer's own is put back
    /// (a slow lookup still beats none) and the public one is left alone for a while, so the two are
    /// not flipped back and forth under a page that is loading.
    /// </summary>
    private async Task GiveUpOtherLookupAsync()
    {
        _otherLookupGaveNothingAt = DateTimeOffset.UtcNow;
        await SwitchLookupAsync(toOther: false).ConfigureAwait(false);
    }

    /// <summary>The check as it was before there was a second lookup: names with a short patience, and a connection by address.</summary>
    private async Task<NetworkVerdict> ProbeOwnLookupAsync(string[] names)
    {
        // The lookups are not cancelled when patience runs out: the system call cannot be interrupted,
        // and letting it finish costs nothing. A lookup never throws, so a late one leaves nothing behind.
        var lookups = names.Select(name => ResolvesAsync(name, ownLookupOnly: false)).ToArray();
        var patience = Task.Delay(LookupPatience);
        var quiet = Task.Delay(QuietBeforeAddressProbe);
        Task<bool>? connects = null;

        var pending = lookups.ToList();
        while (pending.Count > 0)
        {
            var waitFor = new List<Task>(pending) { patience };
            if (connects is null)
            {
                waitFor.Add(quiet);
            }

            var done = await Task.WhenAny(waitFor).ConfigureAwait(false);
            if (done == patience)
            {
                break;
            }

            if (done == quiet)
            {
                connects = ConnectsByAddressAsync();
                continue;
            }

            var lookup = (Task<bool>)done;
            pending.Remove(lookup);
            if (await lookup.ConfigureAwait(false))
            {
                return NetworkVerdict.Ok;
            }
        }

        connects ??= ConnectsByAddressAsync();
        return await connects.ConfigureAwait(false) ? NetworkVerdict.NamesNotAnswering : NetworkVerdict.NoConnection;
    }

    /// <summary>
    /// While the public lookup is in use: has this computer's own come back? Then it is used again.
    /// Otherwise, is the public one answering?
    /// </summary>
    private async Task<NetworkVerdict> ProbeWhileOnOtherLookupAsync(string[] names)
    {
        var other = AnswersAsync(names, ownLookupOnly: false);
        if (DateTimeOffset.UtcNow - _ownLookupAskedAt >= OwnLookupAskedEvery)
        {
            _ownLookupAskedAt = DateTimeOffset.UtcNow;
            if (await AnswersAsync([NeutralName], ownLookupOnly: true).ConfigureAwait(false)
                && await SwitchLookupAsync(toOther: false).ConfigureAwait(false))
            {
                return NetworkVerdict.Ok;
            }
        }

        if (await other.ConfigureAwait(false))
        {
            return NetworkVerdict.OtherLookup;
        }

        // With no connection at all nothing is lost by staying put: the public lookup resumes with the connection.
        if (!await ConnectsByAddressAsync().ConfigureAwait(false))
        {
            return NetworkVerdict.NoConnection;
        }

        await GiveUpOtherLookupAsync().ConfigureAwait(false);
        return NetworkVerdict.NamesNotAnswering;
    }

    /// <summary>Whether any of the names is looked up within the patience of a working lookup.</summary>
    private async Task<bool> AnswersAsync(string[] names, bool ownLookupOnly)
    {
        var patience = Task.Delay(LookupPatience);
        var pending = names.Select(name => ResolvesAsync(name, ownLookupOnly)).ToList();
        while (pending.Count > 0)
        {
            var waitFor = new List<Task>(pending) { patience };
            var done = await Task.WhenAny(waitFor).ConfigureAwait(false);
            if (done == patience)
            {
                return false;
            }

            var lookup = (Task<bool>)done;
            pending.Remove(lookup);
            if (await lookup.ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// One name, asked of the browser the pages load in when the app runs under its shell (its
    /// resolver is not always the system's), and of the system otherwise.
    /// </summary>
    private async Task<bool> ResolvesAsync(string name, bool ownLookupOnly)
    {
        try
        {
            // No token on either: the lookup cannot be interrupted. The caller stops waiting; it ends by itself.
            if (_shell is { IsConnected: true }
                && await _shell.LookUpAsync(name, ownLookupOnly, CancellationToken.None).ConfigureAwait(false) is { } inBrowser)
            {
                return inBrowser.Count > 0;
            }

            var addresses = await Dns.GetHostAddressesAsync(name, CancellationToken.None).ConfigureAwait(false);
            return addresses.Length > 0;
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Moves the browser to the public lookup or back. False when there is no browser to move, or it is switched off.</summary>
    private async Task<bool> SwitchLookupAsync(bool toOther)
    {
        if (_shell is not { IsConnected: true }
            || !await _shell.UseOtherLookupAsync(toOther, CancellationToken.None).ConfigureAwait(false))
        {
            // No browser to move, or the public lookup is switched off: not asked again at every check.
            if (toOther)
            {
                _otherLookupGaveNothingAt = DateTimeOffset.UtcNow;
            }

            return false;
        }

        _otherLookupOn = toOther;
        _ownLookupAskedAt = toOther ? DateTimeOffset.UtcNow : DateTimeOffset.MinValue;
        return true;
    }

    /// <summary>
    /// One background loop at a time re-asks until this computer's own lookup answers, so a notice
    /// clears by itself and the public lookup is given up as soon as it is not needed.
    /// </summary>
    private void KeepCheckingUntilOk()
    {
        if (Interlocked.Exchange(ref _watching, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(RecheckEvery).ConfigureAwait(false);
                    string[] names;
                    lock (_gate)
                    {
                        names = _lastNames;
                    }

                    var result = await CheckAsync(names).ConfigureAwait(false);
                    if (result.Verdict == NetworkVerdict.Ok)
                    {
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Availability re-check stopped");
            }

            Interlocked.Exchange(ref _watching, 0);

            // A check from elsewhere may have recorded a bad answer while this loop was on its way out.
            if (Last is { Verdict: not NetworkVerdict.Ok })
            {
                KeepCheckingUntilOk();
            }
        });
    }
}
