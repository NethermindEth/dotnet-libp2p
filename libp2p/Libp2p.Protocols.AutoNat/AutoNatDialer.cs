// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Multiformats.Address;
using Multiformats.Address.Protocols;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.AutoNat.Dto;

[assembly: InternalsVisibleTo("Nethermind.Libp2p.Protocols.AutoNat.Tests")]

namespace Nethermind.Libp2p.Protocols.AutoNat;

/// <summary>
/// Dials back from a private peer with its own identity and connections, created for each dial back, so the dial
/// never reuses the session the request came on.
/// </summary>
internal sealed class AutoNatDialer(IProtocolStackSettings stack, ILoggerFactory? loggerFactory = null, TimeProvider? timeProvider = null) : IAutoNatDialBack
{
    // Shorter than the server's 15 s request deadline, so a dial that hangs is still reported as E_DIAL_ERROR.
    private static readonly TimeSpan DialTimeout = TimeSpan.FromSeconds(10);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly AutoNatV2DialBackProtocol _dialBack = new(timeProvider);
    private readonly ILogger? _logger = loggerFactory?.CreateLogger<AutoNatDialer>();
    // Built on the first dial back: the builder fills the stack after it creates this dialer.
    private readonly Lazy<ProtocolStackSettings> _dialerStack = new(() => new ProtocolStackSettings
    {
        TopProtocols = stack.TopProtocols,
        Protocols = stack.Protocols?.ToDictionary(p => p.Key, p => p.Value.Where(c => c.Protocol is not ISessionListenerProtocol).ToArray()),
    });

    /// <summary>
    /// The main stack without inbound application protocols, like go-libp2p's dial-back host: no inbound stream reaches
    /// handlers shared with the main peer, and Identify, which would advertise the main peer's protocols, isn't served.
    /// A client that identifies every session keeps the connection for an <see cref="IdentifyRefusalGrace"/>.
    /// </summary>
    internal ProtocolStackSettings DialerStack => _dialerStack.Value;

    // QuicProtocol matches every QUIC address but can't dial without msquic, and a host can't dial an IP family its
    // runtime lacks or has no route in: such an address goes to the next one or is refused, instead of being reported
    // unreachable.
    public bool CanDial(Multiaddress addr) => (!addr.Has<QUICv1>() || QuicListener.IsSupported) && CanReach(addr) && stack.TopProtocols?.Any(p => ITransportProtocol.IsAddressMatch(p.Protocol, addr)) == true;

    private static bool CanReach(Multiaddress addr)
    {
        if (addr.GetDirectIPAddress() is not { } ip) return true;
        // An IPv4-mapped address is dialed over IPv4, from a dual-mode socket.
        if (ip.IsIPv4MappedToIPv6)
        {
            if (!Socket.OSSupportsIPv6) return false;
            ip = ip.MapToIPv4();
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6 ? !Socket.OSSupportsIPv6 : !Socket.OSSupportsIPv4) return false;
        // A host with one family's network usually still has the other's stack. Connecting a UDP socket sends nothing, but fails without a route.
        try
        {
            using UdpClient probe = new(ip.AddressFamily);
            probe.Connect(ip, 9);
            // A route can exist without a usable source, as a VPN's ::/1 and 8000::/1 routes on a host with no global
            // IPv6 address: the OS then picks a link-local source, which can't reach a global address.
            return ip.IsIPv6LinkLocal || probe.Client.LocalEndPoint is not IPEndPoint { Address.IsIPv6LinkLocal: true };
        }
        catch (SocketException)
        {
            return false;
        }
    }

    public async Task<DialStatus> DialBackAsync(PeerId peer, Multiaddress addr, ulong nonce, CancellationToken token)
    {
        // No logger factory: it would keep a peer-<id> logger for every dialer for good.
        await using LocalPeer dialer = new(new Identity(), null, DialerStack, timeProvider: timeProvider);

        ISession session;
        using (CancellationTokenSource timeout = new(DialTimeout, _timeProvider))
        using (CancellationTokenSource dial = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, token))
        {
            try
            {
                session = await dialer.DialAsync(addr.GetPeerId() is null ? addr.Clone().Add<P2P>(peer.ToString()) : addr, dial.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                _logger?.LogDebug(e, "AutoNAT v2: dial back to {Address} failed", addr);
                return DialStatus.EDialError;
            }
        }

        try
        {
            return await session.DialAsync(_dialBack, nonce, token).ConfigureAwait(false) ? DialStatus.Ok : DialStatus.EDialBackError;
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            _logger?.LogDebug(e, "AutoNAT v2: sending the nonce to {Address} failed", addr);
            return DialStatus.EDialBackError;
        }
    }
}
