// <copyright file="PhoneEnvelope.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WireCopy.Infrastructure.Phone;

/// <summary>
/// Opens what the phone sealed (workspace-20vcl). The phone's script (seal.js) takes a
/// page, encrypts it under a one-off content key, and wraps that key once for every Wire
/// Copy computer the phone knows; this is the other end. The format, version 1:
/// <code>
/// {"v":1,"id":"…","eph":"b64 raw P-256","to":[{"k":"key id","iv":"b64","w":"b64"}],"iv":"b64","z":"gzip|none","ct":"b64"}
/// </code>
/// Per computer: ECDH P-256 (ephemeral x ours) → HKDF-SHA256(salt = eph, info =
/// "wirecopy-phone-v1|" + key id) → AES-256-GCM unwrap of the content key. Content:
/// AES-256-GCM with AAD "wirecopy-phone-v1|" + id over UTF-8 JSON {url, title, html, savedAt}.
/// </summary>
public static class PhoneEnvelope
{
    /// <summary>Largest page, after decompression, that is accepted (a guard, not a format rule).</summary>
    public const int MaxPageBytes = 64 * 1024 * 1024;

    private const string Context = "wirecopy-phone-v1|";
    private const int TagBytes = 16;

    /// <summary>What trying to open an envelope came to.</summary>
    public enum Outcome
    {
        /// <summary>Opened: the page is in <see cref="Result.Page"/>.</summary>
        Opened,

        /// <summary>A well-formed envelope, but no part of it is sealed for this computer.</summary>
        NotForThisComputer,

        /// <summary>Sealed for this computer, but what is inside cannot be used. Nothing can ever open it better.</summary>
        Unusable,

        /// <summary>Not an envelope at all.</summary>
        Malformed,
    }

    /// <summary>Opens an envelope with this computer's key.</summary>
    /// <param name="body">What the phone sent. Anything before the first <c>{</c> and after the last <c>}</c> is ignored.</param>
    /// <param name="identity">This computer.</param>
    /// <returns>The outcome, and the page when it opened.</returns>
    public static Result TryOpen(ReadOnlySpan<byte> body, TillIdentity identity)
    {
        var start = body.IndexOf((byte)'{');
        var end = body.LastIndexOf((byte)'}');
        if (start < 0 || end <= start)
        {
            return new Result(Outcome.Malformed, null, null);
        }

        string? id;
        byte[] eph, iv, ct;
        string compression;
        byte[]? wrapIv = null, wrapped = null;
        try
        {
            using var doc = JsonDocument.Parse(body[start..(end + 1)].ToArray());
            var root = doc.RootElement;
            if (root.GetProperty("v").GetInt32() != 1)
            {
                return new Result(Outcome.Malformed, null, null);
            }

            id = root.GetProperty("id").GetString();
            eph = Convert.FromBase64String(root.GetProperty("eph").GetString()!);
            iv = Convert.FromBase64String(root.GetProperty("iv").GetString()!);
            ct = Convert.FromBase64String(root.GetProperty("ct").GetString()!);
            compression = root.TryGetProperty("z", out var z) ? z.GetString() ?? "none" : "none";
            foreach (var part in root.GetProperty("to").EnumerateArray())
            {
                if (part.GetProperty("k").GetString() == identity.KeyId)
                {
                    wrapIv = Convert.FromBase64String(part.GetProperty("iv").GetString()!);
                    wrapped = Convert.FromBase64String(part.GetProperty("w").GetString()!);
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException or InvalidOperationException)
        {
            return new Result(Outcome.Malformed, null, null);
        }

        if (string.IsNullOrEmpty(id) || id.Length > 64 || eph.Length != 65 || eph[0] != 0x04 || iv.Length != 12 || ct.Length <= TagBytes)
        {
            return new Result(Outcome.Malformed, null, null);
        }

        if (wrapIv is null || wrapped is null)
        {
            return new Result(Outcome.NotForThisComputer, id, null);
        }

        try
        {
            if (wrapIv.Length != 12 || wrapped.Length != 32 + TagBytes)
            {
                return new Result(Outcome.Unusable, id, null);
            }

            using var ephemeral = ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = eph[1..33], Y = eph[33..65] },
            });
            var shared = identity.Key.DeriveRawSecretAgreement(ephemeral.PublicKey);
            var kek = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, eph, Encoding.UTF8.GetBytes(Context + identity.KeyId));
            var contentKey = new byte[32];
            using (var wrap = new AesGcm(kek, TagBytes))
            {
                wrap.Decrypt(wrapIv, wrapped.AsSpan(0, 32), wrapped.AsSpan(32), contentKey);
            }

            var plain = new byte[ct.Length - TagBytes];
            using (var aes = new AesGcm(contentKey, TagBytes))
            {
                aes.Decrypt(iv, ct.AsSpan(0, plain.Length), ct.AsSpan(plain.Length), plain, Encoding.UTF8.GetBytes(Context + id));
            }

            CryptographicOperations.ZeroMemory(contentKey);
            CryptographicOperations.ZeroMemory(kek);
            if (compression == "gzip")
            {
                plain = Gunzip(plain);
            }

            using var page = JsonDocument.Parse(plain);
            var url = page.RootElement.GetProperty("url").GetString();
            if (string.IsNullOrWhiteSpace(url))
            {
                return new Result(Outcome.Unusable, id, null);
            }

            var title = page.RootElement.TryGetProperty("title", out var t) ? t.GetString() : null;
            var html = page.RootElement.TryGetProperty("html", out var h) ? h.GetString() : null;
            return new Result(Outcome.Opened, id, new SealedPage(url, title, html ?? string.Empty));
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            // Addressed to this computer's key and still will not open: damaged, or sealed
            // to a key this computer no longer has. No other attempt will do better.
            return new Result(Outcome.Unusable, id, null);
        }
    }

    private static byte[] Gunzip(byte[] data)
    {
        using var input = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (output.Length + read > MaxPageBytes)
            {
                throw new InvalidDataException("page too large");
            }

            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    /// <summary>A page as the phone saw it.</summary>
    /// <param name="Url">The page's address.</param>
    /// <param name="Title">The page's title, if it had one.</param>
    /// <param name="Html">The page's HTML as the phone's browser held it.</param>
    public sealed record SealedPage(string Url, string? Title, string Html);

    /// <summary>What <see cref="TryOpen"/> found.</summary>
    /// <param name="Outcome">How it went.</param>
    /// <param name="Id">The envelope's id, when it could be read.</param>
    /// <param name="Page">The page, when it opened.</param>
    public sealed record Result(Outcome Outcome, string? Id, SealedPage? Page);
}
