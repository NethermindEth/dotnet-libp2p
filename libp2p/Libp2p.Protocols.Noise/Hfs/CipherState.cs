// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;

namespace Nethermind.Libp2p.Protocols.Noise.Hfs;

/// <summary>A ChaChaPoly key with its message counter, as in section 5.1 of the Noise specification.</summary>
internal sealed class CipherState : IDisposable
{
    private readonly byte[] _key = GC.AllocateArray<byte>(Sodium.KeySize, pinned: true);
    private ulong _nonce;

    /// <param name="nonce">The first counter value, zero except in tests.</param>
    public CipherState(ReadOnlySpan<byte> key, ulong nonce = 0)
    {
        SetKey(key);
        _nonce = nonce;
    }

    /// <summary>Installs a new key and restarts the counter.</summary>
    public void SetKey(ReadOnlySpan<byte> key)
    {
        key.CopyTo(_key);
        _nonce = 0;
    }

    public void Encrypt(ReadOnlySpan<byte> associatedData, ReadOnlySpan<byte> plaintext, Span<byte> ciphertext)
    {
        RequireNonce();
        Sodium.Encrypt(_key, _nonce, associatedData, plaintext, ciphertext);
        _nonce++;
    }

    public void Decrypt(ReadOnlySpan<byte> associatedData, ReadOnlySpan<byte> ciphertext, Span<byte> plaintext)
    {
        RequireNonce();
        Sodium.Decrypt(_key, _nonce, associatedData, ciphertext, plaintext);
        _nonce++;
    }

    // The last value is reserved for rekeying.
    private void RequireNonce()
    {
        if (_nonce == ulong.MaxValue) throw new CryptographicException("The Noise cipher is exhausted or disposed.");
    }

    public void Dispose()
    {
        // Without this, a disposed cipher would go on with the erased, all-zero key.
        _nonce = ulong.MaxValue;
        CryptographicOperations.ZeroMemory(_key);
    }
}
