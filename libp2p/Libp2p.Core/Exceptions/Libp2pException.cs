// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT


using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Nethermind.Libp2p.Core.Exceptions;

public class Libp2pException : Exception
{
    public Libp2pException(string? message) : base(message) { }
    public Libp2pException(string? message, Exception? innerException) : base(message, innerException) { }
    public Libp2pException() : base() { }
}

/// <summary>
/// Exception instead of IOResult to signal a channel cannot send or receive data anymore
/// </summary>
public class ChannelClosedException : Libp2pException
{
    public ChannelClosedException() : base("Channel closed") { }
    public ChannelClosedException(IOResult result) : base($"Channel closed. IOResult: {result}") { }
    protected ChannelClosedException(string message) : base(message) { }
}

/// <summary>The remote answered "na" when asked for a protocol: it doesn't support it.</summary>
public class ProtocolNotSupportedException(string protocolId) : ChannelClosedException($"The remote does not support {protocolId}");

public class ChannelAbortedException() : IOException("Channel aborted before all bytes were delivered.");

/// <summary>
/// A protocol that permits only one invocation at a time on a session was asked for a second one.
/// </summary>
/// <remarks>
/// Local contention, not a fault of the remote peer: callers that treat a failed exchange as
/// evidence the peer is gone must not do so for this, or a concurrent caller of their own making
/// would cost them the session.
/// </remarks>
public class ProtocolBusyException(string? message) : Libp2pException(message);

/// <summary>
/// Appears when libp2p is not set up properly in part of protocol tack, IoC, etc.
/// </summary>
/// <param name="message"></param>
public class Libp2pSetupException(string? message = null) : Libp2pException(message)
{
    public static void ThrowIfNull([NotNull] object? argument, [CallerArgumentExpression(nameof(argument))] string? paramName = null)
    {
        if (argument is null)
        {
            Throw(paramName);
        }
    }

    [DoesNotReturn]
    internal static void Throw(string? paramName) =>
            throw new Libp2pSetupException($"{paramName} is not set during libp2p initialization");
}

/// <summary>
/// Appears when there is already active session for the given peer
/// </summary>
public class SessionExistsException(PeerId remotePeerId) : Libp2pException($"Session is already established with {remotePeerId}");


/// <summary>
/// Appears if connection to peer failed or declined
/// </summary>
public class PeerConnectionException : Libp2pException
{
    public PeerConnectionException(string? message = null) : base(message) { }
    public PeerConnectionException(string? message, Exception? innerException) : base(message, innerException) { }

    public PeerConnectionException(
        string? message,
        string sessionId,
        string localPeerId,
        string remoteAddress,
        Exception? innerException = null)
        : base(message, innerException)
    {
        SessionId = sessionId;
        LocalPeerId = localPeerId;
        RemoteAddress = remoteAddress;
    }

    public string? SessionId { get; }
    public string? LocalPeerId { get; }
    public string? RemoteAddress { get; }
}

public class DLibp2pException : Libp2pException
{

}
