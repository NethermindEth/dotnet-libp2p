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

    [TestCase(-1)]
    [TestCase(5)]
    public void SignaturePolicy_RejectsUndefinedValues(int value)
    {
        using PubsubRouter router = CreateRouter();
        ITopic topic = router.GetTopic(Signed);

        Assert.Throws<ArgumentOutOfRangeException>(() => topic.SignaturePolicy = (PubsubSettings.SignaturePolicy)value);

        Assert.That(topic.SignaturePolicy, Is.Null);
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
    public void SignaturePolicy_StrictSignTopicUnderAStrictNoSignRouter()
    {
        using PubsubRouter router = CreateRouter(PubsubSettings.SignaturePolicy.StrictNoSign);
        ITopic topic = router.GetTopic(Signed);
        topic.SignaturePolicy = PubsubSettings.SignaturePolicy.StrictSign;
        int deliveries = 0;
        topic.OnMessage += (_, _) => deliveries++;

        router.OnRpc(TestPeers.PeerId(1), RpcWith(UnsignedMessage(Signed, 1)));

        Assert.That(deliveries, Is.Zero);
    }

    [Test]
    public void SignaturePolicy_StrictSignTopicUnderAStrictNoSignRouterDeliversSignedMessages()
    {
        using PubsubRouter router = CreateRouter(PubsubSettings.SignaturePolicy.StrictNoSign);
        ITopic topic = router.GetTopic(Signed);
        topic.SignaturePolicy = PubsubSettings.SignaturePolicy.StrictSign;
        List<byte[]> deliveries = [];
        topic.OnMessage += (_, data) => deliveries.Add(data);

        router.OnRpc(TestPeers.PeerId(1), new Rpc().WithMessages(Signed, 1, TestPeers.PeerId(3).Bytes, [1], TestPeers.Identity(3)));

        Assert.That(deliveries, Is.EqualTo(new[] { new byte[] { 1 } }));
    }

    [Test]
    public async Task Publish_SignsOnAStrictSignTopicUnderAStrictNoSignRouter()
    {
        using PubsubRouter router = CreateRouter(PubsubSettings.SignaturePolicy.StrictNoSign);
        router.GetTopic(Signed, subscribe: false).SignaturePolicy = PubsubSettings.SignaturePolicy.StrictSign;
        List<Rpc> sent = await StartWithRemotePeer(router, Signed);

        router.Publish(Signed, [1]);
        await router.FlushOutboundAsync();

        Message message = sent.SelectMany(rpc => rpc.Publish).Single();
        Assert.Multiple(() =>
        {
            Assert.That(message.HasSignature && message.HasFrom && message.HasSeqno, Is.True);
            Assert.That(message.VerifySignature(PubsubSettings.SignaturePolicy.StrictSign), Is.True);
        });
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

    [Test]
    public void Validator_ReplacesVerifyMessageForItsTopicOnly()
    {
        using PubsubRouter router = CreateRouter(PubsubSettings.SignaturePolicy.StrictNoSign);
        List<string> routerValidated = [];
        List<string> deliveries = [];
        router.VerifyMessage = (_, message) =>
        {
            routerValidated.Add(message.Topic);
            return MessageValidity.Accepted;
        };
        ITopic validated = router.GetTopic(Unsigned);
        validated.Validator = (_, _) => MessageValidity.Rejected;
        validated.OnMessage += (_, _) => deliveries.Add(Unsigned);
        router.GetTopic(Signed).OnMessage += (_, _) => deliveries.Add(Signed);

        router.OnRpc(TestPeers.PeerId(1), RpcWith(UnsignedMessage(Unsigned, 1)));
        router.OnRpc(TestPeers.PeerId(2), RpcWith(UnsignedMessage(Signed, 1)));

        Assert.Multiple(() =>
        {
            Assert.That(routerValidated, Is.EqualTo(new[] { Signed }));
            Assert.That(deliveries, Is.EqualTo(new[] { Signed }));
        });
    }

    [Test]
    public void Validator_AcceptedMessageIsDeliveredAndForwarded()
    {
        using PubsubRouter router = CreateRouter(PubsubSettings.SignaturePolicy.StrictNoSign);
        router.VerifyMessage = (_, _) => MessageValidity.Rejected;
        ITopic topic = router.GetTopic(Unsigned);
        PeerId? source = null;
        topic.Validator = (peer, _) =>
        {
            source = peer;
            return MessageValidity.Accepted;
        };
        List<byte[]> deliveries = [];
        topic.OnMessage += (_, data) => deliveries.Add(data);
        List<Rpc> forwarded = ConnectForwardingPeer(router, Unsigned);

        router.OnRpc(TestPeers.PeerId(1), RpcWith(UnsignedMessage(Unsigned, 7)));

        Assert.Multiple(() =>
        {
            Assert.That(source, Is.EqualTo(TestPeers.PeerId(1)));
            Assert.That(deliveries, Is.EqualTo(new[] { new byte[] { 7 } }));
            Assert.That(forwarded.SelectMany(rpc => rpc.Publish).Select(m => m.Data.ToByteArray()), Is.EqualTo(new[] { new byte[] { 7 } }));
        });
    }

    [Test]
    public void Validator_RejectionPenalizesTheSourceWithoutDeliveryOrForwarding()
    {
        PubsubSettings settings = Settings(PubsubSettings.SignaturePolicy.StrictNoSign);
        settings.GraylistThreshold = -0.1;
        using PubsubRouter router = new(new PeerStore(), settings);
        ITopic topic = router.GetTopic(Unsigned);
        int validations = 0;
        topic.Validator = (_, _) =>
        {
            validations++;
            return MessageValidity.Rejected;
        };
        int deliveries = 0;
        topic.OnMessage += (_, _) => deliveries++;
        List<Rpc> forwarded = ConnectForwardingPeer(router, Unsigned);

        router.OnRpc(TestPeers.PeerId(1), RpcWith(UnsignedMessage(Unsigned, 1)));
        router.OnRpc(TestPeers.PeerId(1), RpcWith(UnsignedMessage(Unsigned, 2)));

        Assert.Multiple(() =>
        {
            Assert.That(validations, Is.EqualTo(1), "The rejection must graylist the source peer.");
            Assert.That(deliveries, Is.Zero);
            Assert.That(forwarded, Is.Empty);
        });
    }

    [Test]
    public void Validator_ThrowIsIgnoredAndTheRestOfTheFrameIsHandled()
    {
        using PubsubRouter router = CreateRouter(PubsubSettings.SignaturePolicy.StrictNoSign);
        ITopic failing = router.GetTopic(Unsigned);
        int validations = 0;
        failing.Validator = (_, _) =>
        {
            validations++;
            throw new InvalidOperationException("validator bug");
        };
        List<byte[]> deliveries = [];
        router.GetTopic(Signed).OnMessage += (_, data) => deliveries.Add(data);
        Rpc rpc = RpcWith(UnsignedMessage(Unsigned, 1));
        rpc.Publish.Add(UnsignedMessage(Signed, 2));

        router.OnRpc(TestPeers.PeerId(1), rpc);
        router.OnRpc(TestPeers.PeerId(1), RpcWith(UnsignedMessage(Unsigned, 1)));

        Assert.Multiple(() =>
        {
            Assert.That(deliveries, Is.EqualTo(new[] { new byte[] { 2 } }));
            Assert.That(validations, Is.EqualTo(1), "The ignored message ID must be cached.");
        });
    }

    [Test]
    public void Validator_DeferredVerdictCompletesThroughTheRouter()
    {
        using PubsubRouter router = CreateRouter(PubsubSettings.SignaturePolicy.StrictNoSign);
        ITopic topic = router.GetTopic(Unsigned);
        topic.Validator = (_, _) => MessageValidity.Deferred;
        Message? pending = null;
        TaskCompletionSource validationWork = new();
        router.OnDeferredMessage = (_, message) =>
        {
            pending = message;
            return validationWork.Task;
        };
        List<byte[]> deliveries = [];
        topic.OnMessage += (_, data) => deliveries.Add(data);

        router.OnRpc(TestPeers.PeerId(1), RpcWith(UnsignedMessage(Unsigned, 1)));
        Assert.That(deliveries, Is.Empty);

        Assert.That(router.CompleteValidation(pending!, MessageValidity.Accepted), Is.True);
        validationWork.SetResult();
        Assert.That(deliveries, Is.EqualTo(new[] { new byte[] { 1 } }));
    }

    [Test]
    public void Validator_ClearingRestoresVerifyMessage()
    {
        using PubsubRouter router = CreateRouter(PubsubSettings.SignaturePolicy.StrictNoSign);
        int routerValidations = 0;
        router.VerifyMessage = (_, _) =>
        {
            routerValidations++;
            return MessageValidity.Accepted;
        };
        ITopic topic = router.GetTopic(Unsigned);
        topic.Validator = (_, _) => MessageValidity.Rejected;
        int deliveries = 0;
        topic.OnMessage += (_, _) => deliveries++;

        topic.Validator = null;
        router.OnRpc(TestPeers.PeerId(1), RpcWith(UnsignedMessage(Unsigned, 1)));

        Assert.Multiple(() =>
        {
            Assert.That(routerValidations, Is.EqualTo(1));
            Assert.That(deliveries, Is.EqualTo(1));
        });
    }

    [Test]
    public void Validator_UnsubscribeReleasesPendingValidationsAndKeepsTheTopicConfiguration()
    {
        using PubsubRouter router = CreateRouter(PubsubSettings.SignaturePolicy.StrictSign);
        ITopic topic = router.GetTopic(Unsigned);
        topic.SignaturePolicy = PubsubSettings.SignaturePolicy.StrictNoSign;
        int validations = 0;
        MessageValidity verdict = MessageValidity.Deferred;
        topic.Validator = (_, _) =>
        {
            validations++;
            return verdict;
        };
        Message? pending = null;
        TaskCompletionSource validationWork = new();
        router.OnDeferredMessage = (_, message) =>
        {
            pending = message;
            return validationWork.Task;
        };
        List<byte[]> deliveries = [];
        topic.OnMessage += (_, data) => deliveries.Add(data);

        router.OnRpc(TestPeers.PeerId(1), RpcWith(UnsignedMessage(Unsigned, 1)));
        Assert.That(router.PendingValidationCount, Is.EqualTo(1));

        topic.Unsubscribe();
        Assert.Multiple(() =>
        {
            Assert.That(router.PendingValidationCount, Is.Zero);
            Assert.That(router.CompleteValidation(pending!, MessageValidity.Accepted), Is.False);
        });
        validationWork.SetResult();
        router.OnRpc(TestPeers.PeerId(1), RpcWith(UnsignedMessage(Unsigned, 2)));
        Assert.That(validations, Is.EqualTo(1), "An unsubscribed topic must not run its validator.");

        verdict = MessageValidity.Accepted;
        topic.Subscribe();
        router.OnRpc(TestPeers.PeerId(1), RpcWith(UnsignedMessage(Unsigned, 3)));
        Assert.Multiple(() =>
        {
            Assert.That(validations, Is.EqualTo(2));
            Assert.That(topic.SignaturePolicy, Is.EqualTo(PubsubSettings.SignaturePolicy.StrictNoSign));
            Assert.That(deliveries, Is.EqualTo(new[] { new byte[] { 3 } }));
        });
    }

    [Test]
    public async Task Publish_RunsTheTopicValidatorWithTheLocalPeer()
    {
        using PubsubRouter router = CreateRouter(PubsubSettings.SignaturePolicy.StrictNoSign);
        int routerValidations = 0;
        router.VerifyMessage = (_, _) =>
        {
            routerValidations++;
            return MessageValidity.Rejected;
        };
        ITopic topic = router.GetTopic(Unsigned, subscribe: false);
        List<(PeerId Source, byte Data)> validated = [];
        topic.Validator = (peer, message) =>
        {
            validated.Add((peer, message.Data[0]));
            return message.Data[0] == 1 ? MessageValidity.Accepted : MessageValidity.Rejected;
        };
        LocalPeerStub localPeer = new();
        List<Rpc> sent = await StartWithRemotePeer(router, localPeer, Unsigned);

        router.Publish(Unsigned, [1]);
        InvalidOperationException? rejected = Assert.Throws<InvalidOperationException>(() => router.Publish(Unsigned, [2]));
        await router.FlushOutboundAsync();

        Assert.Multiple(() =>
        {
            Assert.That(rejected!.Message, Does.Contain(nameof(MessageValidity.Rejected)));
            Assert.That(validated, Is.EqualTo(new[] { (localPeer.Identity.PeerId, (byte)1), (localPeer.Identity.PeerId, (byte)2) }));
            Assert.That(sent.SelectMany(rpc => rpc.Publish).Select(m => m.Data.ToByteArray()), Is.EqualTo(new[] { new byte[] { 1 } }));
            Assert.That(routerValidations, Is.Zero, "VerifyMessage does not run on publish.");
        });
    }

    [Test]
    public async Task Publish_DeferredVerdictThrows()
    {
        using PubsubRouter router = CreateRouter(PubsubSettings.SignaturePolicy.StrictNoSign);
        router.GetTopic(Unsigned, subscribe: false).Validator = (_, _) => MessageValidity.Deferred;
        List<Rpc> sent = await StartWithRemotePeer(router, Unsigned);

        Assert.Throws<InvalidOperationException>(() => router.Publish(Unsigned, [1]));
        await router.FlushOutboundAsync();

        Assert.That(sent.SelectMany(rpc => rpc.Publish), Is.Empty);
    }

    private static PubsubSettings Settings(PubsubSettings.SignaturePolicy policy) => new()
    {
        DefaultSignaturePolicy = policy,
        GetMessageId = message => new([.. message.Topic.Select(c => (byte)c), .. message.Data.ToByteArray()]),
    };

    private static PubsubRouter CreateRouter(PubsubSettings.SignaturePolicy policy = PubsubSettings.SignaturePolicy.StrictSign) =>
        new(new PeerStore(), Settings(policy));

    private static Task<List<Rpc>> StartWithRemotePeer(PubsubRouter router, params string[] topics) =>
        StartWithRemotePeer(router, new LocalPeerStub(), topics);

    private static async Task<List<Rpc>> StartWithRemotePeer(PubsubRouter router, LocalPeerStub localPeer, params string[] topics)
    {
        using CancellationTokenSource stopped = new();
        stopped.Cancel();
        await router.StartAsync(localPeer, stopped.Token);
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
