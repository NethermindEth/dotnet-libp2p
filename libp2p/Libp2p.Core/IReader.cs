// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Google.Protobuf;
using System.Runtime.CompilerServices;
using System.Text;
using Nethermind.Libp2p.Core.Exceptions;

namespace Nethermind.Libp2p.Core;

public interface IReader
{
    /// <summary>Reads contiguous bytes. Dispose the result once its data is no longer used.</summary>
    /// <remarks>
    /// The data can be backed by pooled storage, which is valid only until disposal. Copy it,
    /// or retain it with <see cref="ReadResult.ToSlice"/>, to keep it longer.
    /// </remarks>
    ValueTask<ReadResult> ReadAsync(int length,
        ReadBlockingMode blockingMode = ReadBlockingMode.WaitAll,
        CancellationToken token = default);

    #region Read helpers
    /// <summary>Reads scoped chunks. Each result is disposed when enumeration advances or ends.</summary>
    /// <remarks>Use <see cref="ReadResult.WriteToAsync"/> to forward a chunk during its iteration.</remarks>
    async IAsyncEnumerable<ReadResult> ReadAllAsync(
        [EnumeratorCancellation] CancellationToken token = default)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            using ReadResult result = await ReadAsync(0, ReadBlockingMode.WaitAny, token).ConfigureAwait(false);
            if (!HasData(result.Result, token)) yield break;
            yield return result;
        }
    }

    private static bool HasData(IOResult result, CancellationToken token) => result switch
    {
        IOResult.Ok => true,
        IOResult.Ended => false,
        IOResult.Cancelled when token.IsCancellationRequested => throw new OperationCanceledException(token),
        IOResult.Aborted => throw new ChannelAbortedException(),
        _ => throw new ChannelClosedException(result),
    };

    /// <summary>Reads a UTF-8 line with a maximum payload of 1,024 bytes, including any trailing newline.</summary>
    /// <exception cref="InvalidDataException">The declared payload exceeds 1,024 bytes.</exception>
    /// <exception cref="FormatException">The length prefix exceeds <see cref="int.MaxValue"/> or five bytes.</exception>
    Task<string> ReadLineAsync() => ReadLineAsync(1024);

    /// <summary>Reads a UTF-8 line with a bounded payload.</summary>
    /// <param name="maxLength">Maximum payload length in bytes, including any trailing newline, excluding the length prefix.</param>
    /// <param name="token">Cancellation token for both prefix and payload reads.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxLength"/> is negative.</exception>
    /// <exception cref="InvalidDataException">The declared payload exceeds <paramref name="maxLength"/>.</exception>
    /// <exception cref="FormatException">The length prefix exceeds <see cref="int.MaxValue"/> or five bytes.</exception>
    async Task<string> ReadLineAsync(int maxLength, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxLength);

        int size = await ReadVarintAsync(token);
        if (size > maxLength)
        {
            throw new InvalidDataException($"Incoming line size {size} exceeds the limit of {maxLength} bytes");
        }

        using ReadResult read = await ReadAsync(size, token: token);
        return Encoding.UTF8.GetString(read.OrThrow().Span).TrimEnd('\n');
    }

    Task<int> ReadVarintAsync(CancellationToken token = default)
    {
        return VarInt.Decode(this, token);
    }

    Task<ulong> ReadVarintUlongAsync()
    {
        return VarInt.DecodeUlong(this);
    }

    Task<ulong> ReadVarintUlongAsync(CancellationToken token)
    {
        return VarInt.DecodeUlong(this, token);
    }

    ValueTask<T> ReadPrefixedProtobufAsync<T>(MessageParser<T> parser, CancellationToken token = default) where T : IMessage<T>
    {
        return ReadPrefixedProtobufAsync(parser, int.MaxValue, token);
    }

    async ValueTask<T> ReadPrefixedProtobufAsync<T>(MessageParser<T> parser, int maxMessageLength, CancellationToken token) where T : IMessage<T>
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxMessageLength);

        ulong messageLength = await ReadVarintUlongAsync(token);
        if (messageLength > (ulong)maxMessageLength)
        {
            throw new InvalidDataException($"Incoming protobuf message size {messageLength} exceeds the limit of {maxMessageLength}");
        }

        using ReadResult read = await ReadAsync((int)messageLength, token: token);
        return parser.ParseFrom(read.OrThrow().Span);
    }
    #endregion
}
