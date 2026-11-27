// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Multiformats.Address;
using Nethermind.Libp2p;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols;
using Nethermind.Libp2p.Protocols.AutoNat;
using NUnit.Framework;

namespace Libp2p.E2eTests;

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
