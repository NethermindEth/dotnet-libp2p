// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Nethermind.Libp2p.Protocols.Noise.Hfs;

/// <summary>
/// The primitives of the hybrid handshake, taken from the libsodium build this package already ships
/// for Noise.NET, so both handshakes run on the same platforms.
/// </summary>
internal static class Sodium
{
    public const int KeySize = 32;
    public const int TagSize = 16;
    private const int NonceSize = 12;

    public const int KemSeedSize = 64;
    public const int KemPublicKeySize = 1184;
    public const int KemSecretKeySize = 2400;
    public const int KemCiphertextSize = 1088;
    public const int KemSharedSecretSize = 32;

    static Sodium()
    {
        if (sodium_init() < 0) throw new CryptographicException("Failed to initialize libsodium.");
    }

    public static void X25519PublicKey(ReadOnlySpan<byte> privateKey, Span<byte> publicKey)
    {
        RequireSize(privateKey, KeySize);
        RequireSize(publicKey, KeySize);
        if (crypto_scalarmult_curve25519_base(ref Ref(publicKey), in Ref(privateKey)) != 0)
            throw new CryptographicException("X25519 key derivation failed.");
    }

    /// <summary>X25519, rejecting the low-order public keys that would make the result independent of the private key.</summary>
    public static void X25519(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> publicKey, Span<byte> sharedSecret)
    {
        RequireSize(privateKey, KeySize);
        RequireSize(publicKey, KeySize);
        RequireSize(sharedSecret, KeySize);
        if (crypto_scalarmult_curve25519(ref Ref(sharedSecret), in Ref(privateKey), in Ref(publicKey)) != 0)
            throw new CryptographicException("X25519 key agreement failed: the remote public key has a low order.");
    }

    public static void KemKeyPair(ReadOnlySpan<byte> seed, Span<byte> publicKey, Span<byte> secretKey)
    {
        RequireSize(seed, KemSeedSize);
        RequireSize(publicKey, KemPublicKeySize);
        RequireSize(secretKey, KemSecretKeySize);
        if (crypto_kem_mlkem768_seed_keypair(ref Ref(publicKey), ref Ref(secretKey), in Ref(seed)) != 0)
            throw new CryptographicException("ML-KEM-768 key generation failed.");
    }

    /// <summary>Encapsulates to a peer's key. libsodium runs the FIPS 203 modulus check on it first.</summary>
    public static void KemEncapsulate(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> randomness, Span<byte> ciphertext, Span<byte> sharedSecret)
    {
        RequireSize(publicKey, KemPublicKeySize);
        RequireSize(randomness, KeySize);
        RequireSize(ciphertext, KemCiphertextSize);
        RequireSize(sharedSecret, KemSharedSecretSize);
        if (crypto_kem_mlkem768_enc_deterministic(ref Ref(ciphertext), ref Ref(sharedSecret), in Ref(publicKey), in Ref(randomness)) != 0)
            throw new CryptographicException("The remote ML-KEM-768 encapsulation key is invalid.");
    }

    public static void KemDecapsulate(ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> secretKey, Span<byte> sharedSecret)
    {
        RequireSize(ciphertext, KemCiphertextSize);
        RequireSize(secretKey, KemSecretKeySize);
        RequireSize(sharedSecret, KemSharedSecretSize);
        if (crypto_kem_mlkem768_dec(ref Ref(sharedSecret), in Ref(ciphertext), in Ref(secretKey)) != 0)
            throw new CryptographicException("ML-KEM-768 decapsulation failed.");
    }

    public static void Encrypt(ReadOnlySpan<byte> key, ulong nonce, ReadOnlySpan<byte> associatedData, ReadOnlySpan<byte> plaintext, Span<byte> ciphertext)
    {
        RequireSize(key, KeySize);
        RequireSize(ciphertext, plaintext.Length + TagSize);
        Span<byte> nonceBytes = stackalloc byte[NonceSize];
        WriteNonce(nonceBytes, nonce);
        if (crypto_aead_chacha20poly1305_ietf_encrypt(ref Ref(ciphertext), out _, in Ref(plaintext), (ulong)plaintext.Length,
                in Ref(associatedData), (ulong)associatedData.Length, 0, in Ref(nonceBytes), in Ref(key)) != 0)
            throw new CryptographicException("Encryption failed.");
    }

    public static void Decrypt(ReadOnlySpan<byte> key, ulong nonce, ReadOnlySpan<byte> associatedData, ReadOnlySpan<byte> ciphertext, Span<byte> plaintext)
    {
        RequireSize(key, KeySize);
        RequireSize(plaintext, ciphertext.Length - TagSize);
        Span<byte> nonceBytes = stackalloc byte[NonceSize];
        WriteNonce(nonceBytes, nonce);
        if (crypto_aead_chacha20poly1305_ietf_decrypt(ref Ref(plaintext), out _, 0, in Ref(ciphertext), (ulong)ciphertext.Length,
                in Ref(associatedData), (ulong)associatedData.Length, in Ref(nonceBytes), in Ref(key)) != 0)
            throw new CryptographicException("Decryption failed.");
    }

    /// <summary>Noise's ChaChaPoly nonce: 32 zero bits, then the counter in little-endian order.</summary>
    private static void WriteNonce(Span<byte> destination, ulong nonce)
    {
        destination.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(destination[4..], nonce);
    }

    // The native code trusts these sizes, so a wrong one must never reach it.
    private static void RequireSize(ReadOnlySpan<byte> buffer, int size)
    {
        if (buffer.Length != size) throw new ArgumentException($"Expected {size} bytes, got {buffer.Length}.");
    }

    private static ref byte Ref(ReadOnlySpan<byte> span) => ref MemoryMarshal.GetReference(span);

    private const string Library = "libsodium";

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sodium_init();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int crypto_scalarmult_curve25519_base(ref byte publicKey, in byte privateKey);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int crypto_scalarmult_curve25519(ref byte sharedSecret, in byte privateKey, in byte publicKey);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int crypto_kem_mlkem768_seed_keypair(ref byte publicKey, ref byte secretKey, in byte seed);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int crypto_kem_mlkem768_enc_deterministic(ref byte ciphertext, ref byte sharedSecret, in byte publicKey, in byte randomness);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int crypto_kem_mlkem768_dec(ref byte sharedSecret, in byte ciphertext, in byte secretKey);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int crypto_aead_chacha20poly1305_ietf_encrypt(ref byte ciphertext, out ulong ciphertextLength,
        in byte plaintext, ulong plaintextLength, in byte associatedData, ulong associatedDataLength, nint unused, in byte nonce, in byte key);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int crypto_aead_chacha20poly1305_ietf_decrypt(ref byte plaintext, out ulong plaintextLength, nint unused,
        in byte ciphertext, ulong ciphertextLength, in byte associatedData, ulong associatedDataLength, in byte nonce, in byte key);
}
