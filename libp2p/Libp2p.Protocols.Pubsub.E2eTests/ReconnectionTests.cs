// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Libp2p.Protocols.Pubsub.E2eTests;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Discovery;
using NUnit.Framework;

namespace Libp2p.Protocols.PubsubPeerDiscovery.E2eTests;

public class ReconnectionTests
{
    [TestCase(0, TestName = "Test_CanReconnect_AsListener")]
    [TestCase(1, TestName = "Test_CanReconnect_AsDialer")]
    public async Task Test_CanReconnect(int disconnectingPeerIndex)
    {
        const string commonTopic = "test";
        await using PubsubE2eTestSetup test = new();

        await test.AddPeersAsync(2);
        test.Subscribe(commonTopic);
        test.PeerStores[1].Discover([.. test.Peers[0].ListenAddresses]);

        await test.WaitForFullMeshAsync(commonTopic);

        ILocalPeer peer = test.Peers[disconnectingPeerIndex];
        ISession originalSession = peer.Sessions.Single();
        TaskCompletionSource reconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.OnConnected += OnConnected;
        try
        {
            await originalSession.DisconnectAsync();
            await reconnected.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            peer.OnConnected -= OnConnected;
        }

        await test.WaitForFullMeshAsync(commonTopic);

        void OnConnected(ISession session)
        {
            if (!ReferenceEquals(session, originalSession) && session.RemotePeerId == originalSession.RemotePeerId)
            {
                reconnected.TrySetResult();
            }
        }
    }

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
