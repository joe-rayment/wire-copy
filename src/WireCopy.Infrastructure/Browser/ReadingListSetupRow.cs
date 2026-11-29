// Licensed under the MIT License. See LICENSE in the repository root.

using WireCopy.Domain.Entities.Collections;

namespace WireCopy.Infrastructure.Browser;

/// <summary>
/// The Reading List's two set-up rows, after the last article. "Save articles from Chrome" starts the
/// browser-button walkthrough (workspace-vkog4) and sits at index <c>Items.Count</c> — the first row (so
/// the selected one) when the list is empty. "Save articles from iPhone" opens the Collect screen
/// (workspace-20vcl) and sits one below it. Other collections get neither.
/// </summary>
internal static class ReadingListSetupRow
{
    /// <summary>The collection that carries the row.</summary>
    internal const string CollectionName = "Reading List";

    /// <summary>True when <paramref name="collection"/> shows the row.</summary>
    internal static bool Shows(Collection? collection) =>
        collection is not null && string.Equals(collection.Name, CollectionName, StringComparison.Ordinal);

    /// <summary>The highest selectable index (the phone row when shown, else the last article); -1 when there is nothing.</summary>
    internal static int LastIndex(Collection? collection)
    {
        if (collection is null)
        {
            return -1;
        }

        return Shows(collection) ? collection.Items.Count + 1 : collection.Items.Count - 1;
    }

    /// <summary>True when <paramref name="index"/> is the browser row.</summary>
    internal static bool IsRow(Collection? collection, int index) =>
        Shows(collection) && index == collection!.Items.Count;

    /// <summary>True when <paramref name="index"/> is the iPhone row.</summary>
    internal static bool IsPhoneRow(Collection? collection, int index) =>
        Shows(collection) && index == collection!.Items.Count + 1;
}
