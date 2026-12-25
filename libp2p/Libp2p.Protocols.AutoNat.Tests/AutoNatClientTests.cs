// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Net;
using Google.Protobuf;
using Multiformats.Address;
using Multiformats.Address.Protocols;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Exceptions;
using Nethermind.Libp2p.Core.TestsBase;
using Nethermind.Libp2p.Protocols.AutoNat.Dto;
using NSubstitute;
using NUnit.Framework;
using ResponseStatus = Nethermind.Libp2p.Protocols.AutoNat.Dto.DialResponse.Types.ResponseStatus;

namespace Nethermind.Libp2p.Protocols.AutoNat.Tests;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public class AutoNatClientTests
{
    private const string PublicAddress = "/ip4/8.8.8.8/tcp/4001";
    private const string OtherPublicAddress = "/ip4/1.1.1.1/tcp/4001";
    private static readonly PeerId Self = TestPeers.PeerId(1);

    [TestCase(DialStatus.Ok)]
    [TestCase(DialStatus.EDialBackError)]
    public async Task AddressIsPublicOnceTwoServersDialItBack(DialStatus reported)
    {
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress]);
        List<AddressReachability> changes = [];
        client.ReachabilityChanged += changes.Add;

        AutoNatProbeResult? first = await client.ProbeAsync(Server(2, peer, reported));
        Reachability afterFirst = client.Addresses.Single().Reachability;
        await client.ProbeAsync(Server(3, peer, reported));
        await DeliveredAsync(client);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.EqualTo(new AutoNatProbeResult(Listen(PublicAddress), TestPeers.PeerId(2), Reachability.Public)));
            Assert.That(afterFirst, Is.EqualTo(Reachability.Unknown));
            Assert.That(changes.Select(c => (c.Address, c.Reachability, c.Results.Count)), Is.EqualTo(new[] { (Listen(PublicAddress), Reachability.Public, 2) }));
        }
    }

    [Test]
    public async Task AddressIsPrivateOnceTwoServersFailToDialIt()
    {
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress]);

        await client.ProbeAsync(Server(2, peer, DialStatus.EDialError));
        AutoNatProbeResult? second = await client.ProbeAsync(Server(3, peer, DialStatus.EDialError));

        Assert.That(second?.Reachability, Is.EqualTo(Reachability.Private));
        Assert.That(client.Addresses.Single().Reachability, Is.EqualTo(Reachability.Private));
    }

    [Test]
    public async Task DecisionUsesTheLatestResultOfEachOfTheLastFiveServers()
    {
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress]);
        Reachability Decision() => client.Addresses.Single().Reachability;

        for (int i = 0; i < 3; i++) await client.ProbeAsync(Server(2, peer, DialStatus.Ok));
        Reachability oneServer = Decision();
        await client.ProbeAsync(Server(3, peer, DialStatus.Ok));
        Reachability twoServers = Decision();
        await client.ProbeAsync(Server(4, peer, DialStatus.EDialError));
        Reachability dissent = Decision();
        await client.ProbeAsync(Server(2, peer, DialStatus.EDialError));
        Reachability changedAnswer = Decision();
        for (int i = 5; i < 9; i++) await client.ProbeAsync(Server(i, peer, DialStatus.EDialError));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(oneServer, Is.EqualTo(Reachability.Unknown));
            Assert.That(twoServers, Is.EqualTo(Reachability.Public));
            Assert.That(dissent, Is.EqualTo(Reachability.Unknown));
            Assert.That(changedAnswer, Is.EqualTo(Reachability.Unknown));
            Assert.That(client.Addresses.Single().Results.Select(r => r.Server), Is.EqualTo(new[] { 2, 5, 6, 7, 8 }.Select(TestPeers.PeerId)));
            Assert.That(Decision(), Is.EqualTo(Reachability.Private));
        }
    }

    [TestCase(ResponseStatus.ERequestRejected, DialStatus.Unused)]
    [TestCase(ResponseStatus.EDialRefused, DialStatus.Unused)]
    [TestCase(ResponseStatus.EInternalError, DialStatus.Unused)]
    [TestCase((ResponseStatus)150, DialStatus.EDialError)]
    [TestCase(ResponseStatus.Ok, DialStatus.Unused)]
    [TestCase(ResponseStatus.Ok, (DialStatus)150)]
    public async Task AnswerWithoutAVerdictIsIgnored(ResponseStatus status, DialStatus dialStatus)
    {
        (_, AutoNatClient client) = Client([PublicAddress]);

        AutoNatProbeResult? result = await client.ProbeAsync(Reply(new Message { DialResponse = new DialResponse { Status = status, DialStatus = dialStatus } }));

        Assert.That(result, Is.Null);
        Assert.That(client.Addresses.Single().Results, Is.Empty);
    }

    [Test]
    public async Task ReportedDialBackWithoutThisProbesNonceIsIgnored()
    {
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress]);
        FakeServer silent = Server(2, peer, DialStatus.Ok);
        silent.DialBack = (_, _) => Task.CompletedTask;
        FakeServer wrongNonce = Server(3, peer, DialStatus.Ok);
        wrongNonce.DialBack = (nonce, addr) => DeliverAsync(peer, nonce + 1, addr);
        FakeServer otherTransport = Server(4, peer, DialStatus.Ok);
        otherTransport.DialBack = (nonce, _) => DeliverAsync(peer, nonce, "/ip4/8.8.8.8/udp/4001/quic-v1");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await client.ProbeAsync(silent), Is.Null);
            Assert.That(await client.ProbeAsync(wrongNonce), Is.Null);
            Assert.That(await client.ProbeAsync(otherTransport), Is.Null);
            Assert.That(client.Addresses.Single().Results, Is.Empty);
        }
    }

    [Test]
    public async Task PaysDialDataWhenTheServerSeesAnotherIp()
    {
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress]);

        AutoNatProbeResult? result = await client.ProbeAsync(Server(2, peer, DialStatus.Ok, observed: OtherPublicAddress));

        Assert.That(result?.Reachability, Is.EqualTo(Reachability.Public));
    }

    [TestCase(30_000ul)]
    [TestCase(100_000ul)]
    public async Task PaysExactlyTheDialDataAskedFor(ulong bytes)
    {
        (_, AutoNatClient client) = Client([PublicAddress]);
        ulong paid = 0;

        await client.ProbeAsync(new FakeServer(TestPeers.PeerId(2), async channel =>
        {
            await channel.ReadPrefixedProtobufAsync(Message.Parser);
            await channel.WriteSizeAndProtobufAsync(new Message { DialDataRequest = new DialDataRequest { AddrIdx = 0, NumBytes = bytes } });
            while (paid < bytes) paid += (ulong)(await channel.ReadPrefixedProtobufAsync(Message.Parser)).DialDataResponse.Data.Length;
            await channel.WriteSizeAndProtobufAsync(new Message { DialResponse = new DialResponse { Status = ResponseStatus.EDialRefused } });
        }));

        Assert.That(paid, Is.EqualTo(bytes));
    }

    [TestCase(0u, 100_001ul)]
    [TestCase(1u, 30_000ul)]
    public void RefusesDialDataItShouldNotPay(uint index, ulong bytes)
    {
        (_, AutoNatClient client) = Client([PublicAddress]);

        Assert.That(async () => await client.ProbeAsync(Reply(new Message { DialDataRequest = new DialDataRequest { AddrIdx = index, NumBytes = bytes } })),
            Throws.InstanceOf<InvalidDataException>());
        Assert.That(client.Addresses.Single().Results, Is.Empty);
    }

    [Test]
    public void RejectsAResponseOfAnotherType()
    {
        (_, AutoNatClient client) = Client([PublicAddress]);

        Assert.That(async () => await client.ProbeAsync(Reply(new Message { DialRequest = new DialRequest() })), Throws.InstanceOf<InvalidDataException>());
    }

    [Test]
    public void RejectsAMalformedResponse()
    {
        (_, AutoNatClient client) = Client([PublicAddress]);
        FakeServer server = new(TestPeers.PeerId(2), async channel =>
        {
            await channel.ReadPrefixedProtobufAsync(Message.Parser);
            // A one-byte message: the tag of a length-delimited field, without its length.
            await channel.WriteAsync((byte[])[1, 0x0A]);
        });

        Assert.That(async () => await client.ProbeAsync(server), Throws.InstanceOf<InvalidDataException>());
    }

    [Test]
    public void RejectsAVerdictForAnAddressItDidNotSend()
    {
        (_, AutoNatClient client) = Client([PublicAddress]);
        Message response = new() { DialResponse = new DialResponse { Status = ResponseStatus.Ok, AddrIdx = 1, DialStatus = DialStatus.EDialError } };

        Assert.That(async () => await client.ProbeAsync(Reply(response)), Throws.InstanceOf<InvalidDataException>());
        Assert.That(client.Addresses.Single().Results, Is.Empty);
    }

    [Test]
    public async Task VerdictForTheAddressTheDialDataWasForCounts()
    {
        (_, AutoNatClient client) = Client([PublicAddress, OtherPublicAddress]);

        AutoNatProbeResult? result = await client.ProbeAsync(DialDataThenVerdict(dataFor: 0, verdictFor: 0));

        Assert.That(result, Is.EqualTo(new AutoNatProbeResult(Listen(PublicAddress), TestPeers.PeerId(2), Reachability.Private)));
    }

    [Test]
    public void RejectsAVerdictForAnotherAddressThanTheDialDataWasFor()
    {
        (_, AutoNatClient client) = Client([PublicAddress, OtherPublicAddress]);

        Assert.That(async () => await client.ProbeAsync(DialDataThenVerdict(dataFor: 0, verdictFor: 1)), Throws.InstanceOf<InvalidDataException>());
        Assert.That(client.Addresses.SelectMany(a => a.Results), Is.Empty);
    }

    [TestCase("/ip4/8.8.8.8/tcp/4001/ws", "/ip4/8.8.8.8/tcp/4001", false)]
    [TestCase("/ip4/8.8.8.8/udp/4001/quic-v1", "/ip4/8.8.8.8/udp/4001", false)]
    [TestCase("/ip4/8.8.8.8/tcp/4001/ws", "/ip4/10.0.0.2/tcp/5001/ws", true)]
    [TestCase("/ip4/8.8.8.8/udp/4001/webrtc-direct/certhash/uEiAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "/ip4/10.0.0.2/udp/5001", true)]
    public async Task DialBackCountsOnlyOverTheReportedAddressesTransport(string listen, string local, bool counts)
    {
        (ILocalPeer peer, AutoNatClient client) = Client([listen]);
        FakeServer server = Server(2, peer, DialStatus.Ok);
        server.DialBack = (nonce, _) => DeliverAsync(peer, nonce, local);

        AutoNatProbeResult? result = await client.ProbeAsync(server);

        Assert.That(result?.Reachability, Is.EqualTo(counts ? Reachability.Public : (Reachability?)null));
    }

    [TestCase("/ip4/8.8.8.8/tcp/4001", "/ip4/1.1.1.1/tcp/5001/ws", false)]
    [TestCase("/ip4/8.8.8.8/tcp/4001", "/ip4/1.1.1.1/udp/5001/quic-v1", false)]
    [TestCase("/ip4/8.8.8.8/tcp/4001/ws", "/ip4/1.1.1.1/tcp/5001/ws", true)]
    [TestCase("/ip4/8.8.8.8/tcp/4001/wss", "/ip4/1.1.1.1/tcp/5001/wss", true)]
    public async Task DialBackOnAConnectionWithoutALocalAddress_CountsByItsRemoteAddressesTransport(string listen, string remote, bool counts)
    {
        (ILocalPeer peer, AutoNatClient client) = Client([listen]);
        FakeServer server = Server(2, peer, DialStatus.Ok);
        server.DialBack = (nonce, addr) => DeliverAsync(peer, nonce, addr, new State { RemoteAddress = $"{remote}/p2p/{TestPeers.PeerId(9)}" });

        AutoNatProbeResult? result = await client.ProbeAsync(server);

        Assert.That(result?.Reachability, Is.EqualTo(counts ? Reachability.Public : (Reachability?)null));
    }

    [TestCase("/ip4/8.8.8.8/tcp/4001", "/ip6/2001:4860:4860::1/tcp/4001", "/ip6/2001:4860:4860::2/tcp/5001", false)]
    [TestCase("/ip6/2001:4860:4860::1/tcp/4001", "/ip4/10.0.0.2/tcp/4001", "/ip4/1.1.1.1/tcp/5001", false)]
    [TestCase("/ip4/8.8.8.8/tcp/4001", null, "/ip6/2001:4860:4860::2/tcp/5001", false)]
    // A dual-mode socket reports IPv4 mapped, and WebRTC's local address can be the wildcard it listens on.
    [TestCase("/ip4/8.8.8.8/tcp/4001", "/ip6/::ffff:10.0.0.2/tcp/4001", "/ip6/::ffff:1.1.1.1/tcp/5001", true)]
    [TestCase("/ip4/8.8.8.8/udp/4001/webrtc-direct", "/ip6/::/udp/4001", "/ip4/1.1.1.1/udp/5001", true)]
    [TestCase("/ip6/2001:4860:4860::1/tcp/4001", null, "/ip6/2001:4860:4860::2/tcp/5001", true)]
    [TestCase("/ip4/8.8.8.8/tcp/4001", null, "/dns/example.com/tcp/5001", true)]
    public async Task DialBackCountsOnlyOverTheReportedAddressesIpFamily(string listen, string? local, string remote, bool counts)
    {
        (ILocalPeer peer, AutoNatClient client) = Client([listen]);
        FakeServer server = Server(2, peer, DialStatus.Ok);
        server.DialBack = (nonce, addr) => DeliverAsync(peer, nonce, addr, new State { LocalAddress = local is null ? null : Multiaddress.Decode(local), RemoteAddress = $"{remote}/p2p/{TestPeers.PeerId(9)}" });

        AutoNatProbeResult? result = await client.ProbeAsync(server);

        Assert.That(result?.Reachability, Is.EqualTo(counts ? Reachability.Public : (Reachability?)null));
    }

    [Test]
    public async Task CancellationEndsTheProbeAndForgetsItsNonce()
    {
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress]);
        TaskCompletionSource<ulong> requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource cancellation = new();

        Task<AutoNatProbeResult?> probe = client.ProbeAsync(new FakeServer(TestPeers.PeerId(2),
            async channel => requested.SetResult((await channel.ReadPrefixedProtobufAsync(Message.Parser)).DialRequest.Nonce)), cancellation.Token);
        ulong nonce = await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancellation.CancelAsync();

        Assert.That(async () => await probe, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(await DeliverAsync(peer, nonce, PublicAddress), Is.False);
    }

    [Test]
    public async Task SilentServerTimesOut()
    {
        ManualTimeProvider clock = new();
        (_, AutoNatClient client) = Client([PublicAddress], clock);
        TaskCompletionSource requested = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<AutoNatProbeResult?> probe = client.ProbeAsync(new FakeServer(TestPeers.PeerId(2), async channel =>
        {
            await channel.ReadPrefixedProtobufAsync(Message.Parser);
            requested.SetResult();
        }));
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(15));

        Assert.That(async () => await probe.WaitAsync(TimeSpan.FromSeconds(10)), Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public async Task ProbesOnlyDirectPublicListenAddresses_InTurn_WithoutPeerId()
    {
        (_, AutoNatClient client) = Client([
            "/ip4/192.168.1.5/tcp/4001", "/dns4/example.com/tcp/4001",
            $"{OtherPublicAddress}/p2p/{TestPeers.PeerId(9)}/p2p-circuit", PublicAddress, OtherPublicAddress]);
        List<string[]> requests = [];
        FakeServer recording = new(TestPeers.PeerId(3), async channel =>
        {
            Message request = await channel.ReadPrefixedProtobufAsync(Message.Parser);
            requests.Add([.. request.DialRequest.Addrs.Select(a => Multiaddress.Decode(a.ToByteArray()).ToString())]);
            await channel.WriteSizeAndProtobufAsync(new Message { DialResponse = new DialResponse { Status = ResponseStatus.Ok, AddrIdx = 0, DialStatus = DialStatus.EDialError } });
        });

        for (int i = 0; i < 3; i++) await client.ProbeAsync(recording);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(client.Addresses.Select(a => a.Address), Is.EquivalentTo(new[] { Listen(PublicAddress), Listen(OtherPublicAddress) }));
            Assert.That(requests, Is.EqualTo(new[] { new[] { PublicAddress, OtherPublicAddress }, [OtherPublicAddress, PublicAddress], [PublicAddress, OtherPublicAddress] }));
        }
    }

    [Test]
    public void WildcardListenAddressesAreProbedOnEachInterfaceAddress()
    {
        (_, AutoNatClient client) = Client(["/ip4/0.0.0.0/tcp/4001", "/ip4/0.0.0.0/udp/4001/quic-v1", "/ip6/::/tcp/4001"],
            settings: new AutoNatV2ClientSettings { AllowPrivateAddresses = true });
        Multiaddress[] tracked = [.. client.Addresses.Select(a => a.Address)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracked, Has.Member(Listen("/ip4/127.0.0.1/tcp/4001")).And.Member(Listen("/ip4/127.0.0.1/udp/4001/quic-v1")));
            Assert.That(tracked.Select(a => a.GetDirectIPAddress()), Has.None.EqualTo(IPAddress.Any).And.None.EqualTo(IPAddress.IPv6Any));
        }
    }

    [Test]
    public void ListenAddressOnTheIPv6Wildcard_IsProbedOnIPv4InterfaceAddressesToo()
    {
        // The transports bind :: dual-mode, so it takes IPv4 connections too.
        (_, AutoNatClient client) = Client(["/ip6/::/tcp/4001", "/ip6/::/udp/4001/quic-v1"], settings: new AutoNatV2ClientSettings { AllowPrivateAddresses = true });

        Assert.That(client.Addresses.Select(a => a.Address), Has.Member(Listen("/ip4/127.0.0.1/tcp/4001")).And.Member(Listen("/ip4/127.0.0.1/udp/4001/quic-v1")));
    }

    [Test]
    public void ListenAddressOnTheMappedIPv4Wildcard_IsProbedOnIPv4InterfaceAddressesOnly()
    {
        (_, AutoNatClient client) = Client(["/ip6/::ffff:0.0.0.0/tcp/4001"], settings: new AutoNatV2ClientSettings { AllowPrivateAddresses = true });
        Multiaddress[] tracked = [.. client.Addresses.Select(a => a.Address)];

        Assert.That(tracked, Has.Member(Listen("/ip4/127.0.0.1/tcp/4001")));
        Assert.That(tracked.Select(a => a.Has<IP4>()), Is.All.True);
    }

    [Test]
    public async Task ServerIsAskedFirstAboutAddressesItHasNoResultFor_ThenAddressesTakeTurns()
    {
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress, OtherPublicAddress]);
        List<Multiaddress?> dialed = [];

        for (int i = 0; i < 6; i++) dialed.Add((await client.ProbeAsync(Server(2 + i % 2, peer, DialStatus.Ok)))?.Address);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dialed, Is.EqualTo(new[] { Listen(PublicAddress), Listen(OtherPublicAddress), Listen(OtherPublicAddress), Listen(PublicAddress), Listen(PublicAddress), Listen(OtherPublicAddress) }));
            Assert.That(client.Addresses.Select(a => a.Reachability), Is.All.EqualTo(Reachability.Public));
        }
    }

    [Test]
    public async Task EachServerRefreshesItsResultForEveryAddress()
    {
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress, OtherPublicAddress]);

        for (int i = 0; i < 12; i++) await client.ProbeAsync(Server(2 + i % 2, peer, i < 4 ? DialStatus.EDialError : DialStatus.Ok));

        Assert.That(client.Addresses.Select(a => a.Reachability), Is.All.EqualTo(Reachability.Public));
    }

    [Test]
    public async Task AddressTheServerCanDialGetsPastTenItRefuses()
    {
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress]);
        await client.ProbeAsync(TcpOnly(peer));
        for (int port = 4002; port < 4012; port++) peer.ListenAddresses.Add(Listen($"/ip4/8.8.8.8/udp/{port}/quic-v1"));

        Multiaddress?[] dialed = [(await client.ProbeAsync(TcpOnly(peer)))?.Address, (await client.ProbeAsync(TcpOnly(peer)))?.Address];

        Assert.That(dialed, Is.EqualTo(new[] { null, Listen(PublicAddress) }));
    }

    [Test]
    public async Task AddressesTheServerCanDialTakeTurns_PastOneItCannot()
    {
        (ILocalPeer peer, AutoNatClient client) = Client(["/ip4/8.8.8.8/udp/4001/quic-v1", PublicAddress, OtherPublicAddress]);
        List<Multiaddress?> dialed = [];

        for (int i = 0; i < 4; i++) dialed.Add((await client.ProbeAsync(TcpOnly(peer)))?.Address);

        Assert.That(dialed, Is.EqualTo(new[] { Listen(PublicAddress), Listen(OtherPublicAddress), Listen(PublicAddress), Listen(OtherPublicAddress) }));
    }

    [Test]
    public async Task ReachabilityChangedIsRaisedOutsideTheClientsLock()
    {
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress]);
        List<bool> readFromAnotherThread = [];
        client.ReachabilityChanged += _ => readFromAnotherThread.Add(Task.Run(() => client.Addresses).Wait(TimeSpan.FromSeconds(5)));

        await client.ProbeAsync(Server(2, peer, DialStatus.Ok));
        await client.ProbeAsync(Server(3, peer, DialStatus.Ok));
        peer.ListenAddresses.Clear();
        await DeliveredAsync(client);

        Assert.That(readFromAnotherThread, Is.EqualTo(new[] { true, true }));
    }

    [Test]
    public async Task AddressThatStopsBeingAListenAddressIsDropped()
    {
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress]);
        await client.ProbeAsync(Server(2, peer, DialStatus.Ok));
        await client.ProbeAsync(Server(3, peer, DialStatus.Ok));
        await DeliveredAsync(client);
        List<AddressReachability> changes = [];
        client.ReachabilityChanged += changes.Add;

        peer.ListenAddresses.Remove(Listen(PublicAddress));
        IReadOnlyList<AddressReachability> afterRemoval = client.Addresses;
        peer.ListenAddresses.Add(Listen(PublicAddress));
        await DeliveredAsync(client);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(afterRemoval, Is.Empty);
            Assert.That(changes.Select(c => (c.Address, c.Reachability, c.Results.Count)), Is.EqualTo(new[] { (Listen(PublicAddress), Reachability.Unknown, 0) }));
            Assert.That(client.Addresses.Select(a => (a.Reachability, a.Results.Count)), Is.EqualTo(new[] { (Reachability.Unknown, 0) }));
        }
    }

    [Test]
    public async Task HandlerCanStopListeningOnAnAddress_WhenAnotherStops()
    {
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress]);
        await client.ProbeAsync(Server(2, peer, DialStatus.Ok));
        await client.ProbeAsync(Server(3, peer, DialStatus.Ok));
        await DeliveredAsync(client);
        peer.ListenAddresses.Add(Listen(OtherPublicAddress));
        // Like the peer's Identify notifier: with two handlers, the collection refuses a change during a change.
        peer.ListenAddresses.CollectionChanged += (_, _) => { };
        TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Changed under a lock, as the peer changes listen addresses under its own.
        client.ReachabilityChanged += _ =>
        {
            lock (peer.ListenAddresses) peer.ListenAddresses.Remove(Listen(OtherPublicAddress));
            stopped.TrySetResult();
        };

        lock (peer.ListenAddresses) peer.ListenAddresses.Remove(Listen(PublicAddress));
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(peer.ListenAddresses, Is.Empty);
        Assert.That(client.Addresses, Is.Empty);
    }

    [Test]
    public async Task HandlerCanStopListeningOnAnAddress_WhenAProbeStartedDuringARemovalFindsTheChange()
    {
        AutoNatClient? started = null;
        Task<AutoNatProbeResult?>? probe = null;
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress], subscribedFirst: (_, e) =>
        {
            // The application hears of the removal before the client does.
            if (e.OldItems?.Contains(Listen(PublicAddress)) == true) probe = started!.ProbeAsync(Reply(new Message { DialResponse = new DialResponse { Status = ResponseStatus.EDialRefused } }));
        });
        started = client;
        await client.ProbeAsync(Server(2, peer, DialStatus.Ok));
        await client.ProbeAsync(Server(3, peer, DialStatus.Ok));
        await DeliveredAsync(client);
        peer.ListenAddresses.Add(Listen(OtherPublicAddress));
        client.ReachabilityChanged += _ =>
        {
            lock (peer.ListenAddresses) peer.ListenAddresses.Remove(Listen(OtherPublicAddress));
        };

        lock (peer.ListenAddresses) peer.ListenAddresses.Remove(Listen(PublicAddress));
        await probe!.WaitAsync(TimeSpan.FromSeconds(10));
        await DeliveredAsync(client);

        Assert.That(peer.ListenAddresses, Is.Empty);
        Assert.That(client.Addresses, Is.Empty);
    }

    [Test]
    public async Task HandlerThatThrows_KeepsNoChangeFromTheOthers()
    {
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress]);
        TaskCompletionSource raised = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim removed = new();
        List<Reachability> changes = [];
        client.ReachabilityChanged += _ =>
        {
            raised.TrySetResult();
            removed.Wait(TimeSpan.FromSeconds(10));
            throw new InvalidOperationException("handler");
        };
        client.ReachabilityChanged += change => changes.Add(change.Reachability);

        await client.ProbeAsync(Server(2, peer, DialStatus.Ok));
        Task<AutoNatProbeResult?> deciding = Task.Run(() => client.ProbeAsync(Server(3, peer, DialStatus.Ok)));
        await raised.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // Queued behind the change whose handler is about to throw.
        peer.ListenAddresses.Clear();
        removed.Set();
        AutoNatProbeResult? result = await deciding;
        await DeliveredAsync(client);

        Assert.That(result?.Reachability, Is.EqualTo(Reachability.Public));
        Assert.That(changes, Is.EqualTo(new[] { Reachability.Public, Reachability.Unknown }));
    }

    [Test]
    public async Task NoHandlerIsCalledOnceTheClientIsDisposed()
    {
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress]);
        List<Reachability> first = [], second = [];
        client.ReachabilityChanged += change =>
        {
            first.Add(change.Reachability);
            // Leaves another change waiting.
            peer.ListenAddresses.Clear();
            client.Dispose();
        };
        client.ReachabilityChanged += change => second.Add(change.Reachability);

        await client.ProbeAsync(Server(2, peer, DialStatus.Ok));
        await client.ProbeAsync(Server(3, peer, DialStatus.Ok));
        await DeliveredAsync(client);

        Assert.That(first, Is.EqualTo(new[] { Reachability.Public }));
        Assert.That(second, Is.Empty);
    }

    [Test]
    public void AddressPublishedWhileTheClientCopiesListenAddressesIsKept()
    {
        ILocalPeer peer = Substitute.For<ILocalPeer, IPeerServices>();
        ObservableCollection<Multiaddress> addresses = [];
        peer.ListenAddresses.Returns(addresses);
        bool published = false;
        // A listener publishes its address right after the client's first copy.
        peer.ListenAddressesSnapshot.Returns(_ =>
        {
            Multiaddress[] copy = [.. addresses];
            if (!published)
            {
                published = true;
                addresses.Add(Listen(PublicAddress));
            }
            return copy;
        });

        AutoNatClient client = new(peer);

        Assert.That(client.Addresses.Select(a => a.Address), Is.EqualTo(new[] { Listen(PublicAddress) }));
    }

    [Test]
    public async Task ResultForAnAddressRemovedDuringTheProbeIsNotRecorded()
    {
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress]);
        FakeServer server = Server(2, peer, DialStatus.Ok);
        server.DialBack = (nonce, addr) =>
        {
            peer.ListenAddresses.Clear();
            return DeliverAsync(peer, nonce, addr);
        };

        AutoNatProbeResult? result = await client.ProbeAsync(server);

        Assert.That(result?.Reachability, Is.EqualTo(Reachability.Public));
        Assert.That(client.Addresses, Is.Empty);
    }

    [Test]
    public async Task ResultForAnAddressReAddedDuringTheProbeIsNotRecorded()
    {
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress]);
        FakeServer server = Server(2, peer, DialStatus.Ok);
        server.DialBack = (nonce, addr) =>
        {
            peer.ListenAddresses.Clear();
            peer.ListenAddresses.Add(Listen(PublicAddress));
            return DeliverAsync(peer, nonce, addr);
        };

        AutoNatProbeResult? result = await client.ProbeAsync(server);

        Assert.That(result?.Reachability, Is.EqualTo(Reachability.Public));
        Assert.That(client.Addresses.Single().Results, Is.Empty);
    }

    [Test]
    public async Task PreCanceledProbeAsksNothing_AndLeavesTheOrderAsItWas()
    {
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress, OtherPublicAddress]);
        List<Multiaddress?> dialed = [];
        FakeServer unused = new(TestPeers.PeerId(2), _ => throw new AssertionException("dialed"));

        dialed.Add((await client.ProbeAsync(Server(2, peer, DialStatus.Ok)))?.Address);
        Assert.ThrowsAsync<OperationCanceledException>(() => client.ProbeAsync(unused, new CancellationToken(true)));
        dialed.Add((await client.ProbeAsync(Server(2, peer, DialStatus.Ok)))?.Address);

        Assert.That(dialed, Is.EqualTo(new[] { Listen(PublicAddress), Listen(OtherPublicAddress) }));
    }

    [Test]
    public async Task VerdictWithAnUnrecognizedDialStatus_LeavesTheOrderAsItWas()
    {
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress, OtherPublicAddress]);
        FakeServer malformed = Reply(new Message { DialResponse = new DialResponse { Status = ResponseStatus.Ok, AddrIdx = 1, DialStatus = (DialStatus)150 } });

        Assert.That(await client.ProbeAsync(malformed), Is.Null);
        AutoNatProbeResult? next = await client.ProbeAsync(Server(2, peer, DialStatus.Ok));

        // Only the first address, which the server tries first, counts as asked.
        Assert.That(next?.Address, Is.EqualTo(Listen(OtherPublicAddress)));
    }

    [Test]
    public async Task ReachabilityChangesReachEverySubscriberInOrder_AlsoThoseAHandlerCauses()
    {
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress]);
        List<Reachability> first = [];
        List<(Reachability, int)> second = [];
        client.ReachabilityChanged += change =>
        {
            first.Add(change.Reachability);
            // Stops listening as soon as the address is decided.
            if (change.Reachability == Reachability.Public) peer.ListenAddresses.Clear();
        };
        client.ReachabilityChanged += change => second.Add((change.Reachability, client.Addresses.Count));

        await client.ProbeAsync(Server(2, peer, DialStatus.Ok));
        await client.ProbeAsync(Server(3, peer, DialStatus.Ok));
        await DeliveredAsync(client);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.EqualTo(new[] { Reachability.Public, Reachability.Unknown }));
            Assert.That(second.Select(c => c.Item1), Is.EqualTo(new[] { Reachability.Public, Reachability.Unknown }));
        }
    }

    [Test]
    public async Task NonceOnTheConnectionTheRequestWentOutOn_IsNotADialBack()
    {
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress]);
        State requestConnection = new() { LocalAddress = Listen(PublicAddress) };
        FakeServer sameConnection = Server(2, peer, DialStatus.Ok);
        sameConnection.Connection = requestConnection;
        sameConnection.DialBack = (nonce, addr) => DeliverAsync(peer, nonce, addr, requestConnection);
        FakeServer otherConnection = Server(3, peer, DialStatus.Ok);
        otherConnection.Connection = new State { LocalAddress = Listen(PublicAddress) };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await client.ProbeAsync(sameConnection), Is.Null);
            Assert.That((await client.ProbeAsync(otherConnection))?.Reachability, Is.EqualTo(Reachability.Public));
        }
    }

    [Test]
    public async Task NonceOnAConnectionThisPeerOpened_IsNotADialBack()
    {
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress]);
        FakeServer server = Server(2, peer, DialStatus.Ok);
        server.DialBack = (nonce, addr) => DeliverAsync(peer, nonce, addr, direction: ConnectionDirection.Outbound);

        Assert.That(await client.ProbeAsync(server), Is.Null);
    }

    [TestCase(2, TestName = "LengthPrefixThatIsNotMinimal_IsRefused")]
    [TestCase(10, TestName = "LengthPrefixLongerThanNineBytes_IsRefused")]
    public void MalformedLengthPrefix_IsRefused(int prefixBytes)
    {
        (_, AutoNatClient client) = Client([PublicAddress]);
        byte[] body = new Message { DialResponse = new DialResponse { Status = ResponseStatus.Ok, DialStatus = DialStatus.EDialError } }.ToByteArray();
        // The body's length, padded with continuation bytes that add nothing.
        byte[] prefix = [(byte)(body.Length | 0x80), .. Enumerable.Repeat((byte)0x80, prefixBytes - 2), 0x00];
        FakeServer server = new(TestPeers.PeerId(2), async channel =>
        {
            await channel.ReadPrefixedProtobufAsync(Message.Parser);
            // The client stops reading at the prefix, so the rest is never taken.
            _ = Task.Run(async () => await channel.WriteAsync((byte[])[.. prefix, .. body]));
        });

        Assert.ThrowsAsync<InvalidDataException>(() => client.ProbeAsync(server));
        Assert.That(client.Addresses.Single().Results, Is.Empty);
    }

    [Test]
    public async Task DialBackWithANonMinimalLengthPrefix_IsRefused()
    {
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress]);
        FakeServer server = Server(2, peer, DialStatus.Ok);
        Exception? refusal = null;
        server.DialBack = async (nonce, addr) =>
        {
            TestChannel channel = new();
            ISessionContext context = Substitute.For<ISessionContext>();
            context.Peer.Returns(peer);
            context.State.Returns(new State { LocalAddress = addr });
            byte[] body = new DialBack { Nonce = nonce }.ToByteArray();
            Task listen = new AutoNatV2DialBackProtocol().ListenAsync(channel, context);
            // The handler stops reading at the prefix, so the rest may never be taken.
            _ = Task.Run(async () => await channel.Reverse().WriteAsync((byte[])[(byte)(body.Length | 0x80), 0x00, .. body]));
            refusal = await listen.ContinueWith(t => t.Exception?.InnerException);
            await channel.AbortAsync();
        };

        Assert.That(await client.ProbeAsync(server), Is.Null);
        Assert.That(refusal, Is.InstanceOf<InvalidDataException>());
    }

    [Test]
    public async Task ServerWithARunningProbe_CanOpenOneRestrictedDialBackConnectionForIt()
    {
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress]);
        IRestrictedConnectionAdmission admission = client;
        List<IDisposable?> admitted = [];
        FakeServer server = Server(2, peer, DialStatus.Ok);
        server.DialBack = (nonce, addr) =>
        {
            admitted.Add(admission.TryAdmit(TestPeers.PeerId(2), new State()));
            admitted.Add(admission.TryAdmit(TestPeers.PeerId(2), new State()));
            admitted.Add(admission.TryAdmit(TestPeers.PeerId(3), new State()));
            admitted[0]!.Dispose();
            admitted.Add(admission.TryAdmit(TestPeers.PeerId(2), new State()));
            return DeliverAsync(peer, nonce, addr);
        };

        IDisposable? before = admission.TryAdmit(TestPeers.PeerId(2), new State());
        await client.ProbeAsync(server);
        IDisposable? after = admission.TryAdmit(TestPeers.PeerId(2), new State());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(before, Is.Null);
            Assert.That(admitted.Select(a => a is not null), Is.EqualTo(new[] { true, false, false, true }));
            Assert.That(after, Is.Null);
            Assert.That(admission.Protocols, Is.EqualTo(new[] { AutoNatV2DialBackProtocol.ProtocolId }));
        }
    }

    [Test]
    public async Task ConnectionACanceledProbeLeftOpen_DoesNotCountAgainstTheServersNextProbe()
    {
        (ILocalPeer peer, AutoNatClient client) = Client([PublicAddress]);
        IRestrictedConnectionAdmission admission = client;
        List<IDisposable?> admitted = [];
        using CancellationTokenSource cancellation = new();
        FakeServer silent = Server(2, peer, DialStatus.Ok);
        silent.DialBack = async (_, _) =>
        {
            admitted.Add(admission.TryAdmit(TestPeers.PeerId(2), new State()));
            await cancellation.CancelAsync();
        };
        FakeServer next = Server(2, peer, DialStatus.Ok);
        next.DialBack = (nonce, addr) =>
        {
            admitted.Add(admission.TryAdmit(TestPeers.PeerId(2), new State()));
            return DeliverAsync(peer, nonce, addr);
        };

        Assert.That(async () => await client.ProbeAsync(silent, cancellation.Token), Throws.InstanceOf<OperationCanceledException>());
        await client.ProbeAsync(next);

        Assert.That(admitted, Has.Count.EqualTo(2).And.None.Null);
    }

    [Test]
    public async Task NoCandidateAddress_DoesNotDial()
    {
        (_, AutoNatClient client) = Client(["/ip4/192.168.1.5/tcp/4001"]);

        Assert.That(await client.ProbeAsync(new FakeServer(TestPeers.PeerId(2), _ => throw new AssertionException("dialed"))), Is.Null);
    }

    private static Multiaddress Listen(string addr) => $"{addr}/p2p/{Self}";

    private static (ILocalPeer Peer, AutoNatClient Client) Client(string[] listen, TimeProvider? clock = null, AutoNatV2ClientSettings? settings = null, NotifyCollectionChangedEventHandler? subscribedFirst = null)
    {
        ILocalPeer peer = Substitute.For<ILocalPeer, IPeerServices>();
        ObservableCollection<Multiaddress> addresses = new(listen.Select(Listen));
        addresses.CollectionChanged += subscribedFirst;
        peer.ListenAddresses.Returns(addresses);
        peer.ListenAddressesSnapshot.Returns(_ => [.. addresses]);
        AutoNatClient client = new(peer, settings, timeProvider: clock);
        ((IPeerServices)peer).GetPeerService<AutoNatClient>().Returns(client);
        return (peer, client);
    }

    // Waits until every change so far has been raised, also those the handlers cause.
    private static async Task DeliveredAsync(AutoNatClient client)
    {
        while (!client.Delivery.IsCompleted) await client.Delivery.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // The same server identity, but a new rate limiter each probe: a shared one can still count the previous request when
    // the next arrives, and a refusal written before the request is read stalls the in-memory channel until the timeout.
    private static FakeServer TcpOnly(ILocalPeer client) => Server(2, client, DialStatus.Ok, canDial: a => a.Has<TCP>());

    /// <summary>A server asking for dial data for one address, then reporting that it failed to dial another.</summary>
    private static FakeServer DialDataThenVerdict(uint dataFor, uint verdictFor) => new(TestPeers.PeerId(2), async channel =>
    {
        await channel.ReadPrefixedProtobufAsync(Message.Parser);
        await channel.WriteSizeAndProtobufAsync(new Message { DialDataRequest = new DialDataRequest { AddrIdx = dataFor, NumBytes = 30_000 } });
        for (ulong paid = 0; paid < 30_000;) paid += (ulong)(await channel.ReadPrefixedProtobufAsync(Message.Parser)).DialDataResponse.Data.Length;
        await channel.WriteSizeAndProtobufAsync(new Message { DialResponse = new DialResponse { Status = ResponseStatus.Ok, AddrIdx = verdictFor, DialStatus = DialStatus.EDialError } });
    });

    /// <summary>A server answering any request with <paramref name="message"/>.</summary>
    private static FakeServer Reply(Message message) => new(TestPeers.PeerId(2), async channel =>
    {
        await channel.ReadPrefixedProtobufAsync(Message.Parser);
        await channel.WriteSizeAndProtobufAsync(message);
    });

    /// <summary>
    /// The real server, whose dial back reports <paramref name="status"/> after handing the nonce to the client's
    /// dial-back handler, unless the status is a dial error or <see cref="FakeServer.DialBack"/> is replaced.
    /// </summary>
    private static FakeServer Server(int id, ILocalPeer client, DialStatus status, string observed = PublicAddress, AutoNatV2ServerSettings? settings = null, Func<Multiaddress, bool>? canDial = null)
    {
        IAutoNatDialBack dialBack = Substitute.For<IAutoNatDialBack>();
        AutoNatV2ServerProtocol server = new(dialBack, settings ?? new AutoNatV2ServerSettings { MaxDialDataDelay = TimeSpan.Zero });
        ISessionContext context = Substitute.For<ISessionContext>();
        context.State.Returns(new State { RemoteAddress = $"{observed}/p2p/{Self}" });
        FakeServer fake = new(TestPeers.PeerId(id), channel => server.ListenAsync(channel, context))
        {
            DialBack = (nonce, addr) => DeliverAsync(client, nonce, addr),
        };
        dialBack.CanDial(Arg.Any<Multiaddress>()).Returns(call => canDial?.Invoke(call.Arg<Multiaddress>()) ?? true);
        dialBack.DialBackAsync(default!, default!, default, default).ReturnsForAnyArgs(async call =>
        {
            if (status != DialStatus.EDialError) await fake.DialBack(call.ArgAt<ulong>(2), call.ArgAt<Multiaddress>(1));
            return status;
        });
        return fake;
    }

    /// <summary>Sends <paramref name="nonce"/> to the client's dial-back handler, as a server's dialer would over a connection to <paramref name="local"/>.</summary>
    private static async Task<bool> DeliverAsync(ILocalPeer client, ulong nonce, Multiaddress local, State? connection = null, ConnectionDirection direction = ConnectionDirection.Inbound)
    {
        TestChannel channel = new();
        ISessionContext context = Substitute.For<ISessionContext>();
        context.Peer.Returns(client);
        context.State.Returns(connection ?? new State { LocalAddress = local });
        context.Direction.Returns(direction);
        Task listen = ServeAndCloseAsync(channel, c => new AutoNatV2DialBackProtocol().ListenAsync(c, context));
        try
        {
            return await new AutoNatV2DialBackProtocol().DialAsync(channel.Reverse(), Substitute.For<ISessionContext>(), nonce);
        }
        catch (ChannelClosedException)
        {
            return false;
        }
        finally
        {
            await listen.ContinueWith(_ => { });
        }
    }

    // End the stream when the handler returns, as the peer does, so the other side fails instead of hanging.
    private static async Task ServeAndCloseAsync(TestChannel channel, Func<IChannel, Task> serve)
    {
        try
        {
            await serve(channel);
        }
        catch
        {
            await channel.AbortAsync();
            throw;
        }
        await channel.CloseReadAsync();
    }

    /// <summary>A session whose dial-request streams are served in memory.</summary>
    private sealed class FakeServer(PeerId id, Func<IChannel, Task> serve) : ISession
    {
        public Func<ulong, Multiaddress, Task> DialBack { get; set; } = (_, _) => Task.CompletedTask;
        // The state of the connection requests go out on.
        public State? Connection { get; set; }
        public Multiaddress RemoteAddress { get; } = $"/p2p/{id}";
        public Activity? Activity => null;

        public Task DialAsync<TProtocol>(CancellationToken token = default) where TProtocol : ISessionProtocol => throw new NotSupportedException();

        public Task<TResponse> DialAsync<TProtocol, TRequest, TResponse>(TRequest request, CancellationToken token = default) where TProtocol : ISessionProtocol<TRequest, TResponse>
            => throw new NotSupportedException();

        // Like a session: the protocol gets the call's token, and cancelling it ends the call and resets the stream.
        public async Task<TResponse> DialAsync<TRequest, TResponse>(ISessionProtocol<TRequest, TResponse> protocol, TRequest request, CancellationToken token = default)
        {
            TestChannel channel = new();
            ISessionContext context = Substitute.For<ISessionContext>();
            context.UpgradeOptions.Returns(new UpgradeOptions { CancellationToken = token });
            context.State.Returns(Connection);
            _ = ServeAndCloseAsync(channel, serve);
            using CancellationTokenRegistration reset = token.Register(() => _ = channel.AbortAsync());
            return await protocol.DialAsync(channel.Reverse(), context, request).WaitAsync(token);
        }

        public Task DisconnectAsync() => Task.CompletedTask;
    }
}
