// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Multiformats.Address;
using Multiformats.Address.Protocols;
using Nethermind.Libp2p.Core;
using System.Net;

namespace Nethermind.Libp2p.Protocols.AutoTls.Internal;

/// <summary>Wait for a public peer to connect directly to an endpoint the broker can dial.</summary>
internal sealed class InboundReachabilityGate(ILocalPeer peer, Task reconfigured, ILogger? logger = null) : IAutoTlsReachabilityGate
{
    public async ValueTask<bool> IsReachableAsync(IReadOnlyList<Multiaddress> announcedAddresses, CancellationToken ct)
    {
        TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observe(ISession session)
        {
            if (session.Direction != ConnectionDirection.Inbound || !session.IsInitialized ||
                session.Closed.IsCancellationRequested) return;

            if (session.LocalAddress is not { } local)
            {
                logger?.LogTrace("Skipping inbound session for AutoTLS reachability because it has no local address.");
                return;
            }

            if (local.GetDirectIPAddress() is not { } bound ||
                session.RemoteAddress.GetDirectIPAddress() is not { } remote ||
                !remote.IsPublicAddressCandidate() || Normalize(remote).Equals(Normalize(bound))) return;

            foreach (Multiaddress address in announcedAddresses)
            {
                if (Matches(address, local, bound, peer.Identity.PeerId))
                {
                    connected.TrySetResult();
                    return;
                }
            }
        }

        // Subscribe first so a connection completing during the snapshot cannot be missed.
        peer.OnConnected += Observe;
        try
        {
            foreach (ISession session in peer.Sessions) Observe(session);
            return await Task.WhenAny(connected.Task, reconfigured).WaitAsync(ct) == connected.Task;
        }
        finally
        {
            peer.OnConnected -= Observe;
        }
    }

    private static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    private static bool Matches(Multiaddress address, Multiaddress local, IPAddress bound, PeerId peerId)
    {
        if (address.GetDirectIPAddress() is not { } ip || !ip.IsPublicAddressCandidate() ||
            !Normalize(ip).Equals(Normalize(bound))) return false;

        if (address.Protocols.Count != local.Protocols.Count &&
            (address.Protocols.Count != local.Protocols.Count + 1 ||
             address.Protocols[^1] is not P2P || address.GetPeerId() != peerId)) return false;

        return (address.Protocols, local.Protocols) switch
        {
            ([_, TCP tcp, ..], [_, TCP port]) => Equals(tcp.Value, port.Value),
            ([_, UDP udp, QUICv1, ..], [_, UDP port, QUICv1]) => Equals(udp.Value, port.Value),
            _ => false,
        };
    }
}
