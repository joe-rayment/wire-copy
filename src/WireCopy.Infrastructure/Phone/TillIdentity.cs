// <copyright file="TillIdentity.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WireCopy.Infrastructure.Phone;

/// <summary>
/// Who this computer is to a phone (workspace-20vcl): a name the phone shows, and the key
/// pair pages are sealed to. The public half travels to the phone inside the code on the
/// Collect screen; the private half never leaves this computer, so a page sealed on the
/// phone can be opened here and nowhere else. Created the first time the Collect screen opens.
/// </summary>
public sealed class TillIdentity : IDisposable
{
    /// <summary>Longest name that still fits the on-screen code.</summary>
    public const int MaxNameLength = 16;

    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    private TillIdentity(string name, ECDiffieHellman key)
    {
        Name = name;
        Key = key;
        var q = key.ExportParameters(false).Q;
        PublicKey = [0x04, .. q.X!, .. q.Y!];
        PublicKeyText = Base32(PublicKey);
        KeyId = KeyIdOf(PublicKey);
    }

    /// <summary>Gets the name the phone shows for this computer: A-Z, 0-9 and hyphens.</summary>
    public string Name { get; }

    /// <summary>Gets the public key as the raw uncompressed P-256 point (65 bytes).</summary>
    public byte[] PublicKey { get; }

    /// <summary>Gets the public key as it appears in the code: base32, 104 characters.</summary>
    public string PublicKeyText { get; }

    /// <summary>Gets the short id an envelope uses to say "this part is for that computer".</summary>
    public string KeyId { get; }

    /// <summary>Gets the private key. Used only to open envelopes.</summary>
    internal ECDiffieHellman Key { get; }

    /// <summary>Where the identity is kept: <c>{LocalAppData}/WireCopy/phone/till.json</c>.</summary>
    /// <returns>The file path.</returns>
    public static string DefaultPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WireCopy",
        "phone",
        "till.json");

    /// <summary>Reads this computer's identity, creating and saving it when there is none.</summary>
    /// <param name="path">The identity file.</param>
    /// <param name="machineName">The computer's own name, reduced to what the code can carry.</param>
    /// <returns>The identity.</returns>
    public static TillIdentity LoadOrCreate(string path, string machineName)
    {
        if (File.Exists(path))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
                var key = ECDiffieHellman.Create();
                key.ImportPkcs8PrivateKey(Convert.FromBase64String(doc.RootElement.GetProperty("key").GetString()!), out _);
                var saved = doc.RootElement.TryGetProperty("name", out var n) ? n.GetString() : null;
                return new TillIdentity(CleanName(saved ?? machineName), key);
            }
            catch (Exception ex) when (ex is JsonException or FormatException or CryptographicException or KeyNotFoundException or InvalidOperationException)
            {
                // Unreadable: a new identity is made below. Phones that knew the old key
                // learn the new one the next time they are pointed at this computer.
            }
        }

        var fresh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var identity = new TillIdentity(CleanName(machineName), fresh);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = JsonSerializer.Serialize(new { name = identity.Name, key = Convert.ToBase64String(fresh.ExportPkcs8PrivateKey()) });
        var temp = path + ".tmp";
        File.WriteAllText(temp, json, new UTF8Encoding(false));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(temp, path, overwrite: true);
        return identity;
    }

    /// <summary>The id of a public key: the first 16 characters of base32(SHA-256(raw key)).</summary>
    /// <param name="rawPublicKey">The raw uncompressed point.</param>
    /// <returns>The key id.</returns>
    public static string KeyIdOf(ReadOnlySpan<byte> rawPublicKey) => Base32(SHA256.HashData(rawPublicKey))[..16];

    /// <summary>RFC 4648 base32, upper case, no padding: the only alphabet the code needs.</summary>
    /// <param name="data">The bytes.</param>
    /// <returns>The text.</returns>
    public static string Base32(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder(((data.Length * 8) + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                sb.Append(Base32Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }

        if (bits > 0)
        {
            sb.Append(Base32Alphabet[(buffer << (5 - bits)) & 31]);
        }

        return sb.ToString();
    }

    /// <inheritdoc />
    public void Dispose() => Key.Dispose();

    /// <summary>A computer's name as the code can carry it: A-Z, 0-9, hyphens, at most 16 characters.</summary>
    /// <param name="name">Any name.</param>
    /// <returns>The reduced name; "WIRE-COPY" when nothing usable is left.</returns>
    internal static string CleanName(string? name)
    {
        var sb = new StringBuilder();
        foreach (var ch in (name ?? string.Empty).ToUpperInvariant())
        {
            if (ch is (>= 'A' and <= 'Z') or (>= '0' and <= '9'))
            {
                sb.Append(ch);
            }
            else if (sb.Length > 0 && sb[^1] != '-')
            {
                sb.Append('-');
            }

            if (sb.Length == MaxNameLength)
            {
                break;
            }
        }

        var cleaned = sb.ToString().Trim('-');
        return cleaned.Length == 0 ? "WIRE-COPY" : cleaned;
    }
}
