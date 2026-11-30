// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Nethermind.Libp2p.Core;

namespace Nethermind.Libp2p;

/// <summary>Inbound stream allowances for built-in protocols. Null explicitly disables a family's limit.</summary>
/// <remarks>Totals span all local peers sharing the builder's registrations. Pubsub versions share one allowance.</remarks>
public sealed class BuiltInProtocolLimits
{
    public InboundStreamLimit? Identify { get; init; } = new(512, 64);
    public InboundStreamLimit? IdentifyPush { get; init; } = new(512, 64);
    /// <remarks>
    /// Ping's <see href="https://github.com/libp2p/specs/blob/master/ping/ping.md">specification</see>
    /// says a listener "SHOULD accept at most two streams per peer". Two is only safe counted per
    /// local and remote pair, so this is the one family that opts into <see cref="InboundStreamLimit.PerLocalPeer"/>:
    /// one instance is shared by every local peer of a factory, and counted per remote alone a peer
    /// holding one stream at each of three local peers would have the third refused. The trade is
    /// that a remote may hold two at each local peer rather than two across the factory; the total
    /// of 512 still spans them all.
    /// </remarks>
    public InboundStreamLimit? Ping { get; init; } = new(512, 2, perLocalPeer: true);
    public InboundStreamLimit? RelayStop { get; init; } = new(512, 64);
    public InboundStreamLimit? RelayHop { get; init; } = new(512, 64);
    public InboundStreamLimit? Pubsub { get; init; } = new(512, 64);
}
