// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Multiformats.Address;
using Nethermind.Libp2p.Core;

[assembly: InternalsVisibleTo("Libp2p.E2eTests")]

namespace Nethermind.Libp2p.Protocols.Relay;

/// <summary>
/// In-memory store for relay slot reservations. Reservations are valid until <see cref="ExpireUtcSeconds"/> or until removed.
/// </summary>
public class RelayReservationStore : IRelayReservationStore
{
    private readonly ConcurrentDictionary<(PeerId Relay, PeerId Peer), ReservationEntry> _reservations = new();
    private readonly TimeProvider _clock;

    public RelayReservationStore() : this(TimeProvider.System)
    {
    }

    internal RelayReservationStore(TimeProvider clock)
    {
        _clock = clock;
    }

    public void Add(PeerId relay, PeerId peer, ulong expireUtcSeconds, IReadOnlyList<byte[]> addrs, byte[]? voucher, ISessionContext sessionContext)
    {
        _reservations[(relay, peer)] = new ReservationEntry(peer, expireUtcSeconds, addrs, voucher, sessionContext);
    }

    public ReservationEntry? TryGet(PeerId relay, PeerId peer)
    {
        while (_reservations.TryGetValue((relay, peer), out ReservationEntry? entry))
        {
            ulong nowUtc = (ulong)_clock.GetUtcNow().ToUnixTimeSeconds();
            if (entry.ExpireUtcSeconds > nowUtc)
            {
                return entry;
            }

            // If the entry changed before removal, retry with the current reservation.
            if (_reservations.TryRemove(new KeyValuePair<(PeerId, PeerId), ReservationEntry>((relay, peer), entry)))
            {
                break;
            }
        }

        return null;
    }

    public void Remove(PeerId relay, PeerId peer)
    {
        _reservations.TryRemove((relay, peer), out _);
    }
}
