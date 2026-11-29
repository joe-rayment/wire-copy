// <copyright file="TillAddress.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace WireCopy.Infrastructure.Phone;

/// <summary>
/// Picks the address a phone in the same room can reach this computer on (workspace-20vcl):
/// an IPv4 address of a network interface that is up, on a private (home or office) range.
/// Never a public address: the till must not be reachable from the internet.
/// </summary>
public static class TillAddress
{
    /// <summary>Environment variable that names the address to use instead of choosing one.</summary>
    public const string OverrideVariable = "WIRECOPY_PHONE_ADDRESS";

    /// <summary>The local-network address to listen on, or null when this computer has none.</summary>
    /// <returns>The address, or null.</returns>
    public static IPAddress? Find()
    {
        var pinned = Environment.GetEnvironmentVariable(OverrideVariable);
        if (!string.IsNullOrWhiteSpace(pinned) && IPAddress.TryParse(pinned.Trim(), out var chosen) && IsPrivate(chosen))
        {
            return chosen;
        }

        IPAddress? best = null;
        var bestScore = -1;
        NetworkInterface[] interfaces;
        try
        {
            interfaces = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException)
        {
            return null;
        }

        foreach (var nic in interfaces)
        {
            if (nic.OperationalStatus != OperationalStatus.Up
                || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            IPInterfaceProperties properties;
            try
            {
                properties = nic.GetIPProperties();
            }
            catch (NetworkInformationException)
            {
                continue;
            }

            foreach (var address in properties.UnicastAddresses.Select(unicast => unicast.Address).Where(IsPrivate))
            {
                // The interface that leads somewhere (has a gateway) is the one a phone on the
                // same Wi-Fi shares; Wi-Fi beats a cable when both do.
                var score = 0;
                try
                {
                    if (properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
                    {
                        score += 2;
                    }
                }
                catch (PlatformNotSupportedException)
                {
                    // No gateway information on this platform: every interface scores the same.
                }

                if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                {
                    score += 1;
                }

                if (score > bestScore)
                {
                    best = address;
                    bestScore = score;
                }
            }
        }

        return best;
    }

    /// <summary>True for 10/8, 172.16/12 and 192.168/16: addresses that exist only on a local network.</summary>
    /// <param name="address">An IPv4 address.</param>
    /// <returns>Whether it is a private-range address.</returns>
    public static bool IsPrivate(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var b = address.GetAddressBytes();
        return b[0] == 10
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168);
    }
}
