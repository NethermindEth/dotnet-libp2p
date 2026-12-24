// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Multiformats.Address;
using Nethermind.Libp2p.Core.Discovery;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Nethermind.Libp2p.Protocols.Pubsub.Tests;

[TestFixture]
[CancelAfter(5_000)]
public class PubsubSessionFailureTests
{
    [TestCase("self")]
    [TestCase("suppressed")]
    [TestCase("stopped")]
    public async Task ListenAsync_RejectedPeerResetsItsStream(string reason)
    {
        await using PubsubRouter router = new(new PeerStore(), new PubsubSettings { AutoConnect = false });
        ILocalPeer local = Substitute.For<ILocalPeer>();
        local.Identity.Returns(TestPeers.Identity(1));
        local.ListenAddresses.Returns([TestPeers.Multiaddr(1)]);
        await router.StartAsync(local);
        Multiaddress address = TestPeers.Multiaddr(reason == "self" ? 1 : 2);
        TaskCompletionSource incoming = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (reason == "suppressed")
            router.InboundConnection(address, PubsubRouter.GossipsubProtocolVersionV12, incoming.Task,
                () => Task.CompletedTask).SuppressReconnection();
        if (reason == "stopped") router.Dispose();
        ISessionContext context = Substitute.For<ISessionContext>();
        context.State.Returns(new State { RemoteAddress = address });
        Channel channel = new();
        try
        {
            await new GossipsubProtocolV12(router).ListenAsync(channel, context).WaitAsync(TestContext.CurrentContext.CancellationToken);
            await channel.CompleteProtocolAsync();
            using ReadResult remote = await channel.Reverse.ReadAsync(1, ReadBlockingMode.DoNotWait);
            Assert.That(remote.Result, Is.EqualTo(IOResult.Aborted));
        }
        finally
        {
            incoming.TrySetResult();
            await channel.AbortAsync();
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ListenAsync_OutboundClosureResetsInboundButRemoteEofStaysGraceful(bool outboundClosed)
    {
        await using PubsubRouter router = new(new PeerStore(), new PubsubSettings { AutoConnect = false });
        ILocalPeer localPeer = Substitute.For<ILocalPeer>();
        localPeer.Identity.Returns(TestPeers.Identity(1));
        localPeer.ListenAddresses.Returns([TestPeers.Multiaddr(1)]);
        await router.StartAsync(localPeer);

        Multiaddress remoteAddress = TestPeers.Multiaddr(2);
        TaskCompletionSource writerClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        router.OutboundConnection(remoteAddress, PubsubRouter.GossipsubProtocolVersionV12, writerClosed.Task, _ => { });
        ISessionContext context = Substitute.For<ISessionContext>();
        context.State.Returns(new State { RemoteAddress = remoteAddress });
        Channel channel = new();
        try
        {
            Task listen = new GossipsubProtocolV12(router).ListenAsync(channel, context);
            if (outboundClosed) writerClosed.SetResult();
            else await channel.Reverse.WriteEofAsync(TestContext.CurrentContext.CancellationToken);
            await listen.WaitAsync(TestContext.CurrentContext.CancellationToken);
            await channel.CompleteProtocolAsync();

            using ReadResult remote = await channel.Reverse.ReadAsync(1, ReadBlockingMode.DoNotWait);
            Assert.That(remote.Result, Is.EqualTo(outboundClosed ? IOResult.Aborted : IOResult.Ended));
        }
        finally
        {
            await channel.AbortAsync();
            writerClosed.TrySetResult();
        }
    }

    [Test]
    public async Task ListenAsync_RouterShutdown_DoesNotMarkActivityAsError()
    {
        using PubsubRouter router = new(new PeerStore());
        ILocalPeer localPeer = Substitute.For<ILocalPeer>();
        localPeer.Identity.Returns(TestPeers.Identity(1));
        localPeer.ListenAddresses.Returns([TestPeers.Multiaddr(1)]);
        await router.StartAsync(localPeer);

        using Activity activity = new Activity("pubsub-listen").Start();
        ISessionContext context = Substitute.For<ISessionContext>();
        context.State.Returns(new State { RemoteAddress = TestPeers.Multiaddr(2) });
        context.Activity.Returns(activity);
        context.DialAsync(Arg.Any<ISessionProtocol>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        CancelableReadChannel channel = new();

        Task listen = new FloodsubProtocol(router).ListenAsync(channel, context);
        await channel.ReadStarted.WaitAsync(TestContext.CurrentContext.CancellationToken);
        router.Dispose();
        await listen.WaitAsync(TestContext.CurrentContext.CancellationToken);

        Assert.That(activity.Status, Is.EqualTo(ActivityStatusCode.Unset));
        Assert.That(channel.IsAborted, Is.True);
        await context.DidNotReceive().DisconnectAsync();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task FailedWriteReportsALostConnection(bool inboundFirst)
    {
        await using PubsubRouter router = new(new PeerStore(), new PubsubSettings { AutoConnect = false });
        router.GetTopic("topic");
        ILocalPeer localPeer = Substitute.For<ILocalPeer>();
        localPeer.Identity.Returns(TestPeers.Identity(1));
        localPeer.ListenAddresses.Returns([TestPeers.Multiaddr(1)]);
        await router.StartAsync(localPeer);

        FloodsubProtocol protocol = new(router);
        CancelableReadChannel unwritable = new();
        TaskCompletionSource<SessionCloseReason> reported = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ISessionContext context = Substitute.For<ISessionContext>();
        context.State.Returns(new State { RemoteAddress = TestPeers.Multiaddr(2) });
        context.DialAsync(Arg.Any<ISessionProtocol>(), Arg.Any<CancellationToken>()).Returns(_ => protocol.DialAsync(unwritable, context));
        context.DisconnectAsync(Arg.Any<SessionCloseReason>()).Returns(call =>
        {
            reported.TrySetResult(call.Arg<SessionCloseReason>());
            return Task.CompletedTask;
        });

        Task stream = inboundFirst ? protocol.ListenAsync(new CancelableReadChannel(), context) : protocol.DialAsync(unwritable, context);

        Assert.That(await reported.Task.WaitAsync(TestContext.CurrentContext.CancellationToken), Is.EqualTo(SessionCloseReason.ConnectionLost));
        await stream.WaitAsync(TestContext.CurrentContext.CancellationToken);
    }

    private sealed class CancelableReadChannel : IChannel
    {
        private readonly TaskCompletionSource<ReadResult> _read = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _readStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task ReadStarted => _readStarted.Task;
        public bool IsAborted => _closed.Task.IsCompleted;

        public ValueTask<ReadResult> ReadAsync(int length, ReadBlockingMode blockingMode = ReadBlockingMode.WaitAll, CancellationToken token = default)
        {
            token.Register(() => _read.TrySetCanceled(token));
            _readStarted.TrySetResult();
            return new(_read.Task);
        }

        public ValueTask<IOResult> WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token = default) => throw new NotSupportedException();
        public ValueTask<IOResult> WriteEofAsync(CancellationToken token = default) => throw new NotSupportedException();
        public ValueTask CloseAsync() => AbortAsync();
        public ValueTask AbortAsync()
        {
            _closed.TrySetResult();
            _read.TrySetResult(ReadResult.Aborted);
            return ValueTask.CompletedTask;
        }
        public TaskAwaiter GetAwaiter() => _closed.Task.GetAwaiter();
    }

    [Test]
    public async Task SuppressReconnection_PreventsAlreadyQueuedRetry()
    {
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CurrentContext.CancellationToken);
        using PubsubRouter router = new(new PeerStore(), new PubsubSettings { ReconnectionPeriod = 200 });
        ILocalPeer localPeer = Substitute.For<ILocalPeer>();
        localPeer.Identity.Returns(TestPeers.Identity(1));
        localPeer.ListenAddresses.Returns([TestPeers.Multiaddr(1)]);
        Multiaddress remoteAddress = TestPeers.Multiaddr(2);
        TaskCompletionSource redial = new(TaskCreationOptions.RunContinuationsAsynchronously);
        localPeer.DialAsync(Arg.Any<Multiaddress[]>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            redial.TrySetResult();
            return new TestRemotePeer(remoteAddress);
        });
        await router.StartAsync(localPeer, cts.Token);

        TaskCompletionSource outboundClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        router.OutboundConnection(remoteAddress, PubsubRouter.FloodsubProtocolVersion, outboundClosed.Task, _ => { }, ConnectionDirection.Outbound);
        Action suppressReconnection = router.InboundConnection(remoteAddress, PubsubRouter.FloodsubProtocolVersion, new TaskCompletionSource().Task,
            () => Task.CompletedTask, ConnectionDirection.Outbound).SuppressReconnection;
        outboundClosed.SetResult();
        while (((IRoutingStateContainer)router).ConnectedPeers.Count != 0)
        {
            await Task.Delay(10, cts.Token);
        }

        suppressReconnection();
        await Task.Delay(500, cts.Token);
        Assert.That(redial.Task.IsCompleted, Is.False);
    }

    [Test]
    public async Task SuppressReconnection_PreservesSessionFromInFlightRetry()
    {
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CurrentContext.CancellationToken);
        using PubsubRouter router = new(new PeerStore(), new PubsubSettings { ReconnectionPeriod = 20 });
        ILocalPeer localPeer = Substitute.For<ILocalPeer>();
        localPeer.Identity.Returns(TestPeers.Identity(1));
        localPeer.ListenAddresses.Returns([TestPeers.Multiaddr(1)]);
        Multiaddress remoteAddress = TestPeers.Multiaddr(2);
        TaskCompletionSource dialStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<ISession> dialResult = new(TaskCreationOptions.RunContinuationsAsynchronously);
        localPeer.DialAsync(Arg.Any<Multiaddress[]>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            dialStarted.TrySetResult();
            return dialResult.Task;
        });
        await router.StartAsync(localPeer, cts.Token);

        TaskCompletionSource outboundClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        router.OutboundConnection(remoteAddress, PubsubRouter.FloodsubProtocolVersion, outboundClosed.Task, _ => { }, ConnectionDirection.Outbound);
        Action suppressReconnection = router.InboundConnection(remoteAddress, PubsubRouter.FloodsubProtocolVersion, new TaskCompletionSource().Task,
            () => Task.CompletedTask, ConnectionDirection.Outbound).SuppressReconnection;
        outboundClosed.SetResult();
        await dialStarted.Task.WaitAsync(cts.Token);

        suppressReconnection();
        ISession session = Substitute.For<ISession>();
        dialResult.SetResult(session);
        await router.DisposeAsync();
        await session.DidNotReceive().DisconnectAsync();
        await localPeer.Received(1).DialAsync(Arg.Any<Multiaddress[]>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task SuppressReconnection_BlocksDiscoveryRetryAndNewStream()
    {
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CurrentContext.CancellationToken);
        PeerStore store = new();
        using PubsubRouter router = new(store, new PubsubSettings { ReconnectionPeriod = 50 });
        ILocalPeer localPeer = Substitute.For<ILocalPeer>();
        localPeer.Identity.Returns(TestPeers.Identity(1));
        localPeer.ListenAddresses.Returns([TestPeers.Multiaddr(1)]);
        Multiaddress remoteAddress = TestPeers.Multiaddr(2);
        int[] dialCount = [0];
        localPeer.DialAsync(Arg.Any<Multiaddress[]>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Interlocked.Increment(ref dialCount[0]);
            return Task.FromException<ISession>(new IOException("Discovery dial failed"));
        });
        await router.StartAsync(localPeer, cts.Token);

        store.Discover([remoteAddress]);
        Assert.That(Volatile.Read(ref dialCount[0]), Is.EqualTo(1));
        Action suppressReconnection = router.InboundConnection(remoteAddress, PubsubRouter.FloodsubProtocolVersion, new TaskCompletionSource().Task, () => Task.CompletedTask).SuppressReconnection;
        suppressReconnection();

        CancellationToken rejected = router.InboundConnection(remoteAddress, PubsubRouter.FloodsubProtocolVersion, new TaskCompletionSource().Task, () => Task.CompletedTask).Token;
        Assert.That(rejected.IsCancellationRequested, Is.True);
        await Task.Delay(200, cts.Token);
        Assert.That(Volatile.Read(ref dialCount[0]), Is.EqualTo(1));
    }

    [TestCase(0)]
    [TestCase(2)]
    public async Task ReconnectionAttempts_BoundsFailedDiscoveryRetries(int retries)
    {
        PeerStore store = new();
        using PubsubRouter router = new(store, new PubsubSettings
        {
            ReconnectionAttempts = retries,
            ReconnectionPeriod = int.MaxValue,
        });
        ILocalPeer localPeer = Substitute.For<ILocalPeer>();
        localPeer.Identity.Returns(TestPeers.Identity(1));
        localPeer.ListenAddresses.Returns([TestPeers.Multiaddr(1)]);
        int dialCount = 0;
        localPeer.DialAsync(Arg.Any<Multiaddress[]>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Interlocked.Increment(ref dialCount);
            return Task.FromException<ISession>(new IOException("Dial failed"));
        });
        await router.StartAsync(localPeer);

        store.Discover([TestPeers.Multiaddr(2)]);
        Assert.That(dialCount, Is.EqualTo(1), "discovery still attempts the initial dial");

        for (int i = 0; i <= retries; i++)
        {
            router.Reconnect(CancellationToken.None);
            Assert.That(dialCount, Is.EqualTo(1 + Math.Min(i + 1, retries)), "only configured retries may dial");
        }
    }

    [Test]
    public async Task ZeroReconnectionAttempts_DoesNotRedialClosedPubsubStream()
    {
        using PubsubRouter router = new(new PeerStore(), new PubsubSettings
        {
            ReconnectionAttempts = 0,
            ReconnectionPeriod = int.MaxValue,
        });
        ILocalPeer localPeer = Substitute.For<ILocalPeer>();
        localPeer.Identity.Returns(TestPeers.Identity(1));
        localPeer.ListenAddresses.Returns([TestPeers.Multiaddr(1)]);
        await router.StartAsync(localPeer);

        Multiaddress remoteAddress = TestPeers.Multiaddr(2);
        TaskCompletionSource streamClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        router.OutboundConnection(remoteAddress, PubsubRouter.FloodsubProtocolVersion, streamClosed.Task, _ => { }, ConnectionDirection.Outbound);
        streamClosed.SetResult();
        Assert.That(SpinWait.SpinUntil(() =>
        {
            lock (router)
            {
                return ((IRoutingStateContainer)router).ConnectedPeers.Count == 0;
            }
        }, TimeSpan.FromSeconds(2)), Is.True);

        router.Reconnect(CancellationToken.None);
        await localPeer.DidNotReceive().DialAsync(Arg.Any<Multiaddress[]>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task SuppressReconnection_DuringProtocolSetupPreservesSession()
    {
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CurrentContext.CancellationToken);
        PeerStore store = new();
        using PubsubRouter router = new(store, new PubsubSettings { ReconnectionPeriod = 20 });
        ILocalPeer localPeer = Substitute.For<ILocalPeer>();
        localPeer.Identity.Returns(TestPeers.Identity(1));
        localPeer.ListenAddresses.Returns([TestPeers.Multiaddr(1)]);
        Multiaddress remoteAddress = TestPeers.Multiaddr(2);
        store.SetSupportedProtocols(remoteAddress.GetPeerId()!, [PubsubRouter.FloodsubProtocolVersion]);

        ISession session = Substitute.For<ISession>();
        session.RemoteAddress.Returns(remoteAddress);
        session.RemotePeerId.Returns(remoteAddress.GetPeerId()!);
        TaskCompletionSource setupStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource setupFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        session.DialAsync<FloodsubProtocol>(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            setupStarted.TrySetResult();
            return setupFinished.Task;
        });
        localPeer.DialAsync(Arg.Any<Multiaddress[]>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(session));
        await router.StartAsync(localPeer, cts.Token);

        TaskCompletionSource outboundClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        router.OutboundConnection(remoteAddress, PubsubRouter.FloodsubProtocolVersion, outboundClosed.Task, _ => { }, ConnectionDirection.Outbound);
        Action suppressReconnection = router.InboundConnection(remoteAddress, PubsubRouter.FloodsubProtocolVersion, new TaskCompletionSource().Task,
            () => Task.CompletedTask, ConnectionDirection.Outbound).SuppressReconnection;
        outboundClosed.SetResult();
        await setupStarted.Task.WaitAsync(cts.Token);

        suppressReconnection();
        CancellationToken rejected = router.InboundConnection(remoteAddress, PubsubRouter.FloodsubProtocolVersion, new TaskCompletionSource().Task, () => Task.CompletedTask).Token;
        Assert.That(rejected.IsCancellationRequested, Is.True);
        setupFinished.SetResult();
        await router.DisposeAsync();
        await session.DidNotReceive().DisconnectAsync();
    }

    [Test]
    public async Task PeerWithoutPubsubCapabilityPreservesSharedSession()
    {
        PeerStore store = new();
        using PubsubRouter router = new(store);
        ILocalPeer localPeer = Substitute.For<ILocalPeer>();
        localPeer.Identity.Returns(TestPeers.Identity(1));
        localPeer.ListenAddresses.Returns([TestPeers.Multiaddr(1)]);
        Multiaddress remoteAddress = TestPeers.Multiaddr(2);
        ISession session = Substitute.For<ISession>();
        session.RemoteAddress.Returns(remoteAddress);
        session.RemotePeerId.Returns(remoteAddress.GetPeerId()!);
        localPeer.DialAsync(Arg.Any<Multiaddress[]>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(session));
        await router.StartAsync(localPeer);

        store.Discover([remoteAddress]);
        await router.DisposeAsync();

        await localPeer.Received(1).DialAsync(Arg.Any<Multiaddress[]>(), Arg.Any<CancellationToken>());
        await session.DidNotReceive().DisconnectAsync();
    }

    [Test]
    public async Task RemotelyInitiatedPubsubRacePreservesSharedSession()
    {
        PeerStore store = new();
        using PubsubRouter router = new(store);
        ILocalPeer localPeer = Substitute.For<ILocalPeer>();
        localPeer.Identity.Returns(TestPeers.Identity(1));
        localPeer.ListenAddresses.Returns([TestPeers.Multiaddr(1)]);
        Multiaddress remoteAddress = TestPeers.Multiaddr(2);
        store.SetSupportedProtocols(remoteAddress.GetPeerId()!, [PubsubRouter.FloodsubProtocolVersion]);
        ISession session = Substitute.For<ISession>();
        session.RemoteAddress.Returns(remoteAddress);
        session.RemotePeerId.Returns(remoteAddress.GetPeerId()!);
        TaskCompletionSource setupStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource setupFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        session.DialAsync<FloodsubProtocol>(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            setupStarted.TrySetResult();
            return setupFinished.Task;
        });
        localPeer.DialAsync(Arg.Any<Multiaddress[]>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(session));
        await router.StartAsync(localPeer);

        store.Discover([remoteAddress]);
        await setupStarted.Task.WaitAsync(TestContext.CurrentContext.CancellationToken);
        router.InboundConnection(remoteAddress, PubsubRouter.FloodsubProtocolVersion, new TaskCompletionSource().Task, () => Task.CompletedTask);
        setupFinished.SetResult();
        await router.DisposeAsync();

        await session.DidNotReceive().DisconnectAsync();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ListenAsync_Eof_DoesNotMarkActivityAsErrorAndReconnects(bool outboundFirst)
    {
        await CheckSessionFailure([], outboundFirst, protocolViolation: false);
    }

    [TestCase(false, new byte[] { 1, 0 })] // Invalid protobuf tag in a small frame.
    [TestCase(true, new byte[] { 1, 0 })]
    [TestCase(false, new byte[] { 0x81, 0x08 })] // 1,025 bytes, exceeding the configured limit.
    [TestCase(true, new byte[] { 0x81, 0x08 })]
    [TestCase(false, new byte[] { 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 2 })]
    [TestCase(true, new byte[] { 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 2 })]
    public async Task ListenAsync_InvalidFrame_DisconnectsWithoutReconnecting(bool outboundFirst, byte[] frame)
    {
        await CheckSessionFailure(frame, outboundFirst, protocolViolation: true);
    }

    private static async Task CheckSessionFailure(byte[] frame, bool outboundFirst, bool protocolViolation)
    {
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CurrentContext.CancellationToken);
        using PubsubRouter router = new(new PeerStore(), new PubsubSettings { MaxRpcBytes = 1_024, ReconnectionPeriod = 10 });
        ILocalPeer localPeer = Substitute.For<ILocalPeer>();
        localPeer.Identity.Returns(TestPeers.Identity(1));
        localPeer.ListenAddresses.Returns([TestPeers.Multiaddr(1)]);
        Multiaddress remoteAddress = TestPeers.Multiaddr(2);
        TaskCompletionSource redial = new(TaskCreationOptions.RunContinuationsAsynchronously);
        localPeer.DialAsync(Arg.Any<Multiaddress[]>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            redial.TrySetResult();
            return new TestRemotePeer(remoteAddress);
        });

        await router.StartAsync(localPeer, cts.Token);
        using Activity activity = new Activity("pubsub-listen").Start();
        ISessionContext context = Substitute.For<ISessionContext>();
        context.State.Returns(new State { RemoteAddress = remoteAddress });
        context.Direction.Returns(ConnectionDirection.Outbound);
        context.Activity.Returns(activity);
        TestChannel channel = new();
        TaskCompletionSource outboundClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void OpenOutbound() => router.OutboundConnection(remoteAddress, PubsubRouter.FloodsubProtocolVersion, outboundClosed.Task, _ => { }, ConnectionDirection.Outbound);
        if (outboundFirst)
        {
            OpenOutbound();
        }
        else
        {
            context.DialAsync(Arg.Any<ISessionProtocol>(), Arg.Any<CancellationToken>()).Returns(_ =>
            {
                OpenOutbound();
                return Task.CompletedTask;
            });
        }
        context.DisconnectAsync().Returns(async _ =>
        {
            outboundClosed.TrySetResult();
            await channel.CloseAsync();
        });

        try
        {
            Task listen = new FloodsubProtocol(router).ListenAsync(channel, context);
            if (frame.Length == 0)
            {
                await channel.Reverse().WriteEofAsync(cts.Token);
            }
            else
            {
                await channel.Reverse().WriteAsync(frame, cts.Token);
            }
            await listen.WaitAsync(cts.Token);
            outboundClosed.TrySetResult();

            if (protocolViolation)
            {
                await context.Received(1).DisconnectAsync();
                Assert.That(activity.Status, Is.EqualTo(ActivityStatusCode.Error));
                await Task.Delay(200, cts.Token);
                Assert.That(((IRoutingStateContainer)router).ConnectedPeers, Is.Empty);
                Assert.That(redial.Task.IsCompleted, Is.False, "A protocol violator must not be redialed by either stream's cleanup.");
            }
            else
            {
                await context.DidNotReceive().DisconnectAsync();
                Assert.That(activity.Status, Is.EqualTo(ActivityStatusCode.Unset));
                await redial.Task.WaitAsync(cts.Token);
            }
        }
        finally
        {
            await cts.CancelAsync();
            await channel.CloseAsync();
            outboundClosed.TrySetResult();
        }
    }
}
