// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Multiformats.Address.Protocols;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.Relay;
using Nethermind.Libp2p.Protocols.Relay.Dto;

namespace Nethermind.Libp2p.Protocols;

/// <summary>
/// Circuit Relay v2 Hop protocol: reservation and connection initiation between clients and the relay.
/// Spec: <see href="https://github.com/libp2p/specs/blob/master/relay/circuit-v2.md">circuit-v2</see>.
/// </summary>
public class RelayHopProtocol : ISessionProtocol<HopMessage, HopMessage>
{
    internal const string ProtocolId = "/libp2p/circuit/relay/0.2.0/hop";
    /// <summary>How long the target has to answer a stop CONNECT; go-libp2p's relay uses the same one minute.</summary>
    internal static readonly TimeSpan StopHandshakeTimeout = TimeSpan.FromMinutes(1);
    private static readonly MessageParser<HopMessage> Parser = HopMessage.Parser;
    private readonly IRelayReservationStore _reservationStore;
    private readonly ILogger<RelayHopProtocol>? _logger;

    public RelayHopProtocol(IRelayReservationStore reservationStore, ILoggerFactory? loggerFactory = null)
    {
        _reservationStore = reservationStore ?? throw new ArgumentNullException(nameof(reservationStore));
        _logger = loggerFactory?.CreateLogger<RelayHopProtocol>();
    }

    public string Id => ProtocolId;

    public async Task ListenAsync(IChannel channel, ISessionContext context)
    {
        HopMessage request = await channel.ReadPrefixedProtobufAsync(Parser).ConfigureAwait(false);
        PeerId? remotePeerId = context.State.RemotePeerId;
        if (remotePeerId is null)
        {
            _logger?.LogWarning("Hop Listen: no remote peer id");
            await SendHopStatusAsync(channel, Status.MalformedMessage).ConfigureAwait(false);
            return;
        }

        // Spec: implementations should not accept reservations or connection initiations over relayed connections.
        if (context.State.RemoteAddress?.Has<P2PCircuit>() == true)
        {
            _logger?.LogDebug("Hop Listen: {Type} from {PeerId} over a relayed connection - PERMISSION_DENIED", request.Type, remotePeerId);
            await SendHopStatusAsync(channel, Status.PermissionDenied).ConfigureAwait(false);
            return;
        }

        switch (request.Type)
        {
            case HopMessage.Types.Type.Reserve:
                await HandleReserveAsync(channel, context, remotePeerId).ConfigureAwait(false);
                break;
            case HopMessage.Types.Type.Connect:
                await HandleConnectAsync(channel, context, request).ConfigureAwait(false);
                break;
            default:
                _logger?.LogWarning("Hop Listen: unexpected type {Type}", request.Type);
                await SendHopStatusAsync(channel, Status.UnexpectedMessage).ConfigureAwait(false);
                break;
        }
    }

    public async Task<HopMessage> DialAsync(IChannel channel, ISessionContext context, HopMessage request)
    {
        if (request.Type != HopMessage.Types.Type.Reserve && request.Type != HopMessage.Types.Type.Connect)
        {
            throw new ArgumentException("HopMessage type must be RESERVE or CONNECT when dialing.", nameof(request));
        }

        await channel.WriteSizeAndProtobufAsync(request).ConfigureAwait(false);
        HopMessage response = await channel.ReadPrefixedProtobufAsync(Parser).ConfigureAwait(false);
        return response;
    }

    private async Task HandleReserveAsync(IChannel channel, ISessionContext context, PeerId peerId)
    {
        ulong expire = (ulong)DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        // Relay addrs (without p2p-circuit) so the client can build circuit multiaddrs; spec 2.2.1. The relay's own
        // circuits through other relays are left out: it refuses hop requests that arrive over them.
        byte[][] addrs = context.Peer.ListenAddressesSnapshot.Where(a => !a.Has<P2PCircuit>()).Select(a => a.ToBytes()).ToArray();
        _reservationStore.Add(context.Peer.Identity.PeerId, peerId, expire, addrs, null, context);
        _logger?.LogDebug("Hop: RESERVE accepted for peer {PeerId}", peerId);

        var response = new HopMessage
        {
            Type = HopMessage.Types.Type.Status,
            Status = Status.Ok,
            Reservation = new Reservation { Expire = expire }
        };
        foreach (byte[] a in addrs)
        {
            response.Reservation.Addrs.Add(ByteString.CopyFrom(a));
        }
        await channel.WriteSizeAndProtobufAsync(response).ConfigureAwait(false);
    }

    private async Task HandleConnectAsync(IChannel channel, ISessionContext context, HopMessage request)
    {
        if (request.Peer?.Id is null || request.Peer.Id.IsEmpty)
        {
            _logger?.LogWarning("Hop: CONNECT with no peer id");
            await SendHopStatusAsync(channel, Status.MalformedMessage).ConfigureAwait(false);
            return;
        }

        PeerId targetPeerId = new(request.Peer.Id.ToByteArray());
        ReservationEntry? entry = _reservationStore.TryGet(context.Peer.Identity.PeerId, targetPeerId);
        if (entry is null)
        {
            _logger?.LogDebug("Hop: CONNECT to {Target} - NO_RESERVATION", targetPeerId);
            await SendHopStatusAsync(channel, Status.NoReservation).ConfigureAwait(false);
            return;
        }

        PeerId? initiatorPeerId = context.State.RemotePeerId;
        if (initiatorPeerId is null)
        {
            await SendHopStatusAsync(channel, Status.MalformedMessage).ConfigureAwait(false);
            return;
        }

        var connectStop = new StopMessage
        {
            Type = StopMessage.Types.Type.Connect,
            Peer = new Peer { Id = ByteString.CopyFrom(initiatorPeerId.Bytes) }
        };

        // The hop stream stays open for the whole circuit: the stop dial confirms it and relays its bytes.
        StopConnect stop = new(connectStop, channel);
        Task circuit = entry.SessionContext.DialAsync(stop, context.UpgradeOptions?.CancellationToken ?? context.Token);
        await Task.WhenAny(stop.Response, circuit).ConfigureAwait(false);
        Status status = stop.Response.IsCompleted ? stop.Response.Result : Status.ConnectionFailed;
        if (status != Status.Ok)
        {
            _logger?.LogDebug("Hop: CONNECT to {Target} - stop returned {Status}", targetPeerId, status);
            await SendHopStatusAsync(channel, status).ConfigureAwait(false);
        }
        else
        {
            _logger?.LogDebug("Hop: CONNECT to {Target} - OK", targetPeerId);
        }

        try
        {
            await circuit.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Hop: circuit from {Initiator} to {Target} ended with an error", initiatorPeerId, targetPeerId);
        }
    }

    /// <summary>
    /// Sends a stop CONNECT to the target. When the target accepts, confirms the circuit on the hop stream
    /// and relays bytes between the two streams until the circuit ends.
    /// </summary>
    private sealed class StopConnect(StopMessage request, IChannel hopChannel) : ISessionProtocol
    {
        private readonly TaskCompletionSource<Status> _response = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The target's status, or CONNECTION_FAILED when the stop stream fails or the target answers with anything but STATUS.</summary>
        public Task<Status> Response => _response.Task;

        public string Id => RelayStopProtocol.ProtocolId;

        public Task ListenAsync(IChannel downChannel, ISessionContext context) => throw new NotSupportedException();

        public async Task DialAsync(IChannel downChannel, ISessionContext context)
        {
            try
            {
                // Expiry aborts the stream, which ends a write the target never drains as well as the read.
                using CancellationTokenSource handshake = new(StopHandshakeTimeout, context.Clock);
                using CancellationTokenRegistration abort = handshake.Token.Register(static state => _ = ((IChannel)state!).AbortAsync(), downChannel);
                await downChannel.WriteSizeAndProtobufAsync(request).ConfigureAwait(false);
                StopMessage response = await downChannel.ReadPrefixedProtobufAsync(StopMessage.Parser).ConfigureAwait(false);
                if (response.Type != StopMessage.Types.Type.Status) return;
                _response.TrySetResult(response.Status);
                if (response.Status != Status.Ok) return;
            }
            finally
            {
                _response.TrySetResult(Status.ConnectionFailed);
            }

            await SendHopStatusAsync(hopChannel, Status.Ok).ConfigureAwait(false);
            await BridgeAsync(hopChannel, downChannel).ConfigureAwait(false);
        }
    }

    /// <summary>Relays bytes both ways until each side ends its writes. If either side fails, aborts both.</summary>
    private static async Task BridgeAsync(IChannel hop, IChannel stop)
    {
        Task hopToStop = ForwardAsync(hop, stop);
        Task stopToHop = ForwardAsync(stop, hop);
        try
        {
            await await Task.WhenAny(hopToStop, stopToHop).ConfigureAwait(false);
            await Task.WhenAll(hopToStop, stopToHop).ConfigureAwait(false);
        }
        catch
        {
            await hop.AbortAsync().ConfigureAwait(false);
            await stop.AbortAsync().ConfigureAwait(false);
            await Task.WhenAll(hopToStop, stopToHop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }
    }

    private static async Task ForwardAsync(IChannel from, IChannel to)
    {
        await foreach (ReadResult chunk in from.ReadAllAsync())
        {
            await chunk.WriteToAsync(to).OrThrow().ConfigureAwait(false);
        }

        await to.WriteEofAsync().ConfigureAwait(false);
    }

    private static async Task SendHopStatusAsync(IChannel channel, Status status)
    {
        var msg = new HopMessage
        {
            Type = HopMessage.Types.Type.Status,
            Status = status
        };
        await channel.WriteSizeAndProtobufAsync(msg).ConfigureAwait(false);
    }
}
