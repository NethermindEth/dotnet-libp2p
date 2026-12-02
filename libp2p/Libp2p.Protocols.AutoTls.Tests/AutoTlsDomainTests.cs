// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Net;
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
}
