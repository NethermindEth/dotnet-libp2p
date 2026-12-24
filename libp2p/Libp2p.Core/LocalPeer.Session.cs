// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Multiformats.Address;
using Nethermind.Libp2p.Core.Exceptions;
using Nethermind.Libp2p.Core.Metrics;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Nethermind.Libp2p.Core;

public partial class LocalPeer
{
    public class Session(LocalPeer peer, Activity? activity = null) : ISession
    {
        private static int SessionIdCounter;
        private PendingDial? _pendingDial;

        internal Session(LocalPeer peer, Activity? activity, PendingDial pendingDial) : this(peer, activity)
        {
            _pendingDial = pendingDial;
        }

        public string Id { get; } = Interlocked.Increment(ref SessionIdCounter).ToString();
        public State State { get; } = new();
        public ConnectionDirection Direction { get; internal set; }
        public Multiaddress? LocalAddress => State.LocalAddress;
        public Activity? Activity { get; } = activity;

        public Multiaddress RemoteAddress => State.RemoteAddress ?? throw new Libp2pException("Session contains uninitialized remote address.");
        public PeerId RemotePeerId => State.RemotePeerId ?? throw new Libp2pException("Session contains uninitialized remote peer id.");
        public bool IsInitialized => Connected.IsCompletedSuccessfully;
        public CancellationToken Closed => ConnectionToken;
        public SessionCloseReason CloseReason => _closeReason;

        private readonly System.Threading.Channels.Channel<UpgradeOptions> SubDialRequests =
            System.Threading.Channels.Channel.CreateUnbounded<UpgradeOptions>();
        internal int QueuedRequestCount => SubDialRequests.Reader.Count;

        /// <inheritdoc />
        public async Task DialAsync<TProtocol>(CancellationToken token = default) where TProtocol : ISessionProtocol
        {
            await DialAsyncCore(peer.GetProtocolInstance<TProtocol>(), null, token);
        }

        /// <summary>
        /// Dials a specific protocol instance on this session.
        /// </summary>
        /// <param name="protocol">The protocol instance to negotiate over this session.</param>
        /// <param name="token">Cancels the queued request or signals cancellation to the running stream invocation.</param>
        /// <returns>A task that completes when the dial request has been handled.</returns>
        public async Task DialAsync(ISessionProtocol protocol, CancellationToken token = default)
        {
            await DialAsyncCore(protocol, null, token);
        }

        /// <inheritdoc />
        public async Task<TResponse> DialAsync<TProtocol, TResponse>(CancellationToken token = default) where TProtocol : ISessionProtocol<TResponse>
        {
            object? result = await DialAsyncCore(peer.GetProtocolInstance<TProtocol>(), null, token);
            return (TResponse)result!;
        }

        /// <inheritdoc />
        public async Task<TResponse> DialAsync<TProtocol, TRequest, TResponse>(TRequest request, CancellationToken token = default) where TProtocol : ISessionProtocol<TRequest, TResponse>
        {
            object? result = await DialAsyncCore(peer.GetProtocolInstance<TProtocol>(), request, token);
            return (TResponse)result!;
        }

        /// <inheritdoc />
        public async Task<TResponse> DialAsync<TRequest, TResponse>(ISessionProtocol<TRequest, TResponse> protocol, TRequest request, CancellationToken token = default)
        {
            object? result = await DialAsyncCore(protocol, request, token);
            return (TResponse)result!;
        }

        private async Task<object?> DialAsyncCore(IProtocol? protocol, object? argument, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            CancellationToken connectionToken = ConnectionToken;
            connectionToken.ThrowIfCancellationRequested();

            // Taken before the request is queued, so a refused stream is never requested and the
            // remote never negotiates it. A protocol checking this inside its own DialAsync would
            // run only after multistream had already selected it.
            IDisposable? outboundAllowance = null;
            if (protocol is IOutboundStreamLimited limited)
            {
                outboundAllowance = limited.TryAcquireOutboundStream(peer, State.RemotePeerId);
                if (outboundAllowance is null)
                {
                    throw new ProtocolBusyException(limited.DescribeOutboundRefusal(State.RemotePeerId));
                }
            }

            try
            {
                TaskCompletionSource<object?> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
                using CancellationTokenRegistration registration = token.Register(() => tcs.TrySetCanceled(token));
                using CancellationTokenRegistration connectionRegistration = connectionToken.Register(() => tcs.TrySetCanceled(connectionToken));
                lock (_lifecycleLock)
                {
                    if (_idleEviction || _disconnection is not null) throw new OperationCanceledException(connectionToken);
                    token.ThrowIfCancellationRequested();
                    connectionToken.ThrowIfCancellationRequested();
                    // Publish before releasing the lock: disconnect sets _disconnection under
                    // this lock, rejecting later dials before draining the queue outside the lock.
                    SubDialRequests.Writer.TryWrite(new UpgradeOptions()
                    {
                        CompletionSource = tcs,
                        SelectedProtocol = protocol,
                        Argument = argument,
                        CancellationToken = token
                    });
                    _applicationOperations++;
                }
                try { return await tcs.Task; }
                finally { lock (_lifecycleLock) EndApplicationOperation(); }
            }
            finally
            {
                outboundAllowance?.Dispose();
            }
        }


        private CancellationTokenSource connectionTokenSource = new();
        private readonly Lock _lifecycleLock = new();
        private TaskCompletionSource? _disconnection;
        private volatile SessionCloseReason _closeReason;
        private bool _connectionCounted;
        private bool _sessionCounted;
        private PeerId? _retainedPeerId;

        private ITimer? _deadline;
        private int _deadlineStage;
        private bool _deadlineExpired;
        private bool _inboundInitializationAcquired;
        private readonly HashSet<Task> _upgrades = [];
        private int _applicationOperations;
        private long _idleSince;
        private bool _idleEviction;

        // Called with the lifecycle lock held, including synchronous upgrade failures.
        private void EndApplicationOperation()
        {
            if (--_applicationOperations == 0 && Connected.IsCompletedSuccessfully)
                _idleSince = peer.Clock.GetTimestamp();
        }

        internal bool TryDisconnectIfIdle(TimeSpan idleTimeout)
        {
            if (idleTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(idleTimeout));
            lock (_lifecycleLock)
            {
                if (_idleEviction || _disconnection is not null || !Connected.IsCompletedSuccessfully || _applicationOperations != 0 ||
                    peer.Clock.GetElapsedTime(_idleSince, peer.Clock.GetTimestamp()) < idleTimeout)
                    return false;
                // Claim eviction before releasing the lock: no new application work may race admission.
                _idleEviction = true;
            }
            ObserveLateFailure(DisconnectAsync(SessionCloseReason.IdleEviction));
            return true;
        }

        internal void StartUpgradeDeadline()
        {
            lock (_lifecycleLock)
            {
                if (_deadlineStage != 0 || _disconnection is not null) return;
                SetDeadline(1, peer.ResourceLimits.InboundUpgradeTimeout);
            }
        }

        // Called with the lifecycle lock held. Stale callbacks cannot expire the next stage.
        private void SetDeadline(int stage, TimeSpan timeout)
        {
            _deadline?.Dispose();
            _deadlineStage = stage;
            _deadline = peer.Clock.CreateTimer(_ =>
            {
                lock (_lifecycleLock)
                {
                    if (_deadlineStage != stage || _disconnection is not null) return;
                    _deadlineExpired = true;
                }
                try { Libp2pMetrics.DeadlinesExpired.Add(1, new KeyValuePair<string, object?>("stage", stage == 1 ? "upgrade" : "initialization")); }
                finally { ObserveLateFailure(DisconnectAsync(SessionCloseReason.ConnectionLost)); }
            }, null, timeout, Timeout.InfiniteTimeSpan);
        }

        internal bool TryBeginInitialization(bool isListener)
        {
            lock (_lifecycleLock)
            {
                if (_deadlineExpired || _disconnection is not null) throw new OperationCanceledException(ConnectionToken);
                if (_deadlineStage == 2) return true;
                if (isListener)
                {
                    if (Interlocked.Increment(ref peer._inboundInitializations) > peer.ResourceLimits.MaxConcurrentInitializations)
                    {
                        Interlocked.Decrement(ref peer._inboundInitializations);
                        return false;
                    }
                    _inboundInitializationAcquired = true;
                }
                // Locally requested sessions keep their deadline without consuming inbound admission.
                SetDeadline(2, peer.ResourceLimits.InitializationTimeout);
                return true;
            }
        }

        internal void EndInitialization()
        {
            lock (_lifecycleLock)
            {
                if (!_inboundInitializationAcquired) return;
                _inboundInitializationAcquired = false;
                Interlocked.Decrement(ref peer._inboundInitializations);
            }
        }

        internal Task RunUpgrade(IChannel channel, Func<Task> run, bool isApplicationStream = false)
        {
            TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            bool closed;
            lock (_lifecycleLock)
            {
                closed = _disconnection is not null || _deadlineExpired || _idleEviction;
                if (!closed)
                {
                    _upgrades.Add(completion.Task);
                    if (isApplicationStream) _applicationOperations++;
                }
            }
            if (closed) return RejectAsync();
            Task task;
            try { task = run(); }
            catch
            {
                lock (_lifecycleLock)
                {
                    _upgrades.Remove(completion.Task);
                    if (isApplicationStream) EndApplicationOperation();
                }
                completion.TrySetResult();
                throw;
            }
            _ = FinishAsync(task);
            return task;

            async Task RejectAsync()
            {
                await channel.AbortAsync();
                throw new ChannelClosedException();
            }

            async Task FinishAsync(Task work)
            {
                await work.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                lock (_lifecycleLock)
                {
                    _upgrades.Remove(completion.Task);
                    if (isApplicationStream) EndApplicationOperation();
                }
                completion.TrySetResult();
            }
        }

        internal async Task DrainUpgradesAsync()
        {
            while (true)
            {
                Task[] pending;
                lock (_lifecycleLock) pending = [.. _upgrades];
                if (pending.Length == 0) return;
                await Task.WhenAll(pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        internal void RegisterConnection()
        {
            lock (_lifecycleLock)
            {
                if (_deadlineExpired || _disconnection is not null) throw new OperationCanceledException(ConnectionToken);
                if (_connectionCounted) return;
                peer._connections.Add(this);
                _connectionCounted = true;
                Libp2pMetrics.ConnectionsOpened.Add(1);
                Libp2pMetrics.ConnectionsActive.Add(1);
            }
        }

        internal void RegisterSession()
        {
            lock (_lifecycleLock)
            {
                if (_deadlineExpired || _disconnection is not null) throw new OperationCanceledException(ConnectionToken);
                if (_sessionCounted) return;
                peer._connections.Add(this);
                PeerId remotePeerId = State.RemotePeerId ?? throw new Libp2pException("Session contains uninitialized remote peer id.");
                peer._peerStore?.Retain(remotePeerId);
                _retainedPeerId = remotePeerId;
                _sessionCounted = true;
                Libp2pMetrics.SessionsOpened.Add(1);
                Libp2pMetrics.SessionsActive.Add(1);
            }
        }

        internal bool TrySetConnected()
        {
            lock (peer.Sessions)
                lock (_lifecycleLock)
                {
                    // A transport can finish setup after the shared dial expires but before its own token is canceled.
                    if (peer._disposal is not null || _disconnection is not null || _deadlineExpired ||
                        DuplicateSessionFailure is not null || _pendingDial?.ConnectionCancellation.IsCancellationRequested == true) return false;
                    _deadlineStage = 3;
                    _deadline?.Dispose();
                    _deadline = null;
                    if (_applicationOperations == 0) _idleSince = peer.Clock.GetTimestamp();
                    if (_pendingDial is not { } pendingDial) return ConnectedTcs.TrySetResult();
                    if (!pendingDial.TrySetConnected(this)) return false;
                    _pendingDial = null;
                    return true;
                }
        }

        public Task DisconnectAsync() => DisconnectAsync(SessionCloseReason.LocalDisconnect);

        public Task DisconnectAsync(SessionCloseReason reason)
        {
            bool closeSession;
            bool closeConnection;
            TaskCompletionSource disconnection;
            lock (_lifecycleLock)
            {
                if (_disconnection is not null) return _disconnection.Task;
                // A caller can fail on a session already claimed for eviction before the eviction closes it.
                _closeReason = peer.IsDisposing ? SessionCloseReason.PeerShutdown : _idleEviction ? SessionCloseReason.IdleEviction : reason;
                _disconnection = disconnection = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingDial = null;
                _deadlineStage = 3;
                _deadline?.Dispose();
                _deadline = null;
                closeSession = _sessionCounted;
                closeConnection = _connectionCounted;
            }

            Exception? failure = null;
            try
            {
                // The recovery watch may not have received this session yet, so it cannot rely on the close reason.
                if (closeSession && _closeReason == SessionCloseReason.LocalDisconnect && State.RemotePeerId is { } remotePeerId)
                    peer.SessionDisconnectedLocally?.Invoke(remotePeerId);
                try { connectionTokenSource.Cancel(); }
                finally
                {
                    ConnectedTcs.TrySetCanceled(ConnectionToken);
                    while (SubDialRequests.Reader.TryRead(out UpgradeOptions? request))
                        request.CompletionSource?.TrySetCanceled(ConnectionToken);
                    if (closeSession)
                    {
                        if (_retainedPeerId is { } peerId) peer._peerStore?.Release(peerId);
                        Libp2pMetrics.SessionsClosed.Add(1);
                        Libp2pMetrics.SessionsActive.Add(-1);
                    }
                    if (closeConnection)
                    {
                        Libp2pMetrics.ConnectionsActive.Add(-1);
                    }
                }
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            peer.CompleteDisconnection(this, disconnection, failure);
            return disconnection.Task;
        }

        public CancellationToken ConnectionToken => connectionTokenSource.Token;


        internal bool IsListenerConnection { get; set; }
        internal bool IsListenerSession { get; set; }
        internal volatile SessionExistsException? DuplicateSessionFailure;
        internal volatile Session? Replacement;
        internal Session? Replaces;

        internal SessionExistsException? GetDuplicateFailure()
            => DuplicateSessionFailure ?? (Replacement is { } replacement && CanAwaitSession(replacement)
                ? new SessionExistsException(RemotePeerId) : null);

        public TaskCompletionSource ConnectedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Connected => ConnectedTcs.Task;

        internal IEnumerable<UpgradeOptions> GetRequestQueue() => GetRequestQueueAsync().ToBlockingEnumerable();

        internal async IAsyncEnumerable<UpgradeOptions> GetRequestQueueAsync([EnumeratorCancellation] CancellationToken token = default)
        {
            using CancellationTokenSource? linked = token.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(ConnectionToken, token) : null;
            // The obsolete DialRequests blocks on this, so it must not resume on the caller's context.
            await foreach (UpgradeOptions request in SubDialRequests.Reader.ReadAllAsync(linked?.Token ?? ConnectionToken).ConfigureAwait(false))
            {
                if (ConnectionToken.IsCancellationRequested)
                {
                    request.CompletionSource?.TrySetCanceled(ConnectionToken);
                    continue;
                }
                if (request.CancellationToken.IsCancellationRequested)
                {
                    request.CompletionSource?.TrySetCanceled(request.CancellationToken);
                    continue;
                }
                yield return request;
            }
        }
    }

    private void CompleteDisconnection(Session session, TaskCompletionSource completion, Exception? failure)
    {
        // Collection and metric callbacks can disconnect during admission. Finish removal
        // after the current notification returns, when ObservableCollection permits it.
        if (Monitor.IsEntered(Sessions)) _ = Task.Run(Finish);
        else Finish();

        void Finish()
        {
            lock (Sessions)
            {
                try { Sessions.Remove(session); }
                catch (Exception exception)
                {
                    failure = failure is null ? exception : new AggregateException(failure, exception);
                }
                _connections.Remove(session);
                if (session.Replaces is { } original && ReferenceEquals(original.Replacement, session)) original.Replacement = null;
                if (failure is null) completion.TrySetResult();
                else completion.TrySetException(failure);
            }
        }
    }
}
