// Licensed under the MIT License. See LICENSE in the repository root.

using WireCopy.Application.DTOs.Scheduling;
using WireCopy.Domain.ValueObjects.Browser;

namespace WireCopy.Application.Interfaces.Scheduling;

/// <summary>
/// workspace-frpl.6 — unattended (no-TUI, still HEADFUL browser) "load a
/// homepage → extracted links + its saved
/// layout config" for the scheduler. Reuses the existing rendered-load path and
/// the durable config store; does NOT touch NavigationService or the foreground
/// page-access queue.
/// </summary>
public interface IUnattendedSectionLoader
{
    Task<UnattendedSectionLoad> LoadLinksAndConfigAsync(string sourceUrl, CancellationToken cancellationToken = default);
}

/// <summary>The links + matched config a scheduled step needs, plus the load classification.</summary>
public sealed record UnattendedSectionLoad
{
    public required LoadOutcome Outcome { get; init; }

    public IReadOnlyList<LinkInfo> Links { get; init; } = Array.Empty<LinkInfo>();

    public SiteHierarchyConfig? Config { get; init; }

    /// <summary>
    /// workspace-42q8.1: the post-redirect URL the links were actually extracted
    /// against (null when the load failed) — config resolution must be able to
    /// follow the same redirect the content did.
    /// </summary>
    public string? FinalUrl { get; init; }

    /// <summary>Short human reason when the load was not Ok.</summary>
    public string? FailureReason { get; init; }

    /// <summary>workspace-px75e: the rendered HTML the links came from (null when the load failed).</summary>
    public string? Html { get; init; }

    /// <summary>
    /// workspace-px75e: set when the page kept listing an earlier print edition than today's for as
    /// long as the run waits for it; the load is then not Ok and <see cref="FailureReason"/> says so.
    /// </summary>
    public DateOnly? StaleEdition { get; init; }
}
