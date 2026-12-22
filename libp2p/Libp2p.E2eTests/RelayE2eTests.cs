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
using System.Collections.Concurrent;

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

        ReservationEntry? entry = reservationStore.TryGet(relay.Identity.PeerId, target.Identity.PeerId);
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
        reservations.Add(TestPeers.PeerId(0), target, ulong.MaxValue, [], null, targetSession);
        ISessionContext initiatorSession = Substitute.For<ISessionContext>();
        initiatorSession.State.Returns(new State { RemoteAddress = TestPeers.Multiaddr(1) });
        initiatorSession.Peer.Identity.Returns(TestPeers.Identity(0));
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
        reservations.Add(TestPeers.PeerId(0), target, ulong.MaxValue, [], null, targetSession);
        ISessionContext initiatorSession = Substitute.For<ISessionContext>();
        initiatorSession.State.Returns(new State { RemoteAddress = TestPeers.Multiaddr(1) });
        initiatorSession.Peer.Identity.Returns(TestPeers.Identity(0));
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
        transport.Peer.DialAsync(Arg.Any<PeerId>(), Arg.Any<CancellationToken>()).Returns(relay);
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

    [Test]
    public async Task RelayListener_ReservesPublishesTheCircuitAndAcceptsThroughIt()
    {
        await using RelayE2eTestSetup test = new(2);
        await test.AddPeersAsync(3);
        (ILocalPeer relay, ILocalPeer initiator, ILocalPeer target) = (test.Peers[0], test.Peers[1], test.Peers[2]);

        Multiaddress published = await ListenThroughAsync(target, relay);

        Assert.That(published.ToString(), Is.EqualTo(CircuitAddress(relay, target).ToString()));
        ISession session = await initiator.DialAsync(published).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(await session.DialAsync<IncrementNumberTestProtocol, int, int>(41).WaitAsync(TimeSpan.FromSeconds(10)), Is.EqualTo(42));
        ISession inbound = target.Sessions.Single(s => s.RemotePeerId == initiator.Identity.PeerId);
        Assert.That(inbound.RemoteAddress.ToString(), Does.EndWith($"/p2p/{relay.Identity.PeerId}/p2p-circuit/p2p/{initiator.Identity.PeerId}"));
    }

    [Test]
    public async Task RelayListener_RefusesCircuitsThroughOtherRelays()
    {
        await using RelayE2eTestSetup test = new(3);
        await test.AddPeersAsync(4);
        (ILocalPeer relay, ILocalPeer otherRelay, ILocalPeer initiator, ILocalPeer target) = (test.Peers[0], test.Peers[1], test.Peers[2], test.Peers[3]);
        await ListenThroughAsync(target, relay);
        await ReserveAsync(target, otherRelay);

        PeerConnectionException? failure = Assert.ThrowsAsync<PeerConnectionException>(
            async () => await initiator.DialAsync(CircuitAddress(otherRelay, target)).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.That(failure!.InnerException, Is.TypeOf<CircuitRelayException>());
        Assert.That(((CircuitRelayException)failure.InnerException!).Status, Is.EqualTo(Status.ConnectionFailed));
    }

    [Test]
    public async Task RelayListener_WithdrawsTheCircuitWhenTheRelayConnectionCloses()
    {
        await using RelayE2eTestSetup test = new(1);
        await test.AddPeersAsync(2);
        (ILocalPeer relay, ILocalPeer target) = (test.Peers[0], test.Peers[1]);
        await ListenThroughAsync(target, relay);

        await target.Sessions.Single(s => s.RemotePeerId == relay.Identity.PeerId).DisconnectAsync();

        await UntilAsync(() => !target.ListenAddressesSnapshot.Any(a => a.Has<P2PCircuit>()));
    }

    [Test]
    public async Task RelayListener_RefreshesTwoMinutesBeforeExpiry_AndStopsWhenARefreshIsRefused()
    {
        ManualTimeProvider clock = new();
        ConcurrentQueue<IChannel> reserves = new();
        ITransportContext transport = RelayListenerContext(clock, reserves);
        TimeSpan refresh = TimeSpan.FromHours(1) - P2pCircuitProtocol.RefreshBeforeExpiry;

        Task listening = new P2pCircuitProtocol().ListenAsync(transport, $"{RelayEndpoint}/p2p-circuit", CancellationToken.None);
        await AnswerReserveAsync(reserves, Reserved(clock, TimeSpan.FromHours(1)));
        await UntilAsync(() => clock.DueTimes.Count(due => due == refresh) == 1);
        transport.Received(1).ListenerReady(Arg.Is<Multiaddress>(a => a.ToString() == $"{RelayEndpoint}/p2p-circuit{TestPeers.Multiaddr(2)}"));

        clock.Advance(refresh);
        await AnswerReserveAsync(reserves, Reserved(clock, TimeSpan.FromHours(1)));
        await UntilAsync(() => clock.DueTimes.Count(due => due == refresh) == 2);

        clock.Advance(refresh);
        await AnswerReserveAsync(reserves, new HopMessage { Type = HopMessage.Types.Type.Status, Status = Status.ReservationRefused });
        CircuitRelayException? failure = Assert.ThrowsAsync<CircuitRelayException>(async () => await listening.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.That(failure!.Status, Is.EqualTo(Status.ReservationRefused));
        transport.Received(1).ListenerStopped();
    }

    [TestCase(HopMessage.Types.Type.Status, Status.Ok, 100000UL, null)]
    [TestCase(HopMessage.Types.Type.Status, Status.ReservationRefused, 100000UL, typeof(CircuitRelayException))]
    [TestCase(HopMessage.Types.Type.Connect, Status.Ok, 100000UL, typeof(Libp2pException))]
    [TestCase(null, Status.Ok, 100000UL, typeof(Libp2pException))]
    [TestCase(HopMessage.Types.Type.Status, Status.Ok, 3000UL, typeof(Libp2pException))]
    [TestCase(HopMessage.Types.Type.Status, Status.Ok, null, typeof(Libp2pException))]
    public async Task RelayListener_PublishesOnlyAGrantedReservation(HopMessage.Types.Type? replyType, Status status, ulong? expire, System.Type? failure)
    {
        ManualTimeProvider clock = new();
        clock.Advance(TimeSpan.FromHours(1));
        ConcurrentQueue<IChannel> reserves = new();
        ITransportContext transport = RelayListenerContext(clock, reserves);
        using CancellationTokenSource stop = new();

        Task listening = new P2pCircuitProtocol().ListenAsync(transport, $"{RelayEndpoint}/p2p-circuit", stop.Token);
        HopMessage reply = new() { Status = status };
        if (replyType is { } type) reply.Type = type;
        if (expire is { } expireAt) reply.Reservation = new Reservation { Expire = expireAt };
        await AnswerReserveAsync(reserves, reply);

        if (failure is null)
        {
            await UntilAsync(() => clock.ActiveTimersFor(P2pCircuitProtocol.MaxRefreshInterval) == 1);
            transport.Received(1).ListenerReady(Arg.Any<Multiaddress>());
            stop.Cancel();
            await listening.WaitAsync(TimeSpan.FromSeconds(10));
        }
        else
        {
            Assert.That(Assert.CatchAsync(async () => await listening.WaitAsync(TimeSpan.FromSeconds(10))), Is.TypeOf(failure));
            transport.DidNotReceive().ListenerReady(Arg.Any<Multiaddress>());
        }
        transport.Received(1).ListenerStopped();
    }

    [Test]
    public async Task RelayListener_StopsWhenTheRelayNeverAnswersTheReservation()
    {
        ManualTimeProvider clock = new();
        ConcurrentQueue<IChannel> reserves = new();
        ITransportContext transport = RelayListenerContext(clock, reserves);

        Task listening = new P2pCircuitProtocol().ListenAsync(transport, $"{RelayEndpoint}/p2p-circuit", CancellationToken.None);
        await NextReserveAsync(reserves);
        await UntilAsync(() => clock.ActiveTimersFor(P2pCircuitProtocol.ReserveTimeout) == 1);
        clock.Advance(P2pCircuitProtocol.ReserveTimeout);

        Assert.CatchAsync(async () => await listening.WaitAsync(TimeSpan.FromSeconds(10)));
        transport.DidNotReceive().ListenerReady(Arg.Any<Multiaddress>());
        transport.Received(1).ListenerStopped();
    }

    [Test]
    public async Task RelayListener_WithdrawsByTheExpiryWhenTheGrantArrivesMidSecond()
    {
        // The relay grants a reservation until second 6 at 0.9 s and never answers the refresh.
        ManualTimeProvider clock = new();
        clock.Advance(TimeSpan.FromSeconds(0.9));
        ConcurrentQueue<IChannel> reserves = new();
        ITransportContext transport = RelayListenerContext(clock, reserves);

        Task listening = new P2pCircuitProtocol().ListenAsync(transport, $"{RelayEndpoint}/p2p-circuit", CancellationToken.None);
        await AnswerReserveAsync(reserves, new HopMessage { Type = HopMessage.Types.Type.Status, Status = Status.Ok, Reservation = new Reservation { Expire = 6 } });
        await UntilAsync(() => Published(transport) && clock.ActiveTimers == 1);
        clock.Advance(TimeSpan.FromSeconds(5.1));

        await UntilAsync(() => listening.IsCompleted);
        transport.Received(1).ListenerStopped();
    }

    [Test]
    public async Task RelayListener_RefreshDeadlineCoversStreamNegotiation()
    {
        ManualTimeProvider clock = new();
        ConcurrentQueue<IChannel> reserves = new();
        ITransportContext transport = RelayListenerContext(clock, reserves, stallFrom: 1);
        TimeSpan refresh = TimeSpan.FromHours(1) - P2pCircuitProtocol.RefreshBeforeExpiry;

        Task listening = new P2pCircuitProtocol().ListenAsync(transport, $"{RelayEndpoint}/p2p-circuit", CancellationToken.None);
        await AnswerReserveAsync(reserves, Reserved(clock, TimeSpan.FromHours(1)));
        await UntilAsync(() => clock.ActiveTimersFor(refresh) == 1);
        clock.Advance(refresh);
        await UntilAsync(() => clock.ActiveTimersFor(P2pCircuitProtocol.ReserveTimeout) == 1);
        clock.Advance(P2pCircuitProtocol.ReserveTimeout);

        await UntilAsync(() => listening.IsCompleted);
        transport.Received(1).ListenerStopped();
    }

    [Test]
    public async Task RelayListener_PublishesTheRouteItReachedTheRelayBy()
    {
        ManualTimeProvider clock = new();
        ConcurrentQueue<IChannel> reserves = new();
        Multiaddress route = $"/ip4/192.0.2.1/tcp/4001{TestPeers.Multiaddr(1)}";
        ITransportContext transport = RelayListenerContext(clock, reserves, route);
        using CancellationTokenSource stop = new();

        Task listening = new P2pCircuitProtocol().ListenAsync(transport, $"/dnsaddr/relay.test{TestPeers.Multiaddr(1)}/p2p-circuit", stop.Token);
        await AnswerReserveAsync(reserves, Reserved(clock, TimeSpan.FromHours(1)));
        await UntilAsync(() => Published(transport));

        transport.Received(1).ListenerReady(Arg.Is<Multiaddress>(a => a.ToString() == $"{route}/p2p-circuit{TestPeers.Multiaddr(2)}"));
        stop.Cancel();
        await listening.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task Relay_LeavesCircuitAddressesOutOfReservations()
    {
        await using RelayE2eTestSetup test = new();
        await test.AddPeersAsync(3);
        (ILocalPeer relay, ILocalPeer otherRelay, ILocalPeer target) = (test.Peers[0], test.Peers[1], test.Peers[2]);
        await ListenThroughAsync(otherRelay, relay);

        ISession session = await target.DialAsync(otherRelay.ListenAddresses.First());
        HopMessage response = await session.DialAsync<RelayHopProtocol, HopMessage, HopMessage>(new HopMessage { Type = HopMessage.Types.Type.Reserve });

        Multiaddress[] addrs = response.Reservation.Addrs.Select(a => Multiaddress.Decode(a.ToByteArray())).ToArray();
        Assert.That(addrs, Is.Not.Empty);
        Assert.That(addrs.Where(a => a.Has<P2PCircuit>()), Is.Empty);
    }

    [Test]
    public async Task Relays_BuiltFromOneFactory_KeepSeparateReservations()
    {
        await using RelayE2eTestSetup test = new(2);
        await test.AddPeersAsync(3);
        (ILocalPeer relay, ILocalPeer initiator, ILocalPeer target) = (test.Peers[0], test.Peers[1], test.Peers[2]);
        await using ILocalPeer sibling = test.ServiceProviders[0].GetRequiredService<IPeerFactory>().Create(TestPeers.Identity(10));
        await sibling.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")]);
        await ListenThroughAsync(target, relay);
        await ListenThroughAsync(target, sibling);

        await initiator.DialAsync(CircuitAddress(relay, target)).WaitAsync(TimeSpan.FromSeconds(10));

        ISession inbound = target.Sessions.Single(s => s.RemotePeerId == initiator.Identity.PeerId);
        Assert.That(inbound.RemoteAddress.ToString(), Does.Contain($"/p2p/{relay.Identity.PeerId}/p2p-circuit/"));
    }

    [Test]
    public async Task RelayListener_ReservesThroughARelayKnownOnlyById()
    {
        await using RelayE2eTestSetup test = new(2);
        await test.AddPeersAsync(3);
        (ILocalPeer relay, ILocalPeer initiator, ILocalPeer target) = (test.Peers[0], test.Peers[1], test.Peers[2]);
        test.PeerStores[1].Discover([relay.ListenAddresses.First()]);
        test.PeerStores[2].Discover([relay.ListenAddresses.First()]);

        Multiaddress published = await ListenThroughAsync(target, relay, $"/p2p/{relay.Identity.PeerId}/p2p-circuit");

        Assert.That(published.ToString(), Is.EqualTo(CircuitAddress(relay, target).ToString()));
        ISession session = await initiator.DialAsync(Multiaddress.Decode($"/p2p/{relay.Identity.PeerId}/p2p-circuit/p2p/{target.Identity.PeerId}")).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(await session.DialAsync<IncrementNumberTestProtocol, int, int>(1).WaitAsync(TimeSpan.FromSeconds(10)), Is.EqualTo(2));
    }

    [Test]
    public async Task RelayListener_FallsBackToAnotherRouteToTheSameRelay()
    {
        await using RelayE2eTestSetup test = new(1);
        await test.AddPeersAsync(2);
        (ILocalPeer relay, ILocalPeer target) = (test.Peers[0], test.Peers[1]);

        Multiaddress published = await ListenThroughAsync(target, relay,
            $"/ip4/127.0.0.1/tcp/1/p2p/{relay.Identity.PeerId}/p2p-circuit", $"{relay.ListenAddresses.First()}/p2p-circuit");

        Assert.That(published.ToString(), Is.EqualTo(CircuitAddress(relay, target).ToString()));
    }

    [Test]
    public async Task RelayListener_AnotherRouteTakesOverWhenTheRelayConnectionCloses()
    {
        await using RelayE2eTestSetup test = new(1);
        await test.AddPeersAsync(2);
        (ILocalPeer relay, ILocalPeer target) = (test.Peers[0], test.Peers[1]);
        await relay.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")]);
        Multiaddress[] routes = relay.ListenAddressesSnapshot.Where(a => !a.Has<P2PCircuit>()).ToArray();
        Assert.That(routes, Has.Length.EqualTo(2));
        Multiaddress first = await ListenThroughAsync(target, relay, $"{routes[0]}/p2p-circuit", $"{routes[1]}/p2p-circuit");

        await target.Sessions.Single(s => s.RemotePeerId == relay.Identity.PeerId).DisconnectAsync();

        string second = $"{routes[1]}/p2p-circuit/p2p/{target.Identity.PeerId}";
        Assert.That(first.ToString(), Is.Not.EqualTo(second));
        await UntilAsync(() => target.ListenAddressesSnapshot.Where(a => a.Has<P2PCircuit>()).Select(a => a.ToString()).SequenceEqual([second]));
    }

    /// <summary>The relay's literal endpoint in the listener unit tests.</summary>
    private static Multiaddress RelayEndpoint => $"/ip4/192.0.2.1/tcp/4001{TestPeers.Multiaddr(1)}";

    [TestCase("/ip4/127.0.0.1/tcp/4001")]
    [TestCase("/ip6/::1/tcp/4001")]
    [TestCase("/dns4/relay.test/tcp/4001")]
    public async Task RelayListener_PublishesAGivenRelayEndpointAsGiven(string endpoint)
    {
        // The session to the relay came up through another endpoint.
        ManualTimeProvider clock = new();
        ConcurrentQueue<IChannel> reserves = new();
        ITransportContext transport = RelayListenerContext(clock, reserves, $"/ip4/127.0.0.1/tcp/46607{TestPeers.Multiaddr(1)}");
        using CancellationTokenSource stop = new();

        Task listening = new P2pCircuitProtocol().ListenAsync(transport, $"{endpoint}{TestPeers.Multiaddr(1)}/p2p-circuit", stop.Token);
        await AnswerReserveAsync(reserves, Reserved(clock, TimeSpan.FromHours(1)));
        await UntilAsync(() => Published(transport));

        transport.Received(1).ListenerReady(Arg.Is<Multiaddress>(a => a.ToString() == $"{endpoint}{TestPeers.Multiaddr(1)}/p2p-circuit{TestPeers.Multiaddr(2)}"));
        stop.Cancel();
        await listening.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [TestCase("/dnsaddr/relay.test")]
    [TestCase("")]
    public async Task RelayListener_PublishesNothingWithoutAnEndpointOfTheRelay(string prefix)
    {
        // The relay opened the only session, and nothing else names an endpoint of the relay.
        ManualTimeProvider clock = new();
        ConcurrentQueue<IChannel> reserves = new();
        ITransportContext transport = RelayListenerContext(clock, reserves, $"/ip4/127.0.0.1/tcp/55555{TestPeers.Multiaddr(1)}", direction: ConnectionDirection.Inbound);
        using CancellationTokenSource stop = new();

        Task listening = new P2pCircuitProtocol().ListenAsync(transport, $"{prefix}{TestPeers.Multiaddr(1)}/p2p-circuit", stop.Token);
        await AnswerReserveAsync(reserves, Reserved(clock, TimeSpan.FromHours(1)));
        await UntilAsync(() => clock.ActiveTimersFor(TimeSpan.FromHours(1) - P2pCircuitProtocol.RefreshBeforeExpiry) == 1);

        transport.DidNotReceive().ListenerReady(Arg.Any<Multiaddress>());
        stop.Cancel();
        await listening.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task RelayListener_PublishesARelayEndpointFromThePeerStore()
    {
        // The relay opened the only session; the peer store also holds a circuit and a /dnsaddr address of the relay.
        ManualTimeProvider clock = new();
        ConcurrentQueue<IChannel> reserves = new();
        ITransportContext transport = RelayListenerContext(clock, reserves, $"/ip4/127.0.0.1/tcp/55555{TestPeers.Multiaddr(1)}", direction: ConnectionDirection.Inbound);
        PeerStore peerStore = new();
        peerStore.Discover([$"/ip4/192.0.2.9/tcp/4001/p2p/{TestPeers.PeerId(3)}/p2p-circuit{TestPeers.Multiaddr(1)}", $"/dnsaddr/relay.test{TestPeers.Multiaddr(1)}", RelayEndpoint]);
        using CancellationTokenSource stop = new();

        Task listening = new P2pCircuitProtocol(peerStore: peerStore).ListenAsync(transport, $"/dnsaddr/relay.test{TestPeers.Multiaddr(1)}/p2p-circuit", stop.Token);
        await AnswerReserveAsync(reserves, Reserved(clock, TimeSpan.FromHours(1)));
        await UntilAsync(() => Published(transport));

        transport.Received(1).ListenerReady(Arg.Is<Multiaddress>(a => a.ToString() == $"{RelayEndpoint}/p2p-circuit{TestPeers.Multiaddr(2)}"));
        stop.Cancel();
        await listening.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [TestCase(new[] { "/ip4/127.0.0.1/tcp/4001", "/ip4/10.0.0.5/tcp/4001", "/ip4/93.184.216.34/tcp/4001" }, "/ip4/93.184.216.34/tcp/4001")]
    [TestCase(new[] { "/ip4/127.0.0.1/tcp/4001", "/ip4/10.0.0.5/tcp/4001" }, "/ip4/10.0.0.5/tcp/4001")]
    [TestCase(new[] { "/ip4/0.0.0.0/tcp/4001", "/ip4/127.0.0.1/tcp/4001" }, "/ip4/127.0.0.1/tcp/4001")]
    [TestCase(new[] { "/dns4/localhost/tcp/4001", "/ip4/10.0.0.5/tcp/4001" }, "/ip4/10.0.0.5/tcp/4001")]
    [TestCase(new[] { "/dns4/relay.localhost/tcp/4001", "/ip4/10.0.0.5/tcp/4001" }, "/ip4/10.0.0.5/tcp/4001")]
    [TestCase(new[] { "/dns4/relay.local/tcp/4001", "/ip4/93.184.216.34/tcp/4001" }, "/ip4/93.184.216.34/tcp/4001")]
    [TestCase(new[] { "/dns4/relay.local/tcp/4001", "/ip4/127.0.0.1/tcp/4001" }, "/dns4/relay.local/tcp/4001")]
    [TestCase(new[] { "/ip4/10.0.0.5/tcp/4001", "/dns4/relay.example.com/tcp/4001" }, "/dns4/relay.example.com/tcp/4001")]
    public async Task RelayListener_PrefersTheMostReachableRelayAddressInThePeerStore(string[] stored, string expected)
    {
        // A relay's signed record lists its loopback and private addresses too; the relay opened the only session.
        ManualTimeProvider clock = new();
        ConcurrentQueue<IChannel> reserves = new();
        ITransportContext transport = RelayListenerContext(clock, reserves, $"/ip4/127.0.0.1/tcp/55555{TestPeers.Multiaddr(1)}", direction: ConnectionDirection.Inbound);
        PeerStore peerStore = new();
        peerStore.Discover(stored.Select(a => Multiaddress.Decode($"{a}{TestPeers.Multiaddr(1)}")).ToArray());
        using CancellationTokenSource stop = new();

        Task listening = new P2pCircuitProtocol(peerStore: peerStore).ListenAsync(transport, $"{TestPeers.Multiaddr(1)}/p2p-circuit", stop.Token);
        await AnswerReserveAsync(reserves, Reserved(clock, TimeSpan.FromHours(1)));
        await UntilAsync(() => Published(transport));

        transport.Received(1).ListenerReady(Arg.Is<Multiaddress>(a => a.ToString() == $"{expected}{TestPeers.Multiaddr(1)}/p2p-circuit{TestPeers.Multiaddr(2)}"));
        stop.Cancel();
        await listening.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [TestCase("/ip4/10.0.0.5/tcp/4001", new[] { "/ip4/93.184.216.34/tcp/4001" }, "/ip4/93.184.216.34/tcp/4001")]
    [TestCase("/ip4/127.0.0.1/tcp/4001", new[] { "/ip4/10.0.0.6/tcp/4001", "/ip4/93.184.216.34/tcp/4001" }, "/ip4/93.184.216.34/tcp/4001")]
    [TestCase("/ip4/10.0.0.5/tcp/4001", new[] { "/ip4/10.0.0.6/tcp/4001", "/ip4/127.0.0.1/tcp/4001" }, "/ip4/10.0.0.5/tcp/4001")]
    public async Task RelayListener_RanksTheDialedRelayEndpointWithThePeerStore(string dialed, string[] stored, string expected)
    {
        // This peer dialed the relay at a local endpoint; the relay's signed record also lists its other addresses.
        ManualTimeProvider clock = new();
        ConcurrentQueue<IChannel> reserves = new();
        ITransportContext transport = RelayListenerContext(clock, reserves, $"{dialed}{TestPeers.Multiaddr(1)}");
        PeerStore peerStore = new();
        peerStore.Discover(stored.Select(a => Multiaddress.Decode($"{a}{TestPeers.Multiaddr(1)}")).ToArray());
        using CancellationTokenSource stop = new();

        Task listening = new P2pCircuitProtocol(peerStore: peerStore).ListenAsync(transport, $"{TestPeers.Multiaddr(1)}/p2p-circuit", stop.Token);
        await AnswerReserveAsync(reserves, Reserved(clock, TimeSpan.FromHours(1)));
        await UntilAsync(() => Published(transport));

        transport.Received(1).ListenerReady(Arg.Is<Multiaddress>(a => a.ToString() == $"{expected}{TestPeers.Multiaddr(1)}/p2p-circuit{TestPeers.Multiaddr(2)}"));
        stop.Cancel();
        await listening.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task RelayListener_PublishesTheGivenRelayAddressOverASessionFromAnotherAddress()
    {
        await using RelayE2eTestSetup test = new(1);
        await test.AddPeersAsync(2);
        (ILocalPeer relay, ILocalPeer target) = (test.Peers[0], test.Peers[1]);
        await relay.StartListenAsync([Multiaddress.Decode("/ip6/::1/tcp/0")]);
        await target.DialAsync(relay.ListenAddressesSnapshot.Single(a => a.Has<IP6>()));

        Multiaddress published = await ListenThroughAsync(target, relay);

        Assert.That(published.ToString(), Is.EqualTo(CircuitAddress(relay, target).ToString()));
    }

    [Test]
    public async Task RelayListener_PublishesTheRelayAddressFromThePeerStoreWhenTheRelayDialedIn()
    {
        await using RelayE2eTestSetup test = new(2);
        await test.AddPeersAsync(3);
        (ILocalPeer relay, ILocalPeer initiator, ILocalPeer target) = (test.Peers[0], test.Peers[1], test.Peers[2]);
        await relay.DialAsync(target.ListenAddresses.First());
        test.PeerStores[2].Discover([relay.ListenAddresses.First()]);

        Multiaddress published = await ListenThroughAsync(target, relay, $"/p2p/{relay.Identity.PeerId}/p2p-circuit");

        Assert.That(published.ToString(), Is.EqualTo(CircuitAddress(relay, target).ToString()));
        ISession session = await initiator.DialAsync(published).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(await session.DialAsync<IncrementNumberTestProtocol, int, int>(1).WaitAsync(TimeSpan.FromSeconds(10)), Is.EqualTo(2));
    }

    /// <summary>
    /// A transport context whose relay session queues the relay's end of every hop stream the listener opens.
    /// Hop streams from number <paramref name="stallFrom"/> on never finish negotiating.
    /// </summary>
    private static ITransportContext RelayListenerContext(TimeProvider clock, ConcurrentQueue<IChannel> reserves, Multiaddress? route = null,
        int stallFrom = int.MaxValue, ConnectionDirection direction = ConnectionDirection.Outbound)
    {
        ISessionContext relaySession = Substitute.For<ISessionContext>();
        relaySession.State.Returns(new State { RemoteAddress = TestPeers.Multiaddr(1) });
        ISession relay = Substitute.For<ISession>();
        if (route is not null)
        {
            relay.RemoteAddress.Returns(route);
            relay.Direction.Returns(direction);
        }
        int streams = 0;
        relay.DialAsync(Arg.Any<ISessionProtocol>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            if (streams++ >= stallFrom) return Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
            Channel hop = new();
            reserves.Enqueue(hop.Reverse);
            return call.Arg<ISessionProtocol>().DialAsync(hop, relaySession);
        });
        ITransportContext transport = Substitute.For<ITransportContext>();
        transport.Clock.Returns(clock);
        transport.Peer.Identity.Returns(TestPeers.Identity(2));
        transport.Peer.DialAsync(Arg.Any<Multiaddress>(), Arg.Any<CancellationToken>()).Returns(relay);
        transport.Peer.DialAsync(Arg.Any<PeerId>(), Arg.Any<CancellationToken>()).Returns(relay);
        return transport;
    }

    private static bool Published(ITransportContext transport)
        => transport.ReceivedCalls().Any(call => call.GetMethodInfo().Name == nameof(ITransportContext.ListenerReady));

    private static HopMessage Reserved(TimeProvider clock, TimeSpan validFor) => new()
    {
        Type = HopMessage.Types.Type.Status,
        Status = Status.Ok,
        Reservation = new Reservation { Expire = (ulong)(clock.GetUtcNow() + validFor).ToUnixTimeSeconds() }
    };

    private static async Task<IChannel> NextReserveAsync(ConcurrentQueue<IChannel> reserves)
    {
        IChannel? relayEnd = null;
        await UntilAsync(() => reserves.TryDequeue(out relayEnd));
        HopMessage request = await relayEnd!.ReadPrefixedProtobufAsync(HopMessage.Parser).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(request.Type, Is.EqualTo(HopMessage.Types.Type.Reserve));
        return relayEnd;
    }

    private static async Task AnswerReserveAsync(ConcurrentQueue<IChannel> reserves, HopMessage reply)
        => await (await NextReserveAsync(reserves)).WriteSizeAndProtobufAsync(reply);

    /// <summary>Listens on the relay's circuit and waits until the circuit address is published.</summary>
    private static Task<Multiaddress> ListenThroughAsync(ILocalPeer target, ILocalPeer relay)
        => ListenThroughAsync(target, relay, $"{relay.ListenAddresses.First()}/p2p-circuit");

    /// <summary>Listens on the addresses and waits until a circuit through the relay is published.</summary>
    private static async Task<Multiaddress> ListenThroughAsync(ILocalPeer target, ILocalPeer relay, params Multiaddress[] listenAddrs)
    {
        await target.StartListenAsync(listenAddrs);
        Multiaddress? published = null;
        await UntilAsync(() => (published = target.ListenAddressesSnapshot.FirstOrDefault(a => a.ToString().Contains($"/p2p/{relay.Identity.PeerId}/p2p-circuit"))) is not null);
        return published!;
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
