// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;

namespace Nethermind.Libp2p.Protocols.Noise.Hfs;

/// <summary>The chaining key, handshake hash and handshake cipher, as in section 5.2 of the Noise specification.</summary>
internal sealed class SymmetricState : IDisposable
{
    private readonly byte[] _chainingKey = GC.AllocateArray<byte>(SHA256.HashSizeInBytes, pinned: true);
    private readonly byte[] _hash = new byte[SHA256.HashSizeInBytes];
    private CipherState? _cipher;

    /// <param name="protocolName">A name longer than the hash, which Noise hashes rather than pads.</param>
    public SymmetricState(ReadOnlySpan<byte> protocolName)
    {
        SHA256.HashData(protocolName, _hash);
        _hash.CopyTo(_chainingKey, 0);
    }

    public ReadOnlySpan<byte> Hash => _hash;

    /// <summary>Bytes added to each encrypted field: none until the first <see cref="MixKey"/>.</summary>
    public int TagSize => _cipher is null ? 0 : Sodium.TagSize;

    public void MixHash(ReadOnlySpan<byte> data)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(_hash);
        hash.AppendData(data);
        hash.GetHashAndReset(_hash);
    }

    public void MixKey(ReadOnlySpan<byte> inputKeyMaterial)
    {
        Span<byte> output = stackalloc byte[2 * SHA256.HashSizeInBytes];
        Derive(inputKeyMaterial, output);
        output[..SHA256.HashSizeInBytes].CopyTo(_chainingKey);
        ReadOnlySpan<byte> key = output[SHA256.HashSizeInBytes..];
        if (_cipher is null) _cipher = new CipherState(key);
        else _cipher.SetKey(key);
        CryptographicOperations.ZeroMemory(output);
    }

    /// <summary>Writes the field, encrypted once a key exists, and returns its size.</summary>
    public int EncryptAndHash(ReadOnlySpan<byte> plaintext, Span<byte> destination)
    {
        Span<byte> output = destination[..(plaintext.Length + TagSize)];
        if (_cipher is null) plaintext.CopyTo(output);
        else _cipher.Encrypt(_hash, plaintext, output);
        MixHash(output);
        return output.Length;
    }

    /// <summary>Reads a field written by <see cref="EncryptAndHash"/>, which must be at least <see cref="TagSize"/> long, and returns the plaintext size.</summary>
    public int DecryptAndHash(ReadOnlySpan<byte> ciphertext, Span<byte> destination)
    {
        Span<byte> output = destination[..(ciphertext.Length - TagSize)];
        if (_cipher is null) ciphertext.CopyTo(output);
        else _cipher.Decrypt(_hash, ciphertext, output);
        MixHash(ciphertext);
        return output.Length;
    }

    /// <summary>The transport ciphers: initiator to responder, then responder to initiator.</summary>
    public (CipherState InitiatorToResponder, CipherState ResponderToInitiator) Split()
    {
        Span<byte> output = stackalloc byte[2 * SHA256.HashSizeInBytes];
        Derive([], output);
        CipherState first = new(output[..SHA256.HashSizeInBytes]);
        CipherState second = new(output[SHA256.HashSizeInBytes..]);
        CryptographicOperations.ZeroMemory(output);
        return (first, second);
    }

    // Noise's HKDF is RFC 5869 with the chaining key as salt and no info. The first step is spelled out as the HMAC
    // it is, because on OpenSSL 3 HKDF.Extract throws for a default span, which is what Split passes.
    private void Derive(ReadOnlySpan<byte> inputKeyMaterial, Span<byte> output)
    {
        Span<byte> temporaryKey = stackalloc byte[SHA256.HashSizeInBytes];
        HMACSHA256.HashData(_chainingKey, inputKeyMaterial, temporaryKey);
        HKDF.Expand(HashAlgorithmName.SHA256, temporaryKey, output, []);
        CryptographicOperations.ZeroMemory(temporaryKey);
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_chainingKey);
        _cipher?.Dispose();
    }
}
