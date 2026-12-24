// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text;
using Libp2p.Protocols.KadDht.Integration;
using Libp2p.Protocols.KadDht.Kademlia;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Multiformats.Address;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Exceptions;
using Nethermind.Libp2p.Protocols;
using Nethermind.Libp2P.Protocols.KadDht.Dto;

namespace Libp2p.Protocols.KadDht.Network;

/// <summary>
/// Generic libp2p Kademlia message sender using the spec-compliant unified Message envelope.
/// All operations use the single /ipfs/kad/1.0.0 protocol with Message.Type dispatch.
/// </summary>
[Obsolete("Use DhtNode and the peer-bound KadDhtProtocol or IDhtMessageSender APIs.")]
public sealed class LibP2pKademliaMessageSender<TPublicKey, TNode> : IKademliaMessageSender<TPublicKey, TNode>, IDisposable, IAsyncDisposable
    where TPublicKey : notnull
    where TNode : class, IComparable<TNode>
{
    private readonly ILocalPeer _localPeer;
    private readonly KadDhtOptions _options;
    private readonly ILogger<LibP2pKademliaMessageSender<TPublicKey, TNode>> _logger;
    private readonly ConcurrentDictionary<TNode, ISession> _activeSessions = new();
    private readonly SemaphoreSlim _connectionSemaphore;
    private bool _disposed;

    public LibP2pKademliaMessageSender(ILocalPeer localPeer, ILoggerFactory? loggerFactory = null)
        : this(new KadDhtOptions(), localPeer, loggerFactory)
    {
    }

    public LibP2pKademliaMessageSender(KadDhtOptions options, ILocalPeer localPeer, ILoggerFactory? loggerFactory = null)
    {
        WirePeerPolicy.Validate(options);
        _options = options;
        ArgumentNullException.ThrowIfNull(localPeer);
        _localPeer = localPeer;

        var factory = loggerFactory ?? NullLoggerFactory.Instance;
        _logger = factory.CreateLogger<LibP2pKademliaMessageSender<TPublicKey, TNode>>();
        _connectionSemaphore = new SemaphoreSlim(Environment.ProcessorCount);
    }

    public async Task Ping(TNode receiver, CancellationToken token)
    {
        ThrowIfDisposed();
        // Kad-DHT PING is deprecated and must not be sent; probe the cached session with the ping protocol.
        // A cached session is not proof of a live connection, so a failed probe evicts it in WithSession.
        LivenessProbe.EnsureSupported(_localPeer);
        // This path reports liveness by completing rather than by a value, so a refusal must not escape.
        await WithSession(receiver, "liveness check", token, async session =>
        {
            // The deadline starts here, once the connection slot and the session are in hand. Starting
            // it earlier would charge the probe for time spent queueing behind other operations, and
            // an expiry before any ping was sent reads as a dead peer.
            using CancellationTokenSource operation = CancellationTokenSource.CreateLinkedTokenSource(token);
            operation.CancelAfter(LivenessProbe.DefaultTimeout);
            await LivenessProbe.ProbeWaitingForStreamAsync(
                session, LivenessProbe.DefaultTimeout, token, operation.Token,
                LivenessProbe.DeadlineExtender(operation, LivenessProbe.DefaultTimeout));
        });
    }

    public async Task<TNode[]> FindNeighbours(TNode receiver, TPublicKey target, CancellationToken token)
    {
        ThrowIfDisposed();
        TNode[] result = Array.Empty<TNode>();

        await WithSession(receiver, "FIND_NODE", token, async session =>
        {
            var request = MessageHelper.CreateFindNodeRequest(ConvertKeyToBytes(target));
            var response = await session
                .DialAsync<RequestResponseProtocol<Message, Message>, Message, Message>(request, token)
                .ConfigureAwait(false);

            var neighbours = new List<TNode>();
            foreach (var peer in new WirePeerPolicy(_options).ReadResponse(response, includeProviders: false).Closer)
            {
                if (typeof(TNode) == typeof(DhtNode)) neighbours.Add((TNode)(object)peer);
            }

            _logger.LogInformation("FIND_NODE returned {Count} neighbours from {Node}", neighbours.Count, receiver);
            result = neighbours.ToArray();
        });

        return result;
    }

    /// <summary>
    /// Store a value on a remote peer using the spec-compliant PUT_VALUE message.
    /// </summary>
    public async Task<bool> PutValue(TNode receiver, byte[] key, byte[] value,
        byte[]? signature = null, long? timestamp = null, byte[]? publisher = null,
        CancellationToken token = default)
    {
        ThrowIfDisposed();
        bool success = false;

        await WithSession(receiver, "PUT_VALUE", token, async session =>
        {
            var request = MessageHelper.CreatePutValueRequest(key, value,
                timestamp.HasValue
                    ? DateTimeOffset.FromUnixTimeSeconds(timestamp.Value).ToString("o")
                    : null);

            var response = await session
                .DialAsync<RequestResponseProtocol<Message, Message>, Message, Message>(request, token)
                .ConfigureAwait(false);

            // Per spec, a successful PUT echoes back the record
            success = response.Record is { } record && record.Key.Span.SequenceEqual(key) && record.Value.Span.SequenceEqual(value);
            if (success)
                _logger.LogInformation("PUT_VALUE completed to {Node}", receiver);
            else
                _logger.LogWarning("PUT_VALUE to {Node} returned no record echo", receiver);
        });

        return success;
    }

    /// <summary>
    /// Retrieve a value from a remote peer using the spec-compliant GET_VALUE message.
    /// </summary>
    public async Task<(bool found, byte[]? value, byte[]? signature, long timestamp, byte[]? publisher)> GetValue(
        TNode receiver, byte[] key, CancellationToken token = default)
    {
        ThrowIfDisposed();
        var result = (found: false, value: (byte[]?)null, signature: (byte[]?)null, timestamp: 0L, publisher: (byte[]?)null);

        await WithSession(receiver, "GET_VALUE", token, async session =>
        {
            var request = MessageHelper.CreateGetValueRequest(key);
            var response = await session
                .DialAsync<RequestResponseProtocol<Message, Message>, Message, Message>(request, token)
                .ConfigureAwait(false);

            if (response.Record != null && response.Record.Value != null && !response.Record.Value.IsEmpty && response.Record.Key.Span.SequenceEqual(key))
            {
                _logger.LogInformation("GET_VALUE found value from {Node}", receiver);
                long ts = 0;
                if (response.Record.HasTimeReceived && DateTimeOffset.TryParse(response.Record.TimeReceived, out var dto))
                    ts = dto.ToUnixTimeSeconds();

                result = (true, response.Record.Value.ToByteArray(), null, ts, null);
            }
            else
            {
                _logger.LogDebug("GET_VALUE from {Node}: value not found, got {CloserPeers} closer peers",
                    receiver, response.CloserPeers.Count);
            }
        });

        return result;
    }

    private async Task WithSession(TNode receiver, string operation, CancellationToken token, Func<ISession, Task> action)
    {
        var acquired = false;
        ISession? session = null;
        try
        {
            await _connectionSemaphore.WaitAsync(token).ConfigureAwait(false);
            acquired = true;

            _logger.LogDebug("{Operation} to {Node}", operation, receiver);

            session = await GetOrCreateSession(receiver, token).ConfigureAwait(false);
            if (session is null)
            {
                _logger.LogError("Failed to establish session with {Node} for {Operation}", receiver, operation);
                throw new InvalidOperationException($"Failed to establish session with {receiver}");
            }

            await action(session);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The caller gave up; that says nothing about the cached session.
            _logger.LogWarning("{Operation} to {Node} cancelled", operation, receiver);
            throw;
        }
        catch (ProtocolBusyException)
        {
            // We never got our own stream. The connection is fine and another ping is using it, so
            // dropping it here would destroy a healthy session over local contention.
            _logger.LogDebug("{Operation} to {Node} never got the stream; keeping the session", operation, receiver);
            throw;
        }
        catch (Exception ex)
        {
            // Any other failure, including InvalidOperationException and a closed connection surfacing as
            // OperationCanceledException, means the cached session cannot be trusted any more.
            if (session is not null)
            {
                _logger.LogError(ex, "{Operation} to {Node} failed: {Error}", operation, receiver, ex.Message);
                if (_activeSessions.TryRemove(new KeyValuePair<TNode, ISession>(receiver, session)))
                    await SafeDisconnectAsync(session, SessionCloseReason.ConnectionLost).ConfigureAwait(false);
            }
            throw;
        }
        finally
        {
            if (acquired) _connectionSemaphore.Release();
        }
    }

    private async Task<ISession?> GetOrCreateSession(TNode node, CancellationToken token)
    {
        if (_activeSessions.TryGetValue(node, out var existing))
        {
            if (!existing.Closed.IsCancellationRequested) return existing;
            if (_activeSessions.TryRemove(new KeyValuePair<TNode, ISession>(node, existing)))
                await SafeDisconnectAsync(existing).ConfigureAwait(false);
        }

        var multiaddress = GetMultiaddressForNode(node);
        if (multiaddress is null)
        {
            _logger.LogError("Cannot get multiaddress for node {Node}", node);
            return null;
        }

        try
        {
            var session = await _localPeer.DialAsync(multiaddress, token).ConfigureAwait(false);
            if (_activeSessions.TryAdd(node, session))
                return session;

            if (_activeSessions.TryGetValue(node, out var cached))
            {
                if (!ReferenceEquals(session, cached)) await SafeDisconnectAsync(session).ConfigureAwait(false);
                if (!cached.Closed.IsCancellationRequested) return cached;
                if (_activeSessions.TryRemove(new KeyValuePair<TNode, ISession>(node, cached)))
                    await SafeDisconnectAsync(cached).ConfigureAwait(false);
                return await GetOrCreateSession(node, token).ConfigureAwait(false);
            }
            return session;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create session to {Node}", node);
            return null;
        }
    }

    private static byte[] ConvertKeyToBytes(TPublicKey key) => key switch
    {
        byte[] bytes => bytes,
        ReadOnlyMemory<byte> rom => rom.ToArray(),
        // Send raw key bytes on the wire; the receiver hashes once to get the DHT key.
        PublicKey kadPublicKey => kadPublicKey.Bytes.ToArray(),
        ValueHash256 valueHash => valueHash.Bytes.ToArray(),
        _ => Encoding.UTF8.GetBytes(key.ToString() ?? string.Empty)
    };

    private Multiaddress? GetMultiaddressForNode(TNode node)
    {
        if (node is not DhtNode dhtNode) return null;

        foreach (var raw in dhtNode.Multiaddrs)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            try { return Multiaddress.Decode(raw); }
            catch { /* skip malformed */ }
        }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var (_, session) in _activeSessions.ToArray())
            await SafeDisconnectAsync(session).ConfigureAwait(false);

        _activeSessions.Clear();
        _connectionSemaphore.Dispose();
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
        GC.SuppressFinalize(this);
    }

    private async Task SafeDisconnectAsync(ISession session, SessionCloseReason reason = SessionCloseReason.LocalDisconnect)
    {
        try { await session.DisconnectAsync(reason).ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogWarning("Error disposing session: {Error}", ex.Message); }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}
