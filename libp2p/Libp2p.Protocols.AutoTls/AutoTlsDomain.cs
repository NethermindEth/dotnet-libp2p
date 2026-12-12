// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Sockets;
using Multiformats.Address;
using Multiformats.Address.Protocols;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.AutoTls.Internal;

namespace Nethermind.Libp2p.Protocols.AutoTls;

public static class AutoTlsDomain
{
    public static string GetPeerDomain(PeerId peerId, string forgeDomain = AutoTlsOptions.DefaultForgeDomain)
    {
        ArgumentNullException.ThrowIfNull(peerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(forgeDomain);

        return $"{PeerIdEncoding.ToBase36CidString(peerId)}.{forgeDomain}";
    }

    /// <summary>
    /// The hostname a forge resolves to <paramref name="ipAddress"/> for this peer, as an A or AAAA
    /// record under the peer's own domain.
    /// </summary>
    /// <remarks>
    /// The forge encodes the address into one DNS label: an IPv4 address with its dots turned into
    /// hyphens, an IPv6 address with its colons turned into hyphens. A leading or trailing colon
    /// becomes a zero, because a label may not begin or end with a hyphen
    /// (<see href="https://datatracker.ietf.org/doc/html/rfc1123#section-2">RFC 1123</see>), so
    /// <c>::1</c> is <c>0--1</c> and <c>1::</c> is <c>1--0</c>. See
    /// <see href="https://github.com/ipshipyard/p2p-forge/blob/main/README.md#handled-dns-records">p2p-forge</see>.
    /// </remarks>
    /// <exception cref="NotSupportedException">
    /// The address family is neither IPv4 nor IPv6. The forge also rejects the dual IPv6/IPv4
    /// notation, so an IPv4-mapped address is encoded as the IPv4 address it carries.
    /// </exception>
    public static string GetIpHost(PeerId peerId, IPAddress ipAddress, string forgeDomain = AutoTlsOptions.DefaultForgeDomain)
    {
        ArgumentNullException.ThrowIfNull(peerId);
        ArgumentNullException.ThrowIfNull(ipAddress);

        return $"{EncodeAddress(ipAddress)}.{GetPeerDomain(peerId, forgeDomain)}";
    }

    /// <summary>Encodes one address into the single DNS label the forge resolves.</summary>
    public static string EncodeAddress(IPAddress ipAddress)
    {
        ArgumentNullException.ThrowIfNull(ipAddress);

        // The dual notation is not a supported forge name, but such an address is reachable at the
        // IPv4 it carries, so it is encoded as that rather than refused.
        if (ipAddress.IsIPv4MappedToIPv6)
        {
            ipAddress = ipAddress.MapToIPv4();
        }

        return ipAddress.AddressFamily switch
        {
            AddressFamily.InterNetwork => ipAddress.ToString().Replace('.', '-'),
            // Rebuilt from the bytes alone: a scope id would otherwise reach the label as "%eth0".
            AddressFamily.InterNetworkV6 => EncodeV6(new IPAddress(ipAddress.GetAddressBytes()).ToString()),
            _ => throw new NotSupportedException(
                $"A libp2p.direct hostname needs an IPv4 or IPv6 address, not {ipAddress.AddressFamily}.")
        };
    }

    private static string EncodeV6(string canonical)
    {
        string label = canonical.Replace(':', '-');

        // A label may not begin or end with a hyphen, so the elided end becomes a zero.
        if (label.StartsWith('-')) label = '0' + label;
        if (label.EndsWith('-')) label += '0';
        return label;
    }

    /// <summary>
    /// The address to announce in place of <paramref name="listenAddress"/>: the same endpoint named
    /// by the forge hostname rather than by its IP literal, so a dialer's TLS stack has a name the
    /// wildcard certificate covers. Returns <c>null</c> when the forge cannot name the address.
    /// </summary>
    /// <remarks>
    /// Only the host is rewritten. The transport, port, <c>/wss</c> and <c>/p2p</c> parts survive, and
    /// the hostname resolves to the same IP, so the announced endpoint is unchanged. An address the
    /// forge will not serve -- a name rather than a literal, a relay path, or an IP that is loopback,
    /// private, link-local or otherwise not a public candidate -- is left for the caller to announce
    /// as it stands.
    /// </remarks>
    public static Multiaddress? TryGetForgeAddress(
        Multiaddress listenAddress,
        PeerId peerId,
        string forgeDomain = AutoTlsOptions.DefaultForgeDomain)
    {
        ArgumentNullException.ThrowIfNull(listenAddress);
        ArgumentNullException.ThrowIfNull(peerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(forgeDomain);

        IPAddress? ip = listenAddress.GetDirectIPAddress();
        if (ip is null || !ip.IsPublicAddressCandidate())
        {
            return null;
        }

        string host = GetIpHost(peerId, ip, forgeDomain);

        // A mapped address is named by the IPv4 it carries, so the forge answers it with an A record
        // -- but it reached us in an IP6 component, and that is the component to replace.
        if (ip.IsIPv4MappedToIPv6)
        {
            return listenAddress.Clone().Replace<IP6, DNS4>(host);
        }

        return ip.AddressFamily is AddressFamily.InterNetworkV6
            ? listenAddress.Clone().Replace<IP6, DNS6>(host)
            : listenAddress.Clone().Replace<IP4, DNS4>(host);
    }
}
