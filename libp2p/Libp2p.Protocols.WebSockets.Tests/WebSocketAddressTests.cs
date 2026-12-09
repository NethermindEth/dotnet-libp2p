// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Net;
using Multiformats.Address;
using Nethermind.Libp2p.Core.Exceptions;
using Nethermind.Libp2p.Protocols;

namespace Libp2p.Protocols.WebSockets.Tests;

/// <summary>
/// Covers the address translation either end of the transport: what a listen multiaddress binds to,
/// and what URI a dial multiaddress becomes. The dial host is what TLS validates a certificate
/// against, so every host form a peer can announce is pinned here.
/// </summary>
public class WebSocketAddressTests
{
    [TestCase("/ip4/1.2.3.4/tcp/443/wss", "wss", "1.2.3.4", 443)]
    [TestCase("/ip4/1.2.3.4/tcp/4001/ws", "ws", "1.2.3.4", 4001)]
    [TestCase("/dns/example.com/tcp/443/wss", "wss", "example.com", 443)]
    [TestCase("/dns4/example.com/tcp/443/wss", "wss", "example.com", 443)]
    [TestCase("/dns6/example.com/tcp/443/wss", "wss", "example.com", 443)]
    [TestCase("/dns4/1-2-3-4.kabc.libp2p.direct/tcp/443/wss", "wss", "1-2-3-4.kabc.libp2p.direct", 443)]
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
}
