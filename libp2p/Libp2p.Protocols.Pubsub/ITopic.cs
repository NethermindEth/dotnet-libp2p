// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Google.Protobuf;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.Pubsub.Dto;

namespace Nethermind.Libp2p.Protocols.Pubsub;

public interface ITopic
{
    event Action<PeerId, byte[]>? OnMessage;

    void Publish(byte[] bytes);
    void Publish(IMessage msg) => Publish(msg.ToByteArray());

    bool IsSubscribed { get; }
    void Subscribe();
    void Unsubscribe();

    /// <summary>
    /// Signature policy for this topic's published and received messages. When null,
    /// <see cref="PubsubSettings.DefaultSignaturePolicy"/> applies. StrictNoSign requires a custom
    /// <see cref="PubsubSettings.GetMessageId"/>.
    /// </summary>
    PubsubSettings.SignaturePolicy? SignaturePolicy { get; set; }

    /// <summary>
    /// Validates this topic's received messages in place of <see cref="PubsubRouter.VerifyMessage"/>,
    /// with the same verdicts and rules, including <see cref="MessageValidity.Deferred"/>. When null,
    /// <see cref="PubsubRouter.VerifyMessage"/> applies. It also checks local messages before
    /// <see cref="Publish(byte[])"/> sends them, with the local peer as source; any verdict other
    /// than <see cref="MessageValidity.Accepted"/> makes the publish throw. Publish cannot wait for
    /// <see cref="PubsubRouter.CompleteValidation"/>, so a validator that defers must return a final
    /// verdict when the source is the local peer. Publish calls it on the caller's thread, so it must
    /// be thread safe. A validator that throws on a received message is logged as a warning and counts
    /// as <see cref="MessageValidity.Ignored"/>, so its message ID is cached; on publish the exception
    /// reaches the caller.
    /// </summary>
    Func<PeerId, Message, MessageValidity>? Validator { get; set; }
}
