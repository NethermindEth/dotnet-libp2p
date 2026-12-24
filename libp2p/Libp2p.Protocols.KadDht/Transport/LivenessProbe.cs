// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Exceptions;
using Nethermind.Libp2p.Protocols;

namespace Libp2p.Protocols.KadDht;

/// <summary>
/// Liveness check shared by the Kad-DHT message senders. The Kad-DHT PING message is deprecated, so a peer is
/// probed with the dedicated ping protocol (/ipfs/ping/1.0.0), which is a real round trip on the session.
/// </summary>
internal static class LivenessProbe
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Fails fast when the local protocol stack cannot ping, so a custom stack without
    /// <see cref="PingProtocol"/> gets a clear error instead of a check that never runs.
    /// </summary>
    public static void EnsureSupported(ILocalPeer localPeer)
    {
        if (localPeer.GetProtocol<PingProtocol>() is null)
            throw new Libp2pSetupException(
                $"Kad-DHT liveness checks need {nameof(PingProtocol)} in the peer's protocol stack, but it is not registered.");
    }

    /// <summary>How long to wait before retrying a ping that another caller currently holds.</summary>
    private static readonly TimeSpan ContentionRetryDelay = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// How long a probe may spend waiting for a ping another caller holds. Callers add this to their
    /// own deadline, so waiting is a deliberate, bounded addition rather than time taken from the
    /// round trip.
    /// </summary>
    public static readonly TimeSpan ContentionAllowance = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Pings the remote end of <paramref name="session"/>, waiting out a ping that someone else already
    /// holds for this peer.
    /// </summary>
    /// <remarks>
    /// The ping protocol keeps one outbound stream per peer, so a refusal means another ping is mid-flight.
    /// That is not an answer about the remote, and a health tracker reads either answer as one: reporting a
    /// failure removes the peer, and reporting success clears its recorded failures without a pong. Waiting
    /// for the stream and then pinging produces a real answer instead.
    /// <para>
    /// <paramref name="waitToken"/> bounds the waiting only, and is required: without it a stream that
    /// never frees would be retried forever. The ping that follows gets its own
    /// <paramref name="timeout"/>, so time spent behind another ping is not charged to the round trip;
    /// a peer is judged on a request it actually had the time to answer.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Hands back a callback that returns to <paramref name="operation"/> the time a probe spent
    /// waiting for someone else's ping, up to <see cref="ContentionAllowance"/> in total. The
    /// deadline therefore starts as the caller's own budget and grows only when contention is
    /// actually met, rather than carrying the allowance on every call.
    /// </summary>
    public static Action<TimeSpan> DeadlineExtender(CancellationTokenSource operation, TimeSpan budget)
    {
        if (budget == Timeout.InfiniteTimeSpan) return static _ => { };

        long started = Stopwatch.GetTimestamp();
        TimeSpan granted = TimeSpan.Zero;
        return waited =>
        {
            TimeSpan room = ContentionAllowance - granted;
            if (room <= TimeSpan.Zero) return;

            granted += waited < room ? waited : room;
            TimeSpan remaining = budget + granted - Stopwatch.GetElapsedTime(started);
            operation.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
        };
    }

    public static async Task ProbeWaitingForStreamAsync(ISession session, TimeSpan timeout,
        CancellationToken callerToken, CancellationToken operationToken, Action<TimeSpan>? waitedForStream = null)
    {
        // Waiting has its own bound, so a held stream cannot eat the time the round trip needs, and
        // the operation's deadline still caps the whole thing.
        using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(operationToken);
        wait.CancelAfter(ContentionAllowance);

        while (true)
        {
            try
            {
                await ProbeAsync(session, timeout, callerToken, operationToken).ConfigureAwait(false);
                return;
            }
            catch (ProtocolBusyException)
            {
                // Running out of the allowance means the stream never freed. That is still local
                // contention and still says nothing about the remote, so it stays distinguishable
                // from a probe the peer actually failed.
                long waitStarted = Stopwatch.GetTimestamp();
                try
                {
                    await Task.Delay(ContentionRetryDelay, wait.Token).ConfigureAwait(false);
                    waitedForStream?.Invoke(Stopwatch.GetElapsedTime(waitStarted));
                }
                catch (OperationCanceledException) when (wait.IsCancellationRequested && !callerToken.IsCancellationRequested)
                {
                    throw new ProtocolBusyException(
                        "The peer's outbound ping stream stayed held for the whole wait; no ping was sent.");
                }
            }
        }
    }

    /// <summary>
    /// Pings the remote end of <paramref name="session"/>. Any failure other than <paramref name="callerToken"/>
    /// cancelling (timeout, closed connection, bad pong) disconnects the session so that the next dial is a fresh one.
    /// <paramref name="operationToken"/> is an optional deadline the caller owns (for example a total operation
    /// timeout); its expiry is a failed probe, not a caller cancellation.
    /// </summary>
    public static async Task ProbeAsync(ISession session, TimeSpan timeout, CancellationToken callerToken,
        CancellationToken operationToken = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken, operationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            await session.DialAsync<PingProtocol>(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ProtocolBusyException)
        {
            // Another probe already holds this session's ping. That says nothing about the remote,
            // so disconnecting would turn our own concurrency into a lost connection -- and would
            // interrupt the probe that is actually running.
            throw;
        }
        catch (Exception ex)
        {
            await DisconnectQuietly(session).ConfigureAwait(false);
            if (ex is OperationCanceledException)
                throw new Libp2pException("Ping did not complete: the connection was closed or the probe timed out.", ex);
            throw;
        }
    }

    private static async Task DisconnectQuietly(ISession session)
    {
        try { await session.DisconnectAsync(SessionCloseReason.ConnectionLost).ConfigureAwait(false); }
        catch { /* the session is already considered dead */ }
    }
}
