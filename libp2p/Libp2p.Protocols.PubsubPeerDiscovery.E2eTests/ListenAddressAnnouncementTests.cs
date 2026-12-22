// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Multiformats.Address;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Discovery;
using Nethermind.Libp2p.Core.TestsBase;
using Nethermind.Libp2p.Protocols;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Libp2p.Protocols.PubsubPeerDiscovery;
using Nethermind.Libp2p.Protocols.PubsubPeerDiscovery.Dto;
using NUnit.Framework;
using System.Collections.Concurrent;

namespace Libp2p.Protocols.PubsubPeerDiscovery.E2eTests;

public class ListenAddressAnnouncementTests
{
    /// <summary>
    /// Discovery started with the peer's own ListenAddresses announces them as they are at each
    /// broadcast. A broadcast while a listener revises its address must announce the revision
    /// whole, not the empty list between removing the old address and adding the new one.
    /// </summary>
    [Test]
    public async Task ABroadcastDoesNotReadAListenAddressHalfwayThroughARevision()
    {
        Identity identity = TestPeers.Identity(0);
        Multiaddress revised = "/ip4/192.168.1.6/tcp/4001";
        await using RevisingListener listener = await RevisingListener.StartAsync(identity, "/ip4/192.168.1.5/tcp/4001");
        ConcurrentQueue<Peer> announcements = new();
        await using PubsubRouter router = new(new PeerStore(), new PubsubSettings
        {
            GetMessageId = message =>
            {
                announcements.Enqueue(Peer.Parser.ParseFrom(message.Data));
                return PubsubSettings.ConcatFromAndSeqno(message);
            },
        });
        await router.StartAsync(listener.Peer);
        // Only the first broadcast comes from the loop; the test makes the second one itself.
        await using PubsubPeerDiscoveryProtocol discovery = new(router, new PeerStore(), new PubsubPeerDiscoverySettings { Interval = int.MaxValue }, listener.Peer);
        await discovery.StartDiscoveryAsync(listener.Peer.ListenAddresses);

        listener.ReadWhileRevising(revised, discovery.BroadcastPeerInfo);

        Assert.That(announcements.Last().Addrs.Select(a => Multiaddress.Decode(a.ToByteArray()).ToString()).ToArray(),
            Is.EqualTo(new[] { $"{revised}/p2p/{identity.PeerId}" }));
    }
}
