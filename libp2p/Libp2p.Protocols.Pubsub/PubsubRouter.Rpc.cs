// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Metrics;
using Nethermind.Libp2p.Protocols.Pubsub.Dto;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Text;

namespace Nethermind.Libp2p.Protocols.Pubsub;

public partial class PubsubRouter : IRoutingStateContainer, IDisposable
{
    private readonly int _maxIncomingEntries;
    private readonly long _maxIncomingBytes;
    private readonly int _maxIncomingEntriesPerPeer;
    private readonly long _maxIncomingBytesPerPeer;
    private int _incomingEntries;
    private long _incomingBytes;
    private static readonly Counter<long> IncomingSkips = Libp2pMetrics.Meter.CreateCounter<long>("libp2p.pubsub.incoming.skipped");
    internal (int Entries, long Bytes) IncomingUsage { get { lock (this) return (_incomingEntries, _incomingBytes); } }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal async Task OnRpcAsync(PeerId peerId, Rpc rpc, string? protocolId = null, bool isFirstRpc = true, CancellationToken token = default)
    {
        long reservedBytes = 0;
        bool reserved = false;
        string? skipReason = null;
        PubsubPeer? admittedPeer = null;
        CancellationToken peerLifetime = default;
        List<PendingValidation> deferredMessages = [];
        try
        {
            // GetMessageId is supplied by the host and can be expensive: Ethereum beacon gossip
            // decompresses Snappy and hashes the uncompressed payload, up to 10 MiB. Running it
            // under the router lock stalls every other peer and the heartbeat. Admit the RPC under
            // a short lock, calculate outside it, then take the lock again to update state. The
            // admission check keeps stopped routers, graylisted peers and unwanted topics away
            // from the calculation; authoritative checks run under the second lock.
            Message[] interestedMessages = [];
            if (rpc.Publish.Count != 0)
            {
                lock (this)
                {
                    if (_stopped.IsCancellationRequested)
                    {
                        return;
                    }

                    bool admitted = IsDirectPeer(peerId) || !ShouldGraylistPeer(peerId);
                    peerState.TryGetValue(peerId, out admittedPeer);
                    peerLifetime = admittedPeer?.TokenSource.Token ?? default;
                    if (admitted && admittedPeer?.Terminal != true && rpc.Publish.Any(message => IsLocallySubscribed(message.Topic)))
                    {
                        long bytes = rpc.CalculateSize();
                        // A connected peer's share is charged across all of its streams, so one peer
                        // cannot hold the router-wide budget by opening many inbound streams. A peer
                        // holding nothing always gets one RPC, up to MaxRpcBytes, so a share smaller than
                        // a maximum-size RPC cannot block it; the share bounds its additional concurrent RPCs.
                        if (_incomingEntries >= _maxIncomingEntries || bytes > _maxIncomingBytes - _incomingBytes)
                        {
                            skipReason = "capacity";
                        }
                        else if (admittedPeer is not null && admittedPeer.IncomingEntries != 0 &&
                            (admittedPeer.IncomingEntries >= _maxIncomingEntriesPerPeer || bytes > _maxIncomingBytesPerPeer - admittedPeer.IncomingBytes))
                        {
                            skipReason = "peer-capacity";
                        }
                        else
                        {
                            _incomingEntries++;
                            _incomingBytes += bytes;
                            if (admittedPeer is not null)
                            {
                                admittedPeer.IncomingEntries++;
                                admittedPeer.IncomingBytes += bytes;
                            }
                            reserved = true;
                            reservedBytes = bytes;
                            interestedMessages = rpc.Publish.Where(message => IsLocallySubscribed(message.Topic)).ToArray();
                        }
                        if (skipReason is not null)
                        {
                            // The peer delivered publishes this router chose not to process. A local capacity
                            // decision must not become a broken-promise penalty, as with MessageValidity.Throttled.
                            _iwantPromises.Clear(peerId);
                        }
                    }
                }
                if (skipReason is not null)
                {
                    IncomingSkips.Add(1, new KeyValuePair<string, object?>("reason", skipReason));
                }
            }

            MessageId[]? publishIds = null;
            if (interestedMessages.Length != 0)
            {
                // The router lock used to serialize these calculations. Bound them explicitly now
                // that it does not, so the transient memory does not scale with peer count.
                using CancellationTokenSource admission = CancellationTokenSource.CreateLinkedTokenSource(
                    token, _stopped.Token, peerLifetime);
                await _messageIdCalculations.WaitAsync(admission.Token).ConfigureAwait(false);
                try
                {
                    lock (this)
                    {
                        if (admission.IsCancellationRequested || admittedPeer?.Terminal == true ||
                            (admittedPeer is not null && (!peerState.TryGetValue(peerId, out PubsubPeer? current) || !ReferenceEquals(current, admittedPeer)))) return;
                        if (!IsDirectPeer(peerId) && ShouldGraylistPeer(peerId)) return;
                        interestedMessages = interestedMessages.Where(message => IsLocallySubscribed(message.Topic)).ToArray();
                    }
                    publishIds = ComputeMessageIds(interestedMessages);
                }
                finally
                {
                    _messageIdCalculations.Release();
                }
            }

            ConcurrentDictionary<PeerId, Rpc> peerMessages = new();
            Dictionary<PeerId, Rpc> idontwantMessages = [];
            List<(string Topic, PeerId PeerId, byte[] Data)> receivedMessages = [];
            List<(string Topic, PeerId PeerId, PartialMessage Message)> receivedPartialMessages = [];
            try
            {
                lock (this)
                {
                    if (_stopped.IsCancellationRequested || token.IsCancellationRequested || admittedPeer?.Terminal == true ||
                        (admittedPeer is not null && (!peerState.TryGetValue(peerId, out PubsubPeer? current) || !ReferenceEquals(current, admittedPeer)))) return;

                    RemoveExpiredPendingValidations();

                    // Gossipsub v1.1: every RPC from a peer scored below GraylistThreshold is
                    // ignored, not only its messages. Direct peers are exempt from scoring.
                    bool isDirectPeer = IsDirectPeer(peerId);
                    if (ShouldIgnoreRpc(peerId, isDirectPeer))
                    {
                        return;
                    }

                    // Penalties can cross the threshold within an RPC. Recheck before later
                    // handlers, without recomputing the score when no penalty was recorded.
                    if (HandleExtensions(peerId, rpc, protocolId, isFirstRpc) && ShouldIgnoreRpc(peerId, isDirectPeer))
                    {
                        return;
                    }

                    // A sender that was already connected when the RPC was admitted must still be
                    // the same PubsubPeer: it can disconnect while the ids are calculated, and a
                    // reconnection must not inherit that work. A sender not yet known then is let
                    // through without that check, which is the usual case and keeps a peer that
                    // becomes known during the calculation from losing this RPC.
                    if (publishIds is not null && (admittedPeer is null ||
                        (peerState.TryGetValue(peerId, out PubsubPeer? sender) && ReferenceEquals(sender, admittedPeer))))
                    {
                        if (HandleNewMessages(peerId, interestedMessages, publishIds, peerMessages, idontwantMessages, receivedMessages, deferredMessages) &&
                            ShouldIgnoreRpc(peerId, isDirectPeer))
                        {
                            return;
                        }
                    }

                    if (rpc.Subscriptions.Count != 0)
                    {
                        HandleSubscriptions(peerId, rpc.Subscriptions);
                    }

                    if (rpc.Partial is not null)
                    {
                        if (HandlePartialMessage(peerId, rpc.Partial, protocolId, receivedPartialMessages) && ShouldIgnoreRpc(peerId, isDirectPeer))
                        {
                            return;
                        }
                    }

                    if (rpc.Control is not null)
                    {
                        if (rpc.Control.Graft.Count != 0)
                        {
                            if (HandleGraft(peerId, rpc.Control.Graft, peerMessages) && ShouldIgnoreRpc(peerId, isDirectPeer))
                            {
                                return;
                            }
                        }

                        if (rpc.Control.Prune.Count != 0)
                        {
                            HandlePrune(peerId, rpc.Control.Prune, peerMessages);
                        }

                        if (rpc.Control.Ihave.Count != 0)
                        {
                            HandleIhave(peerId, rpc.Control.Ihave, peerMessages);
                        }

                        if (rpc.Control.Iwant.Count != 0)
                        {
                            HandleIwant(peerId, rpc.Control.Iwant, peerMessages);
                        }

                        if (rpc.Control.Idontwant.Count != 0)
                        {
                            HandleIdontwant(peerId, rpc.Control.Idontwant);
                        }
                    }
                }
            }
            finally
            {
                try
                {
                    DispatchMessages(receivedMessages, receivedPartialMessages, idontwantMessages, peerMessages);
                }
                finally
                {
                    DispatchDeferredMessages(deferredMessages);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || _stopped.IsCancellationRequested ||
            peerLifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Exception while processing RPC");
        }
        finally
        {
            if (reserved)
            {
                lock (this)
                {
                    _incomingEntries--;
                    _incomingBytes -= reservedBytes;
                    if (admittedPeer is not null)
                    {
                        admittedPeer.IncomingEntries--;
                        admittedPeer.IncomingBytes -= reservedBytes;
                    }
                }
            }
        }
    }

    private bool ShouldIgnoreRpc(PeerId peerId, bool isDirectPeer)
    {
        if (peerState.GetValueOrDefault(peerId)?.Terminal == true) return true;
        if (!isDirectPeer && ShouldGraylistPeer(peerId))
        {
            logger?.LogDebug("Ignoring RPC from graylisted peer {peerId}", peerId);
            return true;
        }

        return false;
    }

    private void DispatchDeferredMessages(List<PendingValidation> deferredMessages)
    {
        foreach (PendingValidation pending in deferredMessages)
        {
            Func<PeerId, Message, Task>? callback = OnDeferredMessage;
            if (callback is null)
            {
                RemovePendingValidation(pending);
                continue;
            }

            try
            {
                lock (this)
                {
                    if (_stopped.IsCancellationRequested ||
                        !_pendingValidations.TryGetValue(pending.Id, out PendingValidation? current) ||
                        !ReferenceEquals(current, pending))
                    {
                        continue;
                    }

                    DateTimeOffset now = _timeProvider.GetUtcNow();
                    if (pending.ExpiresAt <= now)
                    {
                        _pendingValidations.Remove(pending.Id);
                        _pendingValidationBytes -= pending.Size;
                        continue;
                    }

                    if (!TryGetPendingValidationExpiry(now, out DateTimeOffset expiresAt))
                    {
                        throw new ArgumentOutOfRangeException(nameof(PubsubSettings.PendingValidationTimeout));
                    }
                    pending.ExpiresAt = expiresAt;
                }

                Task validation = callback(pending.Source, pending.Original);
                ArgumentNullException.ThrowIfNull(validation);
                _ = ObserveDeferredValidation(validation, new WeakReference<PendingValidation>(pending), pending.Snapshot.Topic);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Deferred pubsub validator failed for topic {topic}", pending.Snapshot.Topic);
                RemovePendingValidation(pending);
            }
        }
    }

    private void RemovePendingValidation(PendingValidation pending)
    {
        lock (this)
        {
            if (_pendingValidations.TryGetValue(pending.Id, out PendingValidation? current) && ReferenceEquals(current, pending))
            {
                _pendingValidations.Remove(pending.Id);
                _pendingValidationBytes -= pending.Size;
            }
        }
    }

    private bool TryGetPendingValidationExpiry(DateTimeOffset now, out DateTimeOffset expiresAt)
    {
        TimeSpan timeout = _settings.PendingValidationTimeout;
        if (timeout <= TimeSpan.Zero || timeout > DateTimeOffset.MaxValue - now)
        {
            expiresAt = default;
            return false;
        }

        expiresAt = now.Add(timeout);
        return true;
    }

    private async Task ObserveDeferredValidation(Task validation, WeakReference<PendingValidation> pendingReference, string topic)
    {
        try
        {
            await validation.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (validation.IsCanceled)
        {
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Deferred pubsub validator failed for topic {topic}", topic);
        }
        finally
        {
            if (pendingReference.TryGetTarget(out PendingValidation? pending))
            {
                RemovePendingValidation(pending);
            }
        }
    }

    /// <summary>
    /// Completes a message for which <see cref="VerifyMessage"/> or a topic's
    /// <see cref="ITopic.Validator"/> returned <see cref="MessageValidity.Deferred"/>. The exact message instance passed to the
    /// validator is required, so a late completion cannot finish a replacement with the same ID.
    /// Returns false if it was not pending, expired, its topic was unsubscribed,
    /// or it was changed after validation began.
    /// </summary>
    public bool CompleteValidation(Message message, MessageValidity validity)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (validity is MessageValidity.Deferred || !Enum.IsDefined(validity))
        {
            throw new ArgumentOutOfRangeException(nameof(validity));
        }

        ConcurrentDictionary<PeerId, Rpc> peerMessages = new();
        List<(string Topic, PeerId PeerId, byte[] Data)> receivedMessages = [];
        lock (this)
        {
            if (_stopped.IsCancellationRequested)
            {
                return false;
            }

            RemoveExpiredPendingValidations();
            KeyValuePair<MessageId, PendingValidation> entry = _pendingValidations.FirstOrDefault(
                pair => ReferenceEquals(pair.Value.Original, message));
            PendingValidation? pending = entry.Value;
            if (pending is null)
            {
                return false;
            }

            _pendingValidations.Remove(entry.Key);
            _pendingValidationBytes -= pending.Size;
            if (!IsLocallySubscribed(pending.Snapshot.Topic) || !message.Equals(pending.Snapshot))
            {
                return false;
            }

            switch (validity)
            {
                case MessageValidity.Accepted:
                    AcceptMessage(entry.Key, pending.Snapshot, pending.Source, peerMessages, receivedMessages);
                    break;
                case MessageValidity.Rejected:
                    _limboMessageCache.Add(entry.Key);
                    RecordMessageDelivery(pending.Source, pending.Id, pending.Snapshot.Topic, false);
                    break;
                case MessageValidity.Ignored:
                    _limboMessageCache.Add(entry.Key);
                    break;
            }
        }

        DispatchMessages(receivedMessages, null, null, peerMessages);
        return true;
    }

    private void RemoveExpiredPendingValidations()
    {
        if (_pendingValidations.Count == 0)
        {
            return;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        foreach (MessageId messageId in _pendingValidations
            .Where(pair => pair.Value.ExpiresAt <= now)
            .Select(pair => pair.Key).ToArray())
        {
            _pendingValidationBytes -= _pendingValidations[messageId].Size;
            _pendingValidations.Remove(messageId);
        }
    }

    private void DispatchMessages(List<(string Topic, PeerId PeerId, byte[] Data)> receivedMessages,
        List<(string Topic, PeerId PeerId, PartialMessage Message)>? receivedPartialMessages,
        Dictionary<PeerId, Rpc>? idontwantMessages, ConcurrentDictionary<PeerId, Rpc> peerMessages)
    {
        if (idontwantMessages is not null)
        {
            foreach ((PeerId recipient, Rpc idontwant) in idontwantMessages)
            {
                peerState.GetValueOrDefault(recipient)?.Send(idontwant);
            }
        }

        SendSharingPublishedMessages(peerMessages);

        foreach ((string topic, PeerId receivedFrom, byte[] data) in receivedMessages)
        {
            if (topicState.TryGetValue(topic, out Topic? topicSubscribers))
            {
                topicSubscribers.Deliver(receivedFrom, data);
            }

            Action<string, PeerId, byte[]>? onMessage = OnMessage;
            if (onMessage is null)
            {
                continue;
            }

            foreach (Action<string, PeerId, byte[]> handler in Delegate.EnumerateInvocationList(onMessage))
            {
                try
                {
                    handler(topic, receivedFrom, data);
                }
                catch (Exception ex)
                {
                    LogSubscriberError(ex, topic);
                }
            }
        }

        if (receivedPartialMessages is null)
        {
            return;
        }

        foreach ((string topic, PeerId receivedFrom, PartialMessage message) in receivedPartialMessages)
        {
            if (topicState.TryGetValue(topic, out Topic? topicSubscribers))
            {
                topicSubscribers.DeliverPartial(receivedFrom, message);
            }

            Action<string, PeerId, PartialMessage>? onPartialMessage = OnPartialMessage;
            if (onPartialMessage is null)
            {
                continue;
            }

            foreach (Action<string, PeerId, PartialMessage> handler in Delegate.EnumerateInvocationList(onPartialMessage))
            {
                try
                {
                    handler(topic, receivedFrom, message);
                }
                catch (Exception ex)
                {
                    LogSubscriberError(ex, topic);
                }
            }
        }
    }

    // A forwarded message usually goes to several peers in otherwise empty RPCs. Those RPCs serialize
    // to the same bytes, so each distinct list of message instances is serialized once for all of them.
    private void SendSharingPublishedMessages(ConcurrentDictionary<PeerId, Rpc> peerMessages)
    {
        Dictionary<Rpc, SharedFrame>? sharedFrames = null;
        foreach (KeyValuePair<PeerId, Rpc> peerMessage in peerMessages)
        {
            if (!peerState.TryGetValue(peerMessage.Key, out PubsubPeer? peer))
            {
                continue;
            }

            Rpc rpc = peerMessage.Value;
            if (peerMessages.Count == 1 || rpc.Subscriptions.Count != 0 || rpc.Control is not null || rpc.Partial is not null)
            {
                peer.Send(rpc);
                continue;
            }

            sharedFrames ??= new(PublishedMessagesComparer.Instance);
            if (!sharedFrames.TryGetValue(rpc, out SharedFrame? frame))
            {
                frame = new SharedFrame(rpc);
                sharedFrames.Add(rpc, frame);
            }
            peer.SendShared(frame);
        }
    }

    private sealed class PublishedMessagesComparer : IEqualityComparer<Rpc>
    {
        public static readonly PublishedMessagesComparer Instance = new();

        public bool Equals(Rpc? x, Rpc? y)
        {
            if (x is null || y is null || x.Publish.Count != y.Publish.Count)
            {
                return ReferenceEquals(x, y);
            }

            for (int i = 0; i < x.Publish.Count; i++)
            {
                if (!ReferenceEquals(x.Publish[i], y.Publish[i]))
                {
                    return false;
                }
            }

            return true;
        }

        public int GetHashCode(Rpc rpc)
        {
            HashCode hash = new();
            for (int i = 0; i < rpc.Publish.Count; i++)
            {
                hash.Add(RuntimeHelpers.GetHashCode(rpc.Publish[i]));
            }

            return hash.ToHashCode();
        }
    }

    internal void LogSubscriberError(Exception ex, string topic)
        => logger?.LogWarning(ex, "Pubsub message subscriber failed for topic {topic}", topic);

    /// <returns><see langword="true"/> if a behavior penalty was applied to the peer.</returns>
    private bool HandleExtensions(PeerId peerId, Rpc rpc, string? protocolId, bool isFirstRpc)
    {
        if (!peerState.TryGetValue(peerId, out PubsubPeer? peer))
        {
            return false;
        }

        ControlExtensions? extensions = rpc.Control?.Extensions;
        if (protocolId is null ? !peer.SupportsExtensions : protocolId != GossipsubProtocolVersionV13)
        {
            if (extensions is not null)
            {
                logger?.LogDebug("Ignoring Gossipsub v1.3 extensions from {peerId} on {protocol}", peerId, peer.Protocol);
            }

            return false;
        }

        if (!isFirstRpc && extensions is not null)
        {
            ApplyBehaviorPenalty(peerId, 1.0);
            logger?.LogDebug("Ignoring repeated Gossipsub v1.3 extensions from {peerId}", peerId);
            return true;
        }
        if (isFirstRpc && extensions?.PartialMessages == true)
        {
            peer.SupportsPartialMessagesExtension = true;
        }

        return false;
    }

    /// <returns><see langword="true"/> if a behavior penalty was applied to the peer.</returns>
    private bool HandlePartialMessage(PeerId peerId, PartialMessagesExtension partialMessage, string? protocolId, List<(string Topic, PeerId PeerId, PartialMessage Message)> receivedPartialMessages)
    {
        if (!_settings.EnablePartialMessages ||
            protocolId is not null && protocolId != GossipsubProtocolVersionV13 ||
            !peerState.TryGetValue(peerId, out PubsubPeer? peer) ||
            !peer.SupportsPartialMessagesExtension)
        {
            return false;
        }

        if (!partialMessage.HasTopicID ||
            !partialMessage.HasGroupID ||
            (!partialMessage.HasPartialMessage && !partialMessage.HasPartsMetadata))
        {
            logger?.LogDebug("Ignoring an incomplete Partial Messages extension payload from {peerId}", peerId);
            return false;
        }

        if (!TryDecodeTopicId(partialMessage.TopicID, out string topicId))
        {
            logger?.LogDebug("Ignoring a Partial Messages extension payload with a non-UTF-8 topic from {peerId}", peerId);
            return false;
        }

        topicState.TryGetValue(topicId, out Topic? topic);
        if (partialMessage.HasPartialMessage && topic?.RequestsPartialMessages is not true)
        {
            // SubOpts have no acknowledgement. A peer may still be acting on a prior request.
            bool penalized = topic?.HasRequestedPartialMessages is not true;
            if (penalized)
            {
                ApplyBehaviorPenalty(peerId, 1.0);
            }
            logger?.LogDebug("Ignoring unsolicited partial data from {peerId} for topic {topicId}", peerId, topicId);
            return penalized;
        }

        if (topic?.IsSubscribed is not true || !topic.SupportsSendingPartialMessages)
        {
            return false;
        }

        receivedPartialMessages.Add((
            topicId,
            peerId,
            new PartialMessage(
                topicId,
                partialMessage.GroupID.ToByteArray(),
                partialMessage.HasPartialMessage ? partialMessage.PartialMessage.ToByteArray() : null,
                partialMessage.HasPartsMetadata ? partialMessage.PartsMetadata.ToByteArray() : null)));
        return false;
    }

    private MessageId[] ComputeMessageIds(IReadOnlyList<Message> messages)
    {
        MessageId[] ids = new MessageId[messages.Count];
        for (int i = 0; i < ids.Length; i++)
        {
            ids[i] = _settings.GetMessageId(messages[i]);
        }

        return ids;
    }

    private bool IsKnownMessage(MessageId messageId) =>
        _pendingValidations.ContainsKey(messageId) || _limboMessageCache.Contains(messageId) || _seenMessages.Contains(messageId);

    /// <returns><see langword="true"/> if an invalid message delivery was recorded.</returns>
    private bool HandleNewMessages(PeerId peerId, IReadOnlyList<Message> messages, MessageId[] messageIds,
        ConcurrentDictionary<PeerId, Rpc> peerMessages,
        Dictionary<PeerId, Rpc> idontwantMessages, List<(string Topic, PeerId PeerId, byte[] Data)> receivedMessages,
        List<PendingValidation> deferredMessages)
    {
        if (logger?.IsEnabled(LogLevel.Trace) is true)
        {
            int knownMessages = messageIds.Count(IsKnownMessage);
            logger?.LogTrace($"Messages received: {messages.Count}, already known: {knownMessages}. All: {string.Join(",", messageIds)}.");
        }
        else
        {
            logger?.LogDebug($"Messages received: {messages.Count}");
        }

        bool penalized = false;
        for (int i = 0; i < messages.Count; i++)
        {
            Message message = messages[i];
            // Interest may change while host-supplied message IDs are computed outside the lock.
            if (!topicState.TryGetValue(message.Topic, out Topic? topic) || !topic.IsSubscribed)
            {
                continue;
            }
            MessageId messageId = messageIds[i];
            if (IsKnownMessage(messageId))
            {
                continue;
            }

            if (!message.VerifySignature(topic.SignaturePolicy ?? _settings.DefaultSignaturePolicy))
            {
                // An unauthenticated copy can share the application message ID of a valid message.
                // It also cannot fulfill an IWANT promise.
                RecordMessageDelivery(peerId, messageId, message.Topic, false);
                penalized = true;
                continue;
            }

            Func<PeerId, Message, MessageValidity>? verify = topic.Validator ?? VerifyMessage;
            Message? authenticated = verify is null ? null : message.Clone();
            MessageValidity validity;
            try
            {
                validity = verify?.Invoke(peerId, message) ?? MessageValidity.Accepted;
            }
            catch (Exception ex)
            {
                // A failing validator must not drop the rest of the frame, which can carry other topics.
                logger?.LogWarning(ex, "Pubsub validator failed for topic {topic}", authenticated?.Topic ?? message.Topic);
                validity = MessageValidity.Ignored;
            }
            // A synchronous validator can unsubscribe from inside its callback.
            if (!IsLocallySubscribed(authenticated?.Topic ?? message.Topic))
            {
                continue;
            }
            if (authenticated is not null && !message.Equals(authenticated))
            {
                logger?.LogWarning("Pubsub validator changed a message after authentication for topic {topic}", authenticated.Topic);
                continue;
            }

            Message validated = authenticated ?? message;
            switch (validity)
            {
                case MessageValidity.Rejected:
                    _limboMessageCache.Add(messageId);
                    _iwantPromises.Fulfill(messageId);
                    RecordMessageDelivery(peerId, messageId, validated.Topic, false);
                    penalized = true;
                    continue;
                case MessageValidity.Ignored:
                    _limboMessageCache.Add(messageId);
                    _iwantPromises.Fulfill(messageId);
                    continue;
                case MessageValidity.Throttled:
                    _iwantPromises.Clear(peerId);
                    continue;
            }

            if (validity == MessageValidity.Deferred)
            {
                // The peer delivered an authenticated message, even if local capacity drops it.
                _iwantPromises.Fulfill(messageId);
                if (OnDeferredMessage is null)
                {
                    logger?.LogDebug("Dropping deferred pubsub message for topic {topic}: no deferred validator is registered", validated.Topic);
                    continue;
                }

                int size = validated.CalculateSize();
                // Local saturation can affect an honest peer, so it is not scored as invalid delivery.
                if (_pendingValidations.Count >= _settings.MaxPendingValidationMessages)
                {
                    logger?.LogDebug("Dropping deferred pubsub message for topic {topic} from {peerId}: pending validation count limit reached", validated.Topic, peerId);
                    continue;
                }
                if (size > _settings.MaxPendingValidationBytes - _pendingValidationBytes)
                {
                    logger?.LogDebug("Dropping deferred pubsub message for topic {topic} from {peerId}: pending validation byte limit reached", validated.Topic, peerId);
                    continue;
                }

                if (!TryGetPendingValidationExpiry(_timeProvider.GetUtcNow(), out DateTimeOffset expiresAt))
                {
                    logger?.LogDebug("Dropping deferred pubsub message for topic {topic}: pending validation timeout is invalid", validated.Topic);
                    continue;
                }

                PendingValidation pending = new(messageId, message, validated, peerId, size) { ExpiresAt = expiresAt };
                _pendingValidations.Add(messageId, pending);
                _pendingValidationBytes += size;
                // Announced once here, before validation starts, so mesh peers stop sending copies
                // while it runs. Acceptance does not announce it again.
                AddIdontwantMessages(validated, messageId, peerId, idontwantMessages);
                deferredMessages.Add(pending);
                continue;
            }

            if (validity != MessageValidity.Accepted)
            {
                continue;
            }

            AddIdontwantMessages(validated, messageId, peerId, idontwantMessages);
            AcceptMessage(messageId, validated, peerId, peerMessages, receivedMessages);
        }

        return penalized;
    }

    private void AcceptMessage(MessageId messageId, Message message, PeerId peerId, ConcurrentDictionary<PeerId, Rpc> peerMessages,
        List<(string Topic, PeerId PeerId, byte[] Data)> receivedMessages)
    {
        if (!IsLocallySubscribed(message.Topic))
        {
            return;
        }
        _seenMessages.Add(messageId);
        _messageCache.Put(messageId, message);
        _iwantPromises.Fulfill(messageId);
        RecordMessageDelivery(peerId, messageId, message.Topic, true);

        PeerId author = new(message.From.ToArray());
        receivedMessages.Add((message.Topic, peerId, message.Data.ToByteArray()));

        foreach (PeerId directPeerId in GetDirectPeersForTopic(message.Topic))
        {
            if (directPeerId != author && directPeerId != peerId && ShouldSendFullMessage(directPeerId, message.Topic, messageId))
            {
                peerMessages.GetOrAdd(directPeerId, _ => new Rpc()).Publish.Add(message);
            }
        }

        if (fPeers.TryGetValue(message.Topic, out HashSet<PeerId>? topicPeers))
        {
            foreach (PeerId peer in topicPeers)
            {
                if (peer == author || peer == peerId || IsDirectPeer(peer))
                {
                    continue;
                }
                if (ShouldSendFullMessage(peer, message.Topic, messageId))
                {
                    peerMessages.GetOrAdd(peer, _ => new Rpc()).Publish.Add(message);
                }
            }
        }
        if (mesh.TryGetValue(message.Topic, out topicPeers))
        {
            foreach (PeerId peer in topicPeers)
            {
                if (peer == author || peer == peerId || IsDirectPeer(peer))
                {
                    continue;
                }

                // Only forward to peers above publish threshold (Gossipsub v1.1)
                if (GetPeerScore(peer) >= _settings.PublishThreshold && ShouldSendFullMessage(peer, message.Topic, messageId))
                {
                    peerMessages.GetOrAdd(peer, _ => new Rpc()).Publish.Add(message);
                }
            }
        }
    }
    private void AddIdontwantMessages(Message message, MessageId messageId, PeerId? source,
        Dictionary<PeerId, Rpc> idontwantMessages)
    {
        // Do not amplify a message ID across the mesh.
        if (!mesh.TryGetValue(message.Topic, out HashSet<PeerId>? meshPeers) ||
            message.Data.Length < _settings.IdontwantMessageThreshold ||
            message.Data.Length < (long)meshPeers.Count * (messageId.Bytes.Length + 16))
        {
            return;
        }

        ByteString idBytes = ByteString.CopyFrom(messageId.Bytes);
        bool requestsPartialMessages = topicState.TryGetValue(message.Topic, out Topic? topic) && topic.RequestsPartialMessages;
        foreach (PeerId meshPeerId in meshPeers)
        {
            if (meshPeerId == source ||
                !peerState.TryGetValue(meshPeerId, out PubsubPeer? meshPeer) ||
                meshPeer.Protocol < PubsubPeer.PubsubProtocol.GossipsubV12 ||
                (requestsPartialMessages && meshPeer.SupportsSendingPartialMessages(message.Topic)))
            {
                continue;
            }

            if (idontwantMessages.TryGetValue(meshPeerId, out Rpc? idontwant) &&
                idontwant.Control.Idontwant[^1].MessageIDs.Count < _settings.MaxIdontwantLength)
            {
                idontwant.Control.Idontwant[^1].MessageIDs.Add(idBytes);
                continue;
            }

            if (!meshPeer.Control.TryReserveIdontwantAttempt(_settings.MaxIdontwantMessages))
            {
                continue;
            }

            if (idontwant is null)
            {
                idontwant = new Rpc { Control = new ControlMessage() };
                idontwantMessages.Add(meshPeerId, idontwant);
            }
            idontwant.Control.Idontwant.Add(new ControlIDontWant { MessageIDs = { idBytes } });
        }
    }

    private static bool TryDecodeTopicId(ByteString topicIdBytes, out string topicId)
    {
        try
        {
            topicId = StrictUtf8.GetString(topicIdBytes.Span);
            return true;
        }
        catch (DecoderFallbackException)
        {
            topicId = string.Empty;
            return false;
        }
    }

    private void HandleSubscriptions(PeerId peerId, IEnumerable<Rpc.Types.SubOpts> subscriptions)
    {
        if (!peerState.TryGetValue(peerId, out PubsubPeer? state))
        {
            return;
        }

        foreach (Rpc.Types.SubOpts sub in subscriptions)
        {
            if (!sub.Subscribe)
            {
                RemoveRemoteSubscription(state, sub.Topicid);
                continue;
            }

            if (!TryAddRemoteSubscription(state, sub.Topicid, out string retainedTopic))
            {
                continue;
            }
            if (_settings.EnablePartialMessages && state.SupportsPartialMessagesExtension)
            {
                state.UpdatePartialMessagesSubscription(retainedTopic, sub.RequestsPartial, sub.SupportsSendingPartial);
            }
        }
    }

    /// <returns><see langword="true"/> if a behavior penalty was applied to the peer.</returns>
    private bool HandleGraft(PeerId peerId, IEnumerable<ControlGraft> grafts, ConcurrentDictionary<PeerId, Rpc> peerMessages)
    {
        bool penalized = false;
        foreach (ControlGraft? graft in grafts)
        {
            if (IsDirectPeer(peerId))
            {
                logger?.LogWarning("Rejecting GRAFT from direct peer {peerId} for topic {topic}", peerId, graft.TopicID);
                peerMessages.GetOrAdd(peerId, _ => new Rpc())
                    .Ensure(r => r.Control.Prune)
                    .Add(CreatePrune(peerId, graft.TopicID, _settings.PruneBackoff));
                continue;
            }

            if (topicState.GetValueOrDefault(graft.TopicID)?.IsSubscribed is not true ||
                !mesh.TryGetValue(graft.TopicID, out HashSet<PeerId>? topicMesh))
            {
                logger?.LogDebug("Ignoring GRAFT from {peerId} for inactive topic {topic}", peerId, graft.TopicID);
                continue;
            }

            // Check if peer is in backoff period
            if (peerState.TryGetValue(peerId, out PubsubPeer? state))
            {
                if (state.Backoff.TryGetValue(graft.TopicID, out DateTime backoffUntil) && backoffUntil > _timeProvider.GetUtcNow().UtcDateTime)
                {
                    // Peer grafting during backoff - apply behavioral penalty and auto-prune
                    logger?.LogDebug("Peer {peerId} attempted GRAFT during backoff for topic {topic}", peerId, graft.TopicID);
                    ApplyBehaviorPenalty(peerId, 1.0);
                    penalized = true;
                    if (topicMesh.Remove(peerId))
                    {
                        RecordPeerLeaveMesh(peerId, graft.TopicID);
                    }
                    RefreshBackoff(peerId, graft.TopicID, LocalBackoff(_settings.PruneBackoff));

                    peerMessages.GetOrAdd(peerId, _ => new Rpc())
                        .Ensure(r => r.Control.Prune)
                        .Add(CreatePrune(peerId, graft.TopicID, _settings.PruneBackoff));
                    continue;
                }
            }

            if (GetPeerScore(peerId) < 0)
            {
                if (topicMesh.Remove(peerId))
                {
                    RecordPeerLeaveMesh(peerId, graft.TopicID);
                }
                RefreshBackoff(peerId, graft.TopicID, LocalBackoff(_settings.PruneBackoff));
                peerMessages.GetOrAdd(peerId, _ => new Rpc())
                    .Ensure(r => r.Control.Prune)
                    .Add(CreatePrune(peerId, graft.TopicID, _settings.PruneBackoff));
                continue;
            }

            int highestDegree = _settings.HighestDegree;
            if (!topicMesh.Contains(peerId) && topicMesh.Count >= highestDegree &&
                (highestDegree <= 0 || !IsOutbound(peerId)))
            {
                ControlPrune prune = CreatePrune(peerId, graft.TopicID, _settings.PruneBackoff);
                RefreshBackoff(peerId, graft.TopicID, LocalBackoff(_settings.PruneBackoff));

                if (peerState.TryGetValue(peerId, out PubsubPeer? peerData) && peerData.SupportsPeerExchange)
                {
                    // Only provide PX if peer score is above threshold
                    if (GetPeerScore(peerId) >= _settings.AcceptPXThreshold)
                    {
                        prune.Peers.AddRange(topicMesh.ToArray()
                            .Where(pid => GetPeerScore(pid) >= 0)  // Only exchange non-negative scoring peers
                            .Select(pid => (PeerId: pid, Record: _peerStore.TryGetPeerInfo(pid, out var info) ? info.SignedPeerRecord : null))
                            .Where(pid => pid.Record is not null)
                            .Select(pid => new PeerInfo
                            {
                                PeerID = ByteString.CopyFrom(pid.PeerId.Bytes),
                                SignedPeerRecord = pid.Record,
                            }));
                    }
                }

                peerMessages.GetOrAdd(peerId, _ => new Rpc())
                    .Ensure(r => r.Control.Prune)
                    .Add(prune);
            }
            else
            {
                if (!topicMesh.Contains(peerId))
                {
                    if (!peerState.TryGetValue(peerId, out PubsubPeer? graftPeer) || !graftPeer.IsGossipSub ||
                        !TryAddRemoteSubscription(graftPeer, graft.TopicID, out _))
                    {
                        peerMessages.GetOrAdd(peerId, _ => new Rpc())
                            .Ensure(r => r.Control.Prune)
                            .Add(CreatePrune(peerId, graft.TopicID, _settings.PruneBackoff));
                        continue;
                    }

                    topicMesh.Add(peerId);
                    RecordPeerJoinMesh(peerId, graft.TopicID);  // Track for scoring
                }
            }
        }

        return penalized;
    }

    private void HandlePrune(PeerId peerId, IEnumerable<ControlPrune> prunes, ConcurrentDictionary<PeerId, Rpc> peerMessages)
    {
        HashSet<PeerId> exchanged = [];
        foreach (ControlPrune? prune in prunes)
        {
            if (topicState.GetValueOrDefault(prune.TopicID)?.IsSubscribed is true &&
                mesh.TryGetValue(prune.TopicID, out HashSet<PeerId>? topicMesh) &&
                topicMesh.Contains(peerId))
            {
                topicMesh.Remove(peerId);
                RecordPeerLeaveMesh(peerId, prune.TopicID);  // Track for scoring (P1 and P3b)
                RefreshBackoff(peerId, prune.TopicID, ReceivedBackoff(prune.Backoff));

                // Handle PX (Peer Exchange) only if peer score is above threshold
                if (prune.Peers.Count > 0 && GetPeerScore(peerId) >= _settings.AcceptPXThreshold)
                {
                    logger?.LogDebug("Received {count} peer(s) via PX from {peerId} for topic {topic}", prune.Peers.Count, peerId, prune.TopicID);

                    PeerInfo[] peers = [.. prune.Peers];
                    if (peers.Length > _settings.PrunePeers)
                    {
                        Random.Shared.Shuffle(peers);
                        peers = peers[..Math.Max(0, _settings.PrunePeers)];
                    }

                    foreach (PeerInfo peer in peers)
                    {
                        DiscoverExchangedPeer(peer, exchanged);
                    }
                }
            }
        }
    }

    /// <remarks>
    /// The signed record is optional in gossipsub v1.1 peer exchange. A record is only
    /// stored when its signer is the advertised peer. Without one, the peer is dialed
    /// only if the store already has its addresses.
    /// </remarks>
    private void DiscoverExchangedPeer(PeerInfo exchanged, HashSet<PeerId> seen)
    {
        if (exchanged.PeerID.IsEmpty) return;
        PeerId peerId = new(exchanged.PeerID.ToByteArray());
        if (!seen.Add(peerId)) return;

        if (!exchanged.SignedPeerRecord.IsEmpty)
        {
            if (RecordSigner(exchanged.SignedPeerRecord) == peerId) _peerStore.Discover(exchanged.SignedPeerRecord);
            return;
        }

        if (peerId == localPeer?.Identity.PeerId || peerState.ContainsKey(peerId)) return;
        if (_peerStore.TryGetPeerInfo(peerId, out var known) && known.Addresses is { Count: > 0 } addrs)
        {
            _onNewPeer?.Invoke([.. addrs]);
        }
    }

    private static PeerId? RecordSigner(ByteString signedPeerRecord)
    {
        try
        {
            Core.Dto.SignedEnvelope envelope = Core.Dto.SignedEnvelope.Parser.ParseFrom(signedPeerRecord);
            return new PeerId(Core.Dto.PublicKeyDecoder.Decode(envelope.PublicKey));
        }
        catch (Exception e) when (e is InvalidProtocolBufferException or Core.Exceptions.Libp2pException)
        {
            return null;
        }
    }

    private void HandleIhave(PeerId peerId, IEnumerable<ControlIHave> ihaves, ConcurrentDictionary<PeerId, Rpc> peerMessages)
    {
        if (GetPeerScore(peerId) < _settings.GossipThreshold || !peerState.TryGetValue(peerId, out PubsubPeer? peer) || !peer.IsGossipSub)
        {
            return;
        }

        PeerControlState control = peer.Control;
        // A single RPC can batch one IHAVE envelope per topic.
        if (!control.TryAcceptIHave(_settings.MaxIHaveMessages) || control.IHaveRequested >= _settings.MaxIHaveLength)
        {
            return;
        }

        HashSet<MessageId> messageIds = [];
        // Both caches use the system clock, so one read serves every ID of the RPC.
        DateTimeOffset now = _seenMessages.Now;
        var pending = _pendingValidations.GetAlternateLookup<ReadOnlySpan<byte>>();
        foreach (ControlIHave ihave in ihaves)
        {
            if (!mesh.ContainsKey(ihave.TopicID))
            {
                continue;
            }

            int advertised = Math.Min(ihave.MessageIDs.Count, _settings.MaxIHaveLength);
            for (int i = 0; i < advertised; i++)
            {
                ByteString idBytes = ihave.MessageIDs[i];
                ReadOnlySpan<byte> id = idBytes.Span;
                if (_seenMessages.Contains(id, now) ||
                    pending.ContainsKey(id) ||
                    _limboMessageCache.Contains(id, now))
                {
                    continue;
                }

                messageIds.Add(new MessageId(id.ToArray()));
                if (messageIds.Count == _settings.MaxIHaveLength)
                {
                    break;
                }
            }

            if (messageIds.Count == _settings.MaxIHaveLength)
            {
                break;
            }
        }

        int requested = control.ReserveIHaveRequests(messageIds.Count, _settings.MaxIHaveLength);
        if (requested == 0)
        {
            return;
        }

        MessageId[] selected = SampleMessageIds(messageIds, requested);
        ControlIWant iwant = new();
        iwant.MessageIDs.AddRange(selected.Select(messageId => ByteString.CopyFrom(messageId.Bytes)));
        peerMessages.GetOrAdd(peerId, _ => new Rpc())
            .Ensure(r => r.Control.Iwant)
            .Add(iwant);
    }

    private void HandleIwant(PeerId peerId, IEnumerable<ControlIWant> iwants, ConcurrentDictionary<PeerId, Rpc> peerMessages)
    {
        if (GetPeerScore(peerId) < _settings.GossipThreshold || !peerState.TryGetValue(peerId, out PubsubPeer? peer) || !peer.IsGossipSub)
        {
            return;
        }

        PeerControlState control = peer.Control;
        // The cached message found while reading the IDs is kept, so it is looked up once. Every listed ID
        // counts toward the limit, whether it is cached or repeated, so the limit bounds the work of one RPC.
        Dictionary<MessageId, Message> requested = [];
        int read = 0;
        foreach (ControlIWant iwant in iwants)
        {
            if (!control.TryAcceptIwant(_settings.MaxIwantMessages))
            {
                break;
            }

            for (int i = 0; i < iwant.MessageIDs.Count && read < _settings.MaxIwantLength; i++, read++)
            {
                if (_messageCache.TryGet(iwant.MessageIDs[i].Span, out MessageId cachedId, out Message cachedMessage))
                {
                    requested.TryAdd(cachedId, cachedMessage);
                }
            }

            if (read >= _settings.MaxIwantLength)
            {
                break;
            }
        }

        List<Message> messages = [];
        long responseBytes = 0;
        foreach ((MessageId messageId, Message message) in requested)
        {
            if (peer.Control.IsUnwanted(messageId))
            {
                continue;
            }

            int messageSize = message.CalculateSize();
            int serializedMessageSize = CodedOutputStream.ComputeTagSize(Rpc.PublishFieldNumber)
                + CodedOutputStream.ComputeLengthSize(messageSize)
                + messageSize;
            if (responseBytes + serializedMessageSize > _settings.MaxIwantResponseBytes)
            {
                continue;
            }

            if (control.TryReserveIwantResponseAttempt(messageId, heartbeatTick, _settings.mcache_len, _settings.GossipRetransmission, _settings.MaxIwantLength))
            {
                messages.Add(message);
                responseBytes += serializedMessageSize;
            }
        }
        if (messages.Any())
        {
            peerMessages.GetOrAdd(peerId, _ => new Rpc())
               .Publish.AddRange(messages);
        }
    }

    private void HandleIdontwant(PeerId peerId, IEnumerable<ControlIDontWant> idontwants)
    {
        if (!peerState.TryGetValue(peerId, out PubsubPeer? peer) || peer.Protocol < PubsubPeer.PubsubProtocol.GossipsubV12)
        {
            return;
        }

        PeerControlState control = peer.Control;
        int maxUnwanted = (int)Math.Min(
            (long)_settings.MaxIdontwantMessages * _settings.MaxIdontwantLength * _settings.IdontwantTtlHeartbeats,
            int.MaxValue);
        foreach (ControlIDontWant idontwant in idontwants)
        {
            if (!control.TryAcceptIdontwant(_settings.MaxIdontwantMessages))
            {
                break;
            }

            int unwantedIds = Math.Min(idontwant.MessageIDs.Count, _settings.MaxIdontwantLength);
            for (int i = 0; i < unwantedIds; i++)
            {
                control.AddUnwanted(idontwant.MessageIDs[i].Span, heartbeatTick + _settings.IdontwantTtlHeartbeats, maxUnwanted);
            }
        }
    }

    private bool IsUnwantedBy(PeerId peerId, MessageId messageId) =>
        peerState.TryGetValue(peerId, out PubsubPeer? peer) && peer.Control.IsUnwanted(messageId);

    private static MessageId[] SampleMessageIds(IEnumerable<MessageId> messageIds, int count)
    {
        List<MessageId> sample = new(count);
        int candidates = 0;
        foreach (MessageId messageId in messageIds)
        {
            candidates++;
            if (sample.Count < count)
            {
                sample.Add(messageId);
                continue;
            }

            int replacementIndex = Random.Shared.Next(candidates);
            if (replacementIndex < count)
            {
                sample[replacementIndex] = messageId;
            }
        }

        return sample.ToArray();
    }
}
