// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Multiformats.Address;
using Nethermind.Libp2p;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Exceptions;
using Nethermind.Libp2p.Core.TestsBase;
using NUnit.Framework;

namespace Libp2p.E2eTests;

public class NoiseHfsNegotiationTests
{
    /// <remarks>
    /// A peer that requires the hybrid handshake offers nothing else, so a session with it proves that both
    /// peers chose the hybrid. The last case is the classical fallback.
    /// </remarks>
    [TestCase("required", "preferred")]
    [TestCase("preferred", "required")]
    [TestCase("preferred", "classical")]
    [TestCase("classical", "preferred")]
    public async Task PeersWithACommonProtocolConnect(string dialing, string listening)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await using ServiceProvider dialerServices = Services(dialing);
        await using ServiceProvider listenerServices = Services(listening);
        await using ILocalPeer dialer = dialerServices.GetRequiredService<IPeerFactory>().Create();
        await using ILocalPeer listener = listenerServices.GetRequiredService<IPeerFactory>().Create();
        await listener.StartListenAsync(["/ip4/127.0.0.1/tcp/0"], deadline.Token);

        ISession session = await dialer.DialAsync(listener.ListenAddresses.Single(), deadline.Token).WaitAsync(deadline.Token);

        Assert.That(session.RemotePeerId, Is.EqualTo(listener.Identity.PeerId));
        Assert.That(await session.DialAsync<IncrementNumberTestProtocol, int, int>(41, deadline.Token).WaitAsync(deadline.Token), Is.EqualTo(42));
    }

    [TestCase("required", "classical")]
    [TestCase("classical", "required")]
    public async Task RequiredHybridRefusesClassicalPeers(string dialing, string listening)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await using ServiceProvider dialerServices = Services(dialing);
        await using ServiceProvider listenerServices = Services(listening);
        await using ILocalPeer dialer = dialerServices.GetRequiredService<IPeerFactory>().Create();
        await using ILocalPeer listener = listenerServices.GetRequiredService<IPeerFactory>().Create();
        await listener.StartListenAsync(["/ip4/127.0.0.1/tcp/0"], deadline.Token);
        Multiaddress address = listener.ListenAddresses.Single();

        Exception? failure = Assert.CatchAsync(async () => await dialer.DialAsync(address, deadline.Token).WaitAsync(deadline.Token));

        Assert.That(failure, Is.TypeOf<TaskCanceledException>().Or.TypeOf<PeerConnectionException>());
        Assert.That(deadline.IsCancellationRequested, Is.False);
    }

    private static ServiceProvider Services(string mode) => new ServiceCollection().AddLibp2p(builder =>
    {
        if (mode != "classical") builder.WithNoiseHfs(allowFallback: mode == "preferred");
        return builder.AddProtocol<IncrementNumberTestProtocol>();
    }).BuildServiceProvider();
}
