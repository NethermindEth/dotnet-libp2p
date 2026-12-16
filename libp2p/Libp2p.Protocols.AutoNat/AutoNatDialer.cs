// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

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
    private const string IdentifyProtocolId = "/ipfs/id/1.0.0";

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly AutoNatV2DialBackProtocol _dialBack = new(timeProvider);
    private readonly ILogger? _logger = loggerFactory?.CreateLogger<AutoNatDialer>();

    /// <summary>
    /// The main stack with Identify as the only inbound application protocol. A Libp2pPeer drops a connection whose
    /// Identify fails, which on a real link happens before the nonce arrives; no other inbound stream reaches handlers
    /// shared with the main peer.
    /// </summary>
    internal ProtocolStackSettings DialerStack => new()
    {
        TopProtocols = stack.TopProtocols,
        Protocols = stack.Protocols?.ToDictionary(p => p.Key, p => p.Value.Where(c => c.Protocol is not ISessionListenerProtocol || c.Id == IdentifyProtocolId).ToArray()),
    };

    // QuicProtocol matches every QUIC address but can't dial without msquic, and a host can't dial an IP family its
    // runtime lacks, or IPv6 without an IPv6 route: such an address goes to the next one or is refused, instead of being
    // reported unreachable.
    public bool CanDial(Multiaddress addr) => (!addr.Has<QUICv1>() || QuicListener.IsSupported) && CanReach(addr) && stack.TopProtocols?.Any(p => ITransportProtocol.IsAddressMatch(p.Protocol, addr)) == true;

    private static bool CanReach(Multiaddress addr)
    {
        if (addr.GetDirectIPAddress() is not { } ip) return true;
        if (ip.AddressFamily != AddressFamily.InterNetworkV6) return Socket.OSSupportsIPv4;
        if (!Socket.OSSupportsIPv6) return false;
        // An IPv4-only host usually still has the IPv6 stack. Connecting a UDP socket sends nothing, but fails without a route.
        try
        {
            using UdpClient probe = new(AddressFamily.InterNetworkV6);
            probe.Connect(ip, 9);
            return true;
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
