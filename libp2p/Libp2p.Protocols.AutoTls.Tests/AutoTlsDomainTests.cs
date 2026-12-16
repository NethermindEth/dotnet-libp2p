// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Net;
using Multiformats.Address;
using Multiformats.Address.Protocols;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.TestsBase;
using Nethermind.Libp2p.Protocols.AutoTls;

namespace Nethermind.Libp2p.Protocols.AutoTls.Tests;

/// <summary>
/// The forge resolves one DNS label per address, so the encoding has to match what it serves:
/// https://github.com/ipshipyard/p2p-forge/blob/main/README.md#handled-dns-records
/// A name this code gets wrong does not fail locally; it fails as a certificate that will not
/// validate against the address a peer actually dialled.
/// </summary>
[TestFixture]
public class AutoTlsDomainTests
{
    [TestCase("1.2.3.4", ExpectedResult = "1-2-3-4")]
    [TestCase("203.0.113.1", ExpectedResult = "203-0-113-1")]
    [TestCase("255.255.255.255", ExpectedResult = "255-255-255-255")]
    public string IPv4DotsBecomeHyphens(string address) =>
        AutoTlsDomain.EncodeAddress(IPAddress.Parse(address));

    /// <summary>The examples the forge documents, plus the ends it says must become a zero.</summary>
    [TestCase("a:b:c:d:1:2:3:4", ExpectedResult = "a-b-c-d-1-2-3-4")]
    [TestCase("a::c:d", ExpectedResult = "a--c-d")]
    [TestCase("::b:c:d", ExpectedResult = "0--b-c-d")]
    [TestCase("1::", ExpectedResult = "1--0")]
    [TestCase("::1", ExpectedResult = "0--1")]
    [TestCase("2001:db8::1", ExpectedResult = "2001-db8--1")]
    public string IPv6ColonsBecomeHyphensAndEndsBecomeZero(string address) =>
        AutoTlsDomain.EncodeAddress(IPAddress.Parse(address));

    /// <summary>
    /// A scope id identifies a local interface and is not part of the address the forge serves, so
    /// it must not reach the label. Left in, it would arrive as "%eth0".
    /// </summary>
    [Test]
    public void AScopeIdIsNotPartOfTheLabel()
    {
        IPAddress scoped = IPAddress.Parse("fe80::1%3");

        string label = AutoTlsDomain.EncodeAddress(scoped);

        Assert.Multiple(() =>
        {
            Assert.That(label, Does.Not.Contain("%"));
            Assert.That(label, Is.EqualTo("fe80--1"));
        });
    }

    /// <summary>
    /// The forge does not serve the dual notation, but such an address is reachable at the IPv4 it
    /// carries, so it is encoded as that rather than refused.
    /// </summary>
    [Test]
    public void AnIPv4MappedAddressIsEncodedAsItsIPv4()
    {
        string label = AutoTlsDomain.EncodeAddress(IPAddress.Parse("::ffff:1.2.3.4"));

        Assert.Multiple(() =>
        {
            Assert.That(label, Is.EqualTo("1-2-3-4"));
            Assert.That(label, Does.Not.Contain("."), "A dot would split the label.");
        });
    }

    /// <summary>Whatever the family, the label has to be usable as one.</summary>
    [TestCase("1.2.3.4")]
    [TestCase("2001:db8::1")]
    [TestCase("::1")]
    [TestCase("1::")]
    [TestCase("a:b:c:d:1:2:3:4")]
    public void TheLabelIsValidForDns(string address)
    {
        string label = AutoTlsDomain.EncodeAddress(IPAddress.Parse(address));

        Assert.Multiple(() =>
        {
            Assert.That(label, Does.Not.StartWith("-"), "RFC 1123 forbids a leading hyphen.");
            Assert.That(label, Does.Not.EndWith("-"), "RFC 1123 forbids a trailing hyphen.");
            Assert.That(label, Does.Not.Contain(":"));
            Assert.That(label, Does.Not.Contain("."));
            Assert.That(label, Has.Length.LessThanOrEqualTo(63), "A DNS label is at most 63 octets.");
            Assert.That(label, Does.Match("^[0-9a-f-]+$"), "Only hex digits and hyphens belong in the label.");
        });
    }

    [Test]
    public void TheHostSitsUnderThePeersOwnDomain()
    {
        Identity identity = TestPeers.Identity(1);

        string host = AutoTlsDomain.GetIpHost(identity.PeerId, IPAddress.Parse("2001:db8::1"));

        Assert.That(host, Is.EqualTo($"2001-db8--1.{AutoTlsDomain.GetPeerDomain(identity.PeerId)}"));
    }

    [Test]
    public void AMissingAddressIsRefusedRatherThanEncoded()
    {
        Assert.Multiple(() =>
        {
            Assert.That(() => AutoTlsDomain.EncodeAddress(null!),
                Throws.InstanceOf<ArgumentNullException>());
            Assert.That(() => AutoTlsDomain.GetIpHost(TestPeers.Identity(1).PeerId, null!),
                Throws.InstanceOf<ArgumentNullException>());
            Assert.That(() => AutoTlsDomain.GetIpHost(null!, IPAddress.Loopback),
                Throws.InstanceOf<ArgumentNullException>());
        });
    }

    /// <summary>
    /// What a WSS listener announces. The forge name has to replace the host in place: an address
    /// whose name lands after the transport is not routable, which is the trap the mDNS work hit
    /// with ReplaceOrAdd.
    /// </summary>
    [Test]
    public void APublicListenAddressIsAnnouncedUnderTheForgeName()
    {
        PeerId peerId = TestPeers.PeerId(1);
        Multiaddress? announced = AutoTlsDomain.TryGetForgeAddress(
            Multiaddress.Decode($"/ip4/1.1.1.1/tcp/443/wss/p2p/{peerId}"), peerId);

        Assert.That(announced, Is.Not.Null);
        Assert.That(
            announced!.ToString(),
            Is.EqualTo($"/dns4/1-1-1-1.{AutoTlsDomain.GetPeerDomain(peerId)}/tcp/443/wss/p2p/{peerId}"));
    }

    [Test]
    public void APublicIPv6ListenAddressIsAnnouncedAsDns6()
    {
        PeerId peerId = TestPeers.PeerId(2);
        Multiaddress? announced = AutoTlsDomain.TryGetForgeAddress(
            Multiaddress.Decode("/ip6/2606:4700::1111/tcp/443/wss"), peerId);

        Assert.That(announced, Is.Not.Null);
        Assert.That(announced!.Has<DNS6>(), Is.True);
        Assert.That(
            announced.ToString(),
            Is.EqualTo($"/dns6/2606-4700--1111.{AutoTlsDomain.GetPeerDomain(peerId)}/tcp/443/wss"));
    }

    /// <summary>The endpoint has to survive the rename, or the peer announces somewhere it is not.</summary>
    [Test]
    public void TheRenamedAddressKeepsItsPortAndTransport()
    {
        PeerId peerId = TestPeers.PeerId(3);
        Multiaddress original = Multiaddress.Decode("/ip4/93.184.216.34/tcp/9001/wss");
        Multiaddress? announced = AutoTlsDomain.TryGetForgeAddress(original, peerId);

        Assert.That(announced!.Get<TCP>().ToString(), Is.EqualTo("9001"));
        Assert.That(announced.Has<WebSocketSecure>(), Is.True);
        // The caller's own address is left alone, so its listener list is not rewritten underneath it.
        Assert.That(original.ToString(), Is.EqualTo("/ip4/93.184.216.34/tcp/9001/wss"));
    }

    /// <summary>
    /// The forge publishes A and AAAA records for addresses it can reach. It has nothing to publish
    /// for an address that is not globally reachable, and issuance would fail its probe, so these
    /// keep the literal they were given.
    /// </summary>
    [TestCase("/ip4/127.0.0.1/tcp/443/wss", TestName = "loopback")]
    [TestCase("/ip4/10.0.0.5/tcp/443/wss", TestName = "RFC 1918")]
    [TestCase("/ip4/192.168.1.2/tcp/443/wss", TestName = "RFC 1918 again")]
    [TestCase("/ip4/169.254.1.1/tcp/443/wss", TestName = "link-local")]
    [TestCase("/ip4/0.0.0.0/tcp/443/wss", TestName = "unspecified")]
    [TestCase("/ip6/::1/tcp/443/wss", TestName = "IPv6 loopback")]
    [TestCase("/ip6/fd00::1/tcp/443/wss", TestName = "unique-local")]
    [TestCase("/dns4/example.com/tcp/443/wss", TestName = "already a name")]
    [TestCase("/ip4/192.0.2.1/tcp/443/wss", TestName = "TEST-NET-1")]
    [TestCase("/ip4/198.51.100.9/tcp/443/wss", TestName = "TEST-NET-2")]
    [TestCase("/ip4/203.0.113.7/tcp/443/wss", TestName = "TEST-NET-3")]
    [TestCase("/ip6/2001:db8::1/tcp/443/wss", TestName = "IPv6 documentation space")]
    [TestCase("/ip4/1.1.1.1/tcp/443/wss/p2p-circuit", TestName = "relayed")]
    public void AnAddressTheForgeCannotNameIsLeftAlone(string address)
    {
        Assert.That(
            AutoTlsDomain.TryGetForgeAddress(Multiaddress.Decode(address), TestPeers.PeerId(4)),
            Is.Null);
    }

    [Test]
    public void ARenameIsRefusedRatherThanGuessed()
    {
        Multiaddress address = Multiaddress.Decode("/ip4/203.0.113.7/tcp/443/wss");

        Assert.Multiple(() =>
        {
            Assert.That(() => AutoTlsDomain.TryGetForgeAddress(null!, TestPeers.PeerId(5)),
                Throws.TypeOf<ArgumentNullException>());
            Assert.That(() => AutoTlsDomain.TryGetForgeAddress(address, null!),
                Throws.TypeOf<ArgumentNullException>());
            Assert.That(() => AutoTlsDomain.TryGetForgeAddress(address, TestPeers.PeerId(5), " "),
                Throws.TypeOf<ArgumentException>());
        });
    }

    /// <summary>
    /// An IPv4-mapped address sits in an IP6 component, so the DNS4 name that replaces it has to
    /// replace that component. Looking for an IP4 component finds nothing and leaves the literal in
    /// place, announcing an address no certificate covers.
    /// </summary>
    [Test]
    public void AMappedAddressIsAnnouncedAsDns4OverTheIPv6Component()
    {
        PeerId peerId = TestPeers.PeerId(6);
        Multiaddress? announced = AutoTlsDomain.TryGetForgeAddress(
            Multiaddress.Decode("/ip6/::ffff:1.1.1.1/tcp/443/wss"), peerId);

        Assert.That(announced, Is.Not.Null);
        Assert.That(announced!.Has<IP6>(), Is.False, "the IPv6 component survived the rename");
        Assert.That(announced.Has<DNS4>(), Is.True);
        Assert.That(
            announced.ToString(),
            Is.EqualTo($"/dns4/1-1-1-1.{AutoTlsDomain.GetPeerDomain(peerId)}/tcp/443/wss"));
    }
}
