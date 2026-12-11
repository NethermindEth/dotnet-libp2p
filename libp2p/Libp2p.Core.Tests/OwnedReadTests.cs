// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Diagnostics.Metrics;
using System.Runtime.InteropServices;
using Nethermind.Libp2p.Channels;
using Nethermind.Libp2p.Core.Metrics;
using NSubstitute;

namespace Nethermind.Libp2p.Core.Tests;

public class OwnedReadTests
{
    [Test]
    [NonParallelizable]
    public async Task ThrowingMetricCallbackReleasesTheUnreturnedRead()
    {
        using MeterListener listener = new();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument == Libp2pMetrics.DataReceivedBytes) meterListener.EnableMeasurementEvents(instrument);
        };
        InvalidOperationException failure = new("Metric callback failed");
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => throw failure);
        listener.Start();
        PoisonPool pool = new();
        Channel channel = new();
        PooledBuffer source = PooledBuffer.Rent(1, pool);
        Task<IOResult> write = channel.WriteAsync(source, 1).AsTask();
        source.Dispose();
        try
        {
            Assert.That(Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                using ReadResult read = await channel.Reverse.ReadAsync(1);
            }), Is.SameAs(failure));
            Assert.That(await write, Is.EqualTo(IOResult.Ok));
            Assert.That(pool.Returns, Is.EqualTo(1));
        }
        finally
        {
            await channel.CloseAsync();
        }
    }

    [Test]
    public async Task AsyncUnwrapDetachesAndDisposesOwnedReads()
    {
        PoisonPool pool = new();
        Channel channel = new();
        PooledBuffer source = PooledBuffer.Rent(3, pool);
        new byte[] { 3, 7, 11 }.CopyTo(source.Memory);
        Task<IOResult> write = channel.WriteAsync(source, 3).AsTask();
        source.Dispose();
        ReadOnlyMemory<byte> data = await channel.Reverse.ReadAsync(3).OrThrow();
        Assert.That(await write, Is.EqualTo(IOResult.Ok));
        Assert.That(pool.Returns, Is.EqualTo(1));
        Assert.That(data.ToArray(), Is.EqualTo(new byte[] { 3, 7, 11 }));
        await channel.CloseAsync();
    }

    [Test]
    public async Task AsyncUnwrapReturnsBorrowedDataWithoutCopying()
    {
        Channel channel = new();
        byte[] data = [3, 7, 11];
        Task<IOResult> write = channel.WriteAsync(data).AsTask();
        ReadOnlyMemory<byte> read = await channel.Reverse.ReadAsync(3).OrThrow();
        Assert.That(await write, Is.EqualTo(IOResult.Ok));
        Assert.That(read.Equals(data.AsMemory()), Is.True);
        await channel.CloseAsync();
    }

    [Test]
    public async Task ReadKeepsPoolRentalUntilTheConsumerDisposesIt()
    {
        PoisonPool pool = new();
        Channel channel = new();
        PooledBuffer source = PooledBuffer.Rent(4, pool);
        new byte[] { 3, 7, 11, 19 }.CopyTo(source.Memory);
        Task<IOResult> write = channel.WriteAsync(source, 4).AsTask();
        using ReadResult read = await channel.Reverse.ReadAsync(4);
        Assert.That(await write, Is.EqualTo(IOResult.Ok));
        source.Dispose();
        await channel.AbortAsync();
        Assert.That(pool.Returns, Is.Zero);
        Assert.That(read.IsOwned, Is.True);
        Assert.That(read.Data.ToArray(), Is.EqualTo(new byte[] { 3, 7, 11, 19 }));
        read.Dispose();
        Assert.That(pool.Returns, Is.EqualTo(1));
        Assert.Throws<ObjectDisposedException>(() => _ = read.Data);
    }

    [Test]
    public async Task BorrowedWritesAreReadWithoutCopying()
    {
        Channel channel = new();
        byte[] data = [3, 7, 11];
        Task<IOResult> write = channel.WriteAsync(data).AsTask();
        using ReadResult read = await channel.Reverse.ReadAsync(3);
        Assert.That(await write, Is.EqualTo(IOResult.Ok));
        Assert.That(read.IsOwned, Is.False);
        Assert.That(MemoryMarshal.TryGetArray(read.Data, out ArraySegment<byte> segment), Is.True);
        Assert.That(segment.Array, Is.SameAs(data));
        await channel.CloseAsync();
    }

    [Test]
    public async Task ReadSpanningBorrowedWritesOwnsOneJoinedRegion()
    {
        Channel channel = new();
        byte[] first = [3, 7];
        byte[] second = [11, 19, 23];
        Task<ReadResult> reading = channel.Reverse.ReadAsync(5).AsTask();
        Assert.That(await channel.WriteAsync(first), Is.EqualTo(IOResult.Ok));
        Assert.That(await channel.WriteAsync(second), Is.EqualTo(IOResult.Ok));
        using ReadResult read = await reading.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(read.IsOwned, Is.True);
        Assert.That(read.Length, Is.EqualTo(5));
        Assert.That(read.Span.SequenceEqual(new byte[] { 3, 7, 11, 19, 23 }), Is.True);
        await channel.CloseAsync();
    }

    [Test]
    public async Task WriterWithoutOwnershipSupportDetachesPooledInput()
    {
        Channel channel = new();
        IWriter writer = new WriterWithoutOwnership(channel);
        PoisonPool pool = new();
        PooledBuffer source = PooledBuffer.Rent(3, pool);
        new byte[] { 3, 7, 11 }.CopyTo(source.Memory);
        Task<IOResult> write = writer.WriteAsync(source, 3).AsTask();
        source.Dispose();
        using ReadResult read = await channel.Reverse.ReadAsync(3);
        Assert.That(await write, Is.EqualTo(IOResult.Ok));
        Assert.That(pool.Returns, Is.EqualTo(1));
        Assert.That(read.IsOwned, Is.False);
        Assert.That(read.Data.ToArray(), Is.EqualTo(new byte[] { 3, 7, 11 }));
        await channel.CloseAsync();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ForwardingKeepsBytesAliveAfterTheReadIsDisposed(bool destinationWithoutOwnership)
    {
        Channel source = new();
        Channel destination = new();
        IWriter writer = destinationWithoutOwnership ? new WriterWithoutOwnership(destination) : destination;
        PoisonPool pool = new();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        try
        {
            using PooledBuffer buffer = PooledBuffer.Rent(5, pool);
            new byte[] { 0, 3, 7, 11, 0 }.CopyTo(buffer.Memory);
            Task<IOResult> write = source.WriteAsync(buffer, 3, offset: 1, token: timeout.Token).AsTask();
            buffer.Dispose();
            using ReadResult read = await source.Reverse.ReadAsync(3, token: timeout.Token);
            Assert.That(await write, Is.EqualTo(IOResult.Ok));

            ValueTask<IOResult> forwarding = read.WriteToAsync(writer, timeout.Token);
            read.Dispose();
            Assert.That(pool.Returns, Is.EqualTo(destinationWithoutOwnership ? 1 : 0));
            using ReadResult received = await destination.Reverse.ReadAsync(3, token: timeout.Token);
            Assert.That(await forwarding, Is.EqualTo(IOResult.Ok));
            Assert.That(received.IsOwned, Is.EqualTo(!destinationWithoutOwnership));
            Assert.That(received.Data.ToArray(), Is.EqualTo(new byte[] { 3, 7, 11 }));
            Assert.That(pool.Returns, Is.EqualTo(destinationWithoutOwnership ? 1 : 0));
            received.Dispose();
            Assert.That(pool.Returns, Is.EqualTo(1));
        }
        finally
        {
            await source.CloseAsync();
            await destination.CloseAsync();
        }
    }

    [Test]
    public void CustomReaderTransfersTheSuppliedSliceToItsConsumer()
    {
        PoisonPool pool = new();
        using PooledBuffer buffer = PooledBuffer.Rent(4, pool);
        new byte[] { 0, 3, 7, 0 }.CopyTo(buffer.Memory);
        using ReadResult read = ReadResult.FromOwnedSlice(buffer[1..3]);
        buffer.Dispose();
        Assert.That(read.IsOwned, Is.True);
        Assert.That(read.OrThrow().ToArray(), Is.EqualTo(new byte[] { 3, 7 }));
        read.Dispose();
        Assert.That(pool.Returns, Is.EqualTo(1));
    }

    [Test]
    public async Task ForwardingBorrowedDataPassesTheSameMemoryAndReturnsTheWriteResult()
    {
        ReadOnlyMemory<byte> data = new byte[] { 0, 1, 2, 3, 4, 0 }.AsMemory(1, 4);
        using CancellationTokenSource cancellation = new();
        IWriter writer = Substitute.For<IWriter>();
        writer.WriteAsync(data, cancellation.Token).Returns(ValueTask.FromResult(IOResult.Aborted));

        ReadResult read = ReadResult.Ok(data);
        Assert.That(await read.WriteToAsync(writer, cancellation.Token), Is.EqualTo(IOResult.Aborted));
        await writer.Received(1).WriteAsync(data, cancellation.Token);
    }

    [TestCase(IOResult.Ended)]
    [TestCase(IOResult.Cancelled)]
    [TestCase(IOResult.Aborted)]
    [TestCase(IOResult.InternalError)]
    public async Task ForwardingAnUnsuccessfulReadLeavesTheDestinationAlone(IOResult status)
    {
        IWriter writer = Substitute.For<IWriter>();
        ReadResult read = new() { Result = status };
        Assert.That(await read.WriteToAsync(writer), Is.EqualTo(status));
        Assert.That(writer.ReceivedCalls(), Is.Empty);
    }

    [Test]
    public async Task StreamReadReleasesItsPooledReadAfterCopyingToTheDestination()
    {
        Channel channel = new();
        using Stream stream = new ChannelStream(channel.Reverse);
        PoisonPool pool = new();
        PooledBuffer source = PooledBuffer.Rent(3, pool);
        new byte[] { 3, 7, 11 }.CopyTo(source.Memory);
        Task<IOResult> write = channel.WriteAsync(source, 3).AsTask();
        source.Dispose();
        byte[] destination = new byte[3];
        await stream.ReadExactlyAsync(destination);
        Assert.That(await write, Is.EqualTo(IOResult.Ok));
        Assert.That(pool.Returns, Is.EqualTo(1));
        Assert.That(destination, Is.EqualTo(new byte[] { 3, 7, 11 }));
    }

    [Test]
    public async Task EndingEnumerationReleasesItsCurrentRead()
    {
        Channel channel = new();
        PoisonPool pool = new();
        PooledBuffer source = PooledBuffer.Rent(1, pool);
        source.Span[0] = 42;
        Task<IOResult> write = channel.WriteAsync(source, 1).AsTask();
        source.Dispose();
        await foreach (ReadResult read in channel.Reverse.ReadAllAsync())
        {
            Assert.That(read.Span[0], Is.EqualTo(42));
            Assert.That(pool.Returns, Is.Zero);
            break;
        }
        Assert.That(await write, Is.EqualTo(IOResult.Ok));
        Assert.That(pool.Returns, Is.EqualTo(1));
        await channel.CloseAsync();
    }

    [Test]
    public async Task AdvancingEnumerationReleasesThePreviousRead()
    {
        Channel channel = new();
        PoisonPool pool = new();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        Task writing = Task.Run(async () =>
        {
            for (byte value = 1; value <= 2; value++)
            {
                using PooledBuffer source = PooledBuffer.Rent(1, pool);
                source.Span[0] = value;
                Assert.That(await channel.WriteAsync(source, 1, token: timeout.Token), Is.EqualTo(IOResult.Ok));
            }
            Assert.That(await channel.WriteEofAsync(timeout.Token), Is.EqualTo(IOResult.Ok));
        });

        List<(byte Value, int Returns)> seen = [];
        await foreach (ReadResult read in channel.Reverse.ReadAllAsync(timeout.Token))
        {
            seen.Add((read.Span[0], pool.Returns));
        }

        await writing;
        Assert.That(seen, Is.EqualTo(new (byte, int)[] { (1, 0), (2, 1) }));
        Assert.That(pool.Returns, Is.EqualTo(2));
        await channel.CloseAsync();
    }

    [Test]
    public async Task CancellingPendingEnumerationReportsTheCallerToken()
    {
        Channel channel = new();
        using CancellationTokenSource cancellation = new();
        try
        {
            IReader reader = channel.Reader;
            Task reading = ConsumeAsync(reader.ReadAllAsync(cancellation.Token));
            Assert.That(reading.IsCompleted, Is.False);
            await cancellation.CancelAsync();

            OperationCanceledException? error = Assert.CatchAsync<OperationCanceledException>(
                async () => await reading.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.That(error!.CancellationToken, Is.EqualTo(cancellation.Token));
        }
        finally
        {
            await channel.CloseAsync();
        }

        static async Task ConsumeAsync(IAsyncEnumerable<ReadResult> reads)
        {
            await foreach (ReadResult _ in reads) { }
        }
    }

    private sealed class WriterWithoutOwnership(Channel channel) : IWriter
    {
        public ValueTask<IOResult> WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token = default)
            => channel.WriteAsync(bytes, token);
        public ValueTask<IOResult> WriteEofAsync(CancellationToken token = default) => channel.WriteEofAsync(token);
    }

    private sealed class PoisonPool : ArrayPool<byte>
    {
        private int _returns;
        public int Returns => Volatile.Read(ref _returns);
        public override byte[] Rent(int minimumLength) => new byte[minimumLength + 17];
        public override void Return(byte[] array, bool clearArray = false)
        {
            Interlocked.Increment(ref _returns);
            array.AsSpan().Fill(0xee);
        }
    }
}
