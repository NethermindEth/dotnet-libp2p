// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Net;
using Multiformats.Address;
using Multiformats.Address.Protocols;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Exceptions;
using Nethermind.Libp2p.Protocols.AutoTls;
using Nethermind.Libp2p.Protocols;

namespace Libp2p.Protocols.WebSockets.Tests;

/// <summary>
/// Covers the address translation either end of the transport: what a listen multiaddress binds to,
/// and what URI a dial multiaddress becomes. The dial host is what TLS validates a certificate
/// against, so every host form a peer can announce is pinned here.
/// </summary>
public class WebSocketAddressTests
{
    private static readonly PeerId PeerId = new Identity().PeerId;

    [TestCase("/ip4/1.2.3.4/tcp/443/wss", "wss", "1.2.3.4", 443)]
    [TestCase("/ip4/1.2.3.4/tcp/4001/ws", "ws", "1.2.3.4", 4001)]
    [TestCase("/dns/example.com/tcp/443/wss", "wss", "example.com", 443)]
    [TestCase("/dns4/example.com/tcp/443/wss", "wss", "example.com", 443)]
    [TestCase("/dns6/example.com/tcp/443/wss", "wss", "example.com", 443)]
    [TestCase("/dns4/1-2-3-4.peer.libp2p.direct/tcp/443/wss", "wss", "1-2-3-4.peer.libp2p.direct", 443)]
    public void ADialAddressBecomesItsUri(string address, string scheme, string host, int port)
    {
        Uri uri = WebSocketProtocol.ToUri(Multiaddress.Decode(address));

        Assert.That(uri.Scheme, Is.EqualTo(scheme));
        Assert.That(uri.Host, Is.EqualTo(host));
        Assert.That(uri.Port, Is.EqualTo(port));
    }

    [Test]
    public void AnIPv6DialHostIsBracketedForTheUri()
    {
        Uri uri = WebSocketProtocol.ToUri(Multiaddress.Decode("/ip6/2001:db8::1/tcp/443/wss"));

        // An IPv6 literal must be bracketed in a URI authority (RFC 3986 section 3.2.2), otherwise
        // its colons read as the port separator.
        Assert.That(uri.Scheme, Is.EqualTo("wss"));
        Assert.That(uri.Host, Is.EqualTo("[2001:db8::1]"));
        Assert.That(uri.Port, Is.EqualTo(443));
        // 443 is the default port for wss, so UriBuilder elides it from the composed URI.
        Assert.That(uri.AbsoluteUri, Is.EqualTo("wss://[2001:db8::1]/"));
    }

    [Test]
    public void ADialAddressWithoutAHostIsRefused()
    {
        Assert.That(
            () => WebSocketProtocol.ToUri(Multiaddress.Decode("/tcp/443/wss")),
            Throws.TypeOf<Libp2pSetupException>());
    }

    [TestCase("/ip4/127.0.0.1/tcp/0/ws", "127.0.0.1", 0)]
    [TestCase("/ip4/0.0.0.0/tcp/4001/ws", "0.0.0.0", 4001)]
    [TestCase("/ip6/::/tcp/4001/wss", "::", 4001)]
    [TestCase("/ip6/2001:db8::1/tcp/443/wss", "2001:db8::1", 443)]
    public void AListenAddressBecomesItsEndpoint(string address, string ip, int port)
    {
        IPEndPoint endpoint = WebSocketProtocol.ToListenEndpoint(Multiaddress.Decode(address));

        Assert.That(endpoint.Address, Is.EqualTo(IPAddress.Parse(ip)));
        Assert.That(endpoint.Port, Is.EqualTo(port));
    }

    [Test]
    public void AListenAddressMustCarryAnIpLiteral()
    {
        // Kestrel binds a socket, so a name it would have to resolve first is refused rather than
        // guessed at.
        Assert.That(
            () => WebSocketProtocol.ToListenEndpoint(Multiaddress.Decode("/dns4/example.com/tcp/443/wss")),
            Throws.TypeOf<Libp2pSetupException>());
    }

    /// <summary>
    /// The broker dials this peer to verify it before it publishes the challenge, so on a first
    /// issuance the WSS listener being certified is the one address it cannot use: no certificate
    /// exists yet for the handshake. Only an endpoint already serving counts.
    /// </summary>
    [Test]
    public void TheCertifiedListenerIsNotItsOwnProbeAddress()
    {
        Multiaddress[] probes = WebSocketProtocol.ProbeAddresses(
        [
            Multiaddress.Decode("/ip4/1.1.1.1/tcp/443/wss"),
            Multiaddress.Decode("/ip4/1.1.1.1/tcp/4001"),
        ]);

        Assert.That(probes, Is.EqualTo(new[] { Multiaddress.Decode("/ip4/1.1.1.1/tcp/4001") }));
    }

    [Test]
    public void AQuicAddressIsAProbeAddress()
    {
        Multiaddress[] probes = WebSocketProtocol.ProbeAddresses(
            [Multiaddress.Decode("/ip4/1.1.1.1/udp/4001/quic-v1")]);

        Assert.That(probes, Has.Length.EqualTo(1));
    }

    /// <summary>
    /// Each of these leaves nothing for the broker to dial, which is reported rather than spent on
    /// an issuance that cannot pass its probe.
    /// </summary>
    [TestCase("/ip4/1.1.1.1/tcp/443/wss", TestName = "only the address being certified")]
    [TestCase("/ip4/1.1.1.1/tcp/443/ws", TestName = "only a plain WebSocket")]
    [TestCase("/ip4/127.0.0.1/tcp/4001", TestName = "only loopback")]
    [TestCase("/ip4/192.168.1.2/tcp/4001", TestName = "only private space")]
    [TestCase("/ip4/203.0.113.7/tcp/4001", TestName = "only documentation space")]
    public void AnAddressTheBrokerCannotDialIsNoProbeAddress(string address)
    {
        Assert.That(WebSocketProtocol.ProbeAddresses([Multiaddress.Decode(address)]), Is.Empty);
    }

    [Test]
    public void NoAnnouncedAddressesMeansNoProbeAddress()
    {
        Assert.That(WebSocketProtocol.ProbeAddresses([]), Is.Empty);
    }

    /// <summary>
    /// Behind a port mapping the bound address is private and the served one is not. Naming the
    /// bound address announces somewhere nobody can reach, and on a private literal the forge
    /// declines to name it at all.
    /// </summary>
    [Test]
    public void AConfiguredPublicEndpointIsPreferredToTheBoundOne()
    {
        Multiaddress bound = Multiaddress.Decode("/ip4/192.168.1.5/tcp/8443/wss");
        Multiaddress served = Multiaddress.Decode("/ip4/1.1.1.1/tcp/443/wss");

        Multiaddress? chosen = WebSocketProtocol.AnnouncedWssEndpoint([
            Multiaddress.Decode("/ip4/1.1.1.1/tcp/4001"),
            served,
        ]);

        Assert.That(chosen, Is.EqualTo(served));
        Assert.That(AutoTlsDomain.TryGetForgeAddress(bound, PeerId), Is.Null,
            "the bound private address cannot be named at all");

        Multiaddress? named = AutoTlsDomain.TryGetForgeAddress(chosen!, PeerId);
        Assert.That(named!.Get<TCP>().ToString(), Is.EqualTo("443"), "the external port was lost");
        Assert.That(named.ToString(), Does.StartWith("/dns4/1-1-1-1."));
    }

    [TestCase("/ip4/1.1.1.1/tcp/443/ws", TestName = "a plain WebSocket is not a secure endpoint")]
    [TestCase("/ip4/1.1.1.1/tcp/4001", TestName = "a TCP address is not a WebSocket endpoint")]
    public void OnlyASecureWebSocketEntryIsTakenAsTheEndpoint(string address)
    {
        Assert.That(WebSocketProtocol.AnnouncedWssEndpoint([Multiaddress.Decode(address)]), Is.Null);
    }

    [Test]
    public void NoConfiguredAddressesLeavesTheBoundEndpointInPlace()
    {
        Assert.That(WebSocketProtocol.AnnouncedWssEndpoint(null), Is.Null);
        Assert.That(WebSocketProtocol.AnnouncedWssEndpoint([]), Is.Null);
    }

    /// <summary>
    /// A configured address is taken on trust: the node's operator said it is reachable, and it may
    /// be a hostname whose address this code cannot see. Only the secure-WebSocket rule applies.
    /// </summary>
    [Test]
    public void AConfiguredHostnameIsStillAProbeCandidate()
    {
        Multiaddress[] candidates = WebSocketProtocol.ProbeCandidates(
        [
            Multiaddress.Decode("/dns4/example.com/tcp/4001"),
            Multiaddress.Decode("/ip4/1.1.1.1/tcp/443/wss"),
        ]);

        Assert.That(candidates.Select(a => a.ToString()),
            Is.EqualTo(new[] { "/dns4/example.com/tcp/4001" }));

        // The same hostname is not offered when it was discovered rather than configured, because
        // nothing has vouched for it.
        Assert.That(
            WebSocketProtocol.ProbeAddresses([Multiaddress.Decode("/dns4/example.com/tcp/4001")]),
            Is.Empty);
    }

    /// <summary>What the node was configured with wins, when any of it is reachable by the broker.</summary>
    [Test]
    public void ConfiguredProbesWinOverTheNodesOwn()
    {
        Multiaddress[] probes = WebSocketProtocol.SelectProbes(
            configured: [Multiaddress.Decode("/ip4/1.1.1.1/tcp/443/wss"), Multiaddress.Decode("/dns4/example.com/tcp/4001")],
            announced: [Multiaddress.Decode("/ip4/8.8.8.8/tcp/4001")]);

        Assert.That(probes.Select(a => a.ToString()), Is.EqualTo(new[] { "/dns4/example.com/tcp/4001" }));
    }

    /// <summary>
    /// A mapped node naturally configures only its /wss mapping. That names nothing the broker can
    /// dial, but the node's own TCP listener does, so giving up would refuse a certificate the node
    /// could have had.
    /// </summary>
    [Test]
    public void AConfigurationWithNothingReachableFallsBackToTheNodesOwn()
    {
        Multiaddress[] probes = WebSocketProtocol.SelectProbes(
            configured: [Multiaddress.Decode("/ip4/1.1.1.1/tcp/443/wss")],
            announced: [Multiaddress.Decode("/ip4/8.8.8.8/tcp/4001")]);

        Assert.That(probes.Select(a => a.ToString()), Is.EqualTo(new[] { "/ip4/8.8.8.8/tcp/4001" }));
    }

    [Test]
    public void NoConfigurationUsesTheNodesOwn()
    {
        Multiaddress[] probes = WebSocketProtocol.SelectProbes(
            configured: null,
            announced: [Multiaddress.Decode("/ip4/8.8.8.8/tcp/4001")]);

        Assert.That(probes, Has.Length.EqualTo(1));
    }

    /// <summary>
    /// The fallback keeps the stricter rule: a hostname is trusted when configured, not when it was
    /// merely found among the node's own addresses.
    /// </summary>
    [TestCase("/ip4/127.0.0.1/tcp/4001", TestName = "loopback")]
    [TestCase("/dns4/example.com/tcp/4001", TestName = "a hostname nobody vouched for")]
    public void NothingReachableEitherWayYieldsNoProbe(string announced)
    {
        Assert.That(
            WebSocketProtocol.SelectProbes(
                configured: [Multiaddress.Decode("/ip4/1.1.1.1/tcp/443/wss")],
                announced: [Multiaddress.Decode(announced)]),
            Is.Empty);
    }
}
