// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Multiformats.Address;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.TestsBase;
using Nethermind.Libp2p.Protocols.Relay;
using NSubstitute;
using NUnit.Framework;

namespace Libp2p.E2eTests;

public class RelayReservationStoreTests
{
    [Test]
    public void LookupReturnsRefreshedSessionWhenOldEntryExpiresDuringLookup()
    {
        DateTimeOffset expiryTime = DateTimeOffset.UnixEpoch.AddHours(1);
        ulong expiry = (ulong)expiryTime.ToUnixTimeSeconds();
        Clock clock = new(expiryTime.AddSeconds(-1));
        RelayReservationStore store = new(clock);
        PeerId relay = TestPeers.Identity(1).PeerId;
        PeerId peer = TestPeers.Identity(0).PeerId;
        ISessionContext refreshedSession = Substitute.For<ISessionContext>();

        store.Add(relay, peer, expiry, [], null, Substitute.For<ISessionContext>());

        // Renew after TryGet reads the old entry but before the old entry expires.
        clock.OnRead = () =>
        {
            store.Add(relay, peer, expiry + 60, [], null, refreshedSession);
            clock.UtcNow = expiryTime.AddSeconds(1);
        };

        Assert.That(store.TryGet(relay, peer)?.SessionContext, Is.SameAs(refreshedSession));
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = now;
        public Action? OnRead { get; set; }

        public override DateTimeOffset GetUtcNow()
        {
            Action? onRead = OnRead;
            OnRead = null;
            onRead?.Invoke();
            return UtcNow;
        }
    }
}
