// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Google.Protobuf;
using Microsoft.Extensions.DependencyInjection;
using Multiformats.Address;
using Nethermind.Libp2p;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Discovery;
using Nethermind.Libp2p.Core.Dto;
using Nethermind.Libp2p.Core.TestsBase;
using Nethermind.Libp2p.Protocols;
using Nethermind.Libp2p.Protocols.Identify.Dto;
using NSubstitute;
using NUnit.Framework;
using System.Buffers;
using System.Collections.ObjectModel;

namespace Libp2p.E2eTests;

/// <summary>
/// Identify with ML-DSA identities. The key is in the message and again in the signed
/// peer record next to a signature of up to 4,627 bytes, so the two do not always fit
/// in one message of 8 KiB.
/// </summary>
public class MLDsaIdentifyTests
{
    private const int MaxMessageLength = 8 * 1024;
    private const int MLDsa44 = 1;
    private const int MLDsa65 = 2;
    private const int MLDsa87 = 3;

    // Seed-only PKCS#8: the three parameter sets differ in the last byte of the OID.
    private static Identity MLDsaIdentity(int parameterSet, byte seed = 0)
    {
        string seedHex = Convert.ToHexString(Enumerable.Repeat(seed, 32).ToArray());
        return new(Convert.FromHexString($"3034020100300b060960864801650304031{parameterSet}04228020{seedHex}"), KeyType.Pkcs8);
    }

    private static Multiaddress[] Ip6Addresses(int count) =>
        [.. Enumerable.Range(1, count).Select(i => (Multiaddress)$"/ip6/2001:db8::{i:x}/tcp/4001")];

    [TestCase(MLDsa44)]
    [TestCase(MLDsa65)]
    [TestCase(MLDsa87)]
    public async Task TwoHostsIdentifyEachOther(int parameterSet)
    {
        await using ServiceProvider dialerServices = new ServiceCollection().AddLibp2p().BuildServiceProvider();
        await using ServiceProvider listenerServices = new ServiceCollection().AddLibp2p().BuildServiceProvider();
        await using ILocalPeer dialer = dialerServices.GetRequiredService<IPeerFactory>().Create(MLDsaIdentity(parameterSet, 1));
        await using ILocalPeer listener = listenerServices.GetRequiredService<IPeerFactory>().Create(MLDsaIdentity(parameterSet, 2));
        await dialer.StartListenAsync(["/ip4/127.0.0.1/tcp/0"]);
        await listener.StartListenAsync(["/ip4/127.0.0.1/tcp/0"]);

        ISession session = await dialer.DialAsync([.. listener.ListenAddresses]);
        IdentifyResult result = await session.DialAsync<IdentifyProtocol, IdentifyResult>();

        Assert.That(result.PeerId, Is.EqualTo(listener.Identity.PeerId));
        Assert.That(result.SignedPeerRecord, Is.Not.Null, "the signed peer record must arrive and verify");
    }

    [TestCase(MLDsa44, 1, 1)]
    [TestCase(MLDsa65, 1, 1)]
    [TestCase(MLDsa65, 12, 1)]
    [TestCase(MLDsa65, 40, 2)]
    [TestCase(MLDsa87, 1, 2)]
    [TestCase(MLDsa87, 12, 2)]
    public async Task EverySentMessageFits_AndTheRecordMovesToASecondOneWhenItMust(int parameterSet, int addresses, int expectedMessages)
    {
        Identity sender = MLDsaIdentity(parameterSet);

        List<Identify> sent = await SendAsync(sender, Ip6Addresses(addresses));

        Assert.That(sent, Has.Count.EqualTo(expectedMessages));
        Assert.That(sent.Select(m => m.CalculateSize()), Is.All.LessThanOrEqualTo(MaxMessageLength));
        Assert.That(sent[0].PublicKey, Is.EqualTo(sender.PublicKey.ToByteString()));
        Assert.That(sent[0].ListenAddrs, Has.Count.EqualTo(addresses));
        Assert.That(sent[^1].HasSignedPeerRecord, Is.True);
        Assert.That(SigningHelper.VerifyPeerRecord(sent[^1].SignedPeerRecord, sender.PublicKey, out _), Is.True);
    }

    [Test]
    public async Task Ed25519IdentityStillGoesOutInOneMessage()
    {
        List<Identify> sent = await SendAsync(new Identity(), Ip6Addresses(12));

        Assert.That(sent, Has.Count.EqualTo(1));
        Assert.That(sent[0].HasSignedPeerRecord, Is.True);
    }

    [TestCase(MLDsa65)]
    [TestCase(MLDsa87)]
    public async Task AddressesAreLeftOutUntilEveryMessageFits(int parameterSet)
    {
        const int tooMany = 400;
        Identity sender = MLDsaIdentity(parameterSet);

        List<Identify> sent = await SendAsync(sender, Ip6Addresses(tooMany));

        Assert.That(sent, Has.Count.EqualTo(2));
        Assert.That(sent.Select(m => m.CalculateSize()), Is.All.LessThanOrEqualTo(MaxMessageLength));
        Assert.That(sent[0].ListenAddrs, Has.Count.GreaterThan(0).And.Count.LessThan(tooMany));
        Assert.That(SigningHelper.VerifyPeerRecord(sent[1].SignedPeerRecord, sender.PublicKey, out _), Is.True);
    }

    [TestCase(false, MLDsa44)]
    [TestCase(false, MLDsa65)]
    [TestCase(false, MLDsa87)]
    [TestCase(true, MLDsa87)]
    public async Task ReceiverMergesWhatTheSenderSplit(bool push, int parameterSet)
    {
        Identity sender = MLDsaIdentity(parameterSet);
        PeerStore store = new();
        Channel channel = new();
        IdentifyProtocolSettings strict = new() { PeerRecordsVerificationPolicy = PeerRecordsVerificationPolicy.RequireCorrect };
        ProtocolStackSettings stack = new() { Protocols = [] };
        Task receive = push
            ? new IdentifyPushProtocol(stack, strict, store).ListenAsync(channel.Reverse, ReceiverContext(sender))
            : new IdentifyProtocol(stack, strict, store).DialAsync(channel.Reverse, ReceiverContext(sender));

        Task send = push
            ? new IdentifyPushProtocol(stack).DialAsync(channel, SenderContext(sender, Ip6Addresses(12)), 1)
            : new IdentifyProtocol(stack).ListenAsync(channel, SenderContext(sender, Ip6Addresses(12)));
        await send;
        // the stack closes a stream when its protocol returns
        await channel.WriteEofAsync();
        await receive.WaitAsync(TimeSpan.FromSeconds(10));

        PeerMetadata info = store.ReadPeerInfo(sender.PeerId);
        Assert.That(info.SignedPeerRecord, Is.Not.Null);
        Assert.That(SigningHelper.VerifyPeerRecord(info.SignedPeerRecord!, sender.PublicKey, out _), Is.True);
    }

    [TestCase(9, true)]
    [TestCase(10, false)]
    public async Task ReceiverAcceptsFewerThanTenMessages(int messages, bool accepted)
    {
        Identity sender = MLDsaIdentity(MLDsa65);
        Channel channel = new();
        Task receive = new IdentifyProtocol(new ProtocolStackSettings()).DialAsync(channel, ReceiverContext(sender));

        await channel.Reverse.WriteSizeAndProtobufAsync(new Identify { PublicKey = sender.PublicKey.ToByteString() });
        for (int i = 1; i < messages; i++)
        {
            await channel.Reverse.WriteSizeAndProtobufAsync(new Identify { Protocols = { $"/part/{i}" } });
        }
        await channel.Reverse.WriteEofAsync();

        if (accepted)
        {
            await receive.WaitAsync(TimeSpan.FromSeconds(10));
        }
        else
        {
            Assert.ThrowsAsync<InvalidDataException>(async () => await receive.WaitAsync(TimeSpan.FromSeconds(10)));
        }
    }

    [Test]
    public async Task ReceiverLimitsEveryMessage_NotOnlyTheFirst()
    {
        Identity sender = MLDsaIdentity(MLDsa65);
        Channel channel = new();
        Task receive = new IdentifyProtocol(new ProtocolStackSettings()).DialAsync(channel, ReceiverContext(sender));

        await channel.Reverse.WriteSizeAndProtobufAsync(new Identify { PublicKey = sender.PublicKey.ToByteString() });
        Task oversized = channel.Reverse.WriteSizeAndProtobufAsync(new Identify { AgentVersion = new string('a', MaxMessageLength) }).AsTask();

        try
        {
            Assert.ThrowsAsync<InvalidDataException>(async () => await receive.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            await channel.CloseAsync();
            await oversized.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static async Task<List<Identify>> SendAsync(Identity sender, Multiaddress[] listenAddresses)
    {
        Channel channel = new();
        Task<byte[]> reading = ReadToEndAsync(channel.Reverse);
        await new IdentifyProtocol(new ProtocolStackSettings { Protocols = [] }).ListenAsync(channel, SenderContext(sender, listenAddresses));
        await channel.WriteEofAsync();

        using MemoryStream bytes = new(await reading.WaitAsync(TimeSpan.FromSeconds(10)));
        List<Identify> messages = [];
        while (bytes.Position < bytes.Length)
        {
            messages.Add(Identify.Parser.ParseDelimitedFrom(bytes));
        }
        return messages;
    }

    private static async Task<byte[]> ReadToEndAsync(IChannel channel)
    {
        using MemoryStream bytes = new();
        await foreach (ReadOnlySequence<byte> chunk in channel.ReadAllAsync())
        {
            bytes.Write(chunk.ToArray());
        }
        return bytes.ToArray();
    }

    private static ISessionContext SenderContext(Identity identity, Multiaddress[] listenAddresses)
    {
        ISessionContext context = Substitute.For<ISessionContext>();
        ILocalPeer peer = Substitute.For<ILocalPeer>();
        peer.Identity.Returns(identity);
        peer.ListenAddresses.Returns(new ObservableCollection<Multiaddress>(listenAddresses));
        context.Peer.Returns(peer);
        context.State.Returns(new State { RemoteAddress = "/ip4/127.0.0.1/tcp/4001" });
        return context;
    }

    private static ISessionContext ReceiverContext(Identity sender)
    {
        ISessionContext context = Substitute.For<ISessionContext>();
        context.State.Returns(new State { RemoteAddress = $"/p2p/{sender.PeerId}", RemotePublicKey = sender.PublicKey });
        return context;
    }
}
