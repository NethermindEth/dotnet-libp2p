// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Collections.Specialized;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using Google.Protobuf;
using Multiformats.Address;
using Multiformats.Address.Protocols;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Exceptions;
using Nethermind.Libp2p.Core.Utils;
using Nethermind.Libp2p.Protocols.AutoNat.Dto;
using ResponseStatus = Nethermind.Libp2p.Protocols.AutoNat.Dto.DialResponse.Types.ResponseStatus;

namespace Nethermind.Libp2p.Protocols.AutoNat;

/// <summary>
/// Tracks the reachability of the local peer's direct listen addresses. Each probe asks one AutoNAT v2 server to dial
/// an address back; the reachability of an address is decided over the recent results of several servers.
/// </summary>
/// <remarks>A peer service: get it with <c>GetPeerService&lt;AutoNatClient&gt;()</c> on a peer built with <c>WithAutoNat()</c>.</remarks>
public sealed class AutoNatClient : IRestrictedConnectionAdmission, IDisposable
{
    // Limits follow the go-libp2p AutoNAT v2 client.
    private const int MaxAddresses = 10;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);
    // Servers each address remembers being asked by; a forgotten one sees the address as new.
    private const int AskedServers = 16;

    private readonly ILocalPeer _peer;
    private readonly AutoNatV2ClientSettings _settings;
    private readonly TimeProvider _timeProvider;
    private readonly AutoNatV2ClientProtocol _protocol;
    private readonly Lock _lock = new();
    private readonly List<Candidate> _addresses = [];
    private readonly Dictionary<ulong, PendingProbe> _pending = [];
    // Reachability changes in the order they were applied, delivered by one caller at a time.
    private readonly Queue<AddressReachability> _changes = [];
    private bool _delivering;
    private long _snapshotVersion;
    private long _appliedSnapshotVersion;
    private long _requests;

    public AutoNatClient(ILocalPeer peer, AutoNatV2ClientSettings? settings = null, TimeProvider? timeProvider = null)
    {
        _peer = peer ?? throw new ArgumentNullException(nameof(peer));
        _settings = settings ?? new AutoNatV2ClientSettings();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _protocol = new AutoNatV2ClientProtocol(OnRequestSent);
        _peer.ListenAddresses.CollectionChanged += OnListenAddressesChanged;
        Track();
    }

    /// <summary>
    /// Raised when an address's decided reachability changes, and with <see cref="Reachability.Unknown"/> when a decided
    /// address stops being a listen address. Raised outside the client's lock, one change at a time and in the order the
    /// changes happened, also for changes a handler causes; when listen addresses change, it is raised outside the peer's
    /// update, on the thread pool unless a handler is running, so a handler may stop listeners too.
    /// </summary>
    public event Action<AddressReachability>? ReachabilityChanged;

    /// <summary>A snapshot of every tracked listen address.</summary>
    public IReadOnlyList<AddressReachability> Addresses
    {
        get
        {
            lock (_lock) return [.. _addresses.Select(a => a.State)];
        }
    }

    /// <summary>
    /// Asks <paramref name="server"/> to dial back one of the tracked addresses and records the answer. The server is
    /// asked first about addresses it hasn't been asked about, then about those it was asked about longest ago, so it
    /// takes turns over the addresses it can dial.
    /// </summary>
    /// <returns>The server's answer, or null if there is no address to probe or the answer doesn't check out: the server didn't dial, or the dial back it reported didn't bring this probe's nonce over a matching transport.</returns>
    /// <exception cref="InvalidDataException">The server broke the protocol.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="token"/> was canceled, or the server didn't answer within 15 seconds.</exception>
    /// <exception cref="ProtocolNotSupportedException">The server doesn't serve AutoNAT v2.</exception>
    public async Task<AutoNatProbeResult?> ProbeAsync(ISession server, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        // A canceled probe asks nothing, so it mustn't count as asking.
        token.ThrowIfCancellationRequested();
        // The interfaces behind a wildcard bind can change without any listen address changing.
        Track();
        DeliverChanges();
        PeerId serverId = server.RemotePeerId;
        Candidate[] candidates;
        long turn;
        lock (_lock)
        {
            // Ties go to the address any server was asked about longest ago.
            candidates = [.. _addresses.OrderBy(a => a.AskedAt(serverId)).ThenBy(a => a.LastAsked).Take(MaxAddresses)];
            if (candidates.Length == 0) return null;
            turn = ++_requests;
            // The server tries the first address first, so it counts as asked even if no answer comes.
            candidates[0].Ask(serverId, turn);
        }

        ulong nonce = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(sizeof(ulong)));
        PendingProbe pending = new(serverId);
        TaskCompletionSource<Multiaddress?> dialBack = pending.DialBack;
        lock (_lock) _pending.Add(nonce, pending);
        try
        {
            using CancellationTokenSource timeout = new(ProbeTimeout, _timeProvider);
            using CancellationTokenSource probe = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, token);
            // Sent without the /p2p suffix, like go-libp2p.
            DialRequest request = new() { Nonce = nonce, Addrs = { candidates.Select(a => ByteString.CopyFrom(new Multiaddress { Protocols = [.. a.Address.Protocols.Where(p => p is not P2P)] }.ToBytes())) } };
            DialResponse response;
            try
            {
                response = await server.DialAsync(_protocol, request, probe.Token).ConfigureAwait(false);
            }
            catch (ChannelClosedException e) when (probe.IsCancellationRequested)
            {
                // A read cut short by the timeout or the caller can surface as a closed channel.
                throw new OperationCanceledException(e.Message, e, probe.Token);
            }

            if (response.Status != ResponseStatus.Ok)
            {
                // A refusal passes over every address.
                if (response.Status == ResponseStatus.EDialRefused) Ask(candidates, serverId, turn);
                return null;
            }

            // A response with a status the spec doesn't define is discarded, so it can't change the order either.
            if (response.DialStatus is not (DialStatus.Ok or DialStatus.EDialError or DialStatus.EDialBackError)) return null;

            // The server dials the first address it can, so it passed over the ones before.
            Ask(candidates.AsSpan(0, (int)response.AddrIdx + 1), serverId, turn);
            Candidate dialed = candidates[response.AddrIdx];
            Reachability reachability = response.DialStatus switch
            {
                DialStatus.EDialError => Reachability.Private,
                // Only our nonce proves a dial back.
                DialStatus.Ok or DialStatus.EDialBackError when dialBack.Task.IsCompletedSuccessfully && SameTransport(dialBack.Task.Result, dialed.Address) => Reachability.Public,
                _ => Reachability.Unknown,
            };
            return reachability == Reachability.Unknown ? null : Record(dialed, new AutoNatProbeResult(dialed.Address, serverId, reachability));
        }
        finally
        {
            lock (_lock) _pending.Remove(nonce);
        }
    }

    /// <summary>
    /// Confirms a dial back carrying the nonce of a running probe, received on <paramref name="localAddress"/> over the
    /// connection whose state is <paramref name="connection"/>.
    /// </summary>
    internal bool TryCompleteDialBack(ulong nonce, Multiaddress? localAddress, State? connection = null)
    {
        lock (_lock)
        {
            // The nonce proves a dial back only on another connection than the one the request went out on.
            return _pending.TryGetValue(nonce, out PendingProbe? pending) &&
                (connection is null || !ReferenceEquals(connection, pending.RequestConnection)) &&
                pending.DialBack.TrySetResult(localAddress);
        }
    }

    // Remembers the connection a request goes out on, before the server can dial back.
    private void OnRequestSent(ulong nonce, State? connection)
    {
        lock (_lock)
        {
            if (_pending.TryGetValue(nonce, out PendingProbe? pending)) pending.RequestConnection = connection;
        }
    }

    IReadOnlyCollection<string> IRestrictedConnectionAdmission.Protocols { get; } = [AutoNatV2DialBackProtocol.ProtocolId];

    // A server may dial back with the identity it took the request on, which the peer would refuse as a duplicate of
    // the request's session: one such connection is let in for each of the server's running probes.
    IDisposable? IRestrictedConnectionAdmission.TryAdmit(PeerId remotePeerId)
    {
        lock (_lock)
        {
            // Counted on the probe, so a connection the server keeps open doesn't count against its next one.
            if (_pending.Values.FirstOrDefault(p => p.Server == remotePeerId && !p.HasConnection) is not { } probe) return null;
            probe.HasConnection = true;
            return new DialBackConnection(this, probe);
        }
    }

    public void Dispose() => _peer.ListenAddresses.CollectionChanged -= OnListenAddressesChanged;

    private AutoNatProbeResult Record(Candidate candidate, AutoNatProbeResult result)
    {
        lock (_lock)
        {
            // Removed during the probe, even if listened on again since.
            if (!_addresses.Contains(candidate)) return result;
            AddressReachability previous = candidate.State;
            candidate.State = previous.Add(result);
            if (candidate.State.Reachability != previous.Reachability) _changes.Enqueue(candidate.State);
        }
        DeliverChanges();
        return result;
    }

    // Changes are queued in the order they're applied, under the lock, and raised outside it by one caller at a time:
    // a change a handler causes, or that another thread applies meanwhile, waits for the change being raised.
    private void DeliverChanges()
    {
        while (true)
        {
            AddressReachability change;
            lock (_lock)
            {
                if (_delivering || !_changes.TryDequeue(out change!)) return;
                _delivering = true;
            }
            try
            {
                ReachabilityChanged?.Invoke(change);
            }
            finally
            {
                lock (_lock) _delivering = false;
            }
        }
    }

    private void Ask(ReadOnlySpan<Candidate> candidates, PeerId server, long turn)
    {
        lock (_lock)
        {
            foreach (Candidate candidate in candidates) candidate.Ask(server, turn);
        }
    }

    // A handler that changes listen addresses would reenter the collection's change, so the changes are raised outside
    // it: by the delivery under way, if any, otherwise on the thread pool.
    private void OnListenAddressesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Track();
        bool post;
        lock (_lock) post = !_delivering && _changes.Count > 0;
        if (post) _ = Task.Run(DeliverChanges);
    }

    // New candidates start Unknown; addresses no longer listened on are dropped with their results.
    private void Track()
    {
        // The copy is taken outside _lock, because the peer raises changes under its own lock, so a newer copy can
        // overtake it. Only the newest is applied.
        long version = Interlocked.Increment(ref _snapshotVersion);
        Multiaddress[] current = [.. ExpandWildcards(_peer.ListenAddressesSnapshot).Where(IsCandidate)];
        lock (_lock)
        {
            if (version < _appliedSnapshotVersion) return;
            _appliedSnapshotVersion = version;
            foreach (Candidate removed in _addresses.Where(a => !current.Contains(a.Address)).ToArray())
            {
                _addresses.Remove(removed);
                if (removed.State.Reachability != Reachability.Unknown) _changes.Enqueue(removed.State with { Reachability = Reachability.Unknown, Results = [] });
            }

            foreach (Multiaddress added in current.Where(a => !_addresses.Exists(s => s.Address.Equals(a))))
            {
                _addresses.Add(new Candidate(added));
            }
        }
    }

    // A wildcard bind listens on every interface, so a server can dial each interface's address but never the wildcard.
    private static IEnumerable<Multiaddress> ExpandWildcards(IEnumerable<Multiaddress> addresses)
    {
        IPAddress[]? interfaces = null;
        foreach (Multiaddress addr in addresses)
        {
            if (addr.GetDirectIPAddress() is not { } ip || !(ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)))
            {
                yield return addr;
                continue;
            }

            interfaces ??= InterfaceAddresses();
            // The transports here bind :: dual-mode, so it serves the IPv4 interfaces too.
            foreach (IPAddress local in interfaces.Where(a => a.AddressFamily == ip.AddressFamily || ip.Equals(IPAddress.IPv6Any)))
            {
                Multiaddress expanded = addr.Clone();
                expanded.Protocols[0] = local.AddressFamily == AddressFamily.InterNetworkV6 ? new IP6(local) : new IP4(local);
                yield return expanded;
            }
        }
    }

    // Track runs while the peer publishes a listen address, so it must not throw; the next probe tries again.
    private static IPAddress[] InterfaceAddresses()
    {
        try
        {
            return [.. IpHelper.GetListenerAddresses()];
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }

    // The same addresses a server would dial: a direct IP that is a public candidate, unless private ones are allowed.
    private bool IsCandidate(Multiaddress addr) => addr.GetDirectIPAddress() is { } ip && (_settings.AllowPrivateAddresses || ip.IsPublicAddressCandidate());

    // The spec lets the client check that the dial back used the reported address's transport. The protocols after the
    // IP are compared, so address and port translation still pass; a connection that doesn't record its local address
    // passes too.
    private static bool SameTransport(Multiaddress? local, Multiaddress dialed) => local is null || Transport(local).SequenceEqual(Transport(dialed));

    // Without /p2p and /certhash, like go-libp2p, and /webrtc-direct, as the WebRTC transport records only the UDP endpoint.
    private static IEnumerable<string> Transport(Multiaddress addr) =>
        addr.Protocols.Skip(1).Select(p => p.Name).Where(name => name is not ("p2p" or "certhash" or "webrtc-direct"));

    private sealed class PendingProbe(PeerId server)
    {
        public PeerId Server => server;
        public TaskCompletionSource<Multiaddress?> DialBack { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // The state of the connection the request went out on, if the session has one.
        public State? RequestConnection { get; set; }
        // Whether a restricted dial-back connection is open for this probe.
        public bool HasConnection { get; set; }
    }

    private sealed class DialBackConnection(AutoNatClient client, PendingProbe probe) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) lock (client._lock) probe.HasConnection = false;
        }
    }

    // One registration of a listen address: listening on it again starts a new one.
    private sealed class Candidate(Multiaddress address)
    {
        // The request number of the last request that asked each recent server about the address.
        private readonly Dictionary<PeerId, long> _asked = [];

        public Multiaddress Address => address;
        public AddressReachability State { get; set; } = new(address, Reachability.Unknown, []);
        public long LastAsked { get; private set; }

        public long AskedAt(PeerId server) => _asked.GetValueOrDefault(server);

        public void Ask(PeerId server, long turn)
        {
            _asked[server] = Math.Max(AskedAt(server), turn);
            LastAsked = Math.Max(LastAsked, turn);
            if (_asked.Count > AskedServers) _asked.Remove(_asked.MinBy(a => a.Value).Key);
        }
    }
}
