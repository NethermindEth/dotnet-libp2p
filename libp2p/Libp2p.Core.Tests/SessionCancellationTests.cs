// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Multiformats.Address;
using Nethermind.Libp2p.Core.TestsBase;

namespace Nethermind.Libp2p.Core.Tests;

internal class SessionCancellationTests
{
    public async Task<ISession> Init(int? delay = null, bool cancelOnToken = true)
    {

        IPeerFactory factory = new StackBuilder(new ServiceCollection()
                .AddSingleton<IProtocolStackSettings>(new ProtocolStackSettings())
                .AddSingleton(new Transport(new Channel()))
                .AddSingleton(new IncrementNumberTestProtocol(delay, cancelOnToken))
                .BuildServiceProvider())
            .AddProtocol<IncrementNumberTestProtocol>().Build();

        var peer1 = factory.Create(TestPeers.Identity(1));
        var peer2 = factory.Create(TestPeers.Identity(2));

        await peer1.StartListenAsync();

        return await peer2.DialAsync(peer1.ListenAddresses.First());
    }

    [Test]
    public async Task Test_SimpleStack()
    {
        ISession session = await Init();
        int res = await session.DialAsync<IncrementNumberTestProtocol, int, int>(42);
        Assert.That(res, Is.EqualTo(43));
    }

    [Test]
    public async Task Test_Cancellation_WhenNotYetDialed()
    {
        ISession session = await Init();
        CancellationToken token = new(true);

        Assert.CatchAsync<OperationCanceledException>(async () =>
            await session.DialAsync<IncrementNumberTestProtocol, int, int>(42, token));
    }


    [Test]
    public async Task Test_Cancellation_WhenDialed()
    {
        ISession session = await Init(2000);
        using CancellationTokenSource cts = new(1000);

        Assert.CatchAsync<OperationCanceledException>(async () =>
            await session.DialAsync<IncrementNumberTestProtocol, int, int>(42, cts.Token));
    }

    [Test]
    public async Task Test_Cancellation_WhenDialedButWithTokenIgnored()
    {
        ISession session = await Init(2000, false);
        using CancellationTokenSource cts = new(1000);

        Assert.CatchAsync<OperationCanceledException>(async () =>
            await session.DialAsync<IncrementNumberTestProtocol, int, int>(42, cts.Token));
    }

    [Test]
    public void Test_DialCancellation_WhenTransportIgnoresToken()
    {
        IPeerFactory factory = new HangingStackBuilder(new ServiceCollection()
                .AddSingleton<IProtocolStackSettings>(new ProtocolStackSettings())
                .AddSingleton(new HangingTransport())
                .BuildServiceProvider())
            .Build();

        ILocalPeer peer = factory.Create(TestPeers.Identity(1));
        Multiaddress remoteAddr = $"/p2p/{TestPeers.Identity(2).PeerId}";
        using CancellationTokenSource cts = new(100);

        Assert.CatchAsync<OperationCanceledException>(async () =>
            await peer.DialAsync(remoteAddr, cts.Token).WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Test]
    public async Task Test_DialToken_RemainsUsableAfterSessionConnects()
    {
        TokenUsingAfterConnectedTransport transport = new();
        IPeerFactory factory = new TokenUsingAfterConnectedStackBuilder(new ServiceCollection()
                .AddSingleton<IProtocolStackSettings>(new ProtocolStackSettings())
                .AddSingleton(transport)
                .BuildServiceProvider())
            .Build();

        ILocalPeer peer = factory.Create(TestPeers.Identity(1));
        Multiaddress remoteAddr = $"/p2p/{TestPeers.Identity(2).PeerId}";

        using CancellationTokenSource cts = new();
        ISession session = await peer.DialAsync(remoteAddr, cts.Token).WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();
        transport.ContinueAfterConnected.SetResult();
        await transport.TokenRegistered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await session.DisconnectAsync();
    }

    [Test]
    public async Task PendingSessionDialIsCanceledWhenConnectionEnds()
    {
        TokenUsingAfterConnectedTransport transport = new();
        IPeerFactory factory = new TokenUsingAfterConnectedStackBuilder(new ServiceCollection()
                .AddSingleton<IProtocolStackSettings>(new ProtocolStackSettings())
                .AddSingleton(transport)
                .AddSingleton(new IncrementNumberTestProtocol())
                .BuildServiceProvider())
            .AddProtocol<IncrementNumberTestProtocol>()
            .Build();

        ILocalPeer peer = factory.Create(TestPeers.Identity(1));
        Multiaddress remoteAddr = $"/p2p/{TestPeers.Identity(2).PeerId}";
        ISession session = await peer.DialAsync(remoteAddr).WaitAsync(TimeSpan.FromSeconds(2));
        transport.ContinueAfterConnected.SetResult();
        await transport.TokenRegistered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Task<int> pending = session.DialAsync<IncrementNumberTestProtocol, int, int>(42);
        Assert.That(pending.IsCompleted, Is.False);

        await session.DisconnectAsync();
        Assert.CatchAsync<OperationCanceledException>(async () => await pending.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.CatchAsync<OperationCanceledException>(async () =>
            await session.DialAsync<IncrementNumberTestProtocol, int, int>(42).WaitAsync(TimeSpan.FromSeconds(2)));
    }
}

class StackBuilder(IServiceProvider serviceProvider) : PeerFactoryBuilderBase<StackBuilder, PeerFactory>(serviceProvider)
{
    protected override ProtocolRef[] BuildStack(IEnumerable<ProtocolRef> additionalProtocols)
    {
        ProtocolRef transport = Get<Transport>();
        Connect([transport], [.. additionalProtocols]);
        return [transport];
    }
}

class Transport(Channel p2p) : ITransportProtocol
{
    public string Id => "t";

    public static Multiaddress[] GetDefaultAddresses(PeerId peerId)
    {
        return [$"/p2p/{peerId}"];
    }

    public static bool IsAddressMatch(Multiaddress addr)
    {
        return true;
    }

    public async Task DialAsync(ITransportContext context, Multiaddress remoteAddr, CancellationToken token)
    {
        IChannel downChan = p2p.Reverse;
        await downChan.WriteLineAsync($"/p2p/{context.Peer.Identity.PeerId}");
        var conCtx = context.CreateConnection();
        conCtx.State.RemoteAddress = remoteAddr;
        var ses = conCtx.UpgradeToSession();

        await foreach (var req in ses.DialRequestsAsync)
        {
            IChannel upChan = conCtx.Upgrade(req);

            Task t1 = Task.Run(async () =>
            {
                await foreach (var line in downChan.ReadAllAsync())
                {
                    await line.WriteToAsync(upChan);
                }
            });

            Task t2 = Task.Run(async () =>
            {
                await foreach (var line in upChan.ReadAllAsync())
                {
                    await line.WriteToAsync(downChan);
                }
            });

            await Task.WhenAll(t1, t2);
        }
    }

    public async Task ListenAsync(ITransportContext context, Multiaddress listenAddr, CancellationToken token)
    {
        IChannel downChan = p2p;
        context.ListenerReady(listenAddr);
        var addr = await downChan.ReadLineAsync();
        var conCtx = context.CreateConnection();
        conCtx.State.RemoteAddress = addr;
        var ses = conCtx.UpgradeToSession();

        IChannel upChan = conCtx.Upgrade();

        while (true)
        {
            token.ThrowIfCancellationRequested();

            Task t1 = Task.Run(async () =>
            {
                await foreach (var line in downChan.ReadAllAsync())
                {
                    await line.WriteToAsync(upChan);
                }
            });

            Task t2 = Task.Run(async () =>
            {
                await foreach (var line in upChan.ReadAllAsync())
                {
                    await line.WriteToAsync(downChan);
                }
            });

            await Task.WhenAll(t1, t2);
        }
    }
}

class HangingStackBuilder(IServiceProvider serviceProvider) : PeerFactoryBuilderBase<HangingStackBuilder, PeerFactory>(serviceProvider)
{
    protected override ProtocolRef[] BuildStack(IEnumerable<ProtocolRef> additionalProtocols)
    {
        ProtocolRef transport = Get<HangingTransport>();
        Connect([transport], [.. additionalProtocols]);
        return [transport];
    }
}

class HangingTransport : ITransportProtocol
{
    public string Id => "hanging";

    public static Multiaddress[] GetDefaultAddresses(PeerId peerId)
    {
        return [$"/p2p/{peerId}"];
    }

    public static bool IsAddressMatch(Multiaddress addr)
    {
        return true;
    }

    public Task DialAsync(ITransportContext context, Multiaddress remoteAddr, CancellationToken token)
    {
        return new TaskCompletionSource().Task;
    }

    public Task ListenAsync(ITransportContext context, Multiaddress listenAddr, CancellationToken token)
    {
        context.ListenerReady(listenAddr);
        return Task.CompletedTask;
    }
}

class TokenUsingAfterConnectedStackBuilder(IServiceProvider serviceProvider) : PeerFactoryBuilderBase<TokenUsingAfterConnectedStackBuilder, PeerFactory>(serviceProvider)
{
    protected override ProtocolRef[] BuildStack(IEnumerable<ProtocolRef> additionalProtocols)
    {
        ProtocolRef transport = Get<TokenUsingAfterConnectedTransport>();
        Connect([transport], [.. additionalProtocols]);
        return [transport];
    }
}

class TokenUsingAfterConnectedTransport : ITransportProtocol
{
    public string Id => "token-after-connected";

    public TaskCompletionSource ContinueAfterConnected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource TokenRegistered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static Multiaddress[] GetDefaultAddresses(PeerId peerId)
    {
        return [$"/p2p/{peerId}"];
    }

    public static bool IsAddressMatch(Multiaddress addr)
    {
        return true;
    }

    public async Task DialAsync(ITransportContext context, Multiaddress remoteAddr, CancellationToken token)
    {
        INewConnectionContext conCtx = context.CreateConnection();
        conCtx.State.RemoteAddress = remoteAddr;
        using INewSessionContext session = conCtx.UpgradeToSession();

        await ContinueAfterConnected.Task;

        try
        {
            if (token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }

            using CancellationTokenRegistration registration = token.Register(static () => { });
            TokenRegistered.SetResult();
        }
        catch (Exception ex)
        {
            TokenRegistered.SetException(ex);
            throw;
        }

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, conCtx.Token);
        }
        catch (OperationCanceledException) when (conCtx.Token.IsCancellationRequested)
        {
        }
    }

    public Task ListenAsync(ITransportContext context, Multiaddress listenAddr, CancellationToken token)
    {
        context.ListenerReady(listenAddr);
        return Task.CompletedTask;
    }
}
