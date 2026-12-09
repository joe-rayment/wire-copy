// Licensed under the MIT License. See LICENSE in the repository root.

using WireCopy.Infrastructure.Documents;
using WireCopy.Infrastructure.Mail;

namespace WireCopy.Infrastructure.Browser;

/// <summary>
/// Addresses that name something held inside Wire Copy and never a web page: a dropped
/// document (<c>document:</c>, workspace-80vp3) and a kept mail (<c>mail:</c>,
/// workspace-ja1oc). Nothing with such an address is loaded, shown in the browser pane,
/// preloaded, written to a page cache, bookmarked or saved to a list: each of those places
/// asks here first. (Whether it may be NARRATED is a different question: a kept mail may, a
/// private document never; that is <see cref="PrivateDocuments"/>' own guard.)
/// </summary>
internal static class InAppAddress
{
    /// <summary>Whether an address names something held inside the app.</summary>
    /// <param name="url">An address.</param>
    /// <returns>True for a document's or a kept mail's address.</returns>
    public static bool Is(string? url) =>
        PrivateDocuments.IsDocumentUrl(url) || (url is not null && url.StartsWith(MailItem.Scheme, StringComparison.OrdinalIgnoreCase));
}
