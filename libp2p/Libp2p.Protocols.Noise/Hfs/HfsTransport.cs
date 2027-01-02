// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Noise;

namespace Nethermind.Libp2p.Protocols.Noise.Hfs;

/// <summary>The transport phase. One reader and one writer may run at the same time, since the directions share no state.</summary>
internal sealed class HfsTransport(CipherState sending, CipherState receiving) : Transport
{
    public bool IsOneWay => false;

    public int WriteMessage(ReadOnlySpan<byte> payload, Span<byte> messageBuffer)
    {
        int length = payload.Length + Sodium.TagSize;
        if (length > Protocol.MaxMessageLength)
            throw new ArgumentException($"A Noise message cannot exceed {Protocol.MaxMessageLength} bytes.", nameof(payload));
        sending.Encrypt([], payload, messageBuffer[..length]);
        return length;
    }

    public int ReadMessage(ReadOnlySpan<byte> message, Span<byte> payloadBuffer)
    {
        if (message.Length is < Sodium.TagSize or > Protocol.MaxMessageLength)
            throw new ArgumentException("The Noise message has an invalid length.", nameof(message));
        int length = message.Length - Sodium.TagSize;
        receiving.Decrypt([], message, payloadBuffer[..length]);
        return length;
    }

    // libp2p never rekeys.
    public void RekeyInitiatorToResponder() => throw new NotSupportedException();
    public void RekeyResponderToInitiator() => throw new NotSupportedException();

    public void Dispose()
    {
        sending.Dispose();
        receiving.Dispose();
    }
}
