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
    private readonly ConcurrentDictionary<PeerId, ReservationEntry> _reservations = new();
    private readonly TimeProvider _clock;

    public RelayReservationStore() : this(TimeProvider.System)
    {
    }

    internal RelayReservationStore(TimeProvider clock)
    {
        _clock = clock;
    }

    public void Add(PeerId peer, ulong expireUtcSeconds, IReadOnlyList<byte[]> addrs, byte[]? voucher, ISessionContext sessionContext)
    {
        _reservations[peer] = new ReservationEntry(peer, expireUtcSeconds, addrs, voucher, sessionContext);
    }

    public ReservationEntry? TryGet(PeerId peer)
    {
        while (_reservations.TryGetValue(peer, out ReservationEntry? entry))
        {
            ulong nowUtc = (ulong)_clock.GetUtcNow().ToUnixTimeSeconds();
            if (entry.ExpireUtcSeconds > nowUtc)
            {
                return entry;
            }

            // If the entry changed before removal, retry with the current reservation.
            if (_reservations.TryRemove(new KeyValuePair<PeerId, ReservationEntry>(peer, entry)))
            {
                break;
            }
        }

        return null;
    }

    public void Remove(PeerId peer)
    {
        _reservations.TryRemove(peer, out _);
    }
}
