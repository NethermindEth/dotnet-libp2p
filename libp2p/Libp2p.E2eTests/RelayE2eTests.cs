// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Google.Protobuf;
using Google.Protobuf.Collections;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.DependencyInjection;
using Multiformats.Address;
using Multiformats.Address.Protocols;
using Nethermind.Libp2p;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Discovery;
using Nethermind.Libp2p.Core.Exceptions;
using Nethermind.Libp2p.Core.TestsBase;
using Nethermind.Libp2p.Protocols;
using Nethermind.Libp2p.Protocols.Relay;
using Nethermind.Libp2p.Protocols.Relay.Dto;
using NSubstitute;
using NUnit.Framework;

namespace Libp2p.E2eTests;

/// <summary>
/// Circuit relay v2 E2e tests. These run in Libp2p.E2eTests (not Pubsub E2eTests);
/// any failure in Libp2p.Protocols.Pubsub.E2eTests is unrelated (e.g. flaky reconnection tests).
/// </summary>
public class RelayE2eTestSetup(params int[] peersWithoutCircuitListener) : E2eTestSetup
{
    /// <summary>Clock of the peers added next, or null for the system clock.</summary>
    public TimeProvider? Clock { get; set; }

    /// <summary>Stop handler of the peers added next in place of relay support, or null for relay support.</summary>
    public StallingStopProtocol? StopHandler { get; set; }

    protected override IPeerFactoryBuilder ConfigureLibp2p(ILibp2pPeerFactoryBuilder builder)
    {
        // Reuse the base stack (Identify, RequestResponse sample, etc.) and enable relay support.
        return StopHandler is null ? base.ConfigureLibp2p(builder.WithRelay()) : base.ConfigureLibp2p(builder).AddProtocol(StopHandler);
    }

    protected override IServiceCollection ConfigureServices(IServiceCollection col)
        => Clock is null ? base.ConfigureServices(col) : base.ConfigureServices(col).AddSingleton<TimeProvider>(Clock);

    protected override Multiaddress[] GetListenAddresses(int index) => peersWithoutCircuitListener.Contains(index)
        ? [Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")]
        : [Multiaddress.Decode("/ip4/127.0.0.1/tcp/0"), Multiaddress.Decode("/p2p-circuit")];
}

/// <summary>Accepts stop streams and never answers them.</summary>
public class StallingStopProtocol : ISessionListenerProtocol
{
    public TaskCompletionSource Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string Id => "/libp2p/circuit/relay/0.2.0/stop";

    public async Task ListenAsync(IChannel downChannel, ISessionContext context)
    {
        Received.TrySetResult();
        await Task.Delay(Timeout.Infinite, context.Token);
    }
}

[TestFixture]
public class RelayE2eTests
{
    [Test]
    public async Task CircuitRelay_ReserveAndConnect_Succeeds()
    {
        const int relayIndex = 0;
        const int initiatorIndex = 1;
        const int targetIndex = 2;

        await using RelayE2eTestSetup test = new();

        await test.AddPeersAsync(3);

        ILocalPeer relay = test.Peers[relayIndex];
        ILocalPeer initiator = test.Peers[initiatorIndex];
        ILocalPeer target = test.Peers[targetIndex];

        // Use first listen address of the relay for simplicity (all are localhost in tests).
        Multiaddress relayAddr = relay.ListenAddresses.First();

        // 1. Target reserves a slot at the relay (Hop RESERVE).
        ISession targetToRelaySession = await target.DialAsync(relayAddr);

        HopMessage reserveRequest = new()
        {
            Type = HopMessage.Types.Type.Reserve
        };

        HopMessage reserveResponse =
            await targetToRelaySession.DialAsync<RelayHopProtocol, HopMessage, HopMessage>(reserveRequest);

        Assert.That(reserveResponse.Status, Is.EqualTo(Status.Ok), "RESERVE should succeed");
        Assert.That(reserveResponse.Reservation, Is.Not.Null, "Reservation details should be present");
        Assert.That(reserveResponse.Reservation.Addrs.Count, Is.GreaterThan(0), "Relay should report at least one listen address");

        // Sanity-check that the reservation is visible in the relay's reservation store.
        IRelayReservationStore reservationStore =
            (IRelayReservationStore)test.ServiceProviders[relayIndex].GetService(typeof(IRelayReservationStore))!;

        ReservationEntry? entry = reservationStore.TryGet(target.Identity.PeerId);
        Assert.That(entry, Is.Not.Null, "Reservation entry should exist for target peer");

        // 2. Initiator asks the relay to CONNECT to the reserved target (Hop CONNECT).
        ISession initiatorToRelaySession = await initiator.DialAsync(relayAddr);

        HopMessage connectRequest = new()
        {
            Type = HopMessage.Types.Type.Connect,
            Peer = new Peer
            {
                Id = ByteString.CopyFrom(target.Identity.PeerId.Bytes)
            }
        };

        HopMessage connectResponse =
            await initiatorToRelaySession.DialAsync<RelayHopProtocol, HopMessage, HopMessage>(connectRequest);

        Assert.That(connectResponse.Status, Is.EqualTo(Status.Ok), "CONNECT should succeed once reservation exists");
    }

    [Test]
    public async Task CircuitAddress_DialsTargetThroughRelay_AndCarriesApplicationData()
    {
        await using RelayE2eTestSetup test = new();
        await test.AddPeersAsync(3);
        (ILocalPeer relay, ILocalPeer initiator, ILocalPeer target) = (test.Peers[0], test.Peers[1], test.Peers[2]);
        await ReserveAsync(target, relay);

        ISession session = await initiator.DialAsync(CircuitAddress(relay, target)).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(session.RemotePeerId, Is.EqualTo(target.Identity.PeerId));
        Assert.That(session.RemoteAddress.Has<P2PCircuit>(), Is.True);
        Assert.That(await session.DialAsync<IncrementNumberTestProtocol, int, int>(41).WaitAsync(TimeSpan.FromSeconds(10)), Is.EqualTo(42));
        await session.DialAsync<PingProtocol>().WaitAsync(TimeSpan.FromSeconds(10));

        ISession inbound = target.Sessions.Single(s => s.RemotePeerId == initiator.Identity.PeerId);
        Assert.That(inbound.RemoteAddress.ToString(), Does.EndWith($"/p2p/{relay.Identity.PeerId}/p2p-circuit/p2p/{initiator.Identity.PeerId}"));
        Assert.That(await inbound.DialAsync<IncrementNumberTestProtocol, int, int>(1).WaitAsync(TimeSpan.FromSeconds(10)), Is.EqualTo(2));
    }

    [Test]
    public async Task CircuitAddress_WithoutReservation_FailsWithNoReservation()
    {
        await using RelayE2eTestSetup test = new();
        await test.AddPeersAsync(3);
        (ILocalPeer relay, ILocalPeer initiator, ILocalPeer target) = (test.Peers[0], test.Peers[1], test.Peers[2]);

        PeerConnectionException? failure = Assert.ThrowsAsync<PeerConnectionException>(
            async () => await initiator.DialAsync(CircuitAddress(relay, target)).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.That(failure!.InnerException, Is.TypeOf<CircuitRelayException>());
        Assert.That(((CircuitRelayException)failure.InnerException!).Status, Is.EqualTo(Status.NoReservation));
    }

    [Test]
    public async Task CircuitAddress_TargetNotListeningOnCircuit_FailsWithConnectionFailed()
    {
        await using RelayE2eTestSetup test = new(2);
        await test.AddPeersAsync(3);
        (ILocalPeer relay, ILocalPeer initiator, ILocalPeer target) = (test.Peers[0], test.Peers[1], test.Peers[2]);
        await ReserveAsync(target, relay);

        PeerConnectionException? failure = Assert.ThrowsAsync<PeerConnectionException>(
            async () => await initiator.DialAsync(CircuitAddress(relay, target)).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.That(failure!.InnerException, Is.TypeOf<CircuitRelayException>());
        Assert.That(((CircuitRelayException)failure.InnerException!).Status, Is.EqualTo(Status.ConnectionFailed));
    }

    [Test]
    public async Task CircuitAddress_TargetNeverAnswersStop_FailsAfterHandshakeTimeout()
    {
        await using RelayE2eTestSetup test = new(2);
        ManualTimeProvider relayClock = new();
        StallingStopProtocol stop = new();
        test.Clock = relayClock;
        await test.AddPeersAsync(1);
        test.Clock = null;
        await test.AddPeersAsync(1);
        test.StopHandler = stop;
        await test.AddPeersAsync(1);
        (ILocalPeer relay, ILocalPeer initiator, ILocalPeer target) = (test.Peers[0], test.Peers[1], test.Peers[2]);
        ISession reservation = await target.DialAsync(relay.ListenAddresses.First());
        HopMessage reserved = await reservation.DialAsync(new RelayHopProtocol(new RelayReservationStore()), new HopMessage { Type = HopMessage.Types.Type.Reserve });
        Assert.That(reserved.Status, Is.EqualTo(Status.Ok));

        Task<ISession> dial = initiator.DialAsync(CircuitAddress(relay, target));
        await stop.Received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // The target can see the stream before the relay finishes negotiating it and starts its timer.
        await UntilAsync(() => relayClock.ActiveTimersFor(RelayHopProtocol.StopHandshakeTimeout) == 1);
        relayClock.Advance(RelayHopProtocol.StopHandshakeTimeout);

        PeerConnectionException? failure = Assert.ThrowsAsync<PeerConnectionException>(async () => await dial.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.That(failure!.InnerException, Is.TypeOf<CircuitRelayException>());
        Assert.That(((CircuitRelayException)failure.InnerException!).Status, Is.EqualTo(Status.ConnectionFailed));
    }

    [Test]
    public async Task Relay_TargetNeverDrainsStop_FailsAfterHandshakeTimeout()
    {
        // Over yamux the write completes as soon as the stream's send pump takes it, so it only blocks once the
        // target's whole connection is backed up. A bare channel blocks it deterministically: a write completes
        // only when a reader takes it, and nothing reads the target's end.
        ManualTimeProvider clock = new();
        PeerId target = TestPeers.PeerId(2);
        Channel stop = new();
        ISessionContext targetSession = Substitute.For<ISessionContext>();
        targetSession.Clock.Returns(clock);
        targetSession.DialAsync(Arg.Any<ISessionProtocol>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<ISessionProtocol>().DialAsync(stop, targetSession));
        RelayReservationStore reservations = new();
        reservations.Add(target, ulong.MaxValue, [], null, targetSession);
        ISessionContext initiatorSession = Substitute.For<ISessionContext>();
        initiatorSession.State.Returns(new State { RemoteAddress = TestPeers.Multiaddr(1) });
        Channel hop = new();
        IChannel initiatorEnd = hop.Reverse;

        Task relaying = new RelayHopProtocol(reservations).ListenAsync(hop, initiatorSession);
        await initiatorEnd.WriteSizeAndProtobufAsync(new HopMessage
        {
            Type = HopMessage.Types.Type.Connect,
            Peer = new Peer { Id = ByteString.CopyFrom(target.Bytes) }
        });
        await UntilAsync(() => clock.ActiveTimersFor(RelayHopProtocol.StopHandshakeTimeout) == 1);
        clock.Advance(RelayHopProtocol.StopHandshakeTimeout);

        HopMessage response = await initiatorEnd.ReadPrefixedProtobufAsync(HopMessage.Parser).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(response.Status, Is.EqualTo(Status.ConnectionFailed));
        await relaying.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [TestCase(StopMessage.Types.Type.Status, Status.Ok)]
    [TestCase(StopMessage.Types.Type.Connect, Status.ConnectionFailed)]
    [TestCase(null, Status.ConnectionFailed)]
    public async Task Relay_ConfirmsTheCircuitOnlyOnAStopStatus(StopMessage.Types.Type? replyType, Status expected)
    {
        PeerId target = TestPeers.PeerId(2);
        Channel stop = new();
        IChannel targetEnd = stop.Reverse;
        ISessionContext targetSession = Substitute.For<ISessionContext>();
        targetSession.Clock.Returns(TimeProvider.System);
        targetSession.DialAsync(Arg.Any<ISessionProtocol>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<ISessionProtocol>().DialAsync(stop, targetSession));
        RelayReservationStore reservations = new();
        reservations.Add(target, ulong.MaxValue, [], null, targetSession);
        ISessionContext initiatorSession = Substitute.For<ISessionContext>();
        initiatorSession.State.Returns(new State { RemoteAddress = TestPeers.Multiaddr(1) });
        Channel hop = new();
        IChannel initiatorEnd = hop.Reverse;

        Task relaying = new RelayHopProtocol(reservations).ListenAsync(hop, initiatorSession);
        await initiatorEnd.WriteSizeAndProtobufAsync(new HopMessage
        {
            Type = HopMessage.Types.Type.Connect,
            Peer = new Peer { Id = ByteString.CopyFrom(target.Bytes) }
        });
        await targetEnd.ReadPrefixedProtobufAsync(StopMessage.Parser).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        StopMessage reply = new() { Status = Status.Ok };
        if (replyType is { } type) reply.Type = type;
        await targetEnd.WriteSizeAndProtobufAsync(reply);

        HopMessage response = await initiatorEnd.ReadPrefixedProtobufAsync(HopMessage.Parser).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(response.Status, Is.EqualTo(expected));
        if (expected == Status.Ok)
        {
            await initiatorEnd.WriteLineAsync("relayed");
            Assert.That(await targetEnd.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)), Is.EqualTo("relayed"));
        }
        else
        {
            await relaying.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [TestCase(HopMessage.Types.Type.Status, true)]
    [TestCase(HopMessage.Types.Type.Connect, false)]
    [TestCase(null, false)]
    public async Task CircuitDial_UpgradesOnlyOnAHopStatus(HopMessage.Types.Type? replyType, bool upgrades)
    {
        Channel hop = new();
        IChannel relayEnd = hop.Reverse;
        ISessionContext relaySession = Substitute.For<ISessionContext>();
        relaySession.State.Returns(new State { RemoteAddress = TestPeers.Multiaddr(1) });
        ISession relay = Substitute.For<ISession>();
        relay.DialAsync(Arg.Any<ISessionProtocol>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<ISessionProtocol>().DialAsync(hop, relaySession));
        ITransportContext transport = Substitute.For<ITransportContext>();
        transport.Peer.DialAsync(Arg.Any<Multiaddress>(), Arg.Any<CancellationToken>()).Returns(relay);
        INewConnectionContext connection = Substitute.For<INewConnectionContext>();
        connection.State.Returns(new State());
        transport.CreateConnection().Returns(connection);

        Task dial = new P2pCircuitProtocol().DialAsync(transport, $"{TestPeers.Multiaddr(1)}/p2p-circuit/p2p/{TestPeers.PeerId(2)}", CancellationToken.None);
        await relayEnd.ReadPrefixedProtobufAsync(HopMessage.Parser).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        HopMessage reply = new() { Status = Status.Ok };
        if (replyType is { } type) reply.Type = type;
        await relayEnd.WriteSizeAndProtobufAsync(reply);

        if (upgrades)
        {
            await dial.WaitAsync(TimeSpan.FromSeconds(10));
        }
        else
        {
            Assert.ThrowsAsync<Libp2pException>(async () => await dial.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        transport.Received(upgrades ? 1 : 0).CreateConnection();
    }

    [Test]
    public async Task RelayedConnection_RefusesHopRequests()
    {
        await using RelayE2eTestSetup test = new();
        await test.AddPeersAsync(3);
        (ILocalPeer relay, ILocalPeer initiator, ILocalPeer target) = (test.Peers[0], test.Peers[1], test.Peers[2]);
        await ReserveAsync(target, relay);
        ISession session = await initiator.DialAsync(CircuitAddress(relay, target)).WaitAsync(TimeSpan.FromSeconds(10));

        HopMessage response = await session.DialAsync<RelayHopProtocol, HopMessage, HopMessage>(
            new HopMessage { Type = HopMessage.Types.Type.Reserve }).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(response.Status, Is.EqualTo(Status.PermissionDenied));
    }

    [Test]
    public async Task RelayedConnection_IdentifyObservesTheCircuitNotTheRelayEndpoint()
    {
        await using RelayE2eTestSetup test = new();
        await test.AddPeersAsync(3);
        (ILocalPeer relay, ILocalPeer initiator, ILocalPeer target) = (test.Peers[0], test.Peers[1], test.Peers[2]);
        await ReserveAsync(target, relay);
        ISession session = await initiator.DialAsync(CircuitAddress(relay, target)).WaitAsync(TimeSpan.FromSeconds(10));

        IdentifyResult identify = await session.DialAsync<IdentifyProtocol, IdentifyResult>().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(Multiaddress.Decode(identify.ObservedAddress!.ToByteArray()).ToString(), Is.EqualTo($"{relay.ListenAddresses.First()}/p2p-circuit"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task RelayedConnection_ClosesOnBothEndsWhenOneEndLeavesRelay(bool initiatorLeaves)
    {
        await using RelayE2eTestSetup test = new();
        await test.AddPeersAsync(3);
        (ILocalPeer relay, ILocalPeer initiator, ILocalPeer target) = (test.Peers[0], test.Peers[1], test.Peers[2]);
        await ReserveAsync(target, relay);
        ISession session = await initiator.DialAsync(CircuitAddress(relay, target)).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(await session.DialAsync<IncrementNumberTestProtocol, int, int>(1).WaitAsync(TimeSpan.FromSeconds(10)), Is.EqualTo(2));
        ISession inbound = target.Sessions.Single(s => s.RemotePeerId == initiator.Identity.PeerId);
        Task closed = Task.WhenAll(WhenClosed(session), WhenClosed(inbound));

        ILocalPeer leaving = initiatorLeaves ? initiator : target;
        await leaving.Sessions.Single(s => s.RemotePeerId == relay.Identity.PeerId).DisconnectAsync();

        await closed.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task ReserveAsync(ILocalPeer target, ILocalPeer relay)
    {
        ISession session = await target.DialAsync(relay.ListenAddresses.First());
        HopMessage response = await session.DialAsync<RelayHopProtocol, HopMessage, HopMessage>(new HopMessage { Type = HopMessage.Types.Type.Reserve });
        Assert.That(response.Status, Is.EqualTo(Status.Ok));
    }

    private static Multiaddress CircuitAddress(ILocalPeer relay, ILocalPeer target)
        => Multiaddress.Decode($"{relay.ListenAddresses.First()}/p2p-circuit/p2p/{target.Identity.PeerId}");

    private static async Task UntilAsync(Func<bool> condition)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    private static Task WhenClosed(ISession session)
    {
        TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Closed.Register(() => closed.TrySetResult());
        return closed.Task;
    }
}
