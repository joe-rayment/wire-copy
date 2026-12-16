// Licensed under the MIT License. See LICENSE in the repository root.

namespace WireCopy.Application.DTOs.Browser;

/// <summary>
/// Request to load a web page.
/// </summary>
public record PageLoadRequest
{
    private readonly int _timeoutMs = 30000;

    /// <summary>
    /// URL to load.
    /// </summary>
    public required string Url { get; init; }

    // Note: there is deliberately no Headless option — the browser is NEVER headless
    // (see BrowserSession.LaunchBrowserAsync, the single hardcoded-headful launch site).

    /// <summary>
    /// Maximum time to wait for page load (milliseconds).
    /// Clamped to [1000, 300000].
    /// </summary>
    public int TimeoutMs
    {
        get => _timeoutMs;
        init => _timeoutMs = Math.Clamp(value, 1000, 300000);
    }

    /// <summary>
    /// Whether to bypass the cache and force a fresh network fetch.
    /// </summary>
    public bool ForceRefresh { get; init; }

    /// <summary>
    /// Whether to skip the HTTP fetch and go straight to the browser.
    /// Used for known-paywalled domains where cookies are needed for authentication.
    /// </summary>
    public bool ForceBrowser { get; init; }

    /// <summary>
    /// Whether to prefer the browser over HTTP for the initial fetch attempt.
    /// When true, tries the browser first and falls back to HTTP on failure.
    /// When false (default), tries HTTP first and falls back to the browser.
    /// Unlike <see cref="ForceBrowser"/>, this still allows HTTP as a fallback.
    /// </summary>
    public bool PreferBrowser { get; init; }

    /// <summary>
    /// The page is loaded to be read aloud: the browser scrolls through it once before its
    /// text is taken, so text that only arrives as it is scrolled into view is there.
    /// </summary>
    public bool ReadThrough { get; init; }
}
