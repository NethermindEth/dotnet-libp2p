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
using Nethermind.Libp2p.Core.Utils;
using Nethermind.Libp2p.Protocols.AutoNat.Dto;
using ResponseStatus = Nethermind.Libp2p.Protocols.AutoNat.Dto.DialResponse.Types.ResponseStatus;

namespace Nethermind.Libp2p.Protocols.AutoNat;

/// <summary>
/// Tracks the reachability of the local peer's direct listen addresses. Each probe asks one AutoNAT v2 server to dial
/// an address back; the reachability of an address is decided over the recent results of several servers.
/// </summary>
/// <remarks>A peer service: get it with <c>GetPeerService&lt;AutoNatClient&gt;()</c> on a peer built with <c>WithAutoNat()</c>.</remarks>
public sealed class AutoNatClient : IDisposable
{
    // Limits follow the go-libp2p AutoNAT v2 client.
    private const int MaxAddresses = 10;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);

    private readonly ILocalPeer _peer;
    private readonly AutoNatV2ClientSettings _settings;
    private readonly TimeProvider _timeProvider;
    private readonly AutoNatV2ClientProtocol _protocol = new();
    private readonly Lock _lock = new();
    private readonly List<AddressReachability> _addresses = [];
    private readonly Dictionary<ulong, TaskCompletionSource<Multiaddress?>> _pending = [];
    private long _snapshotVersion;
    private long _appliedSnapshotVersion;

    public AutoNatClient(ILocalPeer peer, AutoNatV2ClientSettings? settings = null, TimeProvider? timeProvider = null)
    {
        _peer = peer ?? throw new ArgumentNullException(nameof(peer));
        _settings = settings ?? new AutoNatV2ClientSettings();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _peer.ListenAddresses.CollectionChanged += OnListenAddressesChanged;
        Track();
    }

    /// <summary>
    /// Raised when an address's decided reachability changes, and with <see cref="Reachability.Unknown"/> when a decided
    /// address stops being a listen address. Raised outside the client's lock; when listen addresses change, it runs
    /// while the peer updates them, so handlers should return quickly.
    /// </summary>
    public event Action<AddressReachability>? ReachabilityChanged;

    /// <summary>A snapshot of every tracked listen address.</summary>
    public IReadOnlyList<AddressReachability> Addresses
    {
        get
        {
            lock (_lock) return [.. _addresses];
        }
    }

    /// <summary>
    /// Asks <paramref name="server"/> to dial back one of the tracked addresses and records the answer. Addresses the
    /// server has no result for go first; otherwise the addresses take turns.
    /// </summary>
    /// <returns>The server's answer, or null if there is no address to probe or the answer doesn't check out: the server didn't dial, or the dial back it reported didn't bring this probe's nonce over a matching transport.</returns>
    /// <exception cref="InvalidDataException">The server broke the protocol.</exception>
    public async Task<AutoNatProbeResult?> ProbeAsync(ISession server, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        // The interfaces behind a wildcard bind can change without any listen address changing.
        Track();
        Multiaddress[] candidates;
        lock (_lock)
        {
            candidates = [.. _addresses.OrderBy(a => a.Results.Any(r => r.Server == server.RemotePeerId)).Take(MaxAddresses).Select(a => a.Address)];
            if (candidates.Length == 0) return null;
            // The server dials the first address it can, so the head goes last next time.
            MoveToEnd(candidates[0]);
        }

        ulong nonce = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(sizeof(ulong)));
        TaskCompletionSource<Multiaddress?> dialBack = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock) _pending.Add(nonce, dialBack);
        try
        {
            using CancellationTokenSource timeout = new(ProbeTimeout, _timeProvider);
            using CancellationTokenSource probe = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, token);
            // Sent without the /p2p suffix, like go-libp2p.
            DialRequest request = new() { Nonce = nonce, Addrs = { candidates.Select(a => ByteString.CopyFrom(new Multiaddress { Protocols = [.. a.Protocols.Where(p => p is not P2P)] }.ToBytes())) } };
            DialResponse response = await server.DialAsync(_protocol, request, probe.Token).ConfigureAwait(false);
            if (response.Status != ResponseStatus.Ok) return null;

            Multiaddress addr = candidates[response.AddrIdx];
            // So does the one it dialed: a head it can't dial would otherwise leave the rest in the same order.
            lock (_lock) MoveToEnd(addr);
            Reachability reachability = response.DialStatus switch
            {
                DialStatus.EDialError => Reachability.Private,
                // Only our nonce proves a dial back.
                DialStatus.Ok or DialStatus.EDialBackError when dialBack.Task.IsCompletedSuccessfully && SameTransport(dialBack.Task.Result, addr) => Reachability.Public,
                _ => Reachability.Unknown,
            };
            return reachability == Reachability.Unknown ? null : Record(new AutoNatProbeResult(addr, server.RemotePeerId, reachability));
        }
        finally
        {
            lock (_lock) _pending.Remove(nonce);
        }
    }

    /// <summary>Confirms a dial back carrying the nonce of a running probe, received on <paramref name="localAddress"/>.</summary>
    internal bool TryCompleteDialBack(ulong nonce, Multiaddress? localAddress)
    {
        lock (_lock) return _pending.TryGetValue(nonce, out TaskCompletionSource<Multiaddress?>? dialBack) && dialBack.TrySetResult(localAddress);
    }

    public void Dispose() => _peer.ListenAddresses.CollectionChanged -= OnListenAddressesChanged;

    private AutoNatProbeResult Record(AutoNatProbeResult result)
    {
        AddressReachability? changed = null;
        lock (_lock)
        {
            int i = _addresses.FindIndex(a => a.Address.Equals(result.Address));
            if (i < 0) return result; // No longer a listen address.
            AddressReachability previous = _addresses[i];
            _addresses[i] = previous.Add(result);
            if (_addresses[i].Reachability != previous.Reachability) changed = _addresses[i];
        }
        if (changed is not null) ReachabilityChanged?.Invoke(changed);
        return result;
    }

    // Under _lock.
    private void MoveToEnd(Multiaddress address)
    {
        int i = _addresses.FindIndex(a => a.Address.Equals(address));
        if (i < 0) return; // No longer a listen address.
        _addresses.Add(_addresses[i]);
        _addresses.RemoveAt(i);
    }

    private void OnListenAddressesChanged(object? sender, NotifyCollectionChangedEventArgs e) => Track();

    // New candidates start Unknown; addresses no longer listened on are dropped with their results.
    private void Track()
    {
        // The copy is taken outside _lock, because the peer raises changes under its own lock, so a newer copy can
        // overtake it. Only the newest is applied.
        long version = Interlocked.Increment(ref _snapshotVersion);
        Multiaddress[] current = [.. ExpandWildcards(_peer.ListenAddressesSnapshot).Where(IsCandidate)];
        List<AddressReachability> forgotten = [];
        lock (_lock)
        {
            if (version < _appliedSnapshotVersion) return;
            _appliedSnapshotVersion = version;
            foreach (AddressReachability removed in _addresses.Where(a => !current.Contains(a.Address)).ToArray())
            {
                _addresses.Remove(removed);
                if (removed.Reachability != Reachability.Unknown) forgotten.Add(removed with { Reachability = Reachability.Unknown, Results = [] });
            }

            foreach (Multiaddress added in current.Where(a => !_addresses.Exists(s => s.Address.Equals(a))))
            {
                _addresses.Add(new AddressReachability(added, Reachability.Unknown, []));
            }
        }
        foreach (AddressReachability address in forgotten) ReachabilityChanged?.Invoke(address);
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
            foreach (IPAddress local in interfaces.Where(a => a.AddressFamily == ip.AddressFamily))
            {
                Multiaddress expanded = addr.Clone();
                expanded.Protocols[0] = ip.AddressFamily == AddressFamily.InterNetworkV6 ? new IP6(local) : new IP4(local);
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

    // The spec lets the client check that the dial back used the reported address's transport. Only TCP is told
    // apart from the rest: QUIC connections don't record their local address.
    private static bool SameTransport(Multiaddress? local, Multiaddress dialed) => local is null || local.Has<TCP>() == dialed.Has<TCP>();
}
