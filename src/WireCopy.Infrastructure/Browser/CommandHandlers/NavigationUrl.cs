// Licensed under the MIT License. See LICENSE in the repository root.

namespace WireCopy.Infrastructure.Browser.CommandHandlers;

/// <summary>
/// workspace-khpe.3: shared normalize-and-validate step for user-typed
/// navigation targets (the ':open' command argument and the launcher's 'o'
/// URL bar). Bare input gets an https:// scheme, then the result must parse as
/// a well-formed absolute http/https URL — otherwise navigation is rejected
/// with a clear message instead of failing later as an opaque load error.
/// </summary>
internal static class NavigationUrl
{
    /// <summary>
    /// Normalizes <paramref name="input"/> into an absolute http(s) URL.
    /// Returns false with a human-readable <paramref name="error"/> when the
    /// input is blank, contains characters that don't form a valid URL (spaces,
    /// control characters, an empty host), or carries a non-http(s) scheme.
    /// </summary>
    public static bool TryNormalize(string? input, out string url, out string error)
    {
        url = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(input))
        {
            error = "Enter a URL to open";
            return false;
        }

        // workspace-80vp3: a file on this computer is never turned into a web address (the
        // path would be fetched, logged and cached as one). Where a document can be opened
        // the caller asks TryLocalFile first; everywhere else it is refused here.
        if (TryLocalFile(input, out _))
        {
            error = "That is a file on this computer, not a web address";
            return false;
        }

        var candidate = input.Trim();
        if (!candidate.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !candidate.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            candidate = "https://" + candidate;
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            error = $"Not a valid URL: {input.Trim()}";
            return false;
        }

        url = candidate;
        return true;
    }

    /// <summary>
    /// workspace-80vp3: true when what was typed where an address is expected names a file on
    /// this computer — a <c>file:</c> address, or a full path (or <c>~/…</c>) that exists.
    /// Such input is opened as a private document, never as a web page.
    /// </summary>
    public static bool TryLocalFile(string? input, out string path)
    {
        path = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var text = input.Trim().Trim('"', '\'');
        try
        {
            if (text.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || !uri.IsFile)
                {
                    return false;
                }

                path = uri.LocalPath; // missing or not: the reader says which
                return true;
            }

            if (text.StartsWith("~/", StringComparison.Ordinal))
            {
                text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), text[2..]);
            }

            if (!Path.IsPathFullyQualified(text) || !File.Exists(text))
            {
                return false;
            }

            path = text;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
