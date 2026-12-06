// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Google.Protobuf;
using Multiformats.Address;
using Nethermind.Libp2p.Core.Discovery;
using Nethermind.Libp2p.Protocols.Pubsub.Dto;

namespace Nethermind.Libp2p.Protocols.Pubsub.Tests;

[TestFixture]
public class TopicPolicyTests
{
    private const string Signed = "signed";
    private const string Unsigned = "unsigned";

    [Test]
    public void SignaturePolicy_DefaultsToTheRouterPolicy()
    {
        using PubsubRouter router = CreateRouter();

        ITopic topic = router.GetTopic(Signed);

        Assert.That(topic.SignaturePolicy, Is.Null);
    }

    [Test]
    public void SignaturePolicy_StrictNoSignRequiresACustomMessageId()
    {
        using PubsubRouter router = new(new PeerStore(), new PubsubSettings());
        ITopic topic = router.GetTopic(Unsigned);

        InvalidOperationException? exception = Assert.Throws<InvalidOperationException>(
            () => topic.SignaturePolicy = PubsubSettings.SignaturePolicy.StrictNoSign);

        Assert.Multiple(() =>
        {
            Assert.That(exception!.Message, Does.Contain("GetMessageId"));
            Assert.That(topic.SignaturePolicy, Is.Null);
        });
    }

    [Test]
    public void SignaturePolicy_AppliesToInboundMessagesOfItsTopicOnly()
    {
        using PubsubRouter router = CreateRouter();
        List<string> deliveries = [];
        router.GetTopic(Signed).OnMessage += (_, data) => deliveries.Add($"{Signed}:{data[0]}");
        ITopic unsigned = router.GetTopic(Unsigned);
        unsigned.SignaturePolicy = PubsubSettings.SignaturePolicy.StrictNoSign;
        unsigned.OnMessage += (_, data) => deliveries.Add($"{Unsigned}:{data[0]}");

        router.OnRpc(TestPeers.PeerId(1), RpcWith(UnsignedMessage(Unsigned, 1)));
        router.OnRpc(TestPeers.PeerId(1), RpcWith(UnsignedMessage(Signed, 2)));
        Message signedOnUnsignedTopic = UnsignedMessage(Unsigned, 3);
        signedOnUnsignedTopic.Signature = ByteString.CopyFrom([1]);
        router.OnRpc(TestPeers.PeerId(1), RpcWith(signedOnUnsignedTopic));

        Assert.That(deliveries, Is.EqualTo(new[] { $"{Unsigned}:1" }));
    }

    [Test]
    public void SignaturePolicy_ClearingRestoresTheRouterPolicy()
    {
        using PubsubRouter router = CreateRouter();
        ITopic topic = router.GetTopic(Unsigned);
        int deliveries = 0;
        topic.OnMessage += (_, _) => deliveries++;
        topic.SignaturePolicy = PubsubSettings.SignaturePolicy.StrictNoSign;

        topic.SignaturePolicy = null;
        router.OnRpc(TestPeers.PeerId(1), RpcWith(UnsignedMessage(Unsigned, 1)));

        Assert.That(deliveries, Is.Zero);
    }

    [Test]
    public void SignaturePolicy_ForwardsUnsignedMessagesUnchanged()
    {
        using PubsubRouter router = CreateRouter();
        router.GetTopic(Unsigned).SignaturePolicy = PubsubSettings.SignaturePolicy.StrictNoSign;
        List<Rpc> forwarded = ConnectForwardingPeer(router, Unsigned);

        router.OnRpc(TestPeers.PeerId(1), RpcWith(UnsignedMessage(Unsigned, 1)));

        Message message = forwarded.SelectMany(rpc => rpc.Publish).Single();
        Assert.Multiple(() =>
        {
            Assert.That(message.Data.ToByteArray(), Is.EqualTo(new byte[] { 1 }));
            Assert.That(message.HasFrom || message.HasSeqno || message.HasSignature || message.HasKey, Is.False);
        });
    }

    [Test]
    public async Task Publish_SignsAccordingToEachTopicPolicy()
    {
        using PubsubRouter router = CreateRouter();
        router.GetTopic(Signed, subscribe: false);
        router.GetTopic(Unsigned, subscribe: false).SignaturePolicy = PubsubSettings.SignaturePolicy.StrictNoSign;
        List<Rpc> sent = await StartWithRemotePeer(router, Signed, Unsigned);

        router.Publish(Signed, [1]);
        router.Publish(Unsigned, [2]);
        await router.FlushOutboundAsync();

        Message[] published = sent.SelectMany(rpc => rpc.Publish).ToArray();
        Message signed = published.Single(m => m.Topic == Signed);
        Message unsigned = published.Single(m => m.Topic == Unsigned);
        Assert.Multiple(() =>
        {
            Assert.That(signed.HasSignature && signed.HasFrom && signed.HasSeqno, Is.True);
            Assert.That(signed.VerifySignature(PubsubSettings.SignaturePolicy.StrictSign), Is.True);
            Assert.That(unsigned.HasSignature || unsigned.HasFrom || unsigned.HasSeqno || unsigned.HasKey, Is.False);
            Assert.That(unsigned.VerifySignature(PubsubSettings.SignaturePolicy.StrictNoSign), Is.True);
        });
    }

    private static PubsubRouter CreateRouter() => new(new PeerStore(), new PubsubSettings
    {
        GetMessageId = message => new([.. message.Topic.Select(c => (byte)c), .. message.Data.ToByteArray()]),
    });

    private static async Task<List<Rpc>> StartWithRemotePeer(PubsubRouter router, params string[] topics)
    {
        using CancellationTokenSource stopped = new();
        stopped.Cancel();
        await router.StartAsync(new LocalPeerStub(), stopped.Token);
        List<Rpc> sent = [];
        Multiaddress remote = TestPeers.Multiaddr(1);
        router.OutboundConnection(remote, PubsubRouter.FloodsubProtocolVersion, new TaskCompletionSource().Task, sent.Add);
        router.OnRpc(remote.GetPeerId()!, new Rpc().WithTopics(topics, []));
        return sent;
    }

    private static List<Rpc> ConnectForwardingPeer(PubsubRouter router, string topic)
    {
        Task closed = new TaskCompletionSource().Task;
        router.OutboundConnection(TestPeers.Multiaddr(1), PubsubRouter.FloodsubProtocolVersion, closed, _ => { });
        List<Rpc> forwarded = [];
        Multiaddress target = TestPeers.Multiaddr(2);
        router.OutboundConnection(target, PubsubRouter.FloodsubProtocolVersion, closed, rpc =>
        {
            if (rpc.Publish.Count > 0)
            {
                forwarded.Add(rpc);
            }
        });
        router.OnRpc(target.GetPeerId()!, new Rpc().WithTopics([topic], []));
        return forwarded;
    }

    private static Message UnsignedMessage(string topic, byte data) => new() { Topic = topic, Data = ByteString.CopyFrom([data]) };

    private static Rpc RpcWith(Message message)
    {
        Rpc rpc = new();
        rpc.Publish.Add(message);
        return rpc;
    }
}
