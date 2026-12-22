// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Libp2p.Protocols.KadDht;
using Libp2p.Protocols.KadDht.Integration;
using Libp2p.Protocols.KadDht.Kademlia;
using Multiformats.Address;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Exceptions;
using Nethermind.Libp2p.Protocols;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Libp2p.Protocols.KadDht.Tests.Integration;

[TestFixture]
public class LibP2pKademliaMessageSenderPingTests
{
    private const string Address = "/ip4/127.0.0.1/tcp/4001";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    private ILocalPeer _localPeer = null!;
    private ISession _session = null!;
    private DhtNode _node = null!;

    [SetUp]
    public void Setup()
    {
        _localPeer = Substitute.For<ILocalPeer>();
        _localPeer.GetProtocol<PingProtocol>().Returns(new PingProtocol());
        _session = Substitute.For<ISession>();
        _localPeer.DialAsync(Multiaddress.Decode(Address), Arg.Any<CancellationToken>()).Returns(_session);

        var keyBytes = Enumerable.Repeat((byte)7, 32).ToArray();
        _node = new DhtNode
        {
            PublicKey = new PublicKey(keyBytes),
            PeerId = new PeerId(keyBytes),
            Multiaddrs = new[] { Address }
        };
    }

    [TearDown]
    public async Task TearDown() => await _localPeer.DisposeAsync();

    [Test]
    public async Task Ping_OperationDeadlineExpires_DisconnectsSessionAndReportsFailure()
    {
        _session.DialAsync<PingProtocol>(Arg.Any<CancellationToken>())
            .Returns(call => Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>()));
        var sender = new LibP2pKademliaMessageSender(_localPeer, operationTimeout: TimeSpan.FromMilliseconds(100));

        bool alive = await sender.Ping(_node, CancellationToken.None);

        Assert.That(alive, Is.False);
        await _session.Received(1).DisconnectAsync(SessionCloseReason.ConnectionLost);
    }

    [Test]
    public async Task Ping_CallerCancels_KeepsSessionAndPropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        _session.DialAsync<PingProtocol>(Arg.Any<CancellationToken>()).Returns(call =>
        {
            cts.Cancel();
            return Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
        });
        var sender = new LibP2pKademliaMessageSender(_localPeer, operationTimeout: TimeSpan.FromSeconds(30));

        Assert.That(async () => await sender.Ping(_node, cts.Token), Throws.InstanceOf<OperationCanceledException>());
        await _session.DidNotReceive().DisconnectAsync(Arg.Any<SessionCloseReason>());
    }

    /// <summary>
    /// Overlapping checks each make their own round trip. Sharing one answer would tell a caller
    /// about a dial it never made and a session it does not hold.
    /// </summary>
    [Test]
    public async Task Ping_OverlappingChecks_EachSendTheirOwnPing()
    {
        int pings = 0;
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource firstReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _session.DialAsync<PingProtocol>(Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            if (Interlocked.Increment(ref pings) == 1) { firstReached.TrySetResult(); await release.Task; }
        });
        var sender = new LibP2pKademliaMessageSender(_localPeer, operationTimeout: TimeSpan.FromSeconds(30));

        Task<bool> first = sender.Ping(_node, CancellationToken.None);
        await firstReached.Task.WaitAsync(TestTimeout);
        Task<bool> second = sender.Ping(_node, CancellationToken.None);
        release.TrySetResult();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await first.WaitAsync(TestTimeout), Is.True);
            Assert.That(await second.WaitAsync(TestTimeout), Is.True);
        }
        Assert.That(pings, Is.EqualTo(2), "Each caller must get an answer from a ping it made.");
        await _session.DidNotReceive().DisconnectAsync(Arg.Any<SessionCloseReason>());
    }

    /// <summary>One caller giving up must end its own work and leave another caller's alone.</summary>
    [Test]
    public async Task Ping_OneCallerCancels_DoesNotAffectAnother()
    {
        TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int started = 0;
        _session.DialAsync<PingProtocol>(Arg.Any<CancellationToken>()).Returns(async call =>
        {
            if (Interlocked.Increment(ref started) == 1)
            {
                reached.TrySetResult();
                await release.Task.WaitAsync(call.Arg<CancellationToken>());
            }
        });
        var sender = new LibP2pKademliaMessageSender(_localPeer, operationTimeout: TimeSpan.FromSeconds(30));
        using CancellationTokenSource giveUp = new();

        Task<bool> abandoned = sender.Ping(_node, giveUp.Token);
        await reached.Task.WaitAsync(TestTimeout);
        await giveUp.CancelAsync();

        Assert.CatchAsync<OperationCanceledException>(async () => await abandoned.WaitAsync(TestTimeout));
        release.TrySetResult();
        Assert.That(await sender.Ping(_node, CancellationToken.None).WaitAsync(TestTimeout), Is.True,
            "A later caller is unaffected by the one that gave up.");
    }

    /// <summary>
    /// A refusal means another ping holds this peer's one outbound stream. Neither answer may be
    /// invented: reporting a failure removes the peer, and reporting success clears its recorded
    /// failures without a pong. The probe waits for the stream instead.
    /// </summary>
    [Test]
    public async Task Ping_AnotherPingHoldsTheStream_WaitsForItThenProbes()
    {
        int attempts = 0;
        _session.DialAsync<PingProtocol>(Arg.Any<CancellationToken>()).Returns(_ =>
            Interlocked.Increment(ref attempts) == 1
                ? Task.FromException(new ProtocolBusyException("a ping is already in flight"))
                : Task.CompletedTask);
        var sender = new LibP2pKademliaMessageSender(_localPeer, operationTimeout: TimeSpan.FromSeconds(30));

        bool alive = await sender.Ping(_node, CancellationToken.None).WaitAsync(TestTimeout);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(alive, Is.True);
            Assert.That(attempts, Is.EqualTo(2), "Liveness must come from a ping that actually ran.");
        }
        await _session.DidNotReceive().DisconnectAsync(Arg.Any<SessionCloseReason>());
    }

    /// <summary>
    /// A probe outlives the caller that starts it, so a caller that has already given up must not
    /// start one: it would dial, and on timeout disconnect the session, on nobody's behalf.
    /// </summary>
    [Test]
    public async Task Ping_CallerAlreadyCancelled_NeverDials()
    {
        var sender = new LibP2pKademliaMessageSender(_localPeer, operationTimeout: TimeSpan.FromSeconds(30));
        using CancellationTokenSource cancelled = new();
        await cancelled.CancelAsync();

        Assert.That(async () => await sender.Ping(_node, cancelled.Token),
            Throws.InstanceOf<OperationCanceledException>());

        await _localPeer.DidNotReceive().DialAsync(Arg.Any<Multiaddress>(), Arg.Any<CancellationToken>());
        await _session.DidNotReceive().DialAsync<PingProtocol>(Arg.Any<CancellationToken>());
    }

    /// <summary>A finished probe must not keep answering for the next check.</summary>
    [Test]
    public async Task Ping_AfterAProbeFinishes_TheNextCheckProbesAgain()
    {
        int probes = 0;
        _session.DialAsync<PingProtocol>(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Interlocked.Increment(ref probes);
            return Task.CompletedTask;
        });
        var sender = new LibP2pKademliaMessageSender(_localPeer, operationTimeout: TimeSpan.FromSeconds(30));

        await sender.Ping(_node, CancellationToken.None).WaitAsync(TestTimeout);
        await sender.Ping(_node, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.That(probes, Is.EqualTo(2));
    }


    /// <summary>
    /// An infinite operation timeout means no deadline. Adding the contention allowance to the
    /// sentinel would turn it into a two-second one and disconnect a peer that was answering.
    /// </summary>
    [Test]
    public async Task Ping_WithAnInfiniteTimeout_IsNotGivenADeadline()
    {
        // Longer than the contention allowance, which is what the sentinel would wrap into.
        TimeSpan slowPong = LivenessProbe.ContentionAllowance + TimeSpan.FromMilliseconds(500);
        _session.DialAsync<PingProtocol>(Arg.Any<CancellationToken>())
            .Returns(async call => await Task.Delay(slowPong, call.Arg<CancellationToken>()));
        var sender = new LibP2pKademliaMessageSender(_localPeer, operationTimeout: Timeout.InfiniteTimeSpan);

        bool alive = await sender.Ping(_node, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.That(alive, Is.True);
        await _session.DidNotReceive().DisconnectAsync(Arg.Any<SessionCloseReason>());
    }

    /// <summary>
    /// A check that meets no contention costs exactly the configured timeout. The allowance for
    /// waiting behind another ping is earned, not carried on every call, so a dial and a ping that
    /// together overrun the budget still fail.
    /// </summary>
    [Test]
    public async Task Ping_WithNoContention_DoesNotGetTheContentionAllowance()
    {
        TimeSpan budget = TimeSpan.FromMilliseconds(900);
        TimeSpan half = TimeSpan.FromMilliseconds(600);
        _localPeer.DialAsync(Multiaddress.Decode(Address), Arg.Any<CancellationToken>())
            .Returns(async call => { await Task.Delay(half, call.Arg<CancellationToken>()); return _session; });
        _session.DialAsync<PingProtocol>(Arg.Any<CancellationToken>())
            .Returns(async call => await Task.Delay(half, call.Arg<CancellationToken>()));
        var sender = new LibP2pKademliaMessageSender(_localPeer, operationTimeout: budget);

        // 600ms dial plus a 600ms ping is 1200ms against a 900ms budget.
        bool alive = await sender.Ping(_node, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.That(alive, Is.False, "The dial and the ping share the caller's budget.");
    }
}
