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
    private int _watching;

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
    public async Task<NetworkAvailabilityResult> CheckAsync(IEnumerable<string?>? urlsOrHosts = null, CancellationToken cancellationToken = default)
    {
        var result = await CheckOnceAsync(NamesToLookUp(urlsOrHosts), cancellationToken).ConfigureAwait(false);
        if (!result.IsOk)
        {
            KeepCheckingUntilOk();
        }

        return result;
    }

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

            // An address or this computer itself needs no lookup, so it says nothing about lookups.
            if (IPAddress.TryParse(host.Trim('[', ']'), out _)
                || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || Uri.CheckHostName(host) != UriHostNameType.Dns
                || names.Contains(host, StringComparer.OrdinalIgnoreCase))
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

    private static async Task<bool> ConnectsByAddressAsync(CancellationToken cancellationToken)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        patience.CancelAfter(ConnectPatience);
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

        cancellationToken.ThrowIfCancellationRequested();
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

    private async Task<NetworkAvailabilityResult> CheckOnceAsync(string[] names, CancellationToken cancellationToken)
    {
        var verdict = await ProbeAsync(names, cancellationToken).ConfigureAwait(false);
        var result = new NetworkAvailabilityResult(verdict, DateTimeOffset.UtcNow);

        NetworkAvailabilityResult? before;
        lock (_gate)
        {
            before = _last;
            _last = result;
            _lastNames = names;
        }

        if (before?.Verdict == verdict)
        {
            return result;
        }

        if (!result.IsOk)
        {
            _logger.LogWarning("Availability check: {Detail:l}", result.Detail);
        }
        else if (before is null)
        {
            _logger.LogInformation("Availability check: website names resolve");
        }
        else
        {
            _logger.LogInformation("Availability check: website names resolve again");
        }

        // The first good answer of a session changes nothing anyone is looking at.
        if (before is not null || !result.IsOk)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return result;
    }

    private async Task<NetworkVerdict> ProbeAsync(string[] names, CancellationToken cancellationToken)
    {
        // The lookups are not cancelled when patience runs out: the system call cannot be interrupted,
        // and letting it finish costs nothing. A lookup never throws, so a late one leaves nothing behind.
        var lookups = names.Select(ResolvesAsync).ToArray();
        var patience = Task.Delay(LookupPatience, cancellationToken);
        var quiet = Task.Delay(QuietBeforeAddressProbe, cancellationToken);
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
            cancellationToken.ThrowIfCancellationRequested();
            if (done == patience)
            {
                break;
            }

            if (done == quiet)
            {
                connects = ConnectsByAddressAsync(cancellationToken);
                continue;
            }

            var lookup = (Task<bool>)done;
            pending.Remove(lookup);
            if (await lookup.ConfigureAwait(false))
            {
                return NetworkVerdict.Ok;
            }
        }

        connects ??= ConnectsByAddressAsync(cancellationToken);
        return await connects.ConfigureAwait(false) ? NetworkVerdict.NamesNotAnswering : NetworkVerdict.NoConnection;
    }

    /// <summary>
    /// One name, asked of the browser the pages load in when the app runs under its shell (its
    /// resolver is not always the system's), and of the system otherwise.
    /// </summary>
    private async Task<bool> ResolvesAsync(string name)
    {
        try
        {
            // No token on either: the lookup cannot be interrupted. The caller stops waiting; it ends by itself.
            if (_shell is { IsConnected: true }
                && await _shell.ResolveHostAsync(name, CancellationToken.None).ConfigureAwait(false) is { } inBrowser)
            {
                return inBrowser;
            }

            var addresses = await Dns.GetHostAddressesAsync(name, CancellationToken.None).ConfigureAwait(false);
            return addresses.Length > 0;
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>One background loop at a time re-asks until the answer is good, so a notice clears by itself.</summary>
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

                    var result = await CheckOnceAsync(names, CancellationToken.None).ConfigureAwait(false);
                    if (result.IsOk)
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
            if (Last is { IsOk: false })
            {
                KeepCheckingUntilOk();
            }
        });
    }
}
