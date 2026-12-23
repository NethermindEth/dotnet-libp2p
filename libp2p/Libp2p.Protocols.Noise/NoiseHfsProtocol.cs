// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.Noise.Hfs;

namespace Nethermind.Libp2p.Protocols;

/// <summary>
/// Noise with a hybrid post-quantum key exchange, <c>Noise_XXhfs_25519+MLKEM768_ChaChaPoly_SHA256</c>.
/// Traffic recorded today stays secret unless both X25519 and ML-KEM-768 are broken. Peers are still
/// authenticated by their libp2p identity keys, exactly as in <see cref="NoiseProtocol"/>.
/// </summary>
/// <remarks>
/// Experimental: this follows the working draft https://github.com/libp2p/specs/pull/727, and the protocol ID
/// may change before it is final. When <c>/noise</c> or TLS is offered as well, an attacker on the path can
/// tamper with the unauthenticated negotiation and make the peers settle on it.
/// </remarks>
public class NoiseHfsProtocol(ILoggerFactory? loggerFactory = null) : IConnectionProtocol
{
    // Held rather than inherited: the peer builder would otherwise reuse this instance where /noise is asked for.
    private readonly NoiseProtocol _noise = new(
        (initiator, localStatic) => new HfsHandshakeState(initiator, localStatic),
        loggerFactory?.CreateLogger<NoiseHfsProtocol>());

    public string Id => "/noise-mlkem768-hfs/0.2.0";

    public Task DialAsync(IChannel downChannel, IConnectionContext context) => _noise.DialAsync(downChannel, context);

    public Task ListenAsync(IChannel downChannel, IConnectionContext context) => _noise.ListenAsync(downChannel, context);
}
