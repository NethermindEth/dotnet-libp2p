// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Google.Protobuf;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Dto;
using Nethermind.Libp2p.Core.Exceptions;
using Nethermind.Libp2p.Core.TestsBase;
using Nethermind.Libp2p.Protocols;
using Nethermind.Libp2p.Protocols.Identify;
using Nethermind.Libp2p.Protocols.Identify.Dto;
using NSubstitute;
using NUnit.Framework;
using System.Runtime.CompilerServices;

namespace Libp2p.E2eTests;

public class IdentifyReadLimitsTests
{
    [TestCase(false, 8191)]
    [TestCase(true, 8191)]
    [TestCase(false, 8192)]
    [TestCase(true, 8192)]
    [TestCase(false, 8193)]
    [TestCase(true, 8193)]
    public async Task ReadAcceptsOnlyMessagesWithinEightKiB(bool push, int size)
    {
        Identity sender = TestPeers.Identity(91);
        Identify message = new() { PublicKey = sender.PublicKey.ToByteString() };
        message.AgentVersion = new string('a', size - message.CalculateSize() - 3);
        Assert.That(message.CalculateSize(), Is.EqualTo(size));
        Channel channel = new();
        Task read = ReadAsync(channel, Context(sender), push);
        Task write = Task.Run(async () =>
        {
            await channel.Reverse.WriteSizeAndProtobufAsync(message);
            await channel.Reverse.WriteEofAsync();
        });

        try
        {
            if (size > 8192)
            {
                Assert.ThrowsAsync<InvalidDataException>(async () => await read.WaitAsync(TimeSpan.FromSeconds(10)));
            }
            else
            {
                await read.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
        finally
        {
            await channel.CloseAsync();
            await write;
        }
    }

    [TestCase(false, 8193ul)]
    [TestCase(true, 8193ul)]
    [TestCase(false, 1ul << 31)]
    [TestCase(true, 1ul << 31)]
    [TestCase(false, ulong.MaxValue)]
    [TestCase(true, ulong.MaxValue)]
    public async Task OversizedLengthIsRejectedBeforeReadingAnyBody(bool push, ulong length)
    {
        Channel channel = new();
        Task read = ReadAsync(channel, Context(TestPeers.Identity(91)), push);
        try
        {
            do
            {
                byte next = (byte)(length & 0x7f);
                length >>= 7;
                await channel.Reverse.WriteAsync(new[] { length == 0 ? next : (byte)(next | 0x80) });
            } while (length != 0);

            Assert.ThrowsAsync<InvalidDataException>(async () => await read.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            await channel.CloseAsync();
            await read.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [TestCase(false, 0)]
    [TestCase(true, 0)]
    [TestCase(false, 1)]
    [TestCase(true, 1)]
    [TestCase(false, 2)]
    [TestCase(true, 2)]
    public async Task DeadlineCoversMissingPrefixPartialPrefixAndMissingBody(bool push, int stage)
    {
        ManualTimeProvider clock = new();
        ObservedChannel channel = new();
        Task read = ReadAsync(channel, Context(TestPeers.Identity(91)), push, clock);
        try
        {
            if (stage != 0)
            {
                byte[] prefix = stage == 1 ? [0x80] : [0x40];
                await channel.Reverse.WriteAsync(prefix);
            }

            Assert.That(clock.DueTime, Is.EqualTo(TimeSpan.FromSeconds(5)));
            Assert.That(channel.ReadToken.CanBeCanceled, Is.True, "The deadline must cancel the underlying read.");
            clock.Expire();
            ChannelClosedException? error = Assert.ThrowsAsync<ChannelClosedException>(async () => await read.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.That(error!.Message, Does.Contain("Cancelled"));
        }
        finally
        {
            await channel.CloseAsync();
            await read.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        clock.Timer.Received(1).Dispose();
    }

    // The reader takes every message up to the end of the stream, so a remote has to close
    // its side, as the Identify specification says it does. The next three tests pin that
    // down with an Ed25519 identity whose one message is complete and carries a signed record.

    [TestCase(false)]
    [TestCase(true)]
    public async Task CompleteSignedMessageIsAcceptedWhenTheRemoteClosesItsSide(bool push)
    {
        Identity sender = TestPeers.Identity(91);
        Channel channel = new();
        Task read = ReadAsync(channel, Context(sender), push);
        Task write = Task.Run(async () =>
        {
            await channel.Reverse.WriteSizeAndProtobufAsync(SignedMessage(sender));
            await channel.Reverse.WriteEofAsync();
        });

        try
        {
            await read.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await channel.CloseAsync();
            await write;
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CompleteSignedMessageTimesOutWhenTheRemoteKeepsTheStreamOpen(bool push)
    {
        Identity sender = TestPeers.Identity(91);
        ManualTimeProvider clock = new();
        ObservedChannel channel = new();
        Task read = ReadAsync(channel, Context(sender), push, clock);
        try
        {
            // the remote writes one whole message, then neither closes nor writes again
            Identify message = SignedMessage(sender);
            await channel.Reverse.WriteSizeAndProtobufAsync(message).AsTask().WaitAsync(TimeSpan.FromSeconds(10));

            // one read for each byte of the length, one for the body, and then the read
            // for a further message, which is the one left waiting
            int readsUntilWaiting = CodedOutputStream.ComputeLengthSize(message.CalculateSize()) + 2;
            Assert.That(SpinWait.SpinUntil(() => channel.ReadsStarted == readsUntilWaiting, TimeSpan.FromSeconds(10)), Is.True);
            Assert.That(read.IsCompleted, Is.False);
            Assert.That(clock.DueTime, Is.EqualTo(TimeSpan.FromSeconds(5)));
            clock.Expire();
            Assert.ThrowsAsync<ChannelClosedException>(async () => await read.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            await channel.CloseAsync();
            await read.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    public async Task ProtocolsInAMessageAfterTheSignedRecordAreNotLost()
    {
        Identity sender = TestPeers.Identity(91);
        Identify first = SignedMessage(sender);
        first.Protocols.Add("/one/1");
        Identify second = new() { Protocols = { "/two/2" } };
        Channel channel = new();
        Task<IdentifyResult> read = new IdentifyProtocol(new ProtocolStackSettings()).DialAsync(channel, Context(sender));
        Task write = Task.Run(async () =>
        {
            await channel.Reverse.WriteSizeAndProtobufAsync(first);
            await channel.Reverse.WriteSizeAndProtobufAsync(second);
            await channel.Reverse.WriteEofAsync();
        });

        try
        {
            IdentifyResult result = await read.WaitAsync(TimeSpan.FromSeconds(10));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Protocols, Is.EqualTo(new[] { "/one/1", "/two/2" }));
                Assert.That(result.SignedPeerRecord, Is.EqualTo(first.SignedPeerRecord));
            }
        }
        finally
        {
            await channel.CloseAsync();
            await write;
        }
    }

    private static Identify SignedMessage(Identity sender) => new()
    {
        PublicKey = sender.PublicKey.ToByteString(),
        SignedPeerRecord = SigningHelper.CreateSignedEnvelope(sender, [], 1)
    };

    private static Task ReadAsync(IChannel channel, ISessionContext context, bool push, TimeProvider? clock = null) => push
        ? new IdentifyPushProtocol(new ProtocolStackSettings(), timeProvider: clock).ListenAsync(channel, context)
        : new IdentifyProtocol(new ProtocolStackSettings(), timeProvider: clock).DialAsync(channel, context);

    private static ISessionContext Context(Identity sender)
    {
        ISessionContext context = Substitute.For<ISessionContext>();
        context.State.Returns(new State { RemoteAddress = TestPeers.Multiaddr(sender), RemotePublicKey = sender.PublicKey });
        return context;
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private TimerCallback? _callback;
        private object? _state;
        public TimeSpan? DueTime { get; private set; }
        public ITimer Timer { get; } = Substitute.For<ITimer>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback;
            _state = state;
            DueTime = dueTime;
            return Timer;
        }

        public void Expire() => _callback!(_state);
    }

    private sealed class ObservedChannel : IChannel
    {
        private readonly Channel _inner = new();
        public IChannel Reverse => _inner.Reverse;
        private int _readsStarted;
        public CancellationToken ReadToken { get; private set; }
        public int ReadsStarted => Volatile.Read(ref _readsStarted);
        public ValueTask<ReadResult> ReadAsync(int length, ReadBlockingMode blockingMode = ReadBlockingMode.WaitAll, CancellationToken token = default)
        {
            ReadToken = token;
            Interlocked.Increment(ref _readsStarted);
            return _inner.ReadAsync(length, blockingMode, token);
        }
        public ValueTask<IOResult> WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token = default) => _inner.WriteAsync(bytes, token);
        public ValueTask<IOResult> WriteEofAsync(CancellationToken token = default) => _inner.WriteEofAsync(token);
        public ValueTask CloseAsync() => _inner.CloseAsync();
        public ValueTask AbortAsync() => _inner.AbortAsync();
        public TaskAwaiter GetAwaiter() => _inner.GetAwaiter();
    }
}
