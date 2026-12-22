// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Google.Protobuf;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.AutoNat.Dto;
using ResponseStatus = Nethermind.Libp2p.Protocols.AutoNat.Dto.DialResponse.Types.ResponseStatus;

namespace Nethermind.Libp2p.Protocols.AutoNat;

/// <summary>Client side of <c>/libp2p/autonat/2/dial-request</c>, dialed by <see cref="AutoNatClient"/> on a server's session.</summary>
/// <param name="onRequestSent">Called with the request's nonce and the state of the connection it goes out on, before it is sent.</param>
internal sealed class AutoNatV2ClientProtocol(Action<ulong, State?>? onRequestSent = null) : ISessionProtocol<DialRequest, DialResponse>
{
    private const int MaxMessageSize = 8192;
    // The most a server should ask for; the client resets the stream rather than pay more.
    private const ulong MaxDialDataBytes = 100_000;
    private static readonly Message DialData = new() { DialDataResponse = new DialDataResponse { Data = ByteString.CopyFrom(new byte[4096]) } };

    public string Id => AutoNatV2ServerProtocol.ProtocolId;

    public Task ListenAsync(IChannel channel, ISessionContext context) => throw new NotSupportedException("AutoNatV2ServerProtocol serves dial requests.");

    public async Task<DialResponse> DialAsync(IChannel channel, ISessionContext context, DialRequest request)
    {
        CancellationToken token = context.UpgradeOptions?.CancellationToken ?? context.Token;
        onRequestSent?.Invoke(request.Nonce, context.State);
        await channel.WriteSizeAndProtobufAsync(new Message { DialRequest = request }).ConfigureAwait(false);
        Message message = await channel.ReadStrictlyPrefixedProtobufAsync(Message.Parser, MaxMessageSize, token).ConfigureAwait(false);

        uint? paidFor = null;
        if (message.MsgCase == Message.MsgOneofCase.DialDataRequest)
        {
            DialDataRequest dataRequest = message.DialDataRequest;
            paidFor = dataRequest.AddrIdx;
            if (dataRequest.AddrIdx >= request.Addrs.Count || dataRequest.NumBytes > MaxDialDataBytes)
            {
                throw new InvalidDataException($"Refusing {dataRequest.NumBytes} bytes of dial data for address {dataRequest.AddrIdx}");
            }

            ulong chunk = (ulong)DialData.DialDataResponse.Data.Length;
            for (ulong sent = 0; sent < dataRequest.NumBytes; sent += chunk)
            {
                ulong left = dataRequest.NumBytes - sent;
                await channel.WriteSizeAndProtobufAsync(left >= chunk ? DialData : new Message { DialDataResponse = new DialDataResponse { Data = UnsafeByteOperations.UnsafeWrap(DialData.DialDataResponse.Data.Memory[..(int)left]) } }).ConfigureAwait(false);
            }

            message = await channel.ReadStrictlyPrefixedProtobufAsync(Message.Parser, MaxMessageSize, token).ConfigureAwait(false);
        }

        if (message.MsgCase != Message.MsgOneofCase.DialResponse)
        {
            throw new InvalidDataException($"Expected a dial response, got {message.MsgCase}");
        }

        if (message.DialResponse.Status == ResponseStatus.Ok && message.DialResponse.AddrIdx >= request.Addrs.Count)
        {
            throw new InvalidDataException($"Dial response for address {message.DialResponse.AddrIdx} of {request.Addrs.Count}");
        }

        // The server dials the address it asked dial data for.
        if (message.DialResponse.Status == ResponseStatus.Ok && paidFor is { } index && message.DialResponse.AddrIdx != index)
        {
            throw new InvalidDataException($"Dial response for address {message.DialResponse.AddrIdx} after dial data for address {index}");
        }

        return message.DialResponse;
    }
}
