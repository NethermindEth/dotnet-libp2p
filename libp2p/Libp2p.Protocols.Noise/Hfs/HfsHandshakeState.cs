// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using Nethermind.Libp2p.Core.Exceptions;
using Noise;

namespace Nethermind.Libp2p.Protocols.Noise.Hfs;

/// <summary>
/// One side of a Noise XXhfs handshake with ML-KEM-768. Noise.NET has no hybrid patterns, so this implements its
/// <see cref="HandshakeState"/> interface and <see cref="NoiseProtocol"/> drives both handshakes the same way.
/// <code>
/// -> e, e1
/// &lt;- e, ee, ekem1, s, es
/// -> s, se
/// </code>
/// </summary>
/// <remarks>
/// An exception leaves the handshake unusable. The three Diffie-Hellman results and the KEM secret all enter the
/// chaining key, so the session keys stay secret while either X25519 or ML-KEM-768 holds.
/// </remarks>
internal sealed class HfsHandshakeState : HandshakeState
{
    private const int KeySize = Sodium.KeySize;
    private const int Finished = 3;

    private readonly bool _initiator;
    private readonly byte[] _staticPrivate = GC.AllocateArray<byte>(KeySize, pinned: true);
    private readonly byte[] _staticPublic = new byte[KeySize];
    private readonly byte[] _ephemeralPrivate = GC.AllocateArray<byte>(KeySize, pinned: true);
    /// <summary>The initiator's key generation seed, or the responder's encapsulation randomness.</summary>
    private readonly byte[] _kemRandomness;
    private readonly byte[] _kemSecretKey;
    private readonly byte[] _remoteStatic = new byte[KeySize];
    private readonly byte[] _remoteEphemeral = new byte[KeySize];
    private readonly byte[] _remoteKemPublicKey;
    private readonly SymmetricState _symmetric = new("Noise_XXhfs_25519+MLKEM768_ChaChaPoly_SHA256"u8);
    private int _nextMessage;
    private bool _remoteStaticKnown;

    public HfsHandshakeState(bool initiator, KeyPair staticKey)
        : this(initiator, staticKey.PrivateKey, staticKey.PublicKey, RandomNumberGenerator.Fill, RandomNumberGenerator.Fill) { }

    internal delegate void FillRandom(Span<byte> destination);

    /// <summary>Lets the test vectors fix the randomness.</summary>
    internal HfsHandshakeState(bool initiator, ReadOnlySpan<byte> staticPrivate, ReadOnlySpan<byte> staticPublic, FillRandom fillEphemeral, FillRandom fillKem)
    {
        _initiator = initiator;
        staticPrivate.CopyTo(_staticPrivate);
        staticPublic.CopyTo(_staticPublic);
        fillEphemeral(_ephemeralPrivate);
        _kemRandomness = GC.AllocateArray<byte>(initiator ? Sodium.KemSeedSize : KeySize, pinned: true);
        fillKem(_kemRandomness);
        _kemSecretKey = initiator ? GC.AllocateArray<byte>(Sodium.KemSecretKeySize, pinned: true) : [];
        _remoteKemPublicKey = initiator ? [] : new byte[Sodium.KemPublicKeySize];
        // libp2p uses an empty prologue, which Noise still hashes.
        _symmetric.MixHash([]);
    }

    public ReadOnlySpan<byte> RemoteStaticPublicKey => _remoteStaticKnown ? _remoteStatic : [];

    public (int BytesWritten, byte[] HandshakeHash, Transport Transport) WriteMessage(ReadOnlySpan<byte> payload, Span<byte> messageBuffer)
    {
        int step = TakeTurn(writing: true);
        FieldWriter writer = new(_symmetric, messageBuffer);
        switch (step)
        {
            case 0: // e, e1
                if (!payload.IsEmpty) throw new ArgumentException("The first message is not encrypted and carries no payload.", nameof(payload));
                WriteEphemeral(ref writer);
                Span<byte> kemPublicKey = stackalloc byte[Sodium.KemPublicKeySize];
                Sodium.KemKeyPair(_kemRandomness, kemPublicKey, _kemSecretKey);
                writer.Write(kemPublicKey);
                break;
            case 1: // e, ee, ekem1, s, es
                WriteEphemeral(ref writer);
                MixDh(_ephemeralPrivate, _remoteEphemeral);
                WriteKemCiphertext(ref writer);
                writer.Write(_staticPublic);
                MixDh(_staticPrivate, _remoteEphemeral);
                break;
            default: // s, se
                writer.Write(_staticPublic);
                MixDh(_staticPrivate, _remoteEphemeral);
                break;
        }
        writer.Write(payload);
        return (writer.Position, CompleteTurn(step, out Transport? transport), transport!);
    }

    public (int BytesRead, byte[] HandshakeHash, Transport Transport) ReadMessage(ReadOnlySpan<byte> message, Span<byte> payloadBuffer)
    {
        int step = TakeTurn(writing: false);
        FieldReader reader = new(_symmetric, message);
        switch (step)
        {
            case 0: // e, e1
                // Refusing a payload here keeps unauthenticated data out of the transcript, where nothing would read it.
                if (message.Length != KeySize + Sodium.KemPublicKeySize)
                    throw new Libp2pException($"The first Noise HFS message must be {KeySize + Sodium.KemPublicKeySize} bytes, got {message.Length}.");
                ReadEphemeral(ref reader);
                reader.Read(_remoteKemPublicKey);
                break;
            case 1: // e, ee, ekem1, s, es
                ReadEphemeral(ref reader);
                MixDh(_ephemeralPrivate, _remoteEphemeral);
                ReadKemCiphertext(ref reader);
                ReadStatic(ref reader);
                MixDh(_ephemeralPrivate, _remoteStatic);
                break;
            default: // s, se
                ReadStatic(ref reader);
                MixDh(_ephemeralPrivate, _remoteStatic);
                break;
        }
        int bytesRead = reader.ReadRest(payloadBuffer);
        return (bytesRead, CompleteTurn(step, out Transport? transport), transport!);
    }

    public void Fallback(Protocol protocol, ProtocolConfig config) => throw new NotSupportedException();

    // The step counts as failed until CompleteTurn, so an exception cannot be followed by another message.
    private int TakeTurn(bool writing)
    {
        int step = _nextMessage;
        if (step == Finished) throw new InvalidOperationException("The handshake is complete, has failed or was disposed.");
        if (writing != (_initiator == (step % 2 == 0))) throw new InvalidOperationException("It is the remote peer's turn.");
        _nextMessage = Finished;
        return step;
    }

    // As in Noise.NET, only the last message yields the handshake hash and the transport.
    private byte[] CompleteTurn(int step, out Transport? transport)
    {
        transport = null;
        _nextMessage = step + 1;
        if (_nextMessage != Finished) return null!;
        (CipherState toResponder, CipherState toInitiator) = _symmetric.Split();
        transport = _initiator ? new HfsTransport(toResponder, toInitiator) : new HfsTransport(toInitiator, toResponder);
        // The caller may hold this object as long as the connection, so forward secrecy cannot wait for its disposal.
        Dispose();
        return _symmetric.Hash.ToArray();
    }

    // The ephemeral keys are plaintext: no key exists before the first Diffie-Hellman.
    private void WriteEphemeral(ref FieldWriter writer)
    {
        Span<byte> publicKey = stackalloc byte[KeySize];
        Sodium.X25519PublicKey(_ephemeralPrivate, publicKey);
        writer.Write(publicKey);
    }

    private void ReadEphemeral(ref FieldReader reader) => reader.Read(_remoteEphemeral);

    private void ReadStatic(ref FieldReader reader)
    {
        reader.Read(_remoteStatic);
        _remoteStaticKnown = true;
    }

    // Both directions encrypt the ciphertext under the ee key and only then mix in the secret it carries.
    private void WriteKemCiphertext(ref FieldWriter writer)
    {
        Span<byte> ciphertext = stackalloc byte[Sodium.KemCiphertextSize];
        Span<byte> sharedSecret = stackalloc byte[Sodium.KemSharedSecretSize];
        Sodium.KemEncapsulate(_remoteKemPublicKey, _kemRandomness, ciphertext, sharedSecret);
        writer.Write(ciphertext);
        _symmetric.MixKey(sharedSecret);
        CryptographicOperations.ZeroMemory(sharedSecret);
    }

    private void ReadKemCiphertext(ref FieldReader reader)
    {
        Span<byte> ciphertext = stackalloc byte[Sodium.KemCiphertextSize];
        Span<byte> sharedSecret = stackalloc byte[Sodium.KemSharedSecretSize];
        reader.Read(ciphertext);
        Sodium.KemDecapsulate(ciphertext, _kemSecretKey, sharedSecret);
        _symmetric.MixKey(sharedSecret);
        CryptographicOperations.ZeroMemory(sharedSecret);
    }

    private void MixDh(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> publicKey)
    {
        Span<byte> sharedSecret = stackalloc byte[KeySize];
        Sodium.X25519(privateKey, publicKey, sharedSecret);
        _symmetric.MixKey(sharedSecret);
        CryptographicOperations.ZeroMemory(sharedSecret);
    }

    /// <summary>Erases the secrets. The remote static key stays readable.</summary>
    public void Dispose()
    {
        _nextMessage = Finished;
        CryptographicOperations.ZeroMemory(_staticPrivate);
        CryptographicOperations.ZeroMemory(_ephemeralPrivate);
        CryptographicOperations.ZeroMemory(_kemRandomness);
        CryptographicOperations.ZeroMemory(_kemSecretKey);
        _symmetric.Dispose();
    }

    private ref struct FieldWriter(SymmetricState symmetric, Span<byte> buffer)
    {
        private readonly Span<byte> _buffer = buffer;
        public int Position { get; private set; }

        public void Write(scoped ReadOnlySpan<byte> field) => Position += symmetric.EncryptAndHash(field, _buffer[Position..]);
    }

    private ref struct FieldReader(SymmetricState symmetric, ReadOnlySpan<byte> message)
    {
        private ReadOnlySpan<byte> _rest = message;

        public void Read(scoped Span<byte> field)
        {
            int length = field.Length + symmetric.TagSize;
            RequireLength(length);
            symmetric.DecryptAndHash(_rest[..length], field);
            _rest = _rest[length..];
        }

        public readonly int ReadRest(scoped Span<byte> payload)
        {
            RequireLength(symmetric.TagSize);
            return symmetric.DecryptAndHash(_rest, payload);
        }

        private readonly void RequireLength(int length)
        {
            if (_rest.Length < length) throw new Libp2pException("The Noise HFS handshake message is truncated.");
        }
    }
}
