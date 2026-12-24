// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Multiformats.Address;
using Nethermind.Libp2p.Core.Dto;
using System.Diagnostics;

namespace Nethermind.Libp2p.Core;

public interface ITransportContext
{
    ILocalPeer Peer { get; }
    /// <summary>Scope shared by listeners whose inbound TCP connections share an allowance.</summary>
    object ConnectionAdmissionScope => this;
    PeerResourceLimits ResourceLimits => PeerResourceLimits.Default;
    TimeProvider Clock => TimeProvider.System;
    /// <summary>Publishes the address this listener serves, replacing one already published.</summary>
    void ListenerReady(Multiaddress addr);

    /// <summary>Reports that the listener is bound, without publishing an address for it yet.</summary>
    /// <remarks>
    /// For a listener that is bound but not yet usable, so startup is not held on it while nothing
    /// is advertised that a peer would fail to reach: a secure WebSocket listener has no certificate
    /// until issuance finishes, and every handshake to it fails until then. Follow it with
    /// <see cref="ListenerReady"/> once the listener can serve. The default publishes immediately,
    /// which is right for a listener that is usable as soon as it is bound.
    /// </remarks>
    void ListenerBound(Multiaddress addr) => ListenerReady(addr);
    /// <summary>Reports that the listener is unbound. Accepted connections remain owned by the transport until ListenAsync returns.</summary>
    /// <remarks>Legacy transports may omit this notification; their listen task must finish before peer disposal completes.</remarks>
    void ListenerStopped() { }
    INewConnectionContext CreateConnection();
    Activity? Activity { get; }
}

public interface IContextState
{
    string Id { get; }
    State State { get; }
}

public interface IConnectionContext : ITransportContext, IChannelFactory, IContextState
{
    /// <summary>Direction of the underlying transport connection, regardless of who opened this stream.</summary>
    ConnectionDirection Direction => ConnectionDirection.Unknown;
    /// <summary>Lifetime of the connection. Legacy contexts may omit lifetime notifications.</summary>
    CancellationToken Token => CancellationToken.None;
    UpgradeOptions? UpgradeOptions { get; }
    Task DisconnectAsync();
    /// <summary>Disconnects for the given reason. The default implementation ignores the reason.</summary>
    /// <remarks>See <see cref="ISession.DisconnectAsync(SessionCloseReason)"/>.</remarks>
    Task DisconnectAsync(SessionCloseReason reason) => DisconnectAsync();
    INewSessionContext UpgradeToSession();
}

public interface ISessionContext : IConnectionContext
{
    Task DialAsync<TProtocol>() where TProtocol : ISessionProtocol;
    Task DialAsync(ISessionProtocol protocol);

    /// <summary>Dials a nested session protocol with explicit cancellation.</summary>
    /// <param name="token">Cancels the queued request or signals cancellation to the running invocation. Pass the current invocation's token to propagate cancellation.</param>
    /// <remarks>Legacy implementations only cancel the wait after dialing starts; override to forward cancellation to the invocation.</remarks>
    async Task DialAsync<TProtocol>(CancellationToken token) where TProtocol : ISessionProtocol
    {
        token.ThrowIfCancellationRequested();
        await DialAsync<TProtocol>().WaitAsync(token);
    }

    /// <summary>Dials a nested protocol instance with explicit cancellation.</summary>
    /// <param name="protocol">The protocol instance to negotiate.</param>
    /// <param name="token">Cancels the queued request or signals cancellation to the running invocation. Pass the current invocation's token to propagate cancellation.</param>
    /// <remarks>Legacy implementations only cancel the wait after dialing starts; override to forward cancellation to the invocation.</remarks>
    async Task DialAsync(ISessionProtocol protocol, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await DialAsync(protocol).WaitAsync(token);
    }

    /// <summary>Dials a session protocol without a request payload and returns its response.</summary>
    /// <param name="token">Cancels the queued request or signals cancellation to the running invocation.</param>
    /// <remarks>The default implementation does not support typed responses. Implementations must override this method to return protocol results.</remarks>
    /// <exception cref="NotSupportedException">The session implementation does not support typed responses.</exception>
    Task<TResponse> DialAsync<TProtocol, TResponse>(CancellationToken token = default) where TProtocol : ISessionProtocol<TResponse>
        => Task.FromException<TResponse>(new NotSupportedException("This session does not support typed protocol responses."));

    /// <summary>Dials a nested session protocol with a request and returns its response.</summary>
    /// <param name="request">The request passed to the protocol.</param>
    /// <param name="token">Cancels the queued request or signals cancellation to the running invocation. Pass the current invocation's token to propagate cancellation.</param>
    Task<TResponse> DialAsync<TProtocol, TRequest, TResponse>(TRequest request, CancellationToken token = default) where TProtocol : ISessionProtocol<TRequest, TResponse>;
}


public interface INewConnectionContext : IDisposable, IChannelFactory, IContextState
{
    ILocalPeer Peer { get; }
    CancellationToken Token { get; }
    /// <summary>Completes after owned protocol upgrades stop, following disposal.</summary>
    Task Completion => Task.CompletedTask;
    /// <summary>Disconnects an established connection only if it has had no application operations for the given interval.</summary>
    /// <remarks>Legacy contexts without idle tracking remain ineligible for eviction.</remarks>
    bool TryDisconnectIfIdle(TimeSpan idleTimeout) => false;
    INewSessionContext UpgradeToSession();
    Activity? Activity { get; }
}

public interface INewSessionContext : IDisposable, INewConnectionContext
{
    /// <summary>Outbound stream requests for the muxer. Blocks the enumerating thread while the queue is empty.</summary>
    [Obsolete("Blocks a thread for the life of the connection. Use DialRequestsAsync.")]
    IEnumerable<UpgradeOptions> DialRequests { get; }

    /// <summary>Outbound stream requests for the muxer. Waits for the next request without holding a thread.</summary>
    /// <remarks>Ends with <see cref="OperationCanceledException"/> when the session disconnects. The default adapts
    /// <see cref="DialRequests"/> for contexts that only implement it, and blocks like it.</remarks>
#pragma warning disable CS0618
    IAsyncEnumerable<UpgradeOptions> DialRequestsAsync => DialRequests.ToAsyncEnumerable();
#pragma warning restore CS0618
}

public class State
{
    internal Lock PeerRecordLock { get; } = new();
    private ulong? _verifiedPeerRecordSequence;
    public Multiaddress? LocalAddress { get; set; }
    public Multiaddress? RemoteAddress { get; set; }
    public PublicKey? RemotePublicKey { get; set; }
    public PeerId? RemotePeerId => RemoteAddress?.GetPeerId();

    /// <summary>Highest signed peer record sequence verified for this session's remote peer.</summary>
    public ulong? VerifiedPeerRecordSequence
    {
        get
        {
            lock (PeerRecordLock) return _verifiedPeerRecordSequence;
        }
    }

    /// <summary>Records a verified sequence and returns the highest sequence known to this session after the update.</summary>
    public ulong RecordVerifiedPeerRecordSequence(ulong sequence)
    {
        lock (PeerRecordLock)
        {
            if (_verifiedPeerRecordSequence is null || sequence > _verifiedPeerRecordSequence)
            {
                _verifiedPeerRecordSequence = sequence;
            }
            return _verifiedPeerRecordSequence.Value;
        }
    }

    /// <summary>
    /// Largest write the layer below carries as a single unit, when it has such a size. A secure
    /// channel that packs each write into one record sets this so the layer above can size its
    /// frames to fit, instead of every frame spilling into a second record. Larger writes are
    /// still accepted; they are just split further down.
    /// </summary>
    public int? PreferredWriteSize { get; set; }
}
