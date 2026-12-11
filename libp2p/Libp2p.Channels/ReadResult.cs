// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

namespace Nethermind.Libp2p.Channels;

/// <summary>A contiguous read and its storage lease. Copies share one idempotently disposable lease.</summary>
/// <remarks>Owned memory is valid until disposal. Call <see cref="ToSlice"/> to acquire an independent lease.</remarks>
public readonly struct ReadResult : IDisposable
{
    private readonly ReadOnlyMemory<byte> _borrowed;
    internal PooledBuffer.Slice? Owner { get; }

    private ReadResult(IOResult result, ReadOnlyMemory<byte> borrowed, PooledBuffer.Slice? owner = null)
    {
        Result = result;
        _borrowed = borrowed;
        Owner = owner;
    }

    public static readonly ReadResult Ended = new(IOResult.Ended, default);
    public static readonly ReadResult Cancelled = new(IOResult.Cancelled, default);
    public static readonly ReadResult Aborted = new(IOResult.Aborted, default);
    public static readonly ReadResult Empty = new(IOResult.Ok, default);
    public IOResult Result { get; }
    public bool IsOwned => Owner is not null;

    /// <summary>The contents as one region.</summary>
    public ReadOnlyMemory<byte> Data => Owner is null ? _borrowed : Owner.ReadOnlyMemory;
    public ReadOnlySpan<byte> Span => Data.Span;
    public int Length => Owner is null ? _borrowed.Length : Owner.Length;

    /// <summary>Creates a successful read over stable borrowed storage that consumers may retain.</summary>
    public static ReadResult Ok(ReadOnlyMemory<byte> data) => new(IOResult.Ok, data);

    /// <summary>Transfers the supplied slice lease to a successful read. Disposing the result releases that lease.</summary>
    public static ReadResult FromOwnedSlice(PooledBuffer.Slice slice)
    {
        ArgumentNullException.ThrowIfNull(slice);
        return new(IOResult.Ok, default, slice);
    }

    public PooledBuffer.Slice ToSlice() => Owner is not null
        ? Owner.LeaseSlice(0, Owner.Length)
        : throw new InvalidOperationException("A borrowed read has no pooled lease to retain.");

    /// <summary>Forwards the bytes to a writer or returns this read's failure status.</summary>
    /// <remarks>The writer retains pooled bytes before this method returns. The caller still owns this result.</remarks>
    public ValueTask<IOResult> WriteToAsync(IWriter writer, CancellationToken token = default)
    {
        if (Result != IOResult.Ok) return ValueTask.FromResult(Result);
        ArgumentNullException.ThrowIfNull(writer);
        return Owner is null ? writer.WriteAsync(_borrowed, token) : writer.WriteAsync(Owner, token);
    }

    public byte[] ToArray() => Data.ToArray();
    public void Dispose() => Owner?.Dispose();
}
