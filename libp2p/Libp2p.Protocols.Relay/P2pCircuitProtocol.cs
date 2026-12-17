// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Multiformats.Address;
using Multiformats.Address.Protocols;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Exceptions;
using Nethermind.Libp2p.Protocols.Relay;
using Nethermind.Libp2p.Protocols.Relay.Dto;
using System.Collections.Concurrent;

namespace Nethermind.Libp2p.Protocols;

/// <summary>
/// The <c>/p2p-circuit</c> transport: dials and accepts Circuit Relay v2 connections.
/// A relayed connection runs over the initiator's hop stream to the relay, which the relay joins to its
/// stop stream to the target. Both ends then upgrade it with security and a multiplexer, like a TCP connection.
/// Spec: <see href="https://github.com/libp2p/specs/blob/master/relay/circuit-v2.md#interaction">circuit-v2</see>.
/// </summary>
public class P2pCircuitProtocol(ILoggerFactory? loggerFactory = null) : ITransportProtocol
{
    private static readonly Multiaddress Circuit = "/p2p-circuit";
    private readonly ILogger<P2pCircuitProtocol>? _logger = loggerFactory?.CreateLogger<P2pCircuitProtocol>();

    /// <summary>Listeners by local peer: every peer built from the same factory shares this instance.</summary>
    private readonly ConcurrentDictionary<ILocalPeer, ITransportContext> _listeners = new();

    public string Id => "p2p-circuit";

    public static Multiaddress[] GetDefaultAddresses(PeerId peerId) => [$"/p2p-circuit/p2p/{peerId}"];

    public static bool IsAddressMatch(Multiaddress addr) => addr.Has<P2PCircuit>();

    /// <summary>Accepts the relayed connections that relays open to this peer over the stop protocol.</summary>
    /// <remarks>
    /// The listener has no address of its own, so it reports itself bound without publishing one. A peer is
    /// reachable at <c>&lt;relay&gt;/p2p-circuit/p2p/&lt;peer&gt;</c> only while it holds a reservation at that relay.
    /// </remarks>
    public async Task ListenAsync(ITransportContext context, Multiaddress listenAddr, CancellationToken token)
    {
        if (!_listeners.TryAdd(context.Peer, context))
        {
            throw new Libp2pSetupException($"Peer {context.Peer.Identity.PeerId} already listens on p2p-circuit");
        }

        try
        {
            context.ListenerBound(listenAddr);
            await Task.Delay(Timeout.Infinite, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        finally
        {
            _listeners.TryRemove(new KeyValuePair<ILocalPeer, ITransportContext>(context.Peer, context));
            context.ListenerStopped();
        }
    }

    /// <summary>Dials <c>&lt;relay&gt;/p2p-circuit/p2p/&lt;target&gt;</c>: connects to the relay and asks it for a circuit to the target.</summary>
    public async Task DialAsync(ITransportContext context, Multiaddress remoteAddr, CancellationToken token)
    {
        Multiaddress relayAddr = new Multiaddress().Add(remoteAddr.Protocols.Take(remoteAddr.Protocols.FindLastIndex(p => p is P2PCircuit)).ToArray());
        PeerId relay = relayAddr.GetPeerId() ?? throw new Libp2pException($"{remoteAddr} does not name the relay with /p2p before /p2p-circuit");
        PeerId target = remoteAddr.GetPeerId() ?? throw new Libp2pException($"{remoteAddr} does not name the target with /p2p after /p2p-circuit");

        ISession relaySession = await context.Peer.DialAsync(relayAddr, token).ConfigureAwait(false);
        _logger?.LogDebug("Dialing {Target} through relay {Relay}", target, relay);
        await relaySession.DialAsync(new HopConnect(context, target, remoteAddr.Clone()), token).ConfigureAwait(false);
    }

    /// <summary>Creates an inbound relayed connection, or returns null when the peer does not listen on p2p-circuit.</summary>
    internal INewConnectionContext? CreateInboundConnection(ILocalPeer peer)
        => _listeners.TryGetValue(peer, out ITransportContext? listener) ? listener.CreateConnection() : null;

    /// <summary>Runs a relayed connection over a hop or stop stream until the connection ends.</summary>
    internal static async Task RunConnectionAsync(INewConnectionContext connection, IChannel circuit, ISessionContext relay, Multiaddress remoteAddr)
    {
        try
        {
            connection.State.LocalAddress = relay.State.LocalAddress?.Encapsulate(Circuit);
            connection.State.RemoteAddress = remoteAddr;
            await connection.Upgrade(circuit).ConfigureAwait(false);
        }
        finally
        {
            connection.Dispose();
            await connection.Completion.ConfigureAwait(false);
        }
    }

    /// <summary>Sends a hop CONNECT and, once the relay confirms, runs the relayed connection over the same stream.</summary>
    private sealed class HopConnect(ITransportContext transport, PeerId target, Multiaddress remoteAddr) : ISessionProtocol
    {
        public string Id => RelayHopProtocol.ProtocolId;

        public Task ListenAsync(IChannel downChannel, ISessionContext context) => throw new NotSupportedException();

        public async Task DialAsync(IChannel downChannel, ISessionContext context)
        {
            await downChannel.WriteSizeAndProtobufAsync(new HopMessage
            {
                Type = HopMessage.Types.Type.Connect,
                Peer = new Peer { Id = ByteString.CopyFrom(target.Bytes) }
            }).ConfigureAwait(false);
            HopMessage response = await downChannel.ReadPrefixedProtobufAsync(HopMessage.Parser).ConfigureAwait(false);
            if (response.Type != HopMessage.Types.Type.Status)
            {
                throw new Libp2pException($"Relay {context.State.RemotePeerId} answered the circuit to {target} with a {response.Type} message instead of a status");
            }

            if (response.Status != Status.Ok)
            {
                throw new CircuitRelayException(response.Status, $"Relay {context.State.RemotePeerId} refused the circuit to {target}: {response.Status}");
            }

            await RunConnectionAsync(transport.CreateConnection(), downChannel, context, remoteAddr).ConfigureAwait(false);
        }
    }
}
