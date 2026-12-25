// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Multiformats.Address;
using Multiformats.Address.Protocols;
using Nethermind.Libp2p;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Exceptions;
using Nethermind.Libp2p.Core.TestsBase;
using Nethermind.Libp2p.Protocols;
using Nethermind.Libp2p.Protocols.AutoNat;
using Nethermind.Libp2p.Protocols.AutoNat.Dto;
using NUnit.Framework;

namespace Libp2p.E2eTests;

#pragma warning disable CA1416 // QUIC availability is checked before running the test.

public class AutoNatTests
{
    [Test]
    public async Task ServerDialsTheListenAddressBackFromAPrivatePeer()
    {
        await using ServiceProvider provider = Services();
        IPeerFactory factory = provider.GetRequiredService<IPeerFactory>();
        await using ILocalPeer server = factory.Create();
        await using ILocalPeer client = factory.Create();
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await server.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")], deadline.Token);
        await client.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")], deadline.Token);
        ISession session = await client.DialAsync(server.ListenAddresses.Single(), deadline.Token);

        AutoNatProbeResult? result = await ((IPeerServices)client).GetPeerService<AutoNatClient>()!.ProbeAsync(session, deadline.Token);

        Assert.That(result, Is.EqualTo(new AutoNatProbeResult(client.ListenAddresses.Single(), server.Identity.PeerId, Reachability.Public)));
        Assert.That(server.Sessions.Select(s => s.RemotePeerId), Is.EqualTo(new[] { client.Identity.PeerId }));
    }

    [Test]
    public async Task ServerReportsAClosedPortAsUnreachable()
    {
        await using ServiceProvider provider = Services();
        IPeerFactory factory = provider.GetRequiredService<IPeerFactory>();
        await using ILocalPeer server = factory.Create();
        await using ILocalPeer client = factory.Create();
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await server.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")], deadline.Token);
        Multiaddress closed = $"/ip4/127.0.0.1/tcp/{ClosedPort()}/p2p/{client.Identity.PeerId}";
        client.ListenAddresses.Add(closed);
        ISession session = await client.DialAsync(server.ListenAddresses.Single(), deadline.Token);

        AutoNatProbeResult? result = await ((IPeerServices)client).GetPeerService<AutoNatClient>()!.ProbeAsync(session, deadline.Token);

        Assert.That(result, Is.EqualTo(new AutoNatProbeResult(closed, server.Identity.PeerId, Reachability.Private)));
    }

    [Test]
    public async Task DialBackFromAPeerWithoutIdentifyCounts_WhenTheNonceComesAfterTheRefusal()
    {
        await using ServiceProvider provider = Services();
        await using ServiceProvider blankProvider = WithoutIdentify();
        await using ILocalPeer client = provider.GetRequiredService<IPeerFactory>().Create();
        BlankDialBack blank = new(blankProvider.GetRequiredService<IPeerFactory>());
        await using ServiceProvider serverProvider = new ServiceCollection()
            .AddLibp2p(builder => builder.AddProtocol(new AutoNatV2ServerProtocol(blank, new AutoNatV2ServerSettings { AllowPrivateAddresses = true })))
            .BuildServiceProvider();
        await using ILocalPeer server = serverProvider.GetRequiredService<IPeerFactory>().Create();
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await server.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")], deadline.Token);
        await client.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")], deadline.Token);
        ISession session = await client.DialAsync(server.ListenAddresses.Single(), deadline.Token);

        AutoNatProbeResult? result = await ((IPeerServices)client).GetPeerService<AutoNatClient>()!.ProbeAsync(session, deadline.Token);

        Assert.That(result?.Reachability, Is.EqualTo(Reachability.Public));
    }

    [Test]
    public async Task SessionWhoseRemoteRefusesIdentifyClosesAfterTheGrace_WithoutBeingConnected()
    {
        await using ServiceProvider provider = new ServiceCollection()
            .AddSingleton(new IdentifyRefusalGrace(TimeSpan.FromSeconds(1)))
            .AddLibp2p(builder => builder.WithAutoNat())
            .BuildServiceProvider();
        await using ServiceProvider blankProvider = WithoutIdentify();
        await using ILocalPeer peer = provider.GetRequiredService<IPeerFactory>().Create();
        await using ILocalPeer blank = blankProvider.GetRequiredService<IPeerFactory>().Create();
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await peer.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")], deadline.Token);
        int connected = 0;
        peer.OnConnected += _ => Interlocked.Increment(ref connected);

        ISession session = await blank.DialAsync(peer.ListenAddresses.Single(), deadline.Token);
        // An inbound session asks for Identify once the remote opens its first stream.
        Task ping = session.DialAsync<PingProtocol>(deadline.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await ClosesWithin(session, TimeSpan.FromMilliseconds(200)), Is.False, "closed on the refusal");
            Assert.That(await ClosesWithin(session, TimeSpan.FromSeconds(3)), Is.True, "still open after the grace");
            Assert.That(Volatile.Read(ref connected), Is.Zero);
        }
        await ping.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    [TestCase(false, TestName = "DialBackWithTheServersOwnIdentity_CountsBesideTheRequestsSession")]
    [TestCase(true, TestName = "DialBackConnectionTheServerKeepsOpen_DoesNotCountAgainstItsNextProbe")]
    public async Task DialBackWithTheServersOwnIdentity_CountsBesideTheRequestsSession(bool keepOpen)
    {
        await using ServiceProvider provider = Services();
        await using ServiceProvider blankProvider = WithoutIdentify();
        await using ILocalPeer client = provider.GetRequiredService<IPeerFactory>().Create();
        Identity serverIdentity = new();
        // Like rust-libp2p, which dials back from the host that took the request.
        await using SameIdentityDialBack dialBack = new(blankProvider.GetRequiredService<IPeerFactory>(), serverIdentity, keepOpen);
        await using ServiceProvider serverProvider = new ServiceCollection()
            .AddLibp2p(builder => builder.AddProtocol(new AutoNatV2ServerProtocol(dialBack, new AutoNatV2ServerSettings { AllowPrivateAddresses = true })))
            .BuildServiceProvider();
        await using ILocalPeer server = serverProvider.GetRequiredService<IPeerFactory>().Create(serverIdentity);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await server.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")], deadline.Token);
        await client.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")], deadline.Token);
        ISession session = await client.DialAsync(server.ListenAddresses.Single(), deadline.Token);

        AutoNatProbeResult? result = await ((IPeerServices)client).GetPeerService<AutoNatClient>()!.ProbeAsync(session, deadline.Token);
        // The second probe lets in a dial-back connection of its own, also while the server keeps the first one open.
        AutoNatProbeResult? second = await ((IPeerServices)client).GetPeerService<AutoNatClient>()!.ProbeAsync(session, deadline.Token);
        await session.DialAsync<PingProtocol>(deadline.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(new AutoNatProbeResult(client.ListenAddresses.Single(), serverIdentity.PeerId, Reachability.Public)));
            Assert.That(second, Is.EqualTo(result));
            Assert.That(client.Sessions, Is.EqualTo(new[] { session }));
            Assert.That(session.Closed.IsCancellationRequested, Is.False);
        }
    }

    [Test]
    public async Task DialBackConnectionClosedWithoutTheNonce_DoesNotCountAgainstTheProbesNextOne()
    {
        await using ServiceProvider provider = Services();
        await using ServiceProvider blankProvider = WithoutIdentify();
        IPeerFactory blankPeers = blankProvider.GetRequiredService<IPeerFactory>();
        await using ILocalPeer client = provider.GetRequiredService<IPeerFactory>().Create();
        Identity serverIdentity = new();
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await using SameIdentityDialBack dialBack = new(blankPeers, serverIdentity);
        RedirectedDialBack secondTry = new(dialBack, async addr =>
        {
            await using (ILocalPeer first = blankPeers.Create(serverIdentity))
            {
                ISession unused = await first.DialAsync(client.ListenAddresses.Single(), deadline.Token);
                // The client admits the connection once it opens a stream; the nonce never follows.
                _ = unused.DialAsync(new HeldDialBack(Task.Delay(Timeout.Infinite, deadline.Token)), 0ul, deadline.Token);
                await RestrictedConnectionsAsync(1);
            }
            await RestrictedConnectionsAsync(0);
            return addr;
        });
        await using ServiceProvider serverProvider = new ServiceCollection()
            .AddLibp2p(builder => builder.AddProtocol(new AutoNatV2ServerProtocol(secondTry, new AutoNatV2ServerSettings { AllowPrivateAddresses = true })))
            .BuildServiceProvider();
        await using ILocalPeer server = serverProvider.GetRequiredService<IPeerFactory>().Create(serverIdentity);
        await server.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")], deadline.Token);
        await client.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")], deadline.Token);
        ISession session = await client.DialAsync(server.ListenAddresses.Single(), deadline.Token);

        AutoNatProbeResult? result = await ((IPeerServices)client).GetPeerService<AutoNatClient>()!.ProbeAsync(session, deadline.Token);

        Assert.That(result?.Reachability, Is.EqualTo(Reachability.Public));

        // A restricted connection holds an inbound initialization slot, which the client frees last when it closes.
        async Task RestrictedConnectionsAsync(int count)
        {
            FieldInfo slots = typeof(LocalPeer).GetField("_inboundInitializations", BindingFlags.NonPublic | BindingFlags.Instance)!;
            while ((int)slots.GetValue(client)! != count) await Task.Delay(10, deadline.Token);
        }
    }

    [Test]
    public async Task ConcurrentProbesOfOneServer_BothCount_WhenTheDialBacksArriveInAnotherOrder()
    {
        await using ServiceProvider provider = Services();
        await using ServiceProvider blankProvider = WithoutIdentify();
        await using ILocalPeer client = provider.GetRequiredService<IPeerFactory>().Create();
        Identity serverIdentity = new();
        await using SameIdentityDialBack dialBack = new(blankProvider.GetRequiredService<IPeerFactory>(), serverIdentity, keepOpen: true);
        TaskCompletionSource otherCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RedirectedDialBack firstHeld = new(dialBack, async addr =>
        {
            if (held.TrySetResult()) await otherCompleted.Task;
            return addr;
        });
        await using ServiceProvider serverProvider = new ServiceCollection()
            .AddLibp2p(builder => builder.AddProtocol(new AutoNatV2ServerProtocol(firstHeld, new AutoNatV2ServerSettings { AllowPrivateAddresses = true })))
            .BuildServiceProvider();
        await using ILocalPeer server = serverProvider.GetRequiredService<IPeerFactory>().Create(serverIdentity);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await server.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")], deadline.Token);
        await client.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")], deadline.Token);
        ISession session = await client.DialAsync(server.ListenAddresses.Single(), deadline.Token);
        AutoNatClient autoNat = ((IPeerServices)client).GetPeerService<AutoNatClient>()!;

        Task<AutoNatProbeResult?> first = autoNat.ProbeAsync(session, deadline.Token);
        await held.Task.WaitAsync(deadline.Token);
        AutoNatProbeResult? second = await autoNat.ProbeAsync(session, deadline.Token);
        otherCompleted.SetResult();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second?.Reachability, Is.EqualTo(Reachability.Public));
            Assert.That((await first)?.Reachability, Is.EqualTo(Reachability.Public));
        }
    }

    [TestCase("/ip4/127.0.0.1/tcp/0/ws")]
    [TestCase("/ip4/127.0.0.1/udp/0/quic-v1")]
    public async Task DialBackOverAnotherTransportThanTheReportedAddress_DoesNotCount(string otherListener)
    {
        if (otherListener.Contains("quic") && !QuicListener.IsSupported) Assert.Ignore("QUIC is unavailable.");
        await using ServiceProvider provider = new ServiceCollection()
            .AddSingleton(new AutoNatV2ClientSettings { AllowPrivateAddresses = true })
            .AddLibp2p<AllTransportsBuilder>(builder => ((ILibp2pPeerFactoryBuilder)builder).WithAutoNat())
            .BuildServiceProvider();
        await using ServiceProvider blankProvider = WithoutIdentify();
        await using ILocalPeer client = provider.GetRequiredService<IPeerFactory>().Create();
        Identity serverIdentity = new();
        await using SameIdentityDialBack dialBack = new(blankProvider.GetRequiredService<IPeerFactory>(), serverIdentity);
        // Like rust-libp2p, which can dial another address than the one it reports.
        RedirectedDialBack redirected = new(dialBack, _ => Task.FromResult(client.ListenAddresses[1]));
        await using ServiceProvider serverProvider = new ServiceCollection()
            .AddLibp2p(builder => builder.AddProtocol(new AutoNatV2ServerProtocol(redirected, new AutoNatV2ServerSettings { AllowPrivateAddresses = true })))
            .BuildServiceProvider();
        await using ILocalPeer server = serverProvider.GetRequiredService<IPeerFactory>().Create(serverIdentity);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await server.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")], deadline.Token);
        await client.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")], deadline.Token);
        await client.StartListenAsync([Multiaddress.Decode(otherListener)], deadline.Token);
        ISession session = await client.DialAsync(server.ListenAddresses.Single(), deadline.Token);

        AutoNatProbeResult? result = await ((IPeerServices)client).GetPeerService<AutoNatClient>()!.ProbeAsync(session, deadline.Token);

        Assert.That(result, Is.Null);
        Assert.That(dialBack.Last, Is.EqualTo(DialStatus.Ok), "the client confirmed the nonce");
    }

    [Test]
    public async Task PeerCanBeDialed_WhileAConnectionWithItsIdentityThatRefusedIdentifyIsOpen()
    {
        TimeSpan grace = TimeSpan.FromSeconds(17);
        // Never advanced, so the refused connection stays open.
        ManualTimeProvider clock = new();
        await using ServiceProvider provider = new ServiceCollection()
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton(new IdentifyRefusalGrace(grace))
            .AddLibp2p(builder => builder.WithAutoNat())
            .BuildServiceProvider();
        await using ServiceProvider liveProvider = Services();
        await using ServiceProvider blankProvider = WithoutIdentify();
        Identity remote = new();
        await using ILocalPeer peer = provider.GetRequiredService<IPeerFactory>().Create();
        await using ILocalPeer live = liveProvider.GetRequiredService<IPeerFactory>().Create(remote);
        await using ILocalPeer blank = blankProvider.GetRequiredService<IPeerFactory>().Create(remote);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await peer.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")], deadline.Token);
        await live.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")], deadline.Token);
        ISession refused = await blank.DialAsync(peer.ListenAddresses.Single(), deadline.Token);
        Task ping = refused.DialAsync<PingProtocol>(deadline.Token);
        while (clock.ActiveTimersFor(grace) == 0) await Task.Delay(10, deadline.Token);

        ISession session = await peer.DialAsync(live.ListenAddresses.Single(), deadline.Token);
        await session.DialAsync<PingProtocol>(deadline.Token);

        Assert.That(refused.Closed.IsCancellationRequested, Is.False);
        await refused.DisconnectAsync();
        await ping.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    [Test]
    public async Task RedialFailsWithTheTransportsError_WhileTheServerKeepsADialBackConnectionOpen()
    {
        await using ServiceProvider provider = new ServiceCollection()
            .AddSingleton(new PeerResourceLimits(connectionTimeout: TimeSpan.FromSeconds(5)))
            .AddSingleton(new AutoNatV2ClientSettings { AllowPrivateAddresses = true })
            .AddLibp2p(builder => builder.WithAutoNat())
            .BuildServiceProvider();
        await using ServiceProvider blankProvider = WithoutIdentify();
        await using ILocalPeer client = provider.GetRequiredService<IPeerFactory>().Create();
        Identity serverIdentity = new();
        await using SameIdentityDialBack dialBack = new(blankProvider.GetRequiredService<IPeerFactory>(), serverIdentity, keepOpen: true);
        await using ServiceProvider serverProvider = new ServiceCollection()
            .AddLibp2p(builder => builder.AddProtocol(new AutoNatV2ServerProtocol(dialBack, new AutoNatV2ServerSettings { AllowPrivateAddresses = true })))
            .BuildServiceProvider();
        await using ILocalPeer server = serverProvider.GetRequiredService<IPeerFactory>().Create(serverIdentity);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await server.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")], deadline.Token);
        await client.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")], deadline.Token);
        ISession session = await client.DialAsync(server.ListenAddresses.Single(), deadline.Token);
        AutoNatProbeResult? result = await ((IPeerServices)client).GetPeerService<AutoNatClient>()!.ProbeAsync(session, deadline.Token);
        await session.DisconnectAsync();
        Multiaddress closed = $"/ip4/127.0.0.1/tcp/{ClosedPort()}/p2p/{serverIdentity.PeerId}";

        Assert.That(result?.Reachability, Is.EqualTo(Reachability.Public));
        // The dial-back connection never becomes a session, so a redial that fails mustn't wait for it.
        Assert.That(async () => await client.DialAsync(closed, deadline.Token), Throws.InstanceOf<PeerConnectionException>());
    }

    [Test]
    public async Task ConnectionFromAPeerWithASession_IsRefusedWithoutARunningProbe()
    {
        await using ServiceProvider provider = Services();
        await using ServiceProvider blankProvider = WithoutIdentify();
        await using ILocalPeer client = provider.GetRequiredService<IPeerFactory>().Create();
        Identity serverIdentity = new();
        await using ILocalPeer server = provider.GetRequiredService<IPeerFactory>().Create(serverIdentity);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await server.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")], deadline.Token);
        await client.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")], deadline.Token);
        ISession session = await client.DialAsync(server.ListenAddresses.Single(), deadline.Token);
        await using ILocalPeer twin = blankProvider.GetRequiredService<IPeerFactory>().Create(serverIdentity);

        Exception? failure = null;
        try
        {
            ISession second = await twin.DialAsync(client.ListenAddresses.Single(), deadline.Token);
            await second.DialAsync(new AutoNatV2DialBackProtocol(), 1ul, deadline.Token);
        }
        catch (Exception e) when (!deadline.IsCancellationRequested)
        {
            failure = e;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure, Is.Not.Null);
            Assert.That(client.Sessions, Is.EqualTo(new[] { session }));
        }
    }

    // Peers like go-libp2p's dial-back host, which serves no Identify.
    private static ServiceProvider WithoutIdentify() => new ServiceCollection().AddLibp2p<NoIdentifyBuilder>().BuildServiceProvider();

    private class AllTransportsBuilder(IServiceProvider provider) : Libp2pPeerFactoryBuilder(provider)
    {
        protected override ProtocolRef[] StreamTransports() => [.. base.StreamTransports(), Get<WebSocketProtocol>()];
        protected override ProtocolRef[] DatagramTransports() => [Get<QuicProtocol>()];
    }

    private sealed class NoIdentifyBuilder(IServiceProvider provider) : AllTransportsBuilder(provider)
    {
        protected override ProtocolRef? Identify() => null;
        protected override ProtocolRef? IdentifyPush() => null;
    }

    private static async Task<bool> ClosesWithin(ISession session, TimeSpan time)
    {
        try
        {
            await Task.Delay(time, session.Closed);
            return false;
        }
        catch (OperationCanceledException)
        {
            return true;
        }
    }

    /// <summary>Dials back from a new peer without Identify, like go-libp2p.</summary>
    private sealed class BlankDialBack(IPeerFactory peers) : IAutoNatDialBack
    {
        public bool CanDial(Multiaddress addr) => true;

        public async Task<DialStatus> DialBackAsync(PeerId peer, Multiaddress addr, ulong nonce, CancellationToken token)
        {
            await using ILocalPeer blank = peers.Create();
            try
            {
                ISession session = await blank.DialAsync(addr.Clone().Add<P2P>(peer.ToString()), token);
                return await session.DialAsync(new HeldDialBack(), nonce, token) ? DialStatus.Ok : DialStatus.EDialBackError;
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                return DialStatus.EDialBackError;
            }
        }
    }

    /// <summary>Dials the address <paramref name="redirect"/> returns, once it does, in place of the one the server reports.</summary>
    private sealed class RedirectedDialBack(IAutoNatDialBack inner, Func<Multiaddress, Task<Multiaddress>> redirect) : IAutoNatDialBack
    {
        public bool CanDial(Multiaddress addr) => inner.CanDial(addr);

        public async Task<DialStatus> DialBackAsync(PeerId peer, Multiaddress addr, ulong nonce, CancellationToken token)
            => await inner.DialBackAsync(peer, await redirect(addr).WaitAsync(token), nonce, token);
    }

    /// <summary>Dials back from a peer with the server's identity, without Identify.</summary>
    private sealed class SameIdentityDialBack(IPeerFactory peers, Identity identity, bool keepOpen = false) : IAutoNatDialBack, IAsyncDisposable
    {
        private readonly List<ILocalPeer> _kept = [];

        public DialStatus? Last { get; private set; }

        public bool CanDial(Multiaddress addr) => true;

        public async Task<DialStatus> DialBackAsync(PeerId peer, Multiaddress addr, ulong nonce, CancellationToken token)
        {
            ILocalPeer twin = peers.Create(identity);
            // A kept twin leaves its connection open until the test ends, as rust-libp2p keeps an idle one for 10 s.
            if (keepOpen) lock (_kept) _kept.Add(twin);
            await using ILocalPeer? owned = keepOpen ? null : twin;
            try
            {
                ISession session = await twin.DialAsync(addr.GetPeerId() is null ? addr.Clone().Add<P2P>(peer.ToString()) : addr, token);
                Last = await session.DialAsync(new AutoNatV2DialBackProtocol(), nonce, token) ? DialStatus.Ok : DialStatus.EDialBackError;
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                Last = DialStatus.EDialError;
            }
            return Last.Value;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (ILocalPeer twin in _kept) await twin.DisposeAsync();
        }
    }

    // Opens the dial-back stream, which makes the client ask for Identify, and holds the nonce: a client that drops
    // the connection on the refusal does it meanwhile.
    private sealed class HeldDialBack(Task? release = null) : ISessionProtocol<ulong, bool>
    {
        public string Id => AutoNatV2DialBackProtocol.ProtocolId;

        public async Task<bool> DialAsync(IChannel channel, ISessionContext context, ulong nonce)
        {
            await (release ?? Task.Delay(TimeSpan.FromMilliseconds(500)));
            return await new AutoNatV2DialBackProtocol().DialAsync(channel, context, nonce);
        }

        public Task ListenAsync(IChannel channel, ISessionContext context) => throw new NotSupportedException();
    }

    private static ServiceProvider Services() => new ServiceCollection()
        .AddSingleton(new AutoNatV2ServerSettings { AllowPrivateAddresses = true })
        .AddSingleton(new AutoNatV2ClientSettings { AllowPrivateAddresses = true })
        .AddLibp2p(builder => builder.WithAutoNat())
        .BuildServiceProvider();

    private static int ClosedPort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
