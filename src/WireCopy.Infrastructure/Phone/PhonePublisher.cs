// <copyright file="PhonePublisher.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using System.Text;

namespace WireCopy.Infrastructure.Phone;

/// <summary>
/// How the phone learns a computer with nothing scanned (workspace-20vcl.5): the computer
/// writes the page script into the folder the phone's Save shortcut reads, with a card
/// line for itself and for every other computer already in the file. A card is a name
/// and a public key. Each computer only ever adds its own line, so two computers writing
/// in turn end with both.
/// </summary>
public static class PhonePublisher
{
    /// <summary>Most computers one file carries.</summary>
    public const int MaxComputers = 12;

    private const string Placeholder = "PUT-COMPUTERS-HERE";
    private const string CardPrefix = "WIRECOPY/";
    private const int KeyTextLength = 104;
    private static readonly UTF8Encoding Plain = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>What a publish came to.</summary>
    public enum Outcome
    {
        /// <summary>The file holds this computer's card.</summary>
        Published,

        /// <summary>This computer has no folder the phone can see.</summary>
        NoFolder,

        /// <summary>The folder is there but could not be written.</summary>
        Failed,
    }

    /// <summary>This computer's card line.</summary>
    /// <param name="identity">This computer.</param>
    /// <returns>WIRECOPY/key/name.</returns>
    public static string CardOf(TillIdentity identity) => $"{CardPrefix}{identity.PublicKeyText}/{identity.Name}";

    /// <summary>Writes (or refreshes) the script file so that it carries this computer's card.</summary>
    /// <param name="identity">This computer.</param>
    /// <param name="folder">The folder from <see cref="PhoneCloudFolder.Find"/>, or null.</param>
    /// <returns>What happened, and how many computers the file now names.</returns>
    public static Result Publish(TillIdentity identity, string? folder)
    {
        if (folder is null)
        {
            return new Result(Outcome.NoFolder, 0, null, null);
        }

        try
        {
            var directory = Path.Combine(folder, PhoneCloudFolder.Subfolder);
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, PhoneCloudFolder.ScriptFileName);

            // The file itself, plus any copy iCloud kept when two computers wrote at once
            // ("save-script 2.txt"): every card in any of them is kept.
            var copies = Directory.EnumerateFiles(directory, "save-script*.txt").ToList();
            var cards = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var card in copies.SelectMany(copy => File.ReadLines(copy)).Select(ParseCard).OfType<(string Key, string Name)>())
            {
                cards.TryAdd(card.Key, card.Name);
            }

            cards[identity.PublicKeyText] = identity.Name;
            var lines = cards
                .OrderByDescending(card => card.Key == identity.PublicKeyText)
                .Take(MaxComputers)
                .OrderBy(card => card.Value, StringComparer.Ordinal)
                .ThenBy(card => card.Key, StringComparer.Ordinal)
                .Select(card => $"{CardPrefix}{card.Key}/{card.Value}")
                .ToList();

            // Each card on a line of its own, so the next computer can find them again.
            var text = PhoneResources.SealScript().Replace(
                Placeholder,
                "\n" + string.Join("\n", lines) + "\n",
                StringComparison.Ordinal);
            if (!File.Exists(path) || !string.Equals(File.ReadAllText(path), text, StringComparison.Ordinal))
            {
                var temp = Path.Combine(directory, ".save-script.writing");
                File.WriteAllText(temp, text, Plain);
                File.Move(temp, path, overwrite: true);
            }

            foreach (var copy in copies.Where(copy => !string.Equals(copy, path, StringComparison.Ordinal)))
            {
                File.Delete(copy);
            }

            return new Result(Outcome.Published, lines.Count, path, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new Result(
                Outcome.Failed,
                0,
                null,
                ex is UnauthorizedAccessException
                    ? "Wire Copy is not allowed to write to iCloud Drive on this computer"
                    : "Could not write Wire Copy's file to iCloud Drive");
        }
    }

    /// <summary>Reads one line as a card: WIRECOPY/key/name, nothing else on the line.</summary>
    private static (string Key, string Name)? ParseCard(string line)
    {
        var text = line.Trim();
        if (!text.StartsWith(CardPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var parts = text[CardPrefix.Length..].Split('/');
        if (parts.Length != 2
            || parts[0].Length != KeyTextLength
            || parts[1].Length is 0 or > TillIdentity.MaxNameLength
            || !parts[0].All(c => c is (>= 'A' and <= 'Z') or (>= '2' and <= '7'))
            || !parts[1].All(c => c is (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-'))
        {
            return null;
        }

        return (parts[0], parts[1]);
    }

    /// <summary>The result of a publish.</summary>
    /// <param name="Outcome">What happened.</param>
    /// <param name="Computers">How many computers the file names now.</param>
    /// <param name="Path">The file, when it was written or already right.</param>
    /// <param name="Problem">One line saying why it failed, when it did.</param>
    public sealed record Result(Outcome Outcome, int Computers, string? Path, string? Problem);
}
