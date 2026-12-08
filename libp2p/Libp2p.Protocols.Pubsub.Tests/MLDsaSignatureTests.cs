// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Google.Protobuf;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Dto;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Libp2p.Protocols.Pubsub.Dto;

namespace Nethermind.Libp2p.Protocols.Pubsub.Tests;

[TestFixture]
public class MLDsaSignatureTests
{
    private static Message SignedMessage(Identity author)
    {
        Message message = new Rpc().WithMessages("signed", 7, author.PeerId.Bytes, [1, 2, 3], author).Publish[0];

        // over the wire and back
        return Message.Parser.ParseFrom(message.ToByteArray());
    }

    [Test]
    public void MessageSignedWithMLDsa_Verifies_AndCarriesTheKey()
    {
        Message message = SignedMessage(new Identity(keyType: KeyType.Pkcs8));

        Assert.That(message.VerifySignature(PubsubSettings.SignaturePolicy.StrictSign), Is.True);
        // the peer ID is a hash, so the key has to travel with the message
        Assert.That(message.Key.Length, Is.EqualTo(1979));
        Assert.That(message.Signature.Length, Is.EqualTo(3309));
    }

    [Test]
    public void ChangedData_IsRejected()
    {
        Message message = SignedMessage(new Identity(keyType: KeyType.Pkcs8));
        message.Data = ByteString.CopyFrom([1, 2, 4]);

        Assert.That(message.VerifySignature(PubsubSettings.SignaturePolicy.StrictSign), Is.False);
    }

    [Test]
    public void KeyOfAnotherPeer_IsRejected()
    {
        Message message = SignedMessage(new Identity(keyType: KeyType.Pkcs8));
        message.Key = SignedMessage(new Identity(keyType: KeyType.Pkcs8)).Key;

        Assert.That(message.VerifySignature(PubsubSettings.SignaturePolicy.StrictSign), Is.False);
    }

    [Test]
    public void MessageWithoutTheKey_IsRejected()
    {
        Message message = SignedMessage(new Identity(keyType: KeyType.Pkcs8));
        message.ClearKey();

        Assert.That(message.VerifySignature(PubsubSettings.SignaturePolicy.StrictSign), Is.False);
    }
}
