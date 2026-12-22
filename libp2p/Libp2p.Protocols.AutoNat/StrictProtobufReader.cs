// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Google.Protobuf;
using Nethermind.Libp2p.Core;

namespace Nethermind.Libp2p.Protocols.AutoNat;

internal static class StrictProtobufReader
{
    // A Multiformats unsigned varint: at most nine bytes, minimally encoded.
    private const int MaxVarintBytes = 9;

    /// <summary>Reads a message prefixed by its length as an unsigned varint, refusing a prefix that isn't minimal or is longer than nine bytes.</summary>
    /// <exception cref="InvalidDataException">The length prefix is malformed or exceeds <paramref name="maxMessageLength"/>, or the message is malformed.</exception>
    public static async ValueTask<T> ReadStrictlyPrefixedProtobufAsync<T>(this IReader reader, MessageParser<T> parser, int maxMessageLength, CancellationToken token) where T : IMessage<T>
    {
        ulong length = 0;
        for (int i = 0; ; i++)
        {
            if (i == MaxVarintBytes) throw new InvalidDataException("Length prefix longer than nine bytes");
            byte next;
            using (ReadResult read = await reader.ReadAsync(1, token: token).ConfigureAwait(false))
            {
                next = read.OrThrow().Span[0];
            }

            // A last byte of zero after the first adds nothing: the encoding isn't minimal.
            if (i > 0 && next == 0) throw new InvalidDataException("Length prefix is not minimally encoded");
            length |= (ulong)(next & 0x7f) << (7 * i);
            if ((next & 0x80) == 0) break;
        }

        if (length > (ulong)maxMessageLength)
        {
            throw new InvalidDataException($"Incoming protobuf message size {length} exceeds the limit of {maxMessageLength}");
        }

        using ReadResult message = await reader.ReadAsync((int)length, token: token).ConfigureAwait(false);
        try
        {
            return parser.ParseFrom(message.OrThrow().Span);
        }
        catch (InvalidProtocolBufferException e)
        {
            throw new InvalidDataException(e.Message, e);
        }
    }
}
