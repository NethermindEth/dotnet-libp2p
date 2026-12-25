// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Multiformats.Address;
using Multiformats.Address.Protocols;
using Nethermind.Libp2p.Core.Context;
using Nethermind.Libp2p.Core.Discovery;
using Nethermind.Libp2p.Core.Exceptions;
using Nethermind.Libp2p.Core.Metrics;
using System.Collections.ObjectModel;
using System.Diagnostics;

namespace Nethermind.Libp2p.Core;

public partial class LocalPeer(Identity identity, IPeerStore? peerStore, IProtocolStackSettings protocolStackSettings,
    ActivitySource? activitySource = null, Activity? rootActivity = null, ILoggerFactory? loggerFactory = null, MultiaddrResolver? multiaddrResolver = null,
    PeerResourceLimits? resourceLimits = null, TimeProvider? timeProvider = null)
    : ILocalPeer, IPeerServices
{
    public LocalPeer(Identity identity, IPeerStore? peerStore, IProtocolStackSettings protocolStackSettings,
        ActivitySource? activitySource, Activity? rootActivity, ILoggerFactory? loggerFactory, MultiaddrResolver? multiaddrResolver)
        : this(identity, peerStore, protocolStackSettings, activitySource, rootActivity, loggerFactory, multiaddrResolver, null, null) { }

    public PeerResourceLimits ResourceLimits { get; } = resourceLimits ?? PeerResourceLimits.Default;
    internal TimeProvider Clock { get; } = timeProvider ?? TimeProvider.System;
    private int _inboundInitializations;

    private const int MaxConcurrentDials = 16;
    private const int CanceledDialDisposalGracePeriod = 1_000;

    protected readonly ILogger? _logger = loggerFactory?.CreateLogger($"peer-{identity.PeerId}");
    protected readonly IPeerStore? _peerStore = peerStore;
    protected readonly IProtocolStackSettings _protocolStackSettings = protocolStackSettings;
    protected readonly Activity? peerActivity = activitySource?.StartActivity($"Peer {identity.PeerId}", ActivityKind.Internal, rootActivity?.Id);
    protected readonly MultiaddrResolver _multiaddrResolver = multiaddrResolver ?? new();

    private readonly Dictionary<object, ListenerRegistration> _listeners = [];
    private readonly CancellationTokenSource _listenerLifetime = new();
    private readonly Lock _pendingDialsLock = new();
    private readonly Dictionary<PeerId, PendingDial> _pendingDials = [];
    private readonly HashSet<Session> _connections = [];
    private TaskCompletionSource? _disposal;
    internal ObservableCollection<Session> Sessions { get; } = [];

    IReadOnlyList<ISession> ILocalPeer.Sessions
    {
        get
        {
            lock (Sessions)
            {
                return Array.AsReadOnly<ISession>(Sessions.ToArray());
            }
        }
    }

    public override string ToString()
    {
        return $"peer({Identity.PeerId}): addresses {string.Join(",", ListenAddressesSnapshot.Select(la => la.ToString()))} sessions {string.Join("|", Sessions.ToArray().Select(x => $"{x?.State?.RemotePeerId}"))}";
    }

    public Identity Identity { get; } = identity;

    public ObservableCollection<Multiaddress> ListenAddresses { get; } = [];

    /// <inheritdoc />
    /// <remarks>Copied under the same lock that <see cref="ListenerReady"/> publishes under.</remarks>
    public IReadOnlyList<Multiaddress> ListenAddressesSnapshot
    {
        get
        {
            lock (Sessions)
            {
                return Array.AsReadOnly(ListenAddresses.ToArray());
            }
        }
    }


    protected virtual Task ConnectedTo(ISession peer, bool isDialer) => Task.CompletedTask;

    protected virtual ProtocolRef SelectProtocol(Multiaddress addr)
    {
        if (_protocolStackSettings.TopProtocols is null or [])
        {
            throw new Libp2pSetupException($"Protocols are not set in {nameof(_protocolStackSettings)}");
        }

        return _protocolStackSettings.TopProtocols.First(p => ITransportProtocol.IsAddressMatch(p.Protocol, addr));
    }

    protected virtual Multiaddress[] GetDefaultAddresses()
    {
        if (_protocolStackSettings.TopProtocols is null or [])
        {
            throw new Libp2pSetupException($"Protocols are not set in {nameof(_protocolStackSettings)}");
        }

        return _protocolStackSettings.TopProtocols.SelectMany(p => ITransportProtocol.GetDefaultAddresses(p.Protocol, Identity.PeerId)).ToArray();
    }

    protected virtual IEnumerable<Multiaddress> PrepareAddresses(Multiaddress[] addrs)
    {
        foreach (Multiaddress addr in addrs)
        {
            if (!addr.Has<P2P>())
            {
                yield return addr.Add<P2P>(Identity.PeerId.ToString());
            }
            else
            {
                yield return addr;
            }
        }
    }

    public event Connected? OnConnected;

    private sealed class ListenerRegistration(CancellationTokenSource cancellation, Activity? activity)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public Activity? Activity { get; } = activity;
        public TaskCompletionSource<Multiaddress> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Multiaddress? Address;
        public bool Stopping;
    }

    public virtual async Task StartListenAsync(Multiaddress[]? addrs = default, CancellationToken token = default)
    {
        ThrowIfDisposed();
        peerActivity?.SetTag("parent", rootActivity?.Id);
        addrs ??= GetDefaultAddresses();
        List<Task> starts = new(addrs.Length);
        foreach (Multiaddress addr in PrepareAddresses(addrs))
        {
            ProtocolRef protocol = SelectProtocol(addr);
            if (protocol.Protocol is not ITransportProtocol transport)
                throw new Libp2pSetupException($"{nameof(ITransportProtocol)} should be implemented by {protocol.GetType()}");

            Activity? activity = activitySource?.StartActivity("Listen", ActivityKind.Internal, peerActivity?.Id);
            activity?.SetTag("parent", peerActivity?.DisplayName);
            activity?.SetTag("listen-on-addr", addr);
            ITransportContext context = new TransportContext(this, protocol, true, activity);
            ListenerRegistration listener;
            try
            {
                lock (Sessions)
                {
                    ObjectDisposedException.ThrowIf(_disposal is not null, this);
                    listener = new(CancellationTokenSource.CreateLinkedTokenSource(token, _listenerLifetime.Token), activity);
                    _listeners.Add(context, listener);
                }
            }
            catch
            {
                activity?.Dispose();
                throw;
            }
            ObserveLateFailure(listener.Completion.Task);
            ObserveLateFailure(listener.Stopped.Task);
            _ = RunListenerAsync(context, transport, addr, listener);
            starts.Add(WaitForListenerAsync(listener, addr));
        }
        await Task.WhenAll(starts);
    }

    private async Task WaitForListenerAsync(ListenerRegistration listener, Multiaddress addr)
    {
        try { await listener.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception failure)
        {
            _logger?.LogDebug("Failed to start listener for address {Address}: {Message}", addr, failure.Message);
            // A timed-out startup still has an owner and must not bind later.
            try { listener.Cancellation.Cancel(); }
            catch (ObjectDisposedException) { } // The transport has already finished cleanup.
        }
    }

    private void StopAdvertising(ListenerRegistration listener)
    {
        lock (Sessions)
        {
            listener.Stopping = true;
            listener.Ready.TrySetCanceled();
            if (listener.Address is { } address)
            {
                listener.Address = null;
                ListenAddresses.Remove(address);
            }
        }
    }

    private async Task RunListenerAsync(ITransportContext context, ITransportProtocol transport, Multiaddress addr, ListenerRegistration listener)
    {
        Exception? failure = null;
        try
        {
            using CancellationTokenRegistration registration = listener.Cancellation.Token.Register(() => StopAdvertising(listener));
            listener.Cancellation.Token.ThrowIfCancellationRequested();
            await transport.ListenAsync(context, addr, listener.Cancellation.Token);
        }
        catch (OperationCanceledException) when (listener.Cancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            failure = exception;
            listener.Ready.TrySetException(exception);
            listener.Activity?.SetStatus(ActivityStatusCode.Error, exception.Message);
        }
        finally
        {
            try { StopAdvertising(listener); }
            catch (Exception exception) { failure = failure is null ? exception : new AggregateException(failure, exception); }
            finally
            {
                try
                {
                    listener.Cancellation.Dispose();
                    listener.Activity?.Dispose();
                }
                catch (Exception exception) { failure = failure is null ? exception : new AggregateException(failure, exception); }
                lock (Sessions)
                {
                    _listeners.Remove(context);
                    if (failure is null)
                    {
                        listener.Stopped.TrySetResult();
                        listener.Completion.TrySetResult();
                    }
                    else
                    {
                        listener.Stopped.TrySetException(failure);
                        listener.Completion.TrySetException(failure);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Completes a listener's startup without publishing an address for it.
    /// </summary>
    /// <remarks>
    /// Startup allows a listener five seconds and cancels it after that, so a listener that is bound
    /// but not yet usable reports the bind here and publishes later. Nothing reaches
    /// <see cref="ListenAddresses"/>, so Identify cannot advertise an endpoint that would refuse
    /// every dial.
    /// </remarks>
    public void ListenerBound(object sender, Multiaddress addr)
    {
        lock (Sessions)
        {
            if (_disposal is not null || !_listeners.TryGetValue(sender, out ListenerRegistration? listener) ||
                listener.Stopping || listener.Cancellation.IsCancellationRequested) return;

            listener.Ready.TrySetResult(addr);
        }
    }

    /// <summary>Publishes a listener's address, or revises the one it already published.</summary>
    /// <remarks>
    /// A transport may learn a better name for itself after it is bound -- a secure WebSocket
    /// listener can only name itself once its certificate exists -- and announcing the bound address
    /// first keeps startup off that wait. A later call replaces the published address; startup
    /// completed on the first one and is not waited on again. A repeat of the same address does
    /// nothing, and a stopped or cancelled listener still publishes nothing.
    /// </remarks>
    public void ListenerReady(object sender, Multiaddress addr)
    {
        lock (Sessions)
        {
            if (_disposal is not null || !_listeners.TryGetValue(sender, out ListenerRegistration? listener) ||
                listener.Stopping || listener.Cancellation.IsCancellationRequested) return;

            if (listener.Address is { } published)
            {
                if (published.ToString() == addr.ToString()) return;
                ListenAddresses.Remove(published);
            }

            listener.Address = addr;
            ListenAddresses.Add(addr);
            listener.Ready.TrySetResult(addr);
        }
    }

    public void ListenerStopped(object sender)
    {
        lock (Sessions)
        {
            if (!_listeners.TryGetValue(sender, out ListenerRegistration? listener)) return;
            StopAdvertising(listener);
            listener.Stopped.TrySetResult();
        }
    }

    public INewConnectionContext CreateConnection(ProtocolRef proto, Session? session, bool isListener, Activity? activity)
    {
        try
        {
            lock (Sessions)
            {
                if (_disposal is not null) throw new ChannelClosedException();
                session ??= new(this, activity);
                session.RegisterConnection();
                session.IsListenerConnection = isListener;
                session.Direction = isListener ? ConnectionDirection.Inbound : ConnectionDirection.Outbound;
                if (isListener) session.StartUpgradeDeadline();
                // Instrumentation can synchronously reenter shutdown.
                if (_disposal is not null || session.ConnectionToken.IsCancellationRequested) throw new ChannelClosedException();
            }
        }
        catch
        {
            if (session is not null) _ = session.DisconnectAsync();
            throw;
        }
        activity?.SetTag("session.id", session.Id);
        activity?.SetTag("local.peer.id", Identity.PeerId.ToString());
        return new NewConnectionContext(this, session, proto, isListener, null, activitySource, activity);
    }

    public INewSessionContext UpgradeToSession(Session session, ProtocolRef proto, bool isListener, Activity? activity)
    {
        PeerId? remotePeerId = session.State.RemotePeerId ??
            throw new Libp2pSetupException($"{nameof(session.State.RemoteAddress)} should be initialized before session creation");

        bool initializationStarted = false;
        Session? replaced = null;
        IDisposable? restrictedLease = null;
        try
        {
            // Only a duplicate needs it, and it is resolved outside the session lock: creating a peer service can reach
            // back into the peer.
            IRestrictedConnectionAdmission? admission = null;
            if (isListener && _disposal is null && FindSession(remotePeerId) is not null)
            {
                try { admission = GetPeerService<IRestrictedConnectionAdmission>(); }
                catch (ObjectDisposedException) { throw new ChannelClosedException(); }
            }
            lock (Sessions)
            {
                if (_disposal is not null) throw new ChannelClosedException();
                Session? existing = FindSession(remotePeerId);
                if (existing is not null)
                {
                    // Prefer the connection dialed by the smaller peer during simultaneous
                    // initialization. Keep the original alive until the alternative finishes:
                    // an eager transport can register a connection its remote end rejected.
                    bool preferListener = Identity.PeerId.CompareTo(remotePeerId) > 0;
                    if (existing.Connected.IsCompletedSuccessfully || existing.IsListenerSession || !isListener || !preferListener ||
                        existing.Replacement is { } candidate && CanAwaitSession(candidate))
                    {
                        // Beside an established session, a restricted connection can still be let in; it never replaces it.
                        restrictedLease = isListener && existing.Connected.IsCompletedSuccessfully ? admission?.TryAdmit(remotePeerId, session.State) : null;
                        if (restrictedLease is null)
                        {
                            session.DuplicateSessionFailure = new SessionExistsException(remotePeerId);
                            throw session.DuplicateSessionFailure;
                        }
                        session.RestrictedProtocols = admission!.Protocols;
                    }
                    else replaced = existing;
                }
                if (!session.TryBeginInitialization(isListener)) throw new Libp2pException("Concurrent initialization limit reached.");
                initializationStarted = true;
                session.RegisterSession();
                session.IsListenerSession = isListener;
                if (restrictedLease is not null)
                {
                    // Not one of Sessions: the existing session stays the peer's session with the remote.
                    if (_disposal is not null || session.ConnectionToken.IsCancellationRequested) throw new ChannelClosedException();
                    ObserveLateFailure(RunRestrictedConnectionAsync(session, restrictedLease));
                    restrictedLease = null;
                    _logger?.LogDebug("Restricted connection with {PeerId} ({Address}) beside its session", remotePeerId, session.RemoteAddress);
                    return new NewSessionContext(this, session, proto, isListener, null, activitySource, activity, loggerFactory);
                }
                if (_disposal is not null || session.ConnectionToken.IsCancellationRequested) throw new ChannelClosedException();
                if (replaced is null) Sessions.Add(session);
                else
                {
                    session.Replaces = replaced;
                    replaced.Replacement = session;
                }
                // A collection subscriber can dispose the peer before cancellation runs.
                if (_disposal is not null || session.ConnectionToken.IsCancellationRequested) throw new ChannelClosedException();
            }
            _logger?.LogDebug($"New session with {remotePeerId} ({session.RemoteAddress})");
            // Collection notifications and logging can close an already registered session.
            if (session.ConnectionToken.IsCancellationRequested) throw new ChannelClosedException();
        }
        catch
        {
            restrictedLease?.Dispose();
            ObserveLateFailure(initializationStarted ? FinishFailedInitializationAsync(session) : session.DisconnectAsync());
            throw;
        }

        activity?.SetTag("session.id", session.Id);
        activity?.SetTag("local.peer.id", Identity.PeerId.ToString());
        activity?.SetTag("remote.peer.id", remotePeerId.ToString());
        activity?.SetTag("remote.addr", session.RemoteAddress.ToString());

        Task initialization;
        try { initialization = ConnectedTo(session, !isListener); }
        catch (Exception failure)
        {
            session.ConnectedTcs.TrySetException(failure);
            ObserveLateFailure(FinishFailedInitializationAsync(session));
            throw;
        }
        ObserveLateFailure(InitializeSessionAsync(session, initialization));
        return new NewSessionContext(this, session, proto, isListener, null, activitySource, activity, loggerFactory);
    }

    // A restricted connection is never initialized: it keeps the initialization deadline and allowance until it closes.
    private static async Task RunRestrictedConnectionAsync(Session session, IDisposable lease)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, session.ConnectionToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        finally
        {
            lease.Dispose();
            await FinishFailedInitializationAsync(session);
        }
    }

    private async Task InitializeSessionAsync(Session session, Task initialization)
    {
        bool connected = false;
        try
        {
            await initialization;
            connected = await CompleteInitializationAsync(session);
            if (connected) OnConnected?.Invoke(session);
        }
        catch (Exception failure)
        {
            connected = false;
            try
            {
                if (initialization.IsCanceled) session.ConnectedTcs.TrySetCanceled();
                else
                {
                    if (initialization.Exception is { } aggregate) session.ConnectedTcs.TrySetException(aggregate.InnerExceptions);
                    else session.ConnectedTcs.TrySetException(failure);
                    Exception loggedFailure = initialization.Exception?.GetBaseException() ?? failure;
                    _logger?.Log(IsRoutineConnectionFailure(loggedFailure) ? LogLevel.Debug : LogLevel.Warning,
                        loggedFailure, "Disconnecting due to exception");
                }
            }
            finally { await session.DisconnectAsync(); }
        }
        finally
        {
            if (connected) session.EndInitialization();
            else await FinishFailedInitializationAsync(session);
        }
    }

    private async Task<bool> CompleteInitializationAsync(Session session)
    {
        while (true)
        {
            Task? alternative;
            Session? displaced = null;
            bool connected = false;
            lock (Sessions)
            {
                if (session.Replaces is { } original)
                {
                    if (_disposal is not null || !CanAwaitSession(session)) return false;
                    if (original.Connected.IsCompletedSuccessfully && CanAwaitSession(original)) return false;
                    Sessions.Add(session);
                    connected = session.TrySetConnected();
                    if (connected)
                    {
                        session.Replaces = null;
                        original.DuplicateSessionFailure = new SessionExistsException(session.RemotePeerId);
                        displaced = original;
                    }
                    alternative = null;
                }
                else
                {
                    alternative = session.Replacement?.Connected;
                    if (alternative is null || alternative.IsCompleted) return session.TrySetConnected();
                }
            }
            if (alternative is null)
            {
                if (displaced is not null) ObserveLateFailure(displaced.DisconnectAsync());
                return connected;
            }
            // Do not publish the old connection while the preferred alternative is undecided.
            // Both initialization allowances stay owned until their initializers actually finish.
            try { await alternative.WaitAsync(session.ConnectionToken); }
            catch (Exception) when (!session.ConnectionToken.IsCancellationRequested) { }
        }
    }

    private static async Task FinishFailedInitializationAsync(Session session)
    {
        try
        {
            try { await session.DisconnectAsync(); }
            finally { await session.DrainUpgradesAsync(); }
        }
        finally { session.EndInitialization(); }
    }

    internal IEnumerable<IProtocol> GetProtocolsFor(ProtocolRef protocol, bool isListener = false)
    {
        if (_protocolStackSettings.Protocols is null)
        {
            throw new Libp2pSetupException($"Protocols are not set in {nameof(_protocolStackSettings)}");
        }

        if (protocol is InstanceProtocolRef) return [];

        if (!_protocolStackSettings.Protocols.ContainsKey(protocol))
        {
            throw new Libp2pSetupException($"{protocol} is not added");
        }

        return _protocolStackSettings.Protocols[protocol].Where(p => !isListener || p.AcceptInbound).Select(p => p.Protocol);
    }


    // TODO: Remove locking in the entire stack, look only on level for the given parent protocol
    internal IProtocol? GetProtocolInstance<TProtocol>()
    {
        return _protocolStackSettings.Protocols?.Keys.FirstOrDefault(p => p.Protocol.GetType() == typeof(TProtocol))?.Protocol;
    }

    private readonly Lock _peerServicesLock = new();
    private readonly Dictionary<Type, object> _peerServices = [];
    private readonly HashSet<Type> _initializingServices = [];
    private readonly List<object> _ownedPeerServices = [];

    /// <summary>Gets or creates a service owned by this local peer.</summary>
    public TService? GetPeerService<TService>() where TService : class
    {
        lock (_peerServicesLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposal) is not null, this);
            if (_peerServices.TryGetValue(typeof(TService), out var service)) return (TService)service;
            if (!_initializingServices.Add(typeof(TService)))
                throw new InvalidOperationException($"Circular peer service dependency resolving {typeof(TService)}.");
            try
            {
                var registration = PeerServiceRegistry.Get(_protocolStackSettings, typeof(TService));
                service = registration?.Factory(this);
                if (service is not null)
                {
                    _peerServices.Add(typeof(TService), service);
                    if (registration!.OwnsInstance) _ownedPeerServices.Add(service);
                }
                return (TService?)service;
            }
            finally { _initializingServices.Remove(typeof(TService)); }
        }
    }

    /// <summary>Gets an installed protocol or a peer-bound protocol service by type.</summary>
    public T? GetProtocol<T>() where T : class, IProtocol
    {
        return GetProtocolInstance<T>() as T ??
            (PeerServiceRegistry.Get(_protocolStackSettings, typeof(T)) is not null ? GetPeerService<T>() : null);
    }

    /// <summary>Gets the first installed protocol matching the type and wire identifier.</summary>
    public T? GetProtocol<T>(string protocolId) where T : class, IProtocol
    {
        var installed = _protocolStackSettings.Protocols?.Keys.FirstOrDefault(p => p.Id == protocolId && p.Protocol is T)?.Protocol as T;
        if (installed is not null) return installed;
        if (PeerServiceRegistry.Get(_protocolStackSettings, typeof(T)) is null) return null;
        var service = GetPeerService<T>();
        return service?.Id == protocolId ? service : null;
    }

    public Task<ISession> DialAsync(Multiaddress[] addrs, CancellationToken token)
    {
        if (token.IsCancellationRequested)
        {
            return Task.FromCanceled<ISession>(token);
        }
        ThrowIfDisposed();

        if (addrs.Length == 0)
        {
            throw new Libp2pException($"No address was passed into {nameof(DialAsync)}");
        }
        PeerId remotePeerId = addrs.Select(a => a.GetPeerId()).FirstOrDefault(id => id is not null)
            ?? throw new Libp2pException($"Addresses passed into {nameof(DialAsync)} are missing a peer id");
        Multiaddress[] candidates = addrs.Where(a => a.GetPeerId() == remotePeerId).ToArray();
        if (candidates.Length != addrs.Length)
        {
            _logger?.LogDebug("Ignoring {Count} dial addresses without the target peer id {PeerId}", addrs.Length - candidates.Length, remotePeerId);
        }

        Session? existingSession = FindSession(remotePeerId);
        if (existingSession is not null)
        {
            return WaitForExistingSessionAsync(remotePeerId, existingSession, token);
        }

        PendingDial pending;
        lock (_pendingDialsLock)
        {
            if (!_pendingDials.TryGetValue(remotePeerId, out pending!))
            {
                pending = new PendingDial(this, candidates, remotePeerId);
                _pendingDials.Add(remotePeerId, pending);
            }
            pending.Waiters++;
        }
        return WaitForDialAsync(remotePeerId, pending, token);
    }

    private Session? FindSession(PeerId peerId)
    {
        lock (Sessions)
        {
            return Sessions.FirstOrDefault(s => s.State.RemotePeerId == peerId && CanAwaitSession(s)) ??
                _connections.FirstOrDefault(s => s.Replaces is not null && s.State.RemotePeerId == peerId && CanAwaitSession(s));
        }
    }

    // A restricted connection never becomes connected.
    private static bool CanAwaitSession(Session session)
        => session.DuplicateSessionFailure is null && session.RestrictedProtocols is null && !session.Connected.IsFaulted && !session.Connected.IsCanceled && !session.ConnectionToken.IsCancellationRequested;

    private static async Task<ISession> WaitForSessionAsync(Session session, CancellationToken token)
    {
        await session.Connected.WaitAsync(token);
        session.ConnectionToken.ThrowIfCancellationRequested();
        return session;
    }

    private static async Task<ISession> WaitForReplacementAsync(Session session, PeerId remotePeerId, CancellationToken token)
    {
        ISession connected = await WaitForSessionAsync(session, token);
        if (connected.RemotePeerId != remotePeerId) throw new Libp2pException("Replacement session has a different peer identity.");
        return connected;
    }

    private Task<ISession> WaitForExistingSessionAsync(PeerId peerId, Session session, CancellationToken token)
    {
        PendingDial? pending = null;
        lock (_pendingDialsLock)
        {
            if (_pendingDials.TryGetValue(peerId, out PendingDial? inProgress) &&
                (inProgress.Sessions.Contains(session) || !CanAwaitSession(session)))
            {
                pending = inProgress;
                pending.Waiters++;
            }
        }
        return pending is null ? WaitForSessionAsync(session, token) : WaitForDialAsync(peerId, pending, token);
    }

    private async Task<ISession> WaitForDialAsync(PeerId peerId, PendingDial pending, CancellationToken token)
    {
        Task<ISession> attempt = pending.Attempt.Value;
        try
        {
            return await attempt.WaitAsync(token);
        }
        finally
        {
            bool lastWaiter;
            lock (_pendingDialsLock)
            {
                lastWaiter = --pending.Waiters == 0;
                if (lastWaiter)
                {
                    _pendingDials.Remove(peerId);
                }
            }

            if (lastWaiter)
            {
                if (!attempt.IsCompleted)
                {
                    pending.Cancellation.Cancel(false);
                }
                _ = attempt.ContinueWith(static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                    pending.Cancellation, CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    internal sealed class PendingDial
    {
        private readonly Lock _readinessLock = new();
        private bool _readinessClosed;
        private Session? _readySession;

        public PendingDial(LocalPeer peer, Multiaddress[] addrs, PeerId peerId)
        {
            Attempt = new(() => peer.DialAsyncDeduped(addrs, peerId, Cancellation.Token, this));
        }

        public CancellationTokenSource Cancellation { get; } = new();
        public CancellationToken ConnectionCancellation { get; set; }
        public Lazy<Task<ISession>> Attempt { get; }
        public HashSet<Session> Sessions { get; } = [];
        public int Waiters;

        public bool TrySetConnected(Session session)
        {
            lock (_readinessLock)
            {
                if (_readinessClosed || ConnectionCancellation.IsCancellationRequested || !session.ConnectedTcs.TrySetResult())
                    return false;
                _readySession = session;
                return true;
            }
        }

        public Session? CloseReadiness()
        {
            lock (_readinessLock)
            {
                _readinessClosed = true;
                Session? readySession = _readySession;
                _readySession = null;
                return readySession;
            }
        }
    }

    private async Task<ISession> DialAsyncDeduped(Multiaddress[] addrs, PeerId remotePeerId, CancellationToken token, PendingDial pending)
    {
        List<(Session? Session, CancellationTokenSource Cancellation, Task? Transport, Task<ISession> Attempt, bool Borrowed)> active = [];
        Task<ISession>? winningAttempt = null;

        try
        {
            List<Multiaddress> resolvedAddrs = [];

            await foreach (Multiaddress resolvedAddr in _multiaddrResolver.Resolve(addrs, token))
            {
                if (resolvedAddr.GetPeerId() == remotePeerId)
                {
                    resolvedAddrs.Add(resolvedAddr);
                }
            }

            if (resolvedAddrs is { Count: 0 })
            {
                throw new Libp2pException($"No usable address was resolved for peer {remotePeerId}");
            }

            using CancellationTokenSource timeout = new(ResourceLimits.ConnectionTimeout, Clock);
            using CancellationTokenSource waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
            pending.ConnectionCancellation = waitCancellation.Token;
            List<Exception> failures = [];
            int next = 0;
            try
            {
                while (next < resolvedAddrs.Count || active.Count > 0)
                {
                    waitCancellation.Token.ThrowIfCancellationRequested();
                    while (next < resolvedAddrs.Count && active.Count(dial => !dial.Borrowed) < MaxConcurrentDials)
                    {
                        waitCancellation.Token.ThrowIfCancellationRequested();
                        Multiaddress addr = resolvedAddrs[next++];
                        CancellationTokenSource cancellation = new();
                        Task? transport = null;
                        Session? owner = null;
                        Task<ISession> attempt = DialAsyncCore(addr, cancellation.Token,
                            dial => transport = dial, session => owner = session, pending);
                        active.Add((owner, cancellation, transport, attempt, false));
                    }

                    Task<ISession> completed = await Task.WhenAny(active.Select(dial => dial.Attempt)).WaitAsync(waitCancellation.Token);
                    if (completed.IsCompletedSuccessfully)
                    {
                        ISession session = await completed;
                        winningAttempt = completed;
                        return session;
                    }
                    waitCancellation.Token.ThrowIfCancellationRequested();
                    var completedDial = active.First(dial => dial.Attempt == completed);
                    Session? failedOwner = completedDial.Session;
                    SessionExistsException? duplicate = GetTaskException(completed) as SessionExistsException;
                    Session? replacement;
                    lock (Sessions)
                    {
                        replacement = FindSession(remotePeerId) ?? _connections.FirstOrDefault(s =>
                            s.IsListenerConnection && !ReferenceEquals(s, failedOwner) &&
                            s.State.RemotePeerId == remotePeerId && CanAwaitSession(s));
                    }
                    if (replacement is not null && (duplicate is not null || replacement.Connected.IsCompletedSuccessfully))
                    {
                        // Do not join this PendingDial from inside its own attempt or take
                        // cancellation ownership of the alternative connection.
                        try
                        {
                            ISession session = await WaitForReplacementAsync(replacement, remotePeerId, waitCancellation.Token);
                            winningAttempt = active.FirstOrDefault(dial => ReferenceEquals(dial.Session, session)).Attempt;
                            return session;
                        }
                        catch (OperationCanceledException) when (waitCancellation.IsCancellationRequested) { throw; }
                        catch { /* Preserve the original failure if the alternative did not initialize. */ }
                    }
                    else if (replacement is not null && replacement.IsListenerConnection &&
                        !active.Any(dial => ReferenceEquals(dial.Session, replacement)))
                    {
                        // A lazy inbound session can register after the redundant outbound
                        // connection closes. Race its readiness against address fallback; this
                        // borrowed wait neither owns the connection nor occupies a transport slot.
                        CancellationTokenSource cancellation = new();
                        active.Add((replacement, cancellation, null,
                            WaitForReplacementAsync(replacement, remotePeerId, cancellation.Token), true));
                    }
                    if (duplicate is not null)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(duplicate).Throw();

                    try
                    {
                        await completed;
                    }
                    catch (Exception failure)
                    {
                        if (!completedDial.Borrowed) failures.Add(failure);
                    }

                    int index = active.FindIndex(dial => dial.Attempt == completed);
                    var failed = active[index];
                    active.RemoveAt(index);
                    failed.Cancellation.Cancel(false);
                    DisposeCancellationAfterDialCompletes(failed.Cancellation, failed.Transport, waitForTransport: false);
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                // Readiness wins even if the address attempt is still recording metrics.
                Session? ready = pending.CloseReadiness();
                if (ready is not null && !ready.Closed.IsCancellationRequested &&
                    active.FirstOrDefault(dial => ReferenceEquals(dial.Session, ready)).Attempt is { } readyAttempt)
                {
                    token.ThrowIfCancellationRequested();
                    winningAttempt = readyAttempt;
                    return ready;
                }
                throw new TimeoutException("The connection attempt timed out.");
            }
            if (failures.Count == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
            throw new AggregateException(failures);
        }
        finally
        {
            pending.CloseReadiness();
            foreach (var dial in active)
            {
                ObserveLateFailure(dial.Attempt);
                bool ownsConnection = dial.Attempt == winningAttempt;
                if (!ownsConnection)
                {
                    dial.Cancellation.Cancel(false);
                }

                DisposeCancellationAfterDialCompletes(dial.Cancellation, dial.Transport, ownsConnection);
            }

        }
    }

    public Task<ISession> DialAsync(Multiaddress addr, CancellationToken token = default) => DialAsync([addr], token);

    private async Task<ISession> DialAsyncCore(Multiaddress addr, CancellationToken token,
        Action<Task> transportDialStarted, Action<Session> sessionCreated, PendingDial pending)
    {
        Activity? dialActivity = activitySource?.StartActivity($"Dial {addr}", ActivityKind.Internal, peerActivity?.Id);
        dialActivity?.SetTag("parent", peerActivity?.DisplayName);

        Libp2pMetrics.DialAttempts.Add(1);
        long startTimestamp = Stopwatch.GetTimestamp();

        ProtocolRef dialerProtocol = SelectProtocol(addr);

        if (dialerProtocol.Protocol is not ITransportProtocol transportProtocol)
        {
            throw new Libp2pSetupException($"{nameof(ITransportProtocol)} should be implemented by {dialerProtocol.GetType()}");
        }

        Session session = new(this, dialActivity, pending);
        sessionCreated(session);
        lock (_pendingDialsLock)
        {
            pending.Sessions.Add(session);
        }
        bool connected = false;
        try
        {
            dialActivity?.SetTag("session.id", session.Id);
            dialActivity?.SetTag("local.peer.id", Identity.PeerId.ToString());
            dialActivity?.SetTag("remote.addr", addr.ToString());
            ITransportContext ctx = new DialerTransportContext(this, session, dialerProtocol, dialActivity);

            Task dialingTask;
            try
            {
                dialingTask = transportProtocol.DialAsync(ctx, addr, token);
            }
            catch (Exception failure)
            {
                await session.DisconnectAsync();
                Libp2pMetrics.DialFailures.Add(1);
                dialActivity?.SetStatus(ActivityStatusCode.Error, failure.Message);
                dialActivity?.Dispose();
                throw;
            }
            transportDialStarted(dialingTask);

            _ = dialingTask.ContinueWith(t => dialActivity?.Dispose());

            Task dialingResult;
            try
            {
                dialingResult = await Task.WhenAny(dialingTask, session.Connected).WaitAsync(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // A completed session may already be in use by another caller.
                if (!session.Connected.IsCompletedSuccessfully)
                {
                    await session.DisconnectAsync();
                }
                Libp2pMetrics.DialFailures.Add(1);
                dialActivity?.SetStatus(ActivityStatusCode.Error, "Dial was cancelled");
                dialActivity?.Dispose();
                throw;
            }

            if (dialingResult == dialingTask)
            {
                await session.DisconnectAsync();
                Libp2pMetrics.DialFailures.Add(1);
                if (dialingResult.IsCanceled && session.GetDuplicateFailure() is null)
                {
                    dialActivity?.SetStatus(ActivityStatusCode.Error, "Dial was cancelled");
                    dialActivity?.Dispose();
                    throw new OperationCanceledException(token);
                }

                Exception? innerException = session.GetDuplicateFailure() ?? GetTaskException(dialingResult);
                if (innerException is SessionExistsException)
                {
                    dialActivity?.SetStatus(ActivityStatusCode.Error, innerException.Message);
                    dialActivity?.Dispose();
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(innerException).Throw();
                    throw new UnreachableException();
                }
                PeerConnectionException exception = CreatePeerConnectionException(addr, session, dialingResult);
                dialActivity?.SetStatus(ActivityStatusCode.Error, exception.Message);
                dialActivity?.Dispose();
                throw exception;
            }

            try
            {
                await session.Connected;
            }
            catch (Exception ex)
            {
                Libp2pMetrics.DialFailures.Add(1);
                dialActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                dialActivity?.Dispose();
                if (session.GetDuplicateFailure() is { } duplicate) throw duplicate;
                throw;
            }

            double elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            Libp2pMetrics.DialDuration.Record(elapsedMs);

            dialActivity?.AddEvent(new ActivityEvent("connected"));
            connected = true;
            return session;
        }
        finally
        {
            if (!connected)
            {
                lock (_pendingDialsLock) pending.Sessions.Remove(session);
            }
        }
    }

    private static void DisposeCancellationAfterDialCompletes(CancellationTokenSource cts, Task? transportDial, bool waitForTransport)
    {
        if (transportDial is null || transportDial.IsCompleted)
        {
            cts.Dispose();
            return;
        }

        if (waitForTransport)
        {
            _ = transportDial.ContinueWith(static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                cts,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return;
        }

        CancellationTokenSource fallbackDelayCts = new();
        Task fallbackDelay = Task.Delay(CanceledDialDisposalGracePeriod, fallbackDelayCts.Token);
        _ = Task.WhenAny(transportDial, fallbackDelay).ContinueWith(static (_, state) =>
        {
            (CancellationTokenSource cts, CancellationTokenSource fallbackDelayCts) =
                ((CancellationTokenSource, CancellationTokenSource))state!;
            fallbackDelayCts.Cancel();
            fallbackDelayCts.Dispose();
            cts.Dispose();
        },
            (cts, fallbackDelayCts),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void ObserveLateFailure(Task? task)
    {
        if (task is null)
        {
            return;
        }

        _ = task.ContinueWith(static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public Task<ISession> DialAsync(PeerId peerId, CancellationToken token = default)
    {
        if (token.IsCancellationRequested)
        {
            return Task.FromCanceled<ISession>(token);
        }
        ThrowIfDisposed();

        Session? existingSession = FindSession(peerId);

        if (existingSession is not null)
        {
            return WaitForExistingSessionAsync(peerId, existingSession, token);
        }

        PendingDial? pending;
        lock (_pendingDialsLock)
        {
            if (_pendingDials.TryGetValue(peerId, out pending)) pending.Waiters++;
        }
        if (pending is not null) return WaitForDialAsync(peerId, pending, token);

        if (_peerStore is null || !_peerStore.TryGetPeerInfo(peerId, out PeerMetadata? metadata) || metadata.Addresses is null)
        {
            throw new Libp2pException("Peer not found");
        }

        Multiaddress[] addrs = [.. metadata.Addresses.Where(a => a.GetPeerId() == peerId)];
        if (addrs.Length == 0) throw new Libp2pException($"No usable address was found for peer {peerId}");
        return DialAsync(addrs, token);
    }

    private PeerConnectionException CreatePeerConnectionException(Multiaddress remoteAddress, Session session, Task dialingResult)
    {
        Exception? innerException = GetTaskException(dialingResult);

        string message = innerException is null
            ? $"Connection failed for session {session.Id} from {Identity.PeerId} to {remoteAddress}. Dial task status: {dialingResult.Status}."
            : $"Connection failed for session {session.Id} from {Identity.PeerId} to {remoteAddress}. Dial task status: {dialingResult.Status}. {innerException.Message}";

        return new PeerConnectionException(
            message,
            session.Id,
            Identity.PeerId.ToString(),
            remoteAddress.ToString(),
            innerException);
    }

    private static Exception? GetTaskException(Task task)
        => task switch
        {
            { IsFaulted: true } => UnwrapException(task.Exception),
            { IsCanceled: true } => new TaskCanceledException(task),
            _ => null,
        };

    private static Exception? UnwrapException(Exception? exception)
        => exception switch
        {
            AggregateException { InnerExceptions.Count: 1 } aggregateException => aggregateException.InnerExceptions[0],
            System.Reflection.TargetInvocationException { InnerException: not null } targetInvocationException => targetInvocationException.InnerException,
            _ => exception,
        };

    private static void MapToTaskCompletionSource(Task t, TaskCompletionSource<object?> tcs)
    {
        if (t.IsCompletedSuccessfully)
        {
            tcs.TrySetResult(t.GetType().GenericTypeArguments.Any() ? t.GetType().GetProperty("Result")!.GetValue(t) : null);
            return;
        }
        if (t.IsCanceled)
        {
            tcs.TrySetCanceled();
            return;
        }
        if (t.Exception is not null)
        {
            SetTaskCompletionSourceException(tcs, t.Exception);
        }
    }

    private static void SetTaskCompletionSourceException(TaskCompletionSource<object?> tcs, Exception exception)
    {
        exception = UnwrapException(exception) ?? exception;
        if (exception is AggregateException aggregateException)
        {
            tcs.TrySetException(aggregateException.InnerExceptions);
            return;
        }

        tcs.TrySetException(exception);
    }

    // An explicit instance is a leaf for this upgrade only, never a shared registration.
    private sealed class InstanceProtocolRef(IProtocol protocol) : ProtocolRef(protocol, false);

    internal IChannel Upgrade(Session session, ProtocolRef parentProtocol, IProtocol? upgradeProtocol, UpgradeOptions? options, bool isListener, Activity? activity, bool isApplicationStream = false)
    {
        Channel downChannel = new();

        ObserveLateFailure(Upgrade(session, downChannel.Reverse, parentProtocol, upgradeProtocol, options, isListener, activity, isApplicationStream));

        return downChannel;
    }

    internal Task Upgrade(Session session, IChannel downChannel, ProtocolRef parentProtocol, IProtocol? upgradeProtocol, UpgradeOptions? options, bool isListener, Activity? activity, bool isApplicationStream = false)
        => session.RunUpgrade(downChannel, () => RunUpgradeAsync(session, downChannel, parentProtocol, upgradeProtocol, options, isListener, activity), isApplicationStream);

    private Task RunUpgradeAsync(Session session, IChannel downChannel, ProtocolRef parentProtocol, IProtocol? upgradeProtocol, UpgradeOptions? options, bool isListener, Activity? activity)
    {
        if (_protocolStackSettings.Protocols is null)
        {
            throw new Libp2pSetupException($"Protocols are not set in {nameof(_protocolStackSettings)}");
        }

        ProtocolRef[] children = _protocolStackSettings.Protocols[parentProtocol];
        ProtocolRef top = upgradeProtocol is null ? children.Single() :
            children.FirstOrDefault(p => ReferenceEquals(p.Protocol, upgradeProtocol)) ??
            _protocolStackSettings.Protocols.Keys.FirstOrDefault(p => ReferenceEquals(p.Protocol, upgradeProtocol)) ??
            new InstanceProtocolRef(upgradeProtocol);

        isListener = options?.ModeOverride switch { UpgradeModeOverride.Dial => false, UpgradeModeOverride.Listen => true, _ => isListener };

        _logger?.LogInformation($"Upgrade and bind {parentProtocol} to {top}, listen={isListener}");

        Task upgradeTask;
        Activity? upgradeActivity = activitySource?.StartActivity($"Upgrade to {top.Protocol.Id}, {(isListener ? "listen" : "dial")}", ActivityKind.Internal, activity?.Id);
        upgradeActivity?.SetTag("parent", activity?.DisplayName);
        upgradeActivity?.SetTag("proto", top.Protocol.Id);
        CancellationToken connectionToken = session.ConnectionToken;
        CancellationToken callerToken = options?.CancellationToken ?? default;
        CancellationTokenSource upgradeCancellation = CancellationTokenSource.CreateLinkedTokenSource(connectionToken, callerToken);
        CancellationToken upgradeToken = upgradeCancellation.Token;
        TaskCompletionSource<object?>? dialCompletion = options?.SelectedProtocol == top.Protocol ? options.CompletionSource : null;
        // Session protocols receive a per-invocation lifetime. Connection protocols retain
        // the original options when forwarding a request through negotiation and multiplexing.
        SessionContext CreateSessionContext() => new(this, session, top, isListener,
            options is null ? new UpgradeOptions { CancellationToken = upgradeToken }
                : options with { CancellationToken = upgradeToken },
            activitySource, upgradeActivity);
        CancellationTokenRegistration cancellationRegistration = upgradeToken.Register(() =>
        {
            options?.CompletionSource?.TrySetCanceled(upgradeToken);
            if (!downChannel.GetAwaiter().IsCompleted) _ = downChannel.AbortAsync();
        });

        // Only what was acquired may be released. The acquire below is for inbound streams only,
        // so holding the limit itself rather than a flag keeps the dial path from refunding an
        // allowance it never took, which would raise the cap a little further with every dial.
        InboundStreamLimit? acquiredLimit = null;
        PeerId? limitedPeer = null;
        // Captured once so the acquire and the release cannot disagree: releasing with a different
        // local half leaves the entry counted forever and blocks that pair for good.
        PeerId? limitedLocalPeer = null;
        string? limitedProtocolId = null;
        int cleanedUp = 0;
        void ReleaseInboundAllowance()
        {
            if (acquiredLimit is null) return;
            acquiredLimit.Release(limitedPeer, limitedLocalPeer);
            Libp2pMetrics.InboundStreamsActive.Add(-1, new KeyValuePair<string, object?>("protocol", limitedProtocolId));
        }

        try
        {
            if (upgradeToken.IsCancellationRequested)
            {
                Cleanup();
                return Task.FromCanceled(upgradeToken);
            }

            if (isListener && session.RestrictedProtocols is { } restricted && top.Protocol is ISessionListenerProtocol && !restricted.Contains(top.Id))
            {
                _logger?.LogDebug("Inbound stream for {Protocol} refused on a restricted connection", top);
                _ = downChannel.AbortAsync();
                Cleanup();
                return Task.CompletedTask;
            }

            if (isListener && top.InboundLimit is { } inboundLimit)
            {
                limitedPeer = session.State.RemotePeerId;
                // Identity.PeerId rebuilds the id and copies its bytes on every read, so only a
                // limit that actually counts per local peer pays for it.
                limitedLocalPeer = inboundLimit.PerLocalPeer ? Identity.PeerId : null;
                limitedProtocolId = top.Id;
                if (!inboundLimit.TryAcquire(limitedPeer, out bool perPeerLimit, limitedLocalPeer))
                {
                    // Refuse before the protocol reads anything, and reset rather than end the stream,
                    // as go-libp2p does for a denied reservation: an orderly close would reach the peer
                    // as an empty reply it could mistake for a protocol-level answer. Nothing tells the
                    // peer how long to back off; the reset carries no retry interval.
                    string scope = perPeerLimit ? "peer" : "total";
                    _logger?.LogDebug("Inbound stream for {Protocol} refused by {Scope} limit ({Limit})", top, scope,
                        perPeerLimit ? inboundLimit.MaxPerPeer : inboundLimit.MaxConcurrent);
                    Libp2pMetrics.InboundStreamsRefused.Add(1, new("protocol", limitedProtocolId), new("scope", scope));
                    _ = downChannel.AbortAsync();
                    Cleanup();
                    return Task.CompletedTask;
                }

                acquiredLimit = inboundLimit;
            }

            if (acquiredLimit is not null) Libp2pMetrics.InboundStreamsActive.Add(1, new KeyValuePair<string, object?>("protocol", limitedProtocolId));
            switch (top.Protocol)
            {
                case IConnectionProtocol tProto:
                    {
                        ConnectionContext ctx = new(this, session, top, isListener, options, activitySource, upgradeActivity);
                        upgradeTask = isListener ? tProto.ListenAsync(downChannel, ctx) : tProto.DialAsync(downChannel, ctx);
                        break;
                    }
                case ISessionProtocol sProto:
                    {
                        SessionContext ctx = CreateSessionContext();
                        upgradeTask = isListener ? sProto.ListenAsync(downChannel, ctx) : sProto.DialAsync(downChannel, ctx);
                        break;
                    }
                default:
                    if (isListener && top.Protocol is ISessionListenerProtocol listenerProtocol)
                    {
                        SessionContext ctx = CreateSessionContext();
                        upgradeTask = listenerProtocol.ListenAsync(downChannel, ctx);
                        break;
                    }

                    Type? genericInterface = top.Protocol.GetType().GetInterfaces()
                        .FirstOrDefault(i =>
                            i.IsGenericType &&
                            i.GetGenericTypeDefinition() == typeof(ISessionProtocol<,>));

                    if (genericInterface != null)
                    {
                        Type[] genericArguments = genericInterface.GetGenericArguments();
                        Type requestType = genericArguments[0];

                        if (options?.Argument is not null && !options.Argument.GetType().IsAssignableTo(requestType))
                        {
                            throw new ArgumentException($"Invalid request. Argument is of {options.Argument.GetType()} type which is not assignable to {requestType.FullName}");
                        }

                        System.Reflection.MethodInfo? dialAsyncMethod = genericInterface.GetMethod("DialAsync");
                        if (dialAsyncMethod != null)
                        {
                            SessionContext ctx = CreateSessionContext();
                            upgradeTask = (Task)dialAsyncMethod.Invoke(top.Protocol, [downChannel, ctx, options?.Argument])!;
                            break;
                        }
                    }
                    throw new Libp2pSetupException($"Protocol {top.Protocol} does not implement proper protocol interface");
            }

            return FinishAsync(upgradeTask);
        }
        catch (Exception ex)
        {
            try
            {
                if (options?.CompletionSource is not null) SetTaskCompletionSourceException(options.CompletionSource, ex);
                _ = downChannel.AbortAsync();
            }
            finally { Cleanup(); }
            throw;
        }

        async Task FinishAsync(Task task)
        {
            try
            {
                await task;
                // A protocol callback can resume this continuation inline before the core
                // cancellation callback gets to cancel the dial or abort the channel.
                if (dialCompletion is not null && GetRequestedCancellation() is { } canceled && !downChannel.GetAwaiter().IsCompleted)
                    throw new OperationCanceledException(canceled);
                if (downChannel is Channel completedChannel) await completedChannel.CompleteProtocolAsync();
                else await downChannel.CloseAsync();
            }
            catch (Exception ex)
            {
                // Channel helpers can turn canceled I/O into ChannelClosedException
                // before the upgrade's cancellation callback settles the dial.
                CancellationToken? cancellation = ex is OperationCanceledException or ChannelClosedException
                    ? GetRequestedCancellation()
                    : null;
                if (cancellation is { } token)
                {
                    options?.CompletionSource?.TrySetCanceled(token);
                }
                else if (options?.CompletionSource is { } completion)
                {
                    if (!task.IsCompletedSuccessfully && dialCompletion is not null)
                        MapToTaskCompletionSource(task, dialCompletion);
                    SetTaskCompletionSourceException(completion, ex);
                }
                if (cancellation is null || !downChannel.GetAwaiter().IsCompleted)
                    await downChannel.AbortAsync();
                if (task.IsFaulted)
                {
                    if (task.Exception?.GetBaseException() is { } failure && IsRoutineConnectionFailure(failure))
                        _logger?.LogDebug("Upgrade task cancelled (closed or duplicate connection): {Message}", failure.Message);
                    else _logger?.LogWarning(task.Exception, "Upgrade task failed");
                }
                throw;
            }
            finally
            {
                try { Cleanup(); }
                catch (Exception failure)
                {
                    if (options?.CompletionSource is not null) SetTaskCompletionSourceException(options.CompletionSource, failure);
                    throw;
                }
            }

            // After graceful close, cancellation can still settle the pending dial result.
            // Returning normally lets any enclosing upgrade preserve the channel's close.
            if (dialCompletion is not null)
            {
                if (GetRequestedCancellation() is { } canceled)
                    dialCompletion.TrySetCanceled(canceled);
                else
                    MapToTaskCompletionSource(task, dialCompletion);
            }
        }

        CancellationToken? GetRequestedCancellation()
        {
            if (upgradeToken.IsCancellationRequested) return upgradeToken;
            // Cleanup unlinks the upgrade token from these sources before result publication.
            if (connectionToken.IsCancellationRequested) return connectionToken;
            if (callerToken.IsCancellationRequested) return callerToken;
            return null;
        }

        void Cleanup()
        {
            if (Interlocked.Exchange(ref cleanedUp, 1) != 0) return;
            try { ReleaseInboundAllowance(); }
            finally
            {
                cancellationRegistration.Dispose();
                upgradeCancellation.Dispose();
                upgradeActivity?.Dispose();
            }
        }
    }

    private static bool IsRoutineConnectionFailure(Exception failure)
        => failure is ChannelClosedException or ChannelAbortedException or SessionExistsException ||
           failure is AggregateException aggregate && aggregate.InnerExceptions.Count > 0 &&
           aggregate.InnerExceptions.All(IsRoutineConnectionFailure);

    private void ThrowIfDisposed()
    {
        lock (Sessions) ObjectDisposedException.ThrowIf(_disposal is not null, this);
    }

    public ValueTask DisposeAsync()
    {
        Session[] sessions;
        Task[] listeners;
        TaskCompletionSource disposal;
        lock (Sessions)
        {
            if (_disposal is not null) return new(_disposal.Task);
            disposal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _disposal, disposal);
            sessions = [.. _connections.Union(Sessions)];
            listeners = [.. _listeners.Values.Select(listener => listener.Stopped.Task)];
        }
        // Notifications and service factories can synchronously reenter disposal.
        // Run cleanup after admission and factory publication release their locks.
        if (Monitor.IsEntered(Sessions) || _peerServicesLock.IsHeldByCurrentThread)
            _ = Task.Run(() => DisposeResourcesAsync(sessions, listeners, disposal));
        else _ = DisposeResourcesAsync(sessions, listeners, disposal);
        return new(disposal.Task);
    }

    private async Task DisposeResourcesAsync(Session[] sessions, Task[] listeners, TaskCompletionSource disposal)
    {
        List<Exception> failures = [];
        try
        {
            try { _listenerLifetime.Cancel(); }
            catch (Exception failure) { failures.Add(failure); }
            // Start every cleanup even if a listener cancellation callback failed.
            Task cleanup = Task.WhenAll(listeners.Concat(sessions.Select(session => session.DisconnectAsync())));
            try { await cleanup; }
            catch { failures.AddRange(cleanup.Exception!.InnerExceptions); }
        }
        catch (Exception failure) { failures.Add(failure); }
        finally
        {
            object[] peerServices;
            // Shutdown closes admission before waiting for an in-flight service factory.
            // Never hold Sessions while taking the service lock or disposing user code.
            lock (_peerServicesLock)
                peerServices = _ownedPeerServices.AsEnumerable().Reverse().Distinct(ReferenceEqualityComparer.Instance).ToArray();
            foreach (object service in peerServices)
            {
                try
                {
                    if (service is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync();
                    else if (service is IDisposable disposable) disposable.Dispose();
                }
                catch (Exception failure) { failures.Add(failure); }
            }
            try
            {
                _listenerLifetime.Dispose();
                peerActivity?.Dispose();
            }
            catch (Exception failure) { failures.Add(failure); }
        }
        if (failures.Count == 0) disposal.TrySetResult();
        else disposal.TrySetException(failures);
    }
}
