// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Multiformats.Address;
using Multiformats.Address.Protocols;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Discovery;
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
public class P2pCircuitProtocol(ILoggerFactory? loggerFactory = null, IPeerStore? peerStore = null) : ITransportProtocol
{
    private static readonly Multiaddress Circuit = "/p2p-circuit";
    private readonly ILogger<P2pCircuitProtocol>? _logger = loggerFactory?.CreateLogger<P2pCircuitProtocol>();

    /// <summary>How long a relay has to answer a RESERVE: go-libp2p v0.52.0's <c>ReserveTimeout</c> (<see href="https://github.com/libp2p/go-libp2p/blob/v0.52.0/p2p/protocol/circuitv2/client/reservation.go#L19">reservation.go:19</see>).</summary>
    internal static readonly TimeSpan ReserveTimeout = TimeSpan.FromMinutes(1);
    /// <summary>How long before expiry a reservation is refreshed: go-libp2p v0.52.0 AutoRelay's <c>rsvpExpirationSlack</c> (<see href="https://github.com/libp2p/go-libp2p/blob/v0.52.0/p2p/host/autorelay/relay_finder.go#L39">relay_finder.go:39</see>).</summary>
    internal static readonly TimeSpan RefreshBeforeExpiry = TimeSpan.FromMinutes(2);
    /// <summary>Longest wait between refreshes, whatever expiry the relay grants. go-libp2p v0.52.0's relay grants one hour (<see href="https://github.com/libp2p/go-libp2p/blob/v0.52.0/p2p/protocol/circuitv2/relay/resources.go#L50">resources.go:50</see>).</summary>
    internal static readonly TimeSpan MaxRefreshInterval = TimeSpan.FromHours(1);

    /// <summary>
    /// Listeners that accept relayed connections, by local peer and relay, with no relay for <c>/p2p-circuit</c>.
    /// For a relay, the listener whose route holds the reservation. Every peer built from the same factory shares this instance.
    /// </summary>
    private readonly ConcurrentDictionary<(ILocalPeer Peer, PeerId? Relay), ITransportContext> _listeners = new();

    /// <summary>Listeners on routes to the same relay, by local peer and relay.</summary>
    private readonly Dictionary<(ILocalPeer Peer, PeerId Relay), RelayRoutes> _routes = [];

    public string Id => "p2p-circuit";

    public static Multiaddress[] GetDefaultAddresses(PeerId peerId) => [$"/p2p-circuit/p2p/{peerId}"];

    public static bool IsAddressMatch(Multiaddress addr) => addr.Has<P2PCircuit>();

    /// <summary>
    /// Listens on <c>/p2p-circuit</c> to accept relayed connections through any relay, or on
    /// <c>&lt;relay&gt;/p2p-circuit</c> to reserve a slot at that relay and accept relayed connections through it.
    /// </summary>
    /// <remarks>
    /// <c>/p2p-circuit</c> has no address of its own, so it reports itself bound without publishing one.
    /// <c>&lt;relay&gt;/p2p-circuit</c> publishes <c>&lt;relay&gt;/p2p-circuit/p2p/&lt;peer&gt;</c> once the relay grants the
    /// reservation (see <see cref="PublishedRelayAddress"/>), and refreshes the reservation before it expires. A refused
    /// or failed refresh, or a closed connection to the relay, withdraws the address and ends the listener. go-libp2p
    /// v0.52.0's AutoRelay likewise drops a relay whose refresh fails or that disconnects
    /// (<see href="https://github.com/libp2p/go-libp2p/blob/v0.52.0/p2p/host/autorelay/relay_finder.go#L708">relay_finder.go:708</see>,
    /// <see href="https://github.com/libp2p/go-libp2p/blob/v0.52.0/p2p/host/autorelay/relay_finder.go#L153">relay_finder.go:153</see>).
    /// Listeners on several routes to the same relay take turns: one holds the reservation, and the next takes over
    /// when it ends.
    /// </remarks>
    public async Task ListenAsync(ITransportContext context, Multiaddress listenAddr, CancellationToken token)
    {
        int circuit = listenAddr.Protocols.FindLastIndex(p => p is P2PCircuit);
        if (circuit == 0)
        {
            await AcceptThroughAnyRelayAsync(context, listenAddr, token).ConfigureAwait(false);
            return;
        }

        Multiaddress relayAddr = new Multiaddress().Add(listenAddr.Protocols.Take(circuit).ToArray());
        PeerId relay = relayAddr.GetPeerId() ?? throw new Libp2pSetupException($"{listenAddr} does not name the relay with /p2p before /p2p-circuit");
        (ILocalPeer, PeerId) key = (context.Peer, relay);
        RelayRoutes routes;
        lock (_routes)
        {
            routes = _routes.TryGetValue(key, out RelayRoutes? existing) ? existing : _routes[key] = new();
            routes.Listeners++;
        }

        try
        {
            context.ListenerBound(listenAddr);
            await routes.Turn.WaitAsync(token).ConfigureAwait(false);
            try
            {
                _listeners[(context.Peer, relay)] = context;
                await KeepReservationAsync(context, relayAddr, relay, token).ConfigureAwait(false);
            }
            finally
            {
                _listeners.TryRemove(new KeyValuePair<(ILocalPeer, PeerId?), ITransportContext>((context.Peer, relay), context));
                routes.Turn.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            lock (_routes)
            {
                if (--routes.Listeners == 0) _routes.Remove(key);
            }

            context.ListenerStopped();
        }
    }

    private async Task AcceptThroughAnyRelayAsync(ITransportContext context, Multiaddress listenAddr, CancellationToken token)
    {
        if (!_listeners.TryAdd((context.Peer, null), context))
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
            _listeners.TryRemove(new KeyValuePair<(ILocalPeer, PeerId?), ITransportContext>((context.Peer, null), context));
            context.ListenerStopped();
        }
    }

    /// <summary>Reserves a slot at the relay, publishes the circuit address and refreshes the reservation until the listener stops.</summary>
    private async Task KeepReservationAsync(ITransportContext context, Multiaddress relayAddr, PeerId relay, CancellationToken token)
    {
        ISession? session = null;
        try
        {
            session = await DialRelayAsync(context.Peer, relayAddr, relay, token).ConfigureAwait(false);
            Multiaddress? circuitAddr = null;
            using CancellationTokenSource connected = CancellationTokenSource.CreateLinkedTokenSource(token, session.Closed);
            DateTimeOffset deadline = context.Clock.GetUtcNow() + ReserveTimeout;
            while (true)
            {
                DateTimeOffset expiry = await ReserveAsync(session, relay, context.Clock, deadline, connected.Token).ConfigureAwait(false);
                _logger?.LogDebug("Reserved a slot at relay {Relay} until {Expiry}", relay, expiry);
                circuitAddr ??= PublishedRelayAddress(relayAddr, relay, session)?.Encapsulate($"/p2p-circuit/p2p/{context.Peer.Identity.PeerId}");
                if (circuitAddr is null)
                {
                    _logger?.LogDebug("No endpoint of relay {Relay} is known, so no circuit through it is published", relay);
                }
                else
                {
                    context.ListenerReady(circuitAddr);
                }

                // Refresh two minutes before expiry, or halfway to a shorter one, and at least hourly.
                TimeSpan remaining = expiry - context.Clock.GetUtcNow();
                TimeSpan delay = remaining > 2 * RefreshBeforeExpiry ? remaining - RefreshBeforeExpiry : remaining / 2;
                delay = delay < TimeSpan.Zero ? TimeSpan.Zero : delay < MaxRefreshInterval ? delay : MaxRefreshInterval;
                await Task.Delay(delay, context.Clock, connected.Token).ConfigureAwait(false);

                // Give up on the refresh once the reservation expires.
                deadline = context.Clock.GetUtcNow() + ReserveTimeout;
                deadline = deadline < expiry ? deadline : expiry;
            }
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            _logger?.LogDebug(ex, "Stopped listening through relay {Relay}", relay);
            if (ex is OperationCanceledException && session?.Closed.IsCancellationRequested == true)
            {
                throw new Libp2pException($"The connection to relay {relay} closed", ex);
            }

            throw;
        }
    }

    /// <summary>Dials <c>&lt;relay&gt;/p2p-circuit/p2p/&lt;target&gt;</c>: connects to the relay and asks it for a circuit to the target.</summary>
    public async Task DialAsync(ITransportContext context, Multiaddress remoteAddr, CancellationToken token)
    {
        Multiaddress relayAddr = new Multiaddress().Add(remoteAddr.Protocols.Take(remoteAddr.Protocols.FindLastIndex(p => p is P2PCircuit)).ToArray());
        PeerId relay = relayAddr.GetPeerId() ?? throw new Libp2pException($"{remoteAddr} does not name the relay with /p2p before /p2p-circuit");
        PeerId target = remoteAddr.GetPeerId() ?? throw new Libp2pException($"{remoteAddr} does not name the target with /p2p after /p2p-circuit");

        ISession relaySession = await DialRelayAsync(context.Peer, relayAddr, relay, token).ConfigureAwait(false);
        _logger?.LogDebug("Dialing {Target} through relay {Relay}", target, relay);
        await relaySession.DialAsync(new HopConnect(context, target, remoteAddr.Clone()), token).ConfigureAwait(false);
    }

    /// <summary>The relay address to publish the circuit under, or null when no endpoint of the relay is known.</summary>
    /// <remarks>
    /// A listen address that names an endpoint of the relay is published as given. A <c>/dnsaddr</c> or <c>/p2p</c>-only
    /// address names none other peers could use, so it is replaced by the most widely reachable of the endpoint this
    /// peer dialed the relay at and the relay's addresses in the peer store, the dialed endpoint winning a tie. Until a
    /// circuit is published this is tried again at every refresh, since the peer store can learn an address later.
    /// </remarks>
    private Multiaddress? PublishedRelayAddress(Multiaddress relayAddr, PeerId relay, ISession session)
    {
        if (relayAddr.Protocols.Count > 1 && !relayAddr.Has<DnsAddr>()) return relayAddr;
        IEnumerable<Multiaddress> candidates = peerStore is not null && peerStore.TryGetPeerInfo(relay, out PeerMetadata? info) && info.Addresses is not null
            ? info.Addresses.Where(a => a.Protocols.Count > 1 && !a.Has<DnsAddr>() && !a.Has<P2PCircuit>() && !a.IsUnspecified())
            : [];
        if (session.Direction == ConnectionDirection.Outbound) candidates = candidates.Prepend(session.RemoteAddress);
        Multiaddress? known = candidates.OrderBy(Reach).FirstOrDefault();
        return known is null || known.Has<P2P>() ? known : known.Encapsulate($"/p2p/{relay}");
    }

    /// <summary>
    /// Ranks a relay address by how widely it can be dialed: 0 for a public IP or host name, 1 for a private IP or
    /// private-use host name, 2 for loopback, link-local and other special-use IPs and for localhost and unresolvable
    /// names. A relay's signed peer record lists all of them.
    /// </summary>
    /// <remarks>
    /// Host names follow go-multiaddr v0.16.1's <c>IsPublicAddr</c>
    /// (<see href="https://github.com/multiformats/go-multiaddr/blob/v0.16.1/net/private.go#L144-L162">private.go:144-162</see>):
    /// localhost names (<see href="https://github.com/multiformats/go-multiaddr/blob/v0.16.1/net/private.go#L89-L91">:89-91</see>)
    /// and unresolvable names (<see href="https://github.com/multiformats/go-multiaddr/blob/v0.16.1/net/private.go#L63-L73">:63-73</see>)
    /// are not public, and neither are private-use names such as <c>.local</c>
    /// (<see href="https://github.com/multiformats/go-multiaddr/blob/v0.16.1/net/private.go#L75-L87">:75-87</see>), which rank
    /// with private IPs here.
    /// </remarks>
    private static int Reach(Multiaddress addr)
    {
        string? host = addr.Get<DNS>()?.ToString() ?? addr.Get<DNS4>()?.ToString() ?? addr.Get<DNS6>()?.ToString();
        if (host is not null)
        {
            return InDomain(host, LoopbackOrUnresolvableDomains) ? 2 : InDomain(host, PrivateUseDomains) ? 1 : 0;
        }

        return addr.GetDirectIPAddress() is null || addr.IsPublicAddressCandidate() ? 0 : addr.IsPrivateAddress() ? 1 : 2;
    }

    private static readonly string[] LoopbackOrUnresolvableDomains = ["localhost", "in-addr.arpa", "ip6.arpa", "invalid"];
    private static readonly string[] PrivateUseDomains = ["home.arpa", "local", "test"];

    private static bool InDomain(string host, string[] domains)
    {
        string name = host.TrimEnd('.');
        return domains.Any(d => name.Equals(d, StringComparison.OrdinalIgnoreCase) || name.EndsWith($".{d}", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Connects to the relay, through the peer store when the address names only the relay's peer id.</summary>
    private static Task<ISession> DialRelayAsync(ILocalPeer peer, Multiaddress relayAddr, PeerId relay, CancellationToken token)
        => relayAddr.Protocols.Count == 1 ? peer.DialAsync(relay, token) : peer.DialAsync(relayAddr, token);

    /// <summary>
    /// Creates an inbound relayed connection through the relay, or returns null when the peer listens neither on
    /// that relay's circuit nor on p2p-circuit.
    /// </summary>
    internal INewConnectionContext? CreateInboundConnection(ILocalPeer peer, PeerId? relay)
        => _listeners.TryGetValue((peer, relay), out ITransportContext? listener) || _listeners.TryGetValue((peer, null), out listener)
            ? listener.CreateConnection()
            : null;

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

    /// <summary>Listeners on routes to one relay. They take turns holding the reservation.</summary>
    private sealed class RelayRoutes
    {
        public SemaphoreSlim Turn { get; } = new(1, 1);
        public int Listeners;
    }

    /// <summary>
    /// Sends a hop RESERVE and returns when the granted reservation expires. The deadline covers the whole dial,
    /// stream setup and protocol negotiation included.
    /// </summary>
    private static async Task<DateTimeOffset> ReserveAsync(ISession session, PeerId relay, TimeProvider clock, DateTimeOffset deadline, CancellationToken token)
    {
        TimeSpan budget = deadline - clock.GetUtcNow();
        if (budget <= TimeSpan.Zero)
        {
            throw new Libp2pException($"The reservation at relay {relay} expired before it was refreshed");
        }

        using CancellationTokenSource expiry = new(budget, clock);
        using CancellationTokenSource dial = CancellationTokenSource.CreateLinkedTokenSource(token, expiry.Token);
        HopReserve reserve = new(clock, dial.Token);
        try
        {
            await session.DialAsync(reserve, dial.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (expiry.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new Libp2pException($"Relay {relay} did not answer the reservation in time", ex);
        }

        return reserve.Expiry;
    }

    /// <summary>Sends a hop RESERVE and reads the reservation the relay grants.</summary>
    private sealed class HopReserve(TimeProvider clock, CancellationToken deadline) : ISessionProtocol
    {
        private static readonly ulong MaxExpire = (ulong)DateTimeOffset.MaxValue.ToUnixTimeSeconds();

        /// <summary>When the granted reservation expires.</summary>
        public DateTimeOffset Expiry { get; private set; }

        public string Id => RelayHopProtocol.ProtocolId;

        public Task ListenAsync(IChannel downChannel, ISessionContext context) => throw new NotSupportedException();

        public async Task DialAsync(IChannel downChannel, ISessionContext context)
        {
            // The deadline aborts the stream, which ends a write the relay never drains as well as the read.
            using CancellationTokenRegistration abort = deadline.Register(static state => _ = ((IChannel)state!).AbortAsync(), downChannel);
            await downChannel.WriteSizeAndProtobufAsync(new HopMessage { Type = HopMessage.Types.Type.Reserve }).ConfigureAwait(false);
            HopMessage response = await downChannel.ReadPrefixedProtobufAsync(HopMessage.Parser).ConfigureAwait(false);
            if (response.Type != HopMessage.Types.Type.Status)
            {
                throw new Libp2pException($"Relay {context.State.RemotePeerId} answered the reservation with a {response.Type} message instead of a status");
            }

            if (response.Status != Status.Ok)
            {
                throw new CircuitRelayException(response.Status, $"Relay {context.State.RemotePeerId} refused the reservation: {response.Status}");
            }

            DateTimeOffset expiry = response.Reservation is not { } reservation ? DateTimeOffset.MinValue
                : reservation.Expire < MaxExpire ? DateTimeOffset.FromUnixTimeSeconds((long)reservation.Expire) : DateTimeOffset.MaxValue;
            if (expiry <= clock.GetUtcNow())
            {
                throw new Libp2pException($"Relay {context.State.RemotePeerId} granted a reservation that has already expired");
            }

            Expiry = expiry;
        }
    }
}
