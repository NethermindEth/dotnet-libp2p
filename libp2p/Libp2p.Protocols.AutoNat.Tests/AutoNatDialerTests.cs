// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Multiformats.Address;
using Multiformats.Address.Protocols;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.TestsBase;
using Nethermind.Libp2p.Protocols.AutoNat.Dto;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Libp2p.Protocols.AutoNat.Tests;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public class AutoNatDialerTests
{
    [Test]
    public void DialerServesNoInboundApplicationProtocol()
    {
        ProtocolRef transport = new(new StalledTransport());
        ProtocolRef muxer = new(Substitute.For<IConnectionProtocol>());
        ProtocolRef identify = new(Session("/ipfs/id/1.0.0"));
        ProtocolRef pubsub = new(Session("/meshsub/1.1.0"));
        ProtocolRef dialRequest = new(new AutoNatV2ServerProtocol(Substitute.For<IAutoNatDialBack>()));
        ProtocolStackSettings stack = new()
        {
            TopProtocols = [transport],
            Protocols = new() { [transport] = [muxer], [muxer] = [identify, pubsub, dialRequest], [identify] = [], [pubsub] = [], [dialRequest] = [] },
        };

        AutoNatDialer dialer = new(stack);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dialer.DialerStack.TopProtocols, Is.EqualTo(new[] { transport }));
            Assert.That(dialer.DialerStack.Protocols![transport], Is.EqualTo(new[] { muxer }));
            // Not even Identify, which would advertise the main peer's protocols.
            Assert.That(dialer.DialerStack.Protocols[muxer], Is.Empty);
            Assert.That(dialer.CanDial("/ip4/127.0.0.1/tcp/4001"), Is.True);
            Assert.That(dialer.CanDial("/ip4/127.0.0.1/udp/4001/quic-v1"), Is.False);
        }
    }

    [Test]
    public void QuicAddressCanBeDialedOnlyWhereQuicIsSupported()
    {
        ProtocolRef quic = new(new QuicTransport());
        AutoNatDialer dialer = new(new ProtocolStackSettings { TopProtocols = [quic], Protocols = new() { [quic] = [] } });

        Assert.That(dialer.CanDial("/ip4/127.0.0.1/udp/4001/quic-v1"), Is.EqualTo(QuicListener.IsSupported));
    }

    [Test]
    public void AddressCanBeDialedOnlyInAnIpFamilyTheHostCanReach()
    {
        ProtocolRef tcp = new(new StalledTransport());
        AutoNatDialer dialer = new(new ProtocolStackSettings { TopProtocols = [tcp], Protocols = new() { [tcp] = [] } });
        IPAddress ipv6 = IPAddress.Parse("2001:4860:4860::8888");
        bool ipv4Route = Socket.OSSupportsIPv4 && HasRoute(IPAddress.Parse("8.8.8.8"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dialer.CanDial("/ip4/8.8.8.8/tcp/4001"), Is.EqualTo(ipv4Route));
            Assert.That(dialer.CanDial($"/ip6/{ipv6}/tcp/4001"), Is.EqualTo(Socket.OSSupportsIPv6 && HasRoute(ipv6)));
            // An IPv4-mapped address is dialed over IPv4, from a dual-mode socket.
            Assert.That(dialer.CanDial("/ip6/::ffff:8.8.8.8/tcp/4001"), Is.EqualTo(ipv4Route && Socket.OSSupportsIPv6));
        }
    }

    // Whether the OS has a usable route to the address, as a connecting UDP socket reports it.
    private static bool HasRoute(IPAddress ip)
    {
        try
        {
            using UdpClient udp = new(ip.AddressFamily);
            udp.Connect(ip, 9);
            return udp.Client.LocalEndPoint is not IPEndPoint { Address.IsIPv6LinkLocal: true };
        }
        catch (SocketException)
        {
            return false;
        }
    }

    [Test]
    public async Task DialThatHangsIsADialError_EachDialBackFromItsOwnPeer_WithoutAPeerLogger()
    {
        ManualTimeProvider clock = new();
        StalledTransport transport = new();
        ProtocolRef top = new(transport);
        ILoggerFactory loggers = Substitute.For<ILoggerFactory>();
        AutoNatDialer dialer = new(new ProtocolStackSettings { TopProtocols = [top], Protocols = new() { [top] = [] } }, loggers, clock);

        Task<DialStatus>[] dialBacks = [.. Enumerable.Range(0, 2).Select(_ => dialer.DialBackAsync(TestPeers.PeerId(2), "/ip4/8.8.8.8/tcp/4001", 1, CancellationToken.None))];
        for (int i = 0; i < 2; i++) Assert.That(await transport.Dialing.WaitAsync(TimeSpan.FromSeconds(10)), Is.True);
        clock.Advance(TimeSpan.FromSeconds(10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await Task.WhenAll(dialBacks).WaitAsync(TimeSpan.FromSeconds(10)), Is.All.EqualTo(DialStatus.EDialError));
            Assert.That(transport.Dials.Select(d => d.Addr.GetPeerId()), Is.All.EqualTo(TestPeers.PeerId(2)));
            Assert.That(transport.Dials.Select(d => d.Dialer).Distinct().Count(), Is.EqualTo(2));
            // A logger factory keeps every category it creates, and each dialer would add its own peer-<id>.
            loggers.DidNotReceive().CreateLogger(Arg.Is<string>(c => c.StartsWith("peer-")));
        }
    }

    private static ISessionProtocol Session(string id)
    {
        ISessionProtocol protocol = Substitute.For<ISessionProtocol>();
        protocol.Id.Returns(id);
        return protocol;
    }

    private sealed class StalledTransport : ITransportProtocol
    {
        public SemaphoreSlim Dialing { get; } = new(0);
        public ConcurrentQueue<(Multiaddress Addr, PeerId Dialer)> Dials { get; } = new();
        public string Id => "stalled";

        public static Multiaddress[] GetDefaultAddresses(PeerId peerId) => [];
        public static bool IsAddressMatch(Multiaddress addr) => addr.Has<TCP>();

        public Task ListenAsync(ITransportContext context, Multiaddress listenAddr, CancellationToken token) => Task.Delay(Timeout.Infinite, token);

        public Task DialAsync(ITransportContext context, Multiaddress remoteAddr, CancellationToken token)
        {
            Dials.Enqueue((remoteAddr, context.Peer.Identity.PeerId));
            Dialing.Release();
            return Task.Delay(Timeout.Infinite, token);
        }
    }

    private sealed class QuicTransport : ITransportProtocol
    {
        public string Id => "quic";

        public static Multiaddress[] GetDefaultAddresses(PeerId peerId) => [];
        public static bool IsAddressMatch(Multiaddress addr) => addr.Has<QUICv1>();

        public Task ListenAsync(ITransportContext context, Multiaddress listenAddr, CancellationToken token) => throw new NotSupportedException();
        public Task DialAsync(ITransportContext context, Multiaddress remoteAddr, CancellationToken token) => throw new NotSupportedException();
    }
}
