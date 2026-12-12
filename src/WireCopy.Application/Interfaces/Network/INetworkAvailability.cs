// Licensed under the MIT License. See LICENSE in the repository root.

namespace WireCopy.Application.Interfaces.Network;

/// <summary>What the availability check found about reaching websites from this computer.</summary>
public enum NetworkVerdict
{
    /// <summary>Website names are being looked up.</summary>
    Ok,

    /// <summary>
    /// This computer's own lookup gets no answer, so names are being looked up through a public
    /// service instead (workspace-39bia). Pages load.
    /// </summary>
    OtherLookup,

    /// <summary>The connection works by address, but name lookups get no answer.</summary>
    NamesNotAnswering,

    /// <summary>Neither a name lookup nor a connection by address works.</summary>
    NoConnection,
}

/// <summary>One result of the availability check (workspace-5i3dy).</summary>
/// <param name="Verdict">What was found.</param>
/// <param name="CheckedAt">When the check finished.</param>
public sealed record NetworkAvailabilityResult(NetworkVerdict Verdict, DateTimeOffset CheckedAt)
{
    /// <summary>Gets a value indicating whether websites can be reached, by this computer's lookup or the other one.</summary>
    public bool IsOk => Verdict is NetworkVerdict.Ok or NetworkVerdict.OtherLookup;

    /// <summary>
    /// Gets the one line a status slot shows while this computer's lookup is not answering; null when it is.
    /// "May not", never "won't" (workspace-uf0up): a load keeps trying for 30 s, and a lookup that
    /// comes back inside that time still loads the page. While the other lookup is in use the line
    /// says so (workspace-39bia): pages load, and the user is told whose lookup is answering.
    /// </summary>
    public string? Notice => Verdict switch
    {
        NetworkVerdict.OtherLookup => "This computer's name lookups aren't answering. Using a public one.",
        NetworkVerdict.NamesNotAnswering => "⚠ Website name lookups aren't answering. Pages may not load.",
        NetworkVerdict.NoConnection => "⚠ No internet connection. Pages may not load.",
        _ => null,
    };

    /// <summary>Gets what a load still in progress says it is waiting for; null when websites can be reached.</summary>
    public string? Waiting => Verdict switch
    {
        NetworkVerdict.NamesNotAnswering => "Waiting for a website name lookup that isn't answering.",
        NetworkVerdict.NoConnection => "Waiting for an internet connection.",
        _ => null,
    };

    /// <summary>Gets the reason a page did not load, short enough for the failure box; null when websites can be reached.</summary>
    public string? Reason => Verdict switch
    {
        NetworkVerdict.NamesNotAnswering => "This computer can't look up website names right now.",
        NetworkVerdict.NoConnection => "This computer has no internet connection right now.",
        _ => null,
    };

    /// <summary>Gets the full sentence for the log; null when websites can be reached.</summary>
    public string? Detail => Verdict switch
    {
        NetworkVerdict.OtherLookup =>
            "this computer is not answering website name lookups, though a connection by address works; "
            + "the app is looking names up through a public service over HTTPS until this computer answers again",
        NetworkVerdict.NamesNotAnswering =>
            "this computer is not answering website name lookups, though a connection by address works "
            + "(the name server it asks is silent, as happens with some VPNs on); pages may not load until it answers",
        NetworkVerdict.NoConnection => "this computer has no internet connection (no name lookup and no connection by address)",
        _ => null,
    };
}

/// <summary>
/// Checks whether this computer can reach websites, and tells a failed name lookup from a missing
/// connection (workspace-5i3dy). Used when the app loads, when a page load starts or fails, and in a
/// routine run's setup. When only the lookup is failing it switches the app to a public lookup and
/// back again when this computer's own answers (workspace-39bia).
/// </summary>
public interface INetworkAvailability
{
    /// <summary>Raised (on any thread) when the verdict changes.</summary>
    event EventHandler? Changed;

    /// <summary>Gets the most recent result, or null before the first check has finished.</summary>
    NetworkAvailabilityResult? Last { get; }

    /// <summary>
    /// Checks now. A result that is not <see cref="NetworkVerdict.Ok"/> keeps being re-checked in the
    /// background until it is, so <see cref="Last"/> and <see cref="Changed"/> follow a recovery.
    /// A check already under way is joined, not doubled.
    /// </summary>
    /// <param name="urlsOrHosts">Sites whose names to look up (URLs or bare hosts); a neutral name is always added.</param>
    /// <param name="cancellationToken">Stops the wait; the result so far is not recorded.</param>
    /// <returns>The result.</returns>
    Task<NetworkAvailabilityResult> CheckAsync(IEnumerable<string?>? urlsOrHosts = null, CancellationToken cancellationToken = default);

    /// <summary>Whether a load failure's text reads like network trouble: the browser's own error code, or a timeout.</summary>
    /// <param name="reason">The failure text.</param>
    /// <returns>True when the availability check is worth asking.</returns>
    static bool LooksLikeNetworkTrouble(string? reason) =>
        reason is not null
        && (reason.Contains("net::ERR_", StringComparison.OrdinalIgnoreCase) || reason.Contains("Timeout", StringComparison.OrdinalIgnoreCase));
}
