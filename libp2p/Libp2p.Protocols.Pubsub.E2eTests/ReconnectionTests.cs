// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Libp2p.Protocols.Pubsub.E2eTests;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Discovery;
using NUnit.Framework;

namespace Libp2p.Protocols.PubsubPeerDiscovery.E2eTests;

public class ReconnectionTests
{
    [Test]
    public async Task Test_CanReconnect_AsListener()
    {
        string commonTopic = "test";

        int totalCount = 2;
        await using PubsubE2eTestSetup test = new();

        await test.AddPeersAsync(totalCount);
        test.Subscribe(commonTopic);
        foreach ((_, IPeerStore peerStore) in test.PeerStores.Skip(1))
        {
            peerStore.Discover([.. test.Peers[0].ListenAddresses]);
        }

        await test.WaitForFullMeshAsync(commonTopic);

        await DisconnectAsync(test.Peers[0]);

        await test.WaitForBrokenMeshAsync(commonTopic);
        TestContext.Out.WriteLine("Disconnected");

        await test.WaitForFullMeshAsync(commonTopic);
    }

    [Test]
    public async Task Test_CanReconnect_AsDialer()
    {
        string commonTopic = "test";

        int totalCount = 2;
        await using PubsubE2eTestSetup test = new();

        await test.AddPeersAsync(totalCount);
        test.Subscribe(commonTopic);
        foreach ((_, IPeerStore peerStore) in test.PeerStores.Skip(1))
        {
            peerStore.Discover([.. test.Peers[0].ListenAddresses]);
        }

        await test.WaitForFullMeshAsync(commonTopic);

        await DisconnectAsync(test.Peers[1]);

        await test.WaitForBrokenMeshAsync(commonTopic);
        TestContext.Out.WriteLine("Disconnected");

        await test.WaitForFullMeshAsync(commonTopic);
    }

    private static Task DisconnectAsync(ILocalPeer peer) =>
        Task.WhenAll(peer.Sessions.Select(session => session.DisconnectAsync()));

    [Test]
    public async Task Test_CanTrace()
    {
        string commonTopic = "test";

        int totalCount = 2;
        await using PubsubE2eTestSetup test = new();

        await test.AddPeersAsync(totalCount);
        test.Subscribe(commonTopic);
        foreach ((_, IPeerStore peerStore) in test.PeerStores.Skip(1))
        {
            peerStore.Discover([.. test.Peers[0].ListenAddresses]);
        }

        await test.WaitForFullMeshAsync(commonTopic);
    }
}
