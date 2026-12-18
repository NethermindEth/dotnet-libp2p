// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Multiformats.Address;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.Relay.Dto;

namespace Nethermind.Libp2p.Protocols;

/// <summary>
/// Circuit Relay v2 Stop protocol: governs connection termination between the relay and the target peer.
/// Spec: <see href="https://github.com/libp2p/specs/blob/master/relay/circuit-v2.md">circuit-v2</see>.
/// </summary>
public class RelayStopProtocol : ISessionProtocol<StopMessage, StopMessage>
{
    internal const string ProtocolId = "/libp2p/circuit/relay/0.2.0/stop";
    private static readonly MessageParser<StopMessage> Parser = StopMessage.Parser;
    private readonly ILogger<RelayStopProtocol>? _logger;

    public RelayStopProtocol(ILoggerFactory? loggerFactory = null)
    {
        _logger = loggerFactory?.CreateLogger<RelayStopProtocol>();
    }

    public string Id => ProtocolId;

    public async Task ListenAsync(IChannel channel, ISessionContext context)
    {
        StopMessage request = await channel.ReadPrefixedProtobufAsync(Parser).ConfigureAwait(false);
        if (request.Type != StopMessage.Types.Type.Connect)
        {
            _logger?.LogWarning("Stop Listen: unexpected type {Type}", request.Type);
            await SendStatusAsync(channel, Status.UnexpectedMessage).ConfigureAwait(false);
            return;
        }

        if (request.Peer?.Id is null || request.Peer.Id.IsEmpty)
        {
            _logger?.LogWarning("Stop Listen: CONNECT with no initiator peer id");
            await SendStatusAsync(channel, Status.MalformedMessage).ConfigureAwait(false);
            return;
        }

        PeerId initiatorPeerId = new(request.Peer.Id.ToByteArray());
        if (context.State.RemoteAddress is not { } relayAddr || CreateConnection(context) is not { } connection)
        {
            _logger?.LogDebug("Stop Listen: not accepting relayed connections, CONNECT from {Initiator} - CONNECTION_FAILED", initiatorPeerId);
            await SendStatusAsync(channel, Status.ConnectionFailed).ConfigureAwait(false);
            return;
        }

        try
        {
            await SendStatusAsync(channel, Status.Ok).ConfigureAwait(false);
        }
        catch
        {
            connection.Dispose();
            throw;
        }

        // The stop stream is now the relayed connection.
        _logger?.LogDebug("Stop Listen: accepted relayed connection from {Initiator}", initiatorPeerId);
        Multiaddress remoteAddr = relayAddr.Encapsulate($"/p2p-circuit/p2p/{initiatorPeerId}");
        await P2pCircuitProtocol.RunConnectionAsync(connection, channel, context, remoteAddr).ConfigureAwait(false);
    }

    public async Task<StopMessage> DialAsync(IChannel channel, ISessionContext context, StopMessage request)
    {
        if (request.Type != StopMessage.Types.Type.Connect)
        {
            throw new ArgumentException("StopMessage must be CONNECT when dialing.", nameof(request));
        }

        _logger?.LogDebug("Stop Dial: sending CONNECT");
        await channel.WriteSizeAndProtobufAsync(request).ConfigureAwait(false);
        StopMessage response = await channel.ReadPrefixedProtobufAsync(Parser).ConfigureAwait(false);
        _logger?.LogDebug("Stop Dial: received STATUS {Status}", response.Status);
        return response;
    }

    private INewConnectionContext? CreateConnection(ISessionContext context)
    {
        try
        {
            return context.Peer.GetProtocol<P2pCircuitProtocol>()?.CreateInboundConnection(context.Peer, context.State.RemotePeerId);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Stop Listen: could not create the relayed connection");
            return null;
        }
    }

    private static async Task SendStatusAsync(IChannel channel, Status status)
    {
        var msg = new StopMessage
        {
            Type = StopMessage.Types.Type.Status,
            Status = status
        };
        await channel.WriteSizeAndProtobufAsync(msg).ConfigureAwait(false);
    }
}
