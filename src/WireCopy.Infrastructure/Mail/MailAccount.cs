// Licensed under the MIT License. See LICENSE in the repository root.

using System.Globalization;
using WireCopy.Application.Interfaces;

namespace WireCopy.Infrastructure.Mail;

/// <summary>
/// workspace-ja1oc — the mail account Wire Copy reads by itself, as the user typed it on the
/// Mail page. The password is kept encrypted with the other keys and is never written anywhere
/// else: not to a log, not to the kept mail.
/// </summary>
/// <param name="Server">The IMAP server's name.</param>
/// <param name="Port">The IMAP port: 993 is encrypted from the first byte, any other port must upgrade before sign-in.</param>
/// <param name="Address">The sign-in name, normally the mail address.</param>
/// <param name="Password">The password (for Gmail and iCloud, an app password).</param>
/// <param name="Folder">The folder (a Gmail label is a folder) whose new mail is taken.</param>
/// <param name="OnlyFrom">Senders whose mail is taken; empty takes mail from anyone.</param>
internal sealed record MailAccount(
    string Server,
    int Port,
    string Address,
    string Password,
    string Folder,
    IReadOnlyList<string> OnlyFrom)
{
    /// <summary>Settings key: the IMAP server.</summary>
    public const string ServerKey = "MailServer";

    /// <summary>Settings key: the IMAP port.</summary>
    public const string PortKey = "MailPort";

    /// <summary>Settings key: the sign-in name.</summary>
    public const string AddressKey = "MailAddress";

    /// <summary>Settings key: the password, stored encrypted.</summary>
    public const string PasswordKey = "MailPassword";

    /// <summary>Settings key: the folder to watch.</summary>
    public const string FolderKey = "MailFolder";

    /// <summary>Settings key: the senders to take mail from, comma separated.</summary>
    public const string OnlyFromKey = "MailOnlyFrom";

    /// <summary>The port every provider offers for IMAP that is encrypted from the first byte.</summary>
    public const int DefaultPort = 993;

    /// <summary>The folder new mail lands in.</summary>
    public const string DefaultFolder = "INBOX";

    /// <summary>What tells one watched mailbox from another: a different server, name or folder starts afresh.</summary>
    public string Key => string.Create(CultureInfo.InvariantCulture, $"{Server}:{Port}|{Address}|{Folder}").ToLowerInvariant();

    /// <summary>Reads the account from the settings; null until a server, a name and a password are all there.</summary>
    /// <param name="settings">The settings store.</param>
    /// <returns>The account, or null when mail is not set up.</returns>
    public static MailAccount? Load(IUserSettingsStore settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var address = settings.Get(AddressKey)?.Trim();
        var password = settings.Get(PasswordKey);
        if (string.IsNullOrEmpty(address) || string.IsNullOrEmpty(password))
        {
            return null;
        }

        var server = settings.Get(ServerKey)?.Trim();
        if (string.IsNullOrEmpty(server))
        {
            server = ServerFor(address);
        }

        if (string.IsNullOrEmpty(server))
        {
            return null;
        }

        var port = int.TryParse(settings.Get(PortKey), NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is > 0 and < 65536
            ? p
            : DefaultPort;
        var folder = settings.Get(FolderKey)?.Trim();
        return new MailAccount(
            server,
            port,
            address,
            password,
            string.IsNullOrEmpty(folder) ? DefaultFolder : folder,
            ParseSenders(settings.Get(OnlyFromKey)));
    }

    /// <summary>Saves what the setup form collected. A blank password keeps the one already saved.</summary>
    /// <param name="settings">The settings store.</param>
    /// <param name="address">The sign-in name.</param>
    /// <param name="password">The password, or blank to keep the saved one.</param>
    /// <param name="server">The server as typed: <c>name</c> or <c>name:port</c>; blank picks the provider's own.</param>
    /// <param name="folder">The folder; blank means the inbox.</param>
    /// <param name="onlyFrom">Senders to take mail from, comma separated; blank takes anyone's.</param>
    public static void Save(IUserSettingsStore settings, string address, string? password, string? server, string? folder, string? onlyFrom)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Set(AddressKey, address.Trim());
        if (!string.IsNullOrEmpty(password))
        {
            settings.Set(PasswordKey, password, encrypt: true);
        }

        var (host, port) = SplitServer(server);
        if (string.IsNullOrEmpty(host))
        {
            host = ServerFor(address) ?? string.Empty;
        }

        settings.Set(ServerKey, host);
        settings.Set(PortKey, port.ToString(CultureInfo.InvariantCulture));
        settings.Set(FolderKey, string.IsNullOrWhiteSpace(folder) ? DefaultFolder : folder.Trim());
        settings.Set(OnlyFromKey, string.Join(", ", ParseSenders(onlyFrom)));
    }

    /// <summary>Forgets the account: Wire Copy stops reading mail. Kept mail stays.</summary>
    /// <param name="settings">The settings store.</param>
    public static void Forget(IUserSettingsStore settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        foreach (var key in new[] { ServerKey, PortKey, AddressKey, PasswordKey, FolderKey, OnlyFromKey })
        {
            settings.Remove(key);
        }
    }

    /// <summary>The IMAP server of the providers whose address tells it; null for any other.</summary>
    /// <param name="address">A mail address.</param>
    /// <returns>The server name, or null.</returns>
    public static string? ServerFor(string? address)
    {
        var at = address?.LastIndexOf('@') ?? -1;
        if (address is null || at < 0 || at == address.Length - 1)
        {
            return null;
        }

        var domain = address[(at + 1)..].Trim().ToLowerInvariant();
        return domain switch
        {
            "gmail.com" or "googlemail.com" => "imap.gmail.com",
            "icloud.com" or "me.com" or "mac.com" => "imap.mail.me.com",
            "fastmail.com" or "fastmail.fm" => "imap.fastmail.com",
            "yahoo.com" or "ymail.com" => "imap.mail.yahoo.com",
            "aol.com" => "imap.aol.com",
            _ => null,
        };
    }

    /// <summary>What the provider calls the password it wants here, when it is not the normal one.</summary>
    /// <param name="server">The IMAP server.</param>
    /// <returns>A sentence for the sign-in problem line, or null.</returns>
    public static string? PasswordHint(string server)
    {
        if (server.EndsWith("gmail.com", StringComparison.OrdinalIgnoreCase))
        {
            return "Gmail wants an app password here, not your normal one (Google Account, Security, App passwords).";
        }

        if (server.EndsWith("mail.me.com", StringComparison.OrdinalIgnoreCase))
        {
            return "iCloud wants an app-specific password here, not your Apple Account one (account.apple.com, Sign-In and Security).";
        }

        if (server.Contains("outlook", StringComparison.OrdinalIgnoreCase) || server.Contains("office365", StringComparison.OrdinalIgnoreCase))
        {
            return "Outlook and Microsoft 365 no longer accept a password here; use another mailbox.";
        }

        return null;
    }

    /// <summary>Splits <c>name:port</c>; a missing or bad port is the default one.</summary>
    /// <param name="server">The server as typed.</param>
    /// <returns>The name and the port.</returns>
    public static (string Host, int Port) SplitServer(string? server)
    {
        var text = server?.Trim() ?? string.Empty;
        var colon = text.LastIndexOf(':');
        if (colon > 0
            && int.TryParse(text[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            && port is > 0 and < 65536)
        {
            return (text[..colon].Trim(), port);
        }

        return (text, DefaultPort);
    }

    /// <summary>The server the way the setup form shows it: the port only when it is not the usual one.</summary>
    /// <returns>The server, with <c>:port</c> when needed.</returns>
    public string ServerText() => Port == DefaultPort ? Server : string.Create(CultureInfo.InvariantCulture, $"{Server}:{Port}");

    /// <summary>Whether mail from this sender is taken.</summary>
    /// <param name="senderAddress">The address the message came from.</param>
    /// <returns>True when the list is empty or names the sender.</returns>
    public bool Accepts(string? senderAddress) =>
        OnlyFrom.Count == 0
        || (!string.IsNullOrWhiteSpace(senderAddress) && OnlyFrom.Contains(senderAddress.Trim(), StringComparer.OrdinalIgnoreCase));

    private static List<string> ParseSenders(string? text) =>
        (text ?? string.Empty)
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => s.Contains('@', StringComparison.Ordinal))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}
