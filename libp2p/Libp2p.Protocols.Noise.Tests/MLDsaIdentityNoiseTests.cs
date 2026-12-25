// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Dto;
using Nethermind.Libp2p.Core.TestsBase;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Libp2p.Protocols.Noise.Tests;

[TestFixture]
[Parallelizable(scope: ParallelScope.All)]
public class MLDsaIdentityNoiseTests
{
    [TestCase(KeyType.Pkcs8, KeyType.Pkcs8)]
    [TestCase(KeyType.Pkcs8, KeyType.Ed25519)]
    [TestCase(KeyType.Ed25519, KeyType.Pkcs8)]
    public async Task Test_HandshakeCompletes_WithMLDsaIdentity(KeyType dialerKeyType, KeyType listenerKeyType)
    {
        Identity dialerIdentity = new(keyType: dialerKeyType);
        Identity listenerIdentity = new(keyType: listenerKeyType);

        IChannel downChannel = new TestChannel();
        IChannel downChannelFromProtocolPov = ((TestChannel)downChannel).Reverse();

        State dialerState = new() { RemoteAddress = $"/ip4/0.0.0.0/tcp/0/p2p/{listenerIdentity.PeerId}" };
        IConnectionContext dialerContext = Substitute.For<IConnectionContext>();
        dialerContext.Peer.Identity.Returns(dialerIdentity);
        dialerContext.Peer.ListenAddresses.Returns([TestPeers.Multiaddr(dialerIdentity)]);
        dialerContext.State.Returns(dialerState);
        TestChannel dialerUpChannel = new();
        dialerContext.Upgrade(Arg.Any<UpgradeOptions>()).Returns(dialerUpChannel);

        State listenerState = new() { RemoteAddress = "/ip4/0.0.0.0/tcp/0" };
        IConnectionContext listenerContext = Substitute.For<IConnectionContext>();
        listenerContext.Peer.Identity.Returns(listenerIdentity);
        listenerContext.Peer.ListenAddresses.Returns([TestPeers.Multiaddr(listenerIdentity)]);
        listenerContext.State.Returns(listenerState);
        TestChannel listenerUpChannel = new();
        listenerContext.Upgrade(Arg.Any<UpgradeOptions>()).Returns(listenerUpChannel);

        Task listenTask = new NoiseProtocol().ListenAsync(downChannel, listenerContext);
        Task dialTask = new NoiseProtocol().DialAsync(downChannelFromProtocolPov, dialerContext);

        int sent = 42;
        ValueTask<IOResult> writeTask = dialerUpChannel.Reverse().WriteVarintAsync(sent);
        int received = await listenerUpChannel.Reverse().ReadVarintAsync();
        await writeTask;

        await dialerUpChannel.CloseAsync();
        await listenerUpChannel.CloseAsync();
        await downChannel.CloseAsync();
        await dialTask;
        await listenTask;

        Assert.Multiple(() =>
        {
            Assert.That(received, Is.EqualTo(sent));
            Assert.That(dialerState.RemotePublicKey, Is.EqualTo(listenerIdentity.PublicKey));
            Assert.That(listenerState.RemotePublicKey, Is.EqualTo(dialerIdentity.PublicKey));
        });
    }
}
