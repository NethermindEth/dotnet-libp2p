// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Net.Quic;
using Microsoft.Extensions.DependencyInjection;
using Multiformats.Address;
using Nethermind.Libp2p;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols;
using NUnit.Framework;

namespace Libp2p.E2eTests;

#pragma warning disable CA1416 // QUIC availability is checked before running the test.
#pragma warning disable CA2252

/// <summary>Each muxer reads its session's dial requests for the life of the connection (#530).</summary>
[NonParallelizable]
public class IdleDialLoopTests
{
    private const int Connections = 16;

    [TestCase("yamux")]
    [TestCase("mplex")]
    [TestCase("quic")]
    public async Task IdleConnectionsHoldNoPoolThreads(string muxer)
    {
        if (muxer == "quic" && !QuicListener.IsSupported) Assert.Ignore("QUIC is unavailable.");
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        ServiceCollection services = new();
        _ = muxer switch
        {
            "mplex" => services.AddLibp2p<MplexBuilder>(),
            "quic" => services.AddLibp2p(builder => builder.WithQuic()),
            _ => services.AddLibp2p(),
        };
        await using ServiceProvider provider = services.BuildServiceProvider();
        IPeerFactory factory = provider.GetRequiredService<IPeerFactory>();
        int baseline = BusyWorkers();

        await using ILocalPeer listener = factory.Create();
        await listener.StartListenAsync([muxer == "quic" ? "/ip4/127.0.0.1/udp/0/quic-v1" : "/ip4/127.0.0.1/tcp/0"], deadline.Token);
        Multiaddress[] target = [.. listener.ListenAddresses];
        ILocalPeer[] dialers = [.. Enumerable.Range(0, Connections).Select(_ => factory.Create())];
        try
        {
            ISession[] sessions = await Task.WhenAll(dialers.Select(dialer => dialer.DialAsync(target, deadline.Token)))
                .WaitAsync(deadline.Token);
            // One stream per connection, so every dialer's loop has taken a request and gone back to waiting.
            await Task.WhenAll(sessions.Select(session => session.DialAsync<PingProtocol>(deadline.Token)))
                .WaitAsync(deadline.Token);

            // A blocking read parks one worker per loop: at least Connections here, both ends in one process.
            int busy = BusyWorkers() - baseline;
            for (int i = 0; i < 100 && busy >= Connections; i++)
            {
                await Task.Delay(50, deadline.Token);
                busy = BusyWorkers() - baseline;
            }
            Assert.That(busy, Is.LessThan(Connections), $"{Connections} idle connections keep {busy} pool threads busy.");
        }
        finally
        {
            foreach (ILocalPeer dialer in dialers) await dialer.DisposeAsync();
        }
    }

    private static int BusyWorkers()
    {
        ThreadPool.GetMaxThreads(out int max, out _);
        ThreadPool.GetAvailableThreads(out int available, out _);
        return max - available;
    }

    private sealed class MplexBuilder(IServiceProvider provider) : Libp2pPeerFactoryBuilder(provider)
    {
        protected override ProtocolRef[] Muxers() => [Get<MplexProtocol>()];
    }
}
