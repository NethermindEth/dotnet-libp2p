// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Security.Cryptography;
using Google.Protobuf;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Exceptions;
using Nethermind.Libp2p.Core.TestsBase;
using Nethermind.Libp2p.Protocols.Noise.Dto;
using Nethermind.Libp2p.Protocols.Noise.Hfs;
using Noise;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Libp2p.Protocols.Noise.Tests;

[TestFixture(false)]
[TestFixture(true)]
public class HandshakeFramingTests(bool hybrid)
{
    [TestCase(1)]
    [TestCase(2)]
    public async Task PublishedHandshakeBytesStayStableAfterUpgrade(int message)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        using HandshakePeer peer = new(hybrid, message);
        try
        {
            if (message == 2)
                await peer.SendAsync(peer.Frame([]), false, deadline.Token);
            var (prefix, body) = await peer.ReceiveAsync(deadline.Token);
            byte[] originalPrefix = prefix.ToArray();
            byte[] originalBody = body.ToArray();

            await peer.SendAsync(peer.Frame(peer.Payload()), false, deadline.Token);
            if (message == 1)
                await peer.ReceiveAsync(deadline.Token);
            await peer.Upgraded.Task.WaitAsync(deadline.Token);

            Assert.That(prefix.ToArray(), Is.EqualTo(originalPrefix));
            Assert.That(body.ToArray(), Is.EqualTo(originalBody));
        }
        finally
        {
            await peer.CloseAsync();
        }
    }

    // Message 0 and 2 are read by ListenAsync; message 1 is read by DialAsync.
    [TestCase(0, 0x7fff, false)]
    [TestCase(0, 0x8000, false)]
    [TestCase(0, 0xffff, false)]
    [TestCase(1, 0x7fff, false)]
    [TestCase(1, 0x8000, false)]
    [TestCase(1, 0xffff, false)]
    [TestCase(2, 0x7fff, false)]
    [TestCase(2, 0x8000, false)]
    [TestCase(2, 0xffff, false)]
    [TestCase(0, 0x8000, true)]
    [TestCase(1, 0x8000, true)]
    [TestCase(2, 0x8000, true)]
    public async Task AcceptsUnsignedHandshakeLength(int message, int length, bool fragmented)
    {
        if (hybrid && message == 0) Assert.Ignore("The hybrid's first message has one valid length, covered by NoiseHfsTests.");
        Assert.That(Protocol.MaxMessageLength, Is.EqualTo(ushort.MaxValue), "Every two-byte length fits the dependency's limit.");
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        using HandshakePeer peer = new(hybrid, message);
        try
        {
            await peer.PrepareAsync(deadline.Token);
            byte[] frame = peer.Frame(peer.Payload(length));
            Assert.That(BinaryPrimitives.ReadUInt16BigEndian(frame), Is.EqualTo(length));

            // Coalesce the next encrypted record with the last handshake message. It must
            // remain unread until the handshake has authenticated the peer and upgraded.
            byte[] next = message == 2 ? peer.DataFrame() : [];
            Task write = peer.SendAsync([.. frame, .. next], fragmented, deadline.Token);
            if (message != 2)
            {
                await peer.ReceiveAsync(deadline.Token);
                if (message == 0)
                    await peer.SendAsync(peer.Frame(peer.Payload()), false, deadline.Token);
            }
            await write.WaitAsync(deadline.Token);
            await peer.Upgraded.Task.WaitAsync(deadline.Token);
            Assert.That(peer.Context.State.RemotePeerId, Is.EqualTo(TestPeers.PeerId(2)));
            if (message != 2)
                write = peer.SendAsync(peer.DataFrame(), false, deadline.Token);
            Assert.That((await peer.Up.Reverse.ReadAsync(3, token: deadline.Token).OrThrow()).ToArray(), Is.EqualTo(new byte[] { 9, 8, 7 }));
            await write.WaitAsync(deadline.Token);
        }
        finally
        {
            await peer.CloseAsync();
        }
    }

    [TestCase(0, true)]
    [TestCase(1, true)]
    [TestCase(2, true)]
    [TestCase(0, false)]
    [TestCase(1, false)]
    [TestCase(2, false)]
    public async Task TruncatedHandshakeDoesNotUpgrade(int message, bool truncatedPrefix)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        using HandshakePeer peer = new(hybrid, message);
        try
        {
            await peer.PrepareAsync(deadline.Token);
            byte[] frame = peer.Frame(peer.Payload(0x8000));
            await peer.SendAsync(frame[..(truncatedPrefix ? 1 : frame.Length - 1)], true, deadline.Token);
            await peer.Wire.WriteEofAsync(deadline.Token);
            Assert.ThrowsAsync<ChannelClosedException>(async () => await peer.Subject.WaitAsync(deadline.Token));
            Assert.That(peer.Upgraded.Task.IsCompleted, Is.False);
            Assert.That(peer.Context.State.RemotePublicKey, Is.Null);
        }
        finally
        {
            await peer.CloseAsync(allowRejection: true);
        }
    }

    [TestCase(0, true)]
    [TestCase(1, true)]
    [TestCase(2, true)]
    [TestCase(0, false)]
    [TestCase(1, false)]
    [TestCase(2, false)]
    public async Task ConnectionCancellationStopsPartialHandshakeReads(int message, bool partialPrefix)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        using CancellationTokenSource connection = new();
        using HandshakePeer peer = new(hybrid, message, connection.Token);
        try
        {
            await peer.PrepareAsync(deadline.Token);
            byte[] frame = peer.Frame(peer.Payload(0x8000));
            // Await consumption of a prefix fragment or the first payload byte, proving
            // that the handshake has reached its blocked read before cancellation.
            await peer.SendAsync(frame[..(partialPrefix ? 1 : 3)], true, deadline.Token);
            Assert.That(peer.Subject.IsCompleted, Is.False);
            connection.Cancel();
            Assert.ThrowsAsync<ChannelClosedException>(async () => await peer.Subject.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.That(peer.Upgraded.Task.IsCompleted, Is.False);
            Assert.That(peer.Context.State.RemotePublicKey, Is.Null);
        }
        finally
        {
            await peer.CloseAsync(allowRejection: true);
        }
    }

    /// <remarks>DialAsync and ListenAsync return only when the connection closes, so the key cannot wait for that.</remarks>
    [TestCase(1)]
    [TestCase(2)]
    public async Task ErasesStaticKeyWhileConnectionIsOpen(int message)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        KeyPair? localStatic = null;
        NoiseProtocol subject = new((initiator, key) => CreateHandshake(hybrid, initiator, localStatic = key), null);
        using HandshakePeer peer = new(hybrid, message, subject: subject);
        try
        {
            await peer.AuthenticateAsync(deadline.Token);
            Assert.That(peer.Subject.IsCompleted, Is.False);
            Assert.Throws<ObjectDisposedException>(() => _ = localStatic!.PrivateKey);
        }
        finally
        {
            await peer.CloseAsync();
        }
    }

    [TestCase(1, 0, false)]
    [TestCase(1, 1, false)]
    [TestCase(1, 15, false)]
    [TestCase(2, 0, false)]
    [TestCase(2, 1, false)]
    [TestCase(2, 15, false)]
    [TestCase(1, 1, true)]
    [TestCase(1, 15, true)]
    [TestCase(2, 1, true)]
    [TestCase(2, 15, true)]
    public async Task RejectsUndersizedTransportRecordBeforeReadingBody(int message, int length, bool truncated)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        using HandshakePeer peer = new(hybrid, message);
        try
        {
            await peer.AuthenticateAsync(deadline.Token);
            byte[] frame = new byte[2 + (truncated ? length - 1 : length)];
            BinaryPrimitives.WriteUInt16BigEndian(frame, checked((ushort)length));
            // Keep the connection open, even for truncated bodies. Rejection must
            // follow the prefix rather than waiting for the declared body or EOF.
            Task<IOResult> write = peer.Wire.WriteAsync(frame, deadline.Token).AsTask();
            Assert.ThrowsAsync<Libp2pException>(async () => await peer.Subject.WaitAsync(deadline.Token));
            await write.WaitAsync(deadline.Token);
            Assert.That((await peer.Up.Reverse.ReadAsync(1, token: deadline.Token)).Result, Is.EqualTo(IOResult.Aborted));
            Assert.That(peer.Wire.GetAwaiter().IsCompleted, Is.True);
        }
        finally
        {
            await peer.CloseAsync(allowRejection: true);
        }
    }

    [TestCase(1)]
    [TestCase(2)]
    public async Task PropagatesTransportAuthenticationFailure(int message)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        using HandshakePeer peer = new(hybrid, message);
        try
        {
            await peer.AuthenticateAsync(deadline.Token);
            byte[] frame = peer.DataFrame();
            frame[^1] ^= 1;
            await peer.SendAsync(frame, false, deadline.Token);
            Assert.ThrowsAsync<CryptographicException>(async () => await peer.Subject.WaitAsync(deadline.Token));
            Assert.That((await peer.Up.Reverse.ReadAsync(1, token: deadline.Token)).Result, Is.EqualTo(IOResult.Aborted));
            Assert.That(peer.Wire.GetAwaiter().IsCompleted, Is.True);
        }
        finally
        {
            await peer.CloseAsync(allowRejection: true);
        }
    }

    [TestCase(1)]
    [TestCase(2)]
    public async Task AcceptsEmptyTransportRecordFollowedByData(int message)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        using HandshakePeer peer = new(hybrid, message);
        try
        {
            await peer.AuthenticateAsync(deadline.Token);
            byte[] empty = peer.DataFrame([]);
            Assert.That(BinaryPrimitives.ReadUInt16BigEndian(empty), Is.EqualTo(16));
            Task write = peer.SendAsync([.. empty, .. peer.DataFrame()], false, deadline.Token);
            Assert.That((await peer.Up.Reverse.ReadAsync(3, token: deadline.Token).OrThrow()).ToArray(), Is.EqualTo(new byte[] { 9, 8, 7 }));
            await write.WaitAsync(deadline.Token);
            await peer.Wire.WriteEofAsync(deadline.Token);
            Assert.That((await peer.Up.Reverse.ReadAsync(1, token: deadline.Token)).Result, Is.EqualTo(IOResult.Ended));
            await peer.Subject.WaitAsync(deadline.Token);
        }
        finally
        {
            await peer.CloseAsync();
        }
    }

    [TestCase(1, false)]
    [TestCase(2, false)]
    [TestCase(1, true)]
    [TestCase(2, true)]
    public async Task JoinsSiblingPumpAndPropagatesFailure(int message, bool malformedRecord)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        TaskCompletionSource reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource shutdown = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<ReadResult> read = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IChannel up = Substitute.For<IChannel>();
        up.ReadAsync(Arg.Any<int>(), Arg.Any<ReadBlockingMode>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            reading.TrySetResult();
            return new ValueTask<ReadResult>(read.Task);
        });
        up.GetAwaiter().Returns(shutdown.Task.GetAwaiter());
        up.CloseAsync().Returns(_ => { shutdown.TrySetResult(); return ValueTask.CompletedTask; });
        up.AbortAsync().Returns(_ => { shutdown.TrySetResult(); return ValueTask.CompletedTask; });
        using HandshakePeer peer = new(hybrid, message, upChannel: up);
        try
        {
            await peer.AuthenticateAsync(deadline.Token);
            await reading.Task.WaitAsync(deadline.Token);
            if (malformedRecord)
                await peer.Wire.WriteAsync(new byte[2], deadline.Token);
            else
                await peer.Wire.WriteEofAsync(deadline.Token);

            await shutdown.Task.WaitAsync(deadline.Token);
            // The sibling has entered its read and deliberately delays cancellation.
            // Public completion must wait for it even after channel shutdown begins.
            Assert.That(peer.Subject.IsCompleted, Is.False);
            InvalidOperationException siblingFailure = new("Sibling pump failed during shutdown.");
            read.SetException(siblingFailure);
            if (malformedRecord)
                Assert.ThrowsAsync<Libp2pException>(async () => await peer.Subject.WaitAsync(deadline.Token));
            else
                Assert.That(Assert.ThrowsAsync<InvalidOperationException>(async () => await peer.Subject.WaitAsync(deadline.Token)), Is.SameAs(siblingFailure));
        }
        finally
        {
            read.TrySetResult(ReadResult.Aborted);
            await peer.CloseAsync(allowRejection: true);
        }
    }

    [TestCase(1)]
    [TestCase(2)]
    public async Task MirrorsSiblingPumpFailure(int message)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        TaskCompletionSource writing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource shutdown = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<ReadResult> read = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<IOResult> write = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IChannel up = Substitute.For<IChannel>();
        up.ReadAsync(Arg.Any<int>(), Arg.Any<ReadBlockingMode>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<ReadResult>(read.Task));
        up.WriteAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            writing.TrySetResult();
            return new ValueTask<IOResult>(write.Task);
        });
        up.GetAwaiter().Returns(shutdown.Task.GetAwaiter());
        up.CloseAsync().Returns(_ => { shutdown.TrySetResult(); return ValueTask.CompletedTask; });
        up.AbortAsync().Returns(_ => { shutdown.TrySetResult(); return ValueTask.CompletedTask; });
        using HandshakePeer peer = new(hybrid, message, upChannel: up);
        try
        {
            await peer.AuthenticateAsync(deadline.Token);
            // The receive pump decrypts a valid record and blocks delivering it upstream.
            await peer.SendAsync(peer.DataFrame(), false, deadline.Token);
            await writing.Task.WaitAsync(deadline.Token);
            // Let the send pump end normally before faulting its blocked sibling.
            read.SetResult(ReadResult.Ended);
            await shutdown.Task.WaitAsync(deadline.Token);
            Assert.That(peer.Subject.IsCompleted, Is.False);
            InvalidOperationException siblingFailure = new("Receive pump failed during shutdown.");
            write.SetException(siblingFailure);
            Assert.That(Assert.ThrowsAsync<InvalidOperationException>(async () => await peer.Subject.WaitAsync(deadline.Token)), Is.SameAs(siblingFailure));
        }
        finally
        {
            read.TrySetResult(ReadResult.Aborted);
            write.TrySetResult(IOResult.Ended);
            await peer.CloseAsync(allowRejection: true);
        }
    }

    private static HandshakeState CreateHandshake(bool hybrid, bool initiator, KeyPair localStatic) => hybrid
        ? new HfsHandshakeState(initiator, localStatic)
        : new Protocol(HandshakePattern.XX, CipherFunction.ChaChaPoly, HashFunction.Sha256).Create(initiator, s: localStatic.PrivateKey);

    private sealed class HandshakePeer : IDisposable
    {
        private readonly bool _hybrid;
        private readonly int _message;
        private readonly KeyPair _key = KeyPair.Generate();
        private readonly HandshakeState _handshake;
        private Transport? _transport;
        private readonly Channel _down = new();
        public Channel Up { get; } = new();
        public IChannel Wire => _down.Reverse;
        public IConnectionContext Context { get; } = Substitute.For<IConnectionContext>();
        public TaskCompletionSource Upgraded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Subject { get; }

        public HandshakePeer(bool hybrid, int message, CancellationToken connectionToken = default, IChannel? upChannel = null, IConnectionProtocol? subject = null)
        {
            _hybrid = hybrid;
            _message = message;
            _handshake = CreateHandshake(hybrid, message != 1, _key);
            Context.Peer.Identity.Returns(TestPeers.Identity(1));
            Context.Token.Returns(connectionToken);
            Context.State.Returns(new State { RemoteAddress = $"/ip4/127.0.0.1/tcp/0/p2p/{TestPeers.PeerId(2)}" });
            Context.Upgrade(Arg.Any<UpgradeOptions>()).Returns(_ =>
            {
                Upgraded.TrySetResult();
                return upChannel ?? Up;
            });
            subject ??= hybrid ? new NoiseHfsProtocol() : new NoiseProtocol();
            Subject = message == 1 ? subject.DialAsync(_down, Context) : subject.ListenAsync(_down, Context);
        }

        public async Task PrepareAsync(CancellationToken token)
        {
            if (_message == 2)
                await SendAsync(Frame([]), false, token);
            if (_message != 0)
                await ReceiveAsync(token);
        }

        public async Task AuthenticateAsync(CancellationToken token)
        {
            await PrepareAsync(token);
            await SendAsync(Frame(Payload()), false, token);
            if (_message != 2)
            {
                await ReceiveAsync(token);
                if (_message == 0)
                    await SendAsync(Frame(Payload()), false, token);
            }
            await Upgraded.Task.WaitAsync(token);
            Assert.That(Context.State.RemotePeerId, Is.EqualTo(TestPeers.PeerId(2)));
        }

        public byte[] Payload(int? wireLength = null)
        {
            int overhead = _message == 0 ? 32 : _message == 1 ? (_hybrid ? 1200 : 96) : 64;
            if (_message == 0 && _transport is null && wireLength.HasValue)
                return _hybrid ? [] : new byte[wireLength.Value - overhead];
            NoiseHandshakePayload payload = new()
            {
                IdentityKey = TestPeers.Identity(2).PublicKey.ToByteString(),
                IdentitySig = ByteString.CopyFrom(TestPeers.Identity(2).Sign([.. "noise-libp2p-static-key:"u8, .. _key.PublicKey]))
            };
            byte[] encoded = payload.ToByteArray();
            if (!wireLength.HasValue) return encoded;
            // An unknown length-delimited protobuf field is legal extension data.
            int padding = wireLength.Value - overhead - encoded.Length - 4;
            using MemoryStream stream = new();
            stream.Write(encoded);
            using (CodedOutputStream output = new(stream, leaveOpen: true))
            {
                output.WriteTag(15, WireFormat.WireType.LengthDelimited);
                output.WriteBytes(ByteString.CopyFrom(new byte[padding]));
            }
            return stream.ToArray();
        }

        public byte[] Frame(byte[] payload)
        {
            byte[] frame = new byte[Protocol.MaxMessageLength + 2];
            var result = _handshake.WriteMessage(payload, frame.AsSpan(2));
            _transport = result.Transport;
            BinaryPrimitives.WriteUInt16BigEndian(frame, checked((ushort)result.BytesWritten));
            return frame[..(result.BytesWritten + 2)];
        }

        public async Task<(ReadOnlyMemory<byte> Prefix, ReadOnlyMemory<byte> Body)> ReceiveAsync(CancellationToken token)
        {
            ReadOnlyMemory<byte> prefix = await Wire.ReadAsync(2, token: token).OrThrow();
            int length = BinaryPrimitives.ReadUInt16BigEndian(prefix.ToArray());
            byte[] buffer = new byte[Protocol.MaxMessageLength];
            ReadOnlyMemory<byte> body = await Wire.ReadAsync(length, token: token).OrThrow();
            var result = _handshake.ReadMessage(body.ToArray(), buffer);
            _transport = result.Transport;
            return (prefix, body);
        }

        public byte[] DataFrame() => DataFrame([9, 8, 7]);

        public byte[] DataFrame(byte[] payload)
        {
            byte[] frame = new byte[2 + 16 + payload.Length];
            int length = _transport!.WriteMessage(payload, frame.AsSpan(2));
            BinaryPrimitives.WriteUInt16BigEndian(frame, checked((ushort)length));
            return frame;
        }

        public async Task SendAsync(byte[] bytes, bool fragmented, CancellationToken token)
        {
            for (int offset = 0; offset < bytes.Length;)
            {
                int count = fragmented ? Math.Min(offset < 2 ? 1 : 997, bytes.Length - offset) : bytes.Length;
                await Wire.WriteAsync(bytes.AsMemory(offset, count), token).OrThrow();
                offset += count;
            }
        }

        public async Task CloseAsync(bool allowRejection = false)
        {
            await Up.CloseAsync();
            await _down.CloseAsync();
            try { await Subject.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (Exception) when (allowRejection && Subject.IsFaulted) { }
        }

        public void Dispose()
        {
            _transport?.Dispose();
            _handshake.Dispose();
            _key.Dispose();
        }
    }
}
