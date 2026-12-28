// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Google.Protobuf;
using System.Buffers;
using System.Text;
using Nethermind.Libp2p.Channels;

namespace Nethermind.Libp2p.Core;

public interface IWriter
{
    /// <summary>Receives into pooled storage managed by the shared channel API.</summary>
    /// <param name="readAsync">
    /// Fills the supplied memory and returns its byte count, or zero for EOF. Destinations may
    /// be shorter than <paramref name="bufferSize"/>; access must stop when the callback completes.
    /// </param>
    /// <param name="bufferSize">Maximum receive size and logical size of each rented buffer.</param>
    /// <param name="token">Cancellation for receiving and channel writes.</param>
    /// <returns><see cref="IOResult.Ok"/> on source EOF, or the first unsuccessful write result.</returns>
    /// <remarks>
    /// The shared pump reuses storage only after every reader releases its lease, otherwise
    /// filling unused regions. Writers without ownership support receive detached copies.
    /// Source exceptions propagate. The caller decides when to publish EOF or close.
    /// </remarks>
    async ValueTask<IOResult> WriteFromAsync(
        Func<Memory<byte>, CancellationToken, ValueTask<int>> readAsync,
        int bufferSize, CancellationToken token = default)
    {
        return (IOResult)await WriterExtensions.WriteFromAsync(
            WriteReceivedAsync, readAsync, bufferSize, ArrayPool<byte>.Shared, token).ConfigureAwait(false);

        async ValueTask<Channels.IOResult> WriteReceivedAsync(
            PooledBuffer buffer, int length, int offset, CancellationToken cancellation)
            => (Channels.IOResult)await WriteAsync(buffer, length, offset, cancellation).ConfigureAwait(false);
    }

    /// <summary>Writes pooled storage while retaining an independent channel lease.</summary>
    /// <remarks>
    /// The caller may dispose its lease as soon as this method returns. Published bytes
    /// must remain unchanged while readers use them.
    /// Writers without ownership support detach a copy for their existing read contract.
    /// </remarks>
    ValueTask<IOResult> WriteAsync(PooledBuffer buffer, int length, int offset = 0, CancellationToken token = default)
        => WriteAsync(buffer.Memory.Slice(offset, length).ToArray(), token);

    /// <summary>Writes a pooled slice without consuming the caller's lease.</summary>
    /// <remarks>The writer must retain its own lease or detach a copy before this method returns.</remarks>
    ValueTask<IOResult> WriteAsync(PooledBuffer.Slice slice, CancellationToken token = default)
        => WriteAsync(slice.ReadOnlyMemory.ToArray(), token);

    /// <summary>Writes a UTF-8 line terminated by a newline.</summary>
    /// <param name="str">The text to write.</param>
    /// <param name="prependedWithSize">Whether to prefix the line with its byte length, including the newline, as a varint.</param>
    ValueTask<IOResult> WriteLineAsync(string str, bool prependedWithSize = true)
        => prependedWithSize
            ? WriteLineAsync(str, CancellationToken.None)
            : WriteAsync(EncodeLine(str, prependedWithSize: false));

    ValueTask<IOResult> WriteLineAsync(string str, CancellationToken token)
        => WriteAsync(EncodeLine(str, prependedWithSize: true), token);

    private static byte[] EncodeLine(string str, bool prependedWithSize)
    {
        int len = Encoding.UTF8.GetByteCount(str) + 1;
        int prefixLength = prependedWithSize ? VarInt.GetSizeInBytes(len) : 0;
        byte[] buf = new byte[prefixLength + len];
        int offset = 0;
        if (prependedWithSize)
        {
            VarInt.Encode(len, buf, ref offset);
        }
        Encoding.UTF8.GetBytes(str, 0, str.Length, buf, offset);
        buf[^1] = 0x0a;
        return buf;
    }

    ValueTask<IOResult> WriteVarintAsync(int val)
    {
        byte[] buf = new byte[VarInt.GetSizeInBytes(val)];
        int offset = 0;
        VarInt.Encode(val, buf, ref offset);
        return WriteAsync(buf);
    }

    ValueTask<IOResult> WriteVarintAsync(ulong val)
    {
        byte[] buf = new byte[VarInt.GetSizeInBytes(val)];
        int offset = 0;
        VarInt.Encode(val, buf, ref offset);
        return WriteAsync(buf);
    }

    ValueTask<IOResult> WriteSizeAndDataAsync(byte[] data)
    {
        byte[] buf = new byte[VarInt.GetSizeInBytes(data.Length) + data.Length];
        int offset = 0;
        VarInt.Encode(data.Length, buf, ref offset);
        Array.ConstrainedCopy(data, 0, buf, offset, data.Length);
        return WriteAsync(buf);
    }

    async ValueTask WriteSizeAndProtobufAsync<T>(T grpcMessage) where T : IMessage<T>
    {
        int length = grpcMessage.CalculateSize();
        byte[] buf = new byte[VarInt.GetSizeInBytes(length) + length];
        int offset = 0;
        VarInt.Encode(length, buf, ref offset);
        grpcMessage.WriteTo(buf.AsSpan(offset));
        await WriteAsync(buf);
    }

    /// <summary>
    /// Writes <paramref name="bytes"/> as one chunk, which is delivered whole or not at all.
    /// </summary>
    /// <remarks>
    /// Readers may retain the memory after this write completes. Its storage must stay unchanged.
    /// To forward a channel read with its storage lifetime intact, use <see cref="ReadResult.WriteToAsync"/>.
    /// Cancelling before any of the chunk has been read retracts it and reports
    /// <see cref="IOResult.Cancelled"/>. Once a read has taken part of it the remainder is still
    /// owed to the reader, so the call returns only after that remainder is consumed — reporting
    /// <see cref="IOResult.Ok"/>, because the bytes did arrive — or after the channel is closed.
    /// The token does not bound how long that takes.
    /// </remarks>
    ValueTask<IOResult> WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token = default);
    ValueTask<IOResult> WriteEofAsync(CancellationToken token = default);
}

