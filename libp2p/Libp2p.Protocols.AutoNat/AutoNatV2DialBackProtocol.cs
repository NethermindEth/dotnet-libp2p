// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.AutoNat;
using Nethermind.Libp2p.Protocols.AutoNat.Dto;

namespace Nethermind.Libp2p.Protocols;

/// <summary>
/// AutoNAT v2 dial back (<c>/libp2p/autonat/2/dial-back</c>): the server sends the request's nonce on a new
/// connection, and the client confirms it only if one of its <see cref="AutoNatClient"/> probes is waiting for it.
/// </summary>
public class AutoNatV2DialBackProtocol(TimeProvider? timeProvider = null) : ISessionProtocol<ulong, bool>
{
    public const string ProtocolId = "/libp2p/autonat/2/dial-back";

    // Limits follow the go-libp2p AutoNAT v2 client.
    private const int MaxMessageSize = 1024;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public string Id => ProtocolId;

    /// <summary>Sends <paramref name="nonce"/> and returns whether the client confirmed it.</summary>
    public async Task<bool> DialAsync(IChannel channel, ISessionContext context, ulong nonce)
    {
        await channel.WriteSizeAndProtobufAsync(new DialBack { Nonce = nonce }).ConfigureAwait(false);
        DialBackResponse response = await channel.ReadStrictlyPrefixedProtobufAsync(DialBackResponse.Parser, MaxMessageSize, context.UpgradeOptions?.CancellationToken ?? context.Token).ConfigureAwait(false);
        return response.Status == DialBackResponse.Types.DialBackStatus.Ok;
    }

    public async Task ListenAsync(IChannel channel, ISessionContext context)
    {
        using CancellationTokenSource timeout = new(ReadTimeout, _timeProvider);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, context.UpgradeOptions?.CancellationToken ?? context.Token);
        DialBack dialBack = await channel.ReadStrictlyPrefixedProtobufAsync(DialBack.Parser, MaxMessageSize, linked.Token).ConfigureAwait(false);

        // Only a connection the server dialed proves a dial back, not one this peer opened.
        if (context.Direction != ConnectionDirection.Inbound) throw new InvalidDataException("AutoNAT v2 dial back on a connection this peer opened");

        if ((context.Peer as IPeerServices)?.GetPeerService<AutoNatClient>()?.TryCompleteDialBack(dialBack.Nonce, context.State.LocalAddress, context.State) != true)
        {
            throw new InvalidDataException("AutoNAT v2 dial back with a nonce no probe is waiting for");
        }

        await channel.WriteSizeAndProtobufAsync(new DialBackResponse { Status = DialBackResponse.Types.DialBackStatus.Ok }).ConfigureAwait(false);
    }
}
