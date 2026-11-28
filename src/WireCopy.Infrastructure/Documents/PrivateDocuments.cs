// <copyright file="PrivateDocuments.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

namespace WireCopy.Infrastructure.Documents;

/// <summary>
/// The address scheme of documents the user dropped on the app (workspace-80vp3). A
/// document's page has the URL <c>document:&lt;n&gt;</c> — a counter, never its path or its
/// name — so every store and sender can refuse it by address alone, whoever calls.
/// </summary>
public static class PrivateDocuments
{
    public const string Scheme = "document";

    /// <summary>The one line every refused action answers with.</summary>
    public const string NotSaved = "Documents stay in memory only and are gone when you quit";

    private static int _next;

    /// <summary>True for a document's address: such a URL must never be stored, fetched or sent.</summary>
    public static bool IsDocumentUrl(string? url) =>
        url != null && url.StartsWith(Scheme + ":", StringComparison.OrdinalIgnoreCase);

    /// <summary>A fresh address for a document opened this session.</summary>
    public static string NextUrl() => $"{Scheme}:{Interlocked.Increment(ref _next)}";
}
