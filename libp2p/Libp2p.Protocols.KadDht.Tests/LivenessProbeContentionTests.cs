// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Libp2p.Protocols.KadDht;
using System.Diagnostics;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Exceptions;
using Nethermind.Libp2p.Protocols;
using NSubstitute;
using NUnit.Framework;

namespace Libp2p.Protocols.KadDht;

/// <summary>
/// The probe reads a failed ping as evidence the peer is gone and drops the session. Two of its own
/// probes overlapping on one session is not that, and must not cost the session (#250).
/// </summary>
[TestFixture]
public class LivenessProbeContentionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Test]
    public void ContentionIsRethrownWithoutDisconnectingTheSession()
    {
        ISession session = Substitute.For<ISession>();
        session.DialAsync<PingProtocol>(Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new ProtocolBusyException("a ping is already in flight")));

        Assert.ThrowsAsync<ProtocolBusyException>(
            async () => await LivenessProbe.ProbeAsync(session, Timeout, CancellationToken.None));

        session.DidNotReceive().DisconnectAsync(Arg.Any<SessionCloseReason>());
    }

    [Test]
    public void AnyOtherFailureStillDropsTheSession()
    {
        ISession session = Substitute.For<ISession>();
        session.DialAsync<PingProtocol>(Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new ChannelClosedException()));

        Assert.ThrowsAsync<ChannelClosedException>(
            async () => await LivenessProbe.ProbeAsync(session, Timeout, CancellationToken.None));

        session.Received(1).DisconnectAsync(SessionCloseReason.ConnectionLost);
    }

    /// <summary>
    /// Waiting for a held stream is bounded by its own allowance, so it cannot consume the budget the
    /// round trip needs. Callers add that allowance to their deadline, which keeps an not contended
    /// check inside the operation timeout.
    /// </summary>
    [Test]
    public async Task WaitingForAHeldStreamStopsAtItsOwnAllowance()
    {
        ISession session = Substitute.For<ISession>();
        session.DialAsync<PingProtocol>(Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new ProtocolBusyException("held throughout")));
        // Far longer than the contention allowance: the wait must end on the allowance, not on this.
        using CancellationTokenSource operation = new(TimeSpan.FromSeconds(30));

        long start = Stopwatch.GetTimestamp();
        Assert.CatchAsync<ProtocolBusyException>(async () => await LivenessProbe
            .ProbeWaitingForStreamAsync(session, Timeout, CancellationToken.None, operation.Token));
        TimeSpan waited = Stopwatch.GetElapsedTime(start);

        Assert.That(waited, Is.LessThan(LivenessProbe.ContentionAllowance * 3),
            $"Waited {waited.TotalSeconds:F1}s; the allowance is {LivenessProbe.ContentionAllowance.TotalSeconds:F1}s.");
        await session.DidNotReceive().DisconnectAsync(Arg.Any<SessionCloseReason>());
    }

    /// <summary>
    /// A stream that never frees is still local contention. It must stay distinguishable from a probe
    /// the peer failed, so callers do not tear down a healthy session or evict a peer over it.
    /// </summary>
    [Test]
    public void AWaitThatNeverGetsTheStreamIsReportedAsContention()
    {
        ISession session = Substitute.For<ISession>();
        session.DialAsync<PingProtocol>(Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new ProtocolBusyException("held throughout")));
        using CancellationTokenSource wait = new(TimeSpan.FromMilliseconds(120));

        Assert.ThrowsAsync<ProtocolBusyException>(async () => await LivenessProbe
            .ProbeWaitingForStreamAsync(session, Timeout, CancellationToken.None, wait.Token));
    }

    /// <summary>A caller giving up is cancellation, not contention, whatever the stream is doing.</summary>
    [Test]
    public void ACallerGivingUpWhileWaitingStillReportsCancellation()
    {
        ISession session = Substitute.For<ISession>();
        session.DialAsync<PingProtocol>(Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new ProtocolBusyException("held throughout")));
        using CancellationTokenSource caller = new(TimeSpan.FromMilliseconds(120));
        using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);

        // CatchAsync, not ThrowsAsync: Task.Delay surfaces the derived TaskCanceledException.
        Assert.CatchAsync<OperationCanceledException>(async () => await LivenessProbe
            .ProbeWaitingForStreamAsync(session, Timeout, caller.Token, wait.Token));
    }
}
