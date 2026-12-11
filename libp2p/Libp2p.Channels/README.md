# Channels and pooled buffers

`Nethermind.Libp2p.Channels` supplies the byte-channel engine used by libp2p. It is included in
the [root solution](../../Libp2p.slnx), CI tests, and package publishing.

## Ownership

`PooledBuffer.Rent(length)` owns one reference to pooled storage. Its `Memory` and `Span`
expose only the requested length, even if the pool supplies a larger array. The managed
array header is never changed, and no implicit array conversion exposes unused capacity.

A slice, a channel publication, and an owned read each retain an independent reference.
Disposing a lease releases only its reference and is idempotent. A copied `ReadResult`
shares the same lease; call `ToSlice()` to create an independent reference. Storage returns
to the pool after the final reference is released. Memory must not be accessed after its
lease is disposed. Retaining can race with disposal, but accessing memory and disposing
that same lease must not race; use an independent slice when ownership crosses tasks.

```csharp
Channel channel = new();
using PooledBuffer buffer = PooledBuffer.Rent(4);
new byte[] { 1, 2, 3, 4 }.CopyTo(buffer.Memory);
Task<IOResult> writing = channel.WriteAsync(buffer, 4).AsTask();
using ReadResult read = await channel.Reverse.ReadAsync(4);
await writing;
Console.WriteLine(read.Length);
```

Published bytes must remain unchanged while readers retain them. A write completing means
that its bytes have been taken by a reader; it does not mean the reader has finished using
them. Caller disposal is safe because channel writes acquire their own reference before
returning, including while a write waits behind another publication.

## Reading and forwarding

`ReadAsync` returns a disposable `ReadResult` whose bytes are always one contiguous region:
`Data` is its `ReadOnlyMemory<byte>`, `Span` the same bytes as a span, and `Length` their
count. Dispose the result once the bytes are no longer used. Pooled bytes are valid only
until then.

A read served by one publication is not copied, whether that publication was pooled or
borrowed. A `WaitAll` read spanning several publications is joined into pooled storage,
which grows with the bytes received rather than with a potentially large requested
length. An atomic multi-slice write is joined into one pooled publication the same way.

```csharp
using ReadResult read = await incoming.ReadAsync(length, token: token);
await read.WriteToAsync(outgoing, token).OrThrow();
```

`ReadAllAsync` owns the current result for each `await foreach` iteration. Leave disposal
to the enumerator, which releases the result when it advances or the loop exits. Use
`ToSlice()` to retain pooled data beyond the iteration. Use `WriteToAsync` to forward
borrowed or pooled bytes. The destination takes its own lease on pooled data before
the call returns.

`WriteAsync(ReadOnlyMemory<byte>)` publishes borrowed bytes without copying them. Their
storage must stay unchanged after the write completes, because a reader can still hold
it. Publish storage that is reused through the pooled overloads instead. A buffer or
slice never converts to memory implicitly, so passing one to a writer selects a pooled
overload.

Custom readers can return `ReadResult.Ok(memory)` for stable borrowed storage.
To return pooled data, pass a slice to `ReadResult.FromOwnedSlice(buffer[..length])`.
This transfers the slice lease to the result. The reader can dispose its root buffer,
and the consumer releases the slice by disposing the result.

`WaitAll` waits for the requested length, `WaitAny` takes the available prefix, and
`DoNotWait` returns an empty successful result when no data is available. Cancellation
retracts a publication only before any bytes are consumed; after partial consumption the
remainder stays owed until delivery or channel teardown. `WriteEofAsync`, `CloseAsync`,
`CloseReadAsync`, and `AbortAsync` preserve libp2p's existing half-close and abort semantics.

Read and write operations reuse asynchronous state through .NET's pooled ValueTask builder.
Await each returned `ValueTask` once. If an operation needs blocking or multiple awaits,
call `AsTask()` once and use that task; `ChannelStream` handles this for synchronous callers.

Pending waits also reuse a bounded cache of completion sources. Caller and shutdown
cancellation register directly for pending waits; both registrations finish disposal before
their completion source can be reused.

## Receiving

Use the shared callback pump to keep allocation and lifetime handling inside the channel API:

```csharp
await writer.WriteFromAsync(stream.ReadAsync, bufferSize: 64 * 1024, token);
```

The callback fills the supplied memory, accepts short destinations, and returns its written
length or zero for EOF. It must stop accessing the memory when it completes. The pump
waits for channel acknowledgement before receiving again. It reuses storage only when the
pump owns its sole remaining reference; otherwise it fills unused regions or rents another
buffer. Source exceptions propagate, unsuccessful writes stop receiving, and all pump
references are released on exit. The transport decides when to publish EOF or close.

This bounds receive-buffer amplification from tiny fragments. It does not impose a peer
memory limit: consumers retaining reads, message limits, and active receive buffers still
contribute to memory use.

## Libp2p adapter

`Nethermind.Libp2p.Core.Channel` adapts this engine to libp2p's types, framing helpers,
and metrics. Its `ReadAsync` returns a Core `ReadResult` with the same contract: one
contiguous region that is valid until the result is disposed. `ReadAllAsync` scopes each
result to its iteration. Core framing helpers and `ChannelStream` release their reads
themselves.

```csharp
using Nethermind.Libp2p.Core;

using ReadResult read = await channel.ReadAsync(length);
ReadOnlyMemory<byte> data = read.OrThrow();
// Consume data before read is disposed.
```

Awaiting `channel.ReadAsync(length).OrThrow()` instead releases the read and returns bytes
that outlive it, copying pooled bytes first.

A custom writer only has to implement `WriteAsync(ReadOnlyMemory<byte>)`. The pooled
overloads then pass it a detached copy; implement them to keep pooled writes copy-free.

The [transport benchmark](../Libp2p.Transport.Benchmarks/README.md) measures local TCP and QUIC throughput.
