// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Multiformats.Address;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Discovery;
using Nethermind.Libp2p.Protocols;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Libp2p.Protocols.PubsubPeerDiscovery;
using Nethermind.Libp2p.Protocols.PubsubPeerDiscovery.Dto;
using NUnit.Framework;

namespace Libp2p.Protocols.PubsubPeerDiscovery.E2eTests;

public class NetworkDiscoveryTests
{
    [Test]
    [Retry(3)]
    public async Task Test_NetworkDiscoveredByEveryPeer()
    {
        string commonTopic = "test";

        int totalCount = 3;
        await using PubsubDiscoveryE2eTestSetup test = new();
        // This test only checks discovery; its idle topics should not penalize missing message deliveries.
        test.DefaultSettings.TopicScoreParams[commonTopic] = new() { MeshMessageDeliveriesThreshold = 0 };
        foreach (string discoveryTopic in test.DefaultDiscoverySettings.Topics)
            test.DefaultSettings.TopicScoreParams[discoveryTopic] = new() { MeshMessageDeliveriesThreshold = 0 };

        await test.AddPeersAsync(totalCount);
        test.Subscribe(commonTopic);

        // Each peer discovers peer 0; wait for an actual connection before proceeding.
        foreach ((int index, IPeerStore peerStore) in test.PeerStores.Skip(1))
        {
            TaskCompletionSource connectedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            test.Peers[index].OnConnected += _ => connectedTcs.TrySetResult();

            peerStore.Discover(test.Peers[0].ListenAddresses.ToArray());

            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
            try { await connectedTcs.Task.WaitAsync(cts.Token); }
            catch (OperationCanceledException) { /* proceed — mesh will catch up */ }
        }

        await test.WaitForFullMeshAsync(commonTopic);
    }

    [Test]
    public async Task Test_ConnectedPeerIsDiscoveredImmediatelyOnStartup()
    {
        await using PubsubDiscoveryE2eTestSetup test = new();
        // Far longer than the wait below: only the broadcast sent on startup can make the peer discoverable in time.
        test.DefaultDiscoverySettings = new PubsubPeerDiscoverySettings { Interval = 60_000 };
        foreach (string discoveryTopic in test.DefaultDiscoverySettings.Topics)
            test.DefaultSettings.TopicScoreParams[discoveryTopic] = new() { MeshMessageDeliveriesThreshold = 0 };

        // AddPeersAsync starts discovery before the peers are connected, so restart it once they are.
        await test.AddPeersAsync(2);
        foreach (PubsubPeerDiscoveryProtocol discovery in test.Discovery.Values)
            await discovery.DisposeAsync();

        _ = await test.Peers[1].DialAsync([.. test.Peers[0].ListenAddresses]);

        // Observe the announcements peer 1 sends to peer 0 on the discovery topic.
        TaskCompletionSource<byte[]> announced = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ITopic topic = test.Routers[0].GetTopic(test.DefaultDiscoverySettings.Topics[0]);
        topic.OnMessage += (_, payload) => announced.TrySetResult(payload);

        // Isolate discovery from the addresses exchanged by Identify on connection.
        PeerStore receiverStore = new();
        TaskCompletionSource discovered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        receiverStore.OnNewPeer += _ => discovered.TrySetResult();
        test.Discovery[0] = new(test.Routers[0], receiverStore, test.DefaultDiscoverySettings, test.Peers[0]);
        test.Discovery[1] = new(test.Routers[1], test.PeerStores[1], test.DefaultDiscoverySettings, test.Peers[1]);

        await test.Discovery[0].StartDiscoveryAsync(test.Peers[0].ListenAddresses);
        await Task.Delay(1000); // let peer 1 learn that peer 0 is subscribed
        PeerId senderId = test.Peers[1].Identity.PeerId;
        const string bareEndpoint = "/ip4/127.0.0.1/tcp/1";
        Multiaddress bareAddress = Multiaddress.Decode(bareEndpoint);
        string completeAddress = $"/ip4/127.0.0.1/tcp/2/p2p/{senderId}";
        string[] expectedAddresses = [$"{bareEndpoint}/p2p/{senderId}", completeAddress];
        await test.Discovery[1].StartDiscoveryAsync([bareAddress, Multiaddress.Decode(completeAddress)]);

        Peer announcement = Peer.Parser.ParseFrom(await announced.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.That(announcement.Addrs.Select(a => Multiaddress.Decode(a.ToByteArray()).ToString()),
            Is.EqualTo(expectedAddresses));
        await discovered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(receiverStore.TryGetPeerInfo(senderId, out PeerMetadata? discoveredPeer), Is.True);
        Assert.That(discoveredPeer?.Addresses?.Select(a => a.ToString()), Is.EquivalentTo(expectedAddresses));
        Assert.That(bareAddress.ToString(), Is.EqualTo(bareEndpoint));

        Assert.That(test.PeerStores[1].TryGetPeerInfo(test.Peers[0].Identity.PeerId, out _), Is.True, "peer 1 did not discover peer 0");
    }
}
