// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;

namespace Nethermind.Libp2p.Core;

public interface ILibp2pPeerFactoryBuilder : IPeerFactoryBuilder
{
    /// <summary>
    /// Provides access to the underlying service collection for advanced protocol integration.
    /// This enables protocols like KadDHT to register their services properly.
    /// </summary>
    IServiceCollection Services { get; }

    public ILibp2pPeerFactoryBuilder WithPlaintextEnforced();

    /// <summary>Selects the standard pubsub handlers. Register a router with <c>AddPubsub()</c> and start it explicitly.</summary>
    public ILibp2pPeerFactoryBuilder WithPubsub();

    public ILibp2pPeerFactoryBuilder WithRelay();
    public ILibp2pPeerFactoryBuilder WithQuic();

    /// <summary>
    /// Offers the experimental hybrid post-quantum Noise handshake before the other security protocols.
    /// </summary>
    /// <param name="allowFallback">
    /// Whether to also offer <c>/noise</c> and TLS, for peers without the hybrid handshake. The negotiation is not
    /// authenticated, so an attacker on the path can force that fallback. Pass <c>false</c> to refuse such
    /// connections instead.
    /// </param>
    public ILibp2pPeerFactoryBuilder WithNoiseHfs(bool allowFallback = true) => throw new NotSupportedException();
}
