// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Multiformats.Address;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.TestsBase;
using Nethermind.Libp2p.Protocols.AutoTls.Internal;
using NSubstitute;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Nethermind.Libp2p.Protocols.AutoTls.Tests;

/// <summary>
/// The broker dials the announced addresses before publishing the DNS-01 record, and Let's Encrypt
/// counts the attempt either way, so an unreachable node must not ask.
/// </summary>
[TestFixture]
public class AutoTlsReachabilityTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly Multiaddress Announced = Multiaddress.Decode("/ip4/1.1.1.1/tcp/443/wss");

    [Test]
    public async Task AnUnreachableNodeDoesNotAskForACertificate()
    {
        GateStub gate = new(reachable: false);
        await using Harness harness = new(gate);

        harness.Manager.Configure(TestPeers.Identity(1), [Announced]);
        await harness.Manager.StartAsync(CancellationToken.None);
        await gate.Consulted.Task.WaitAsync(Timeout);

        Assert.That(harness.Acme.Attempts, Is.Zero, "issuance was attempted while unreachable");
        Assert.That(harness.Manager.Current, Is.Null);
        Assert.That(gate.Addresses, Is.EqualTo(new[] { Announced }));
    }

    [Test]
    public async Task AReachableNodeAsksOnce()
    {
        GateStub gate = new(reachable: true);
        await using Harness harness = new(gate);

        harness.Manager.Configure(TestPeers.Identity(2), [Announced]);
        await harness.Manager.StartAsync(CancellationToken.None);

        X509Certificate2 issued = await harness.Manager.WaitForCertificateAsync(new CancellationTokenSource(Timeout).Token);

        Assert.That(issued, Is.Not.Null);
        Assert.That(harness.Acme.Attempts, Is.EqualTo(1));
        Assert.That(harness.Acme.Addresses, Is.EqualTo(new[] { Announced }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ListenerWaitsForAPublicInboundConnectionOnTheCurrentProbeEndpoint(bool renewing)
    {
        await using Harness harness = new(gate: null);
        ILocalPeer peer = Substitute.For<ILocalPeer>();
        peer.Identity.Returns(TestPeers.Identity(3));
        using X509Certificate2? cached = renewing ? Harness.SelfSigned(DateTimeOffset.UtcNow.AddDays(10)) : null;
        if (cached is not null) harness.Save(peer.Identity, cached);
        using SemaphoreSlim inspected = new(0);
        peer.Sessions.Returns(_ =>
        {
            inspected.Release();
            return Array.Empty<ISession>();
        });

        ITlsCertificateProvider provider = harness.Manager;
        Multiaddress initial = "/ip4/1.1.1.1/tcp/4001";
        Multiaddress current = "/ip4/1.1.1.1/tcp/4002";
        Multiaddress probe = $"{current}/p2p/{peer.Identity.PeerId}";
        using IDisposable? original = provider.RegisterListener(peer, [probe]);
        await harness.Manager.StartAsync(CancellationToken.None);
        Task snapshot = inspected.WaitAsync();
        Task first = await Task.WhenAny(snapshot, harness.Acme.Attempted.Task).WaitAsync(Timeout);
        Assert.That(first, Is.SameAs(snapshot), "The listener ordered before checking reachability.");
        Assert.That(harness.Manager.Current?.Thumbprint, Is.EqualTo(cached?.Thumbprint));

        using (provider.RegisterListener(peer, [initial]))
        {
            await inspected.WaitAsync().WaitAsync(Timeout);
        }
        // Removing the newer listener restores the older one's probes.
        await inspected.WaitAsync().WaitAsync(Timeout);
        peer.OnConnected += Raise.Event<Connected>(Session(initial));
        peer.OnConnected += Raise.Event<Connected>(Session(current));
        await harness.Acme.Attempted.Task.WaitAsync(Timeout);
        Assert.That(harness.Acme.Attempts, Is.EqualTo(1));
        Assert.That(harness.Acme.Addresses, Is.EqualTo(new[] { probe }));
    }

    [Test]
    public async Task RemovingTheLastListenerReleasesThePendingGate()
    {
        await using Harness harness = new(gate: null);
        ILocalPeer peer = Substitute.For<ILocalPeer>();
        peer.Identity.Returns(TestPeers.Identity(3));
        TaskCompletionSource subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.When(p => p.OnConnected += Arg.Any<Connected>()).Do(_ => subscribed.TrySetResult());
        peer.When(p => p.OnConnected -= Arg.Any<Connected>()).Do(_ => released.TrySetResult());
        Multiaddress probe = "/ip4/1.1.1.1/tcp/4001";

        using (harness.Manager.RegisterListener(peer, [probe]))
        {
            await harness.Manager.StartAsync(CancellationToken.None);
            await subscribed.Task.WaitAsync(Timeout);
        }
        await released.Task.WaitAsync(Timeout);
        peer.OnConnected += Raise.Event<Connected>(Session(probe));
        await harness.Manager.StopAsync(CancellationToken.None).WaitAsync(Timeout);
        Assert.That(harness.Acme.Attempts, Is.Zero);
    }

    [TestCase("/ip4/1.1.1.1/tcp/4001", "/ip4/1.1.1.1/tcp/4001", true)]
    [TestCase("/ip4/1.1.1.1/tcp/4001", "/ip6/::ffff:1.1.1.1/tcp/4001", true)]
    [TestCase("/ip6/2606:4700:4700::1111/udp/4001/quic-v1", "/ip6/2606:4700:4700::1111/udp/4001/quic-v1", true)]
    [TestCase("/ip4/1.1.1.1/tcp/4001", "/ip4/1.1.1.1/udp/4001/quic-v1", false)]
    [TestCase("/ip4/1.1.1.1/tcp/4001", "/ip4/1.1.1.1/tcp/4002", false)]
    [TestCase("/ip4/1.1.1.1/tcp/4001", "/ip4/1.0.0.1/tcp/4001", false)]
    [TestCase("/ip4/1.1.1.1/tcp/4001/p2p-circuit", "/ip4/1.1.1.1/tcp/4001", false)]
    [TestCase("/ip4/127.0.0.1/tcp/4001", "/ip4/127.0.0.1/tcp/4001", false)]
    [TestCase("/ip4/1.1.1.1/tcp/4001", "/ip4/1.1.1.1/tcp/4001", true, 3)]
    [TestCase("/ip4/1.1.1.1/tcp/4001", "/ip4/1.1.1.1/tcp/4001", false, 4)]
    public async Task ExistingSessionMustMatchThePublicProbe(string probe, string bound, bool expected, int? probePeer = null)
    {
        ILocalPeer peer = Substitute.For<ILocalPeer>();
        peer.Identity.Returns(TestPeers.Identity(3));
        ISession session = Session(bound);
        peer.Sessions.Returns(new[] { session });
        TaskCompletionSource changed = new();
        InboundReachabilityGate gate = new(peer, changed.Task);
        if (probePeer is { } index) probe = $"{probe}/p2p/{TestPeers.PeerId(index)}";
        ValueTask<bool> check = gate.IsReachableAsync([probe], CancellationToken.None);
        changed.SetResult();
        Assert.That(await check, Is.EqualTo(expected));
    }

    [Test]
    public async Task OnlyAnInitializedDirectPublicInboundSessionCanOpenTheGate()
    {
        ILocalPeer peer = Substitute.For<ILocalPeer>();
        peer.Identity.Returns(TestPeers.Identity(3));
        Multiaddress probe = "/ip4/1.1.1.1/tcp/4001";
        ISession outbound = Session(probe);
        outbound.Direction.Returns(ConnectionDirection.Outbound);
        ISession local = Session(probe);
        local.RemoteAddress.Returns(Multiaddress.Decode("/ip4/192.168.0.2/tcp/3434"));
        ISession relayed = Session(probe);
        relayed.RemoteAddress.Returns(Multiaddress.Decode("/ip4/8.8.8.8/tcp/3434/p2p-circuit"));
        ISession closing = Session(probe);
        closing.Closed.Returns(new CancellationToken(canceled: true));
        ISession initializing = Session(probe);
        initializing.IsInitialized.Returns(false);
        initializing.RemoteAddress.Returns(_ => throw new InvalidOperationException("The session is still initializing."));
        ISession missingLocalAddress = Session(null);
        ISession self = Session(probe);
        self.RemoteAddress.Returns(Multiaddress.Decode("/ip6/::ffff:1.1.1.1/tcp/2345"));
        peer.Sessions.Returns(new[] { outbound, local, relayed, closing, initializing, missingLocalAddress, self });

        using CancellationTokenSource cancellation = new();
        ILogger logger = Substitute.For<ILogger>();
        InboundReachabilityGate gate = new(peer, new TaskCompletionSource().Task, logger);
        Task<bool> check = gate.IsReachableAsync([probe], cancellation.Token).AsTask();
        Assert.That(check.IsCompleted, Is.False);
        Assert.That(logger.ReceivedCalls().Select(call => call.GetArguments()[0]), Is.EqualTo(new[] { LogLevel.Trace }));
        await cancellation.CancelAsync();
        Assert.CatchAsync<OperationCanceledException>(async () => await check.WaitAsync(Timeout));
        peer.Received().OnConnected -= Arg.Any<Connected>();
    }

    [Test]
    public async Task CustomGateCanConfirmAPortMappingWithoutAnInboundSession()
    {
        await using Harness harness = new(new GateStub(reachable: true));
        ILocalPeer peer = Substitute.For<ILocalPeer>();
        peer.Identity.Returns(TestPeers.Identity(3));
        using IDisposable? registration = harness.Manager.RegisterListener(peer, ["/ip4/1.1.1.1/tcp/4001"]);
        await harness.Manager.StartAsync(CancellationToken.None);
        await harness.Acme.Attempted.Task.WaitAsync(Timeout);
        _ = peer.DidNotReceive().Sessions;
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task ReplacingAListenerCancelsTheCustomGateAndChecksTheNewEndpoint(
        bool acceptOnCancellation, bool unregisterOriginal)
    {
        Multiaddress oldEndpoint = "/ip4/1.1.1.1/tcp/4001";
        Multiaddress replacement = "/ip4/1.1.1.1/tcp/4002";
        WaitingGate gate = new(oldEndpoint, acceptOnCancellation);
        // A frozen clock makes a retry delay distinguishable from an immediate recheck.
        await using Harness harness = new(gate, new ManualTimeProvider());
        ILocalPeer peer = Substitute.For<ILocalPeer>();
        peer.Identity.Returns(TestPeers.Identity(3));
        using IDisposable? original = harness.Manager.RegisterListener(peer, [oldEndpoint]);
        await harness.Manager.StartAsync(CancellationToken.None);
        await gate.Started.Task.WaitAsync(Timeout);

        if (unregisterOriginal) original?.Dispose();
        using IDisposable? current = harness.Manager.RegisterListener(peer, [replacement]);
        await gate.Cancelled.Task.WaitAsync(Timeout);
        await harness.Acme.Attempted.Task.WaitAsync(Timeout);
        Assert.That(gate.Addresses, Is.EqualTo(new[] { replacement }));
        Assert.That(harness.Acme.Addresses, Is.EqualTo(new[] { replacement }));
        Assert.That(harness.Acme.Attempts, Is.EqualTo(1));
    }

    [Test]
    public async Task StoppingCancelsThePendingCustomGateWithoutIssuing()
    {
        WaitingGate gate = new(Announced);
        await using Harness harness = new(gate);
        harness.Manager.Configure(TestPeers.Identity(3), [Announced]);
        await harness.Manager.StartAsync(CancellationToken.None);
        await gate.Started.Task.WaitAsync(Timeout);

        await harness.Manager.StopAsync(CancellationToken.None).WaitAsync(Timeout);
        Assert.That(gate.Cancelled.Task.IsCompletedSuccessfully, Is.True);
        Assert.That(harness.Acme.Attempts, Is.Zero);
    }

    private static ISession Session(Multiaddress? local)
    {
        ISession session = Substitute.For<ISession>();
        session.IsInitialized.Returns(true);
        session.Direction.Returns(ConnectionDirection.Inbound);
        session.LocalAddress.Returns(local);
        session.RemoteAddress.Returns(Multiaddress.Decode("/ip4/8.8.8.8/tcp/2345"));
        return session;
    }

    /// <summary>Manual configuration supplies addresses the caller has already checked.</summary>
    [Test]
    public async Task ManualConfigurationAcceptsCallerVerifiedAddresses()
    {
        await using Harness harness = new(gate: null);

        harness.Manager.Configure(TestPeers.Identity(3), [Announced]);
        await harness.Manager.StartAsync(CancellationToken.None);

        await harness.Manager.WaitForCertificateAsync(new CancellationTokenSource(Timeout).Token);

        Assert.That(harness.Acme.Attempts, Is.EqualTo(1));
    }


    /// <summary>
    /// X509Certificate2.NotAfter is local time, so comparing it against DateTime.UtcNow is wrong by
    /// this machine's UTC offset. A certificate just inside its renewal window is the case that
    /// shows it: east of UTC the offset pushes it back outside, and the manager sleeps instead of
    /// renewing. Here RenewBefore is 30 days and the certificate has 30 days less two hours left,
    /// which any offset east of UTC+2 reads as not yet due.
    /// </summary>
    [Test]
    public async Task ACertificateJustInsideItsRenewalWindowIsRenewed()
    {
        GateStub gate = new(reachable: true);
        await using Harness harness = new(gate);

        Identity identity = TestPeers.Identity(8);
        using X509Certificate2 nearlyDue = Harness.SelfSigned(
            DateTimeOffset.UtcNow + AutoTlsOptions.DefaultRenewBefore - TimeSpan.FromHours(2));
        harness.Save(identity, nearlyDue);

        harness.Manager.Configure(identity, [Announced]);
        await harness.Manager.StartAsync(CancellationToken.None);
        await harness.Acme.Attempted.Task.WaitAsync(Timeout);

        Assert.That(harness.Acme.Attempts, Is.EqualTo(1), "the renewal was not started");
        Assert.That(nearlyDue.Thumbprint, Is.Not.Null);
    }


    /// <summary>
    /// Holds everywhere, including on a UTC machine, where no behavior can show the bug: the
    /// expiry fed to a DateTime.UtcNow comparison must have DateTimeKind.Utc. NotAfter carries
    /// DateTimeKind.Local even when the offset is zero, so this catches a regression that CI's
    /// clock would otherwise hide.
    /// </summary>
    [Test]
    public void TheExpiryUsedForComparisonIsUtc()
    {
        using X509Certificate2 certificate = Harness.SelfSigned(DateTimeOffset.UtcNow.AddDays(90));

        Assert.That(certificate.NotAfter.Kind, Is.EqualTo(DateTimeKind.Local), "assumption changed");
        Assert.That(AutoTlsCertificateManager.ExpiryOf(certificate).Kind, Is.EqualTo(DateTimeKind.Utc));
        Assert.That(
            AutoTlsCertificateManager.ExpiryOf(certificate),
            Is.EqualTo(certificate.NotAfter.ToUniversalTime()));
    }


    /// <summary>
    /// A restart inside the renewal window with the gate shut must still serve what is on disk.
    /// Gating the publish as well as the renewal takes a working listener down for the sake of a
    /// renewal it is not allowed to attempt.
    /// </summary>
    [Test]
    public async Task ACachedCertificateInsideItsRenewalWindowIsServedWhileTheGateIsShut()
    {
        GateStub gate = new(reachable: false);
        await using Harness harness = new(gate);

        Identity identity = TestPeers.Identity(9);
        using X509Certificate2 cached = Harness.SelfSigned(
            DateTimeOffset.UtcNow + AutoTlsOptions.DefaultRenewBefore - TimeSpan.FromHours(2));
        harness.Save(identity, cached);

        harness.Manager.Configure(identity, [Announced]);
        await harness.Manager.StartAsync(CancellationToken.None);
        await gate.Consulted.Task.WaitAsync(Timeout);

        Assert.That(harness.Manager.Current, Is.Not.Null, "a valid cached certificate was not served");
        Assert.That(harness.Manager.Current!.Thumbprint, Is.EqualTo(cached.Thumbprint));
        Assert.That(harness.Acme.Attempts, Is.Zero, "renewal was attempted while unreachable");
    }

    /// <summary>An expired certificate on disk is not served just because it is there.</summary>
    [Test]
    public async Task AnExpiredCachedCertificateIsNotServed()
    {
        GateStub gate = new(reachable: false);
        await using Harness harness = new(gate);

        Identity identity = TestPeers.Identity(10);
        using X509Certificate2 expired = Harness.SelfSigned(DateTimeOffset.UtcNow.AddDays(-1));
        harness.Save(identity, expired);

        harness.Manager.Configure(identity, [Announced]);
        await harness.Manager.StartAsync(CancellationToken.None);
        await gate.Consulted.Task.WaitAsync(Timeout);

        Assert.That(harness.Manager.Current, Is.Null, "an expired certificate was served");
    }

    /// <summary>
    /// A node that obtained a certificate before, then restarts with nothing for the broker to dial,
    /// still has a valid certificate on disk. Requiring an address before reading the store would
    /// leave it serving nothing, which is the opposite of what it has.
    /// </summary>
    [Test]
    public async Task ACachedCertificateIsServedWithNoAddressToProbe()
    {
        await using Harness harness = new(gate: null);

        Identity identity = TestPeers.Identity(11);
        using X509Certificate2 cached = Harness.SelfSigned(DateTimeOffset.UtcNow.AddDays(60));
        harness.Save(identity, cached);

        // What a WSS-only node offers once its secure endpoint is ruled out as its own probe.
        harness.Manager.Configure(identity, []);
        await harness.Manager.StartAsync(CancellationToken.None);

        X509Certificate2 served = await harness.Manager.WaitForCertificateAsync(
            new CancellationTokenSource(Timeout).Token);

        Assert.That(served.Thumbprint, Is.EqualTo(cached.Thumbprint));
        Assert.That(harness.Acme.Attempts, Is.Zero, "issuance was attempted with nothing to dial");
    }

    /// <summary>And with no certificate to fall back on, nothing is asked for either.</summary>
    [Test]
    public async Task NoAddressAndNoCacheAsksForNothing()
    {
        await using Harness harness = new(gate: null);

        harness.Manager.Configure(TestPeers.Identity(12), []);
        await harness.Manager.StartAsync(CancellationToken.None);
        await Task.Delay(500);

        Assert.That(harness.Manager.Current, Is.Null);
        Assert.That(harness.Acme.Attempts, Is.Zero);
    }

    /// <summary>
    /// A listener with nothing for the broker to dial reports that it has no probe, not that the node
    /// has none. Replacing the addresses with its empty list would erase what another listener found.
    /// </summary>
    [Test]
    public async Task AnEmptyProbeListDoesNotErodeWhatAnotherListenerSupplied()
    {
        GateStub gate = new(reachable: true);
        await using Harness harness = new(gate);
        Identity identity = TestPeers.Identity(13);

        harness.Manager.Configure(identity, [Announced]);
        harness.Manager.Configure(identity, []);
        await harness.Manager.StartAsync(CancellationToken.None);
        await harness.Acme.Attempted.Task.WaitAsync(Timeout);

        Assert.That(harness.Acme.Addresses, Is.EqualTo(new[] { Announced }),
            "the second caller's empty list replaced the probe another listener supplied");
    }

    /// <summary>
    /// An address arriving after the identity must start issuance then, not a RetryDelay later. The
    /// listener initializes the identity first so a cached certificate is served at once, which
    /// leaves the loop sitting in its no-address wait when a sibling listener is still binding.
    /// </summary>
    /// <remarks>
    /// The clock never advances here. Anything the test observes therefore happened because the loop
    /// was woken, not because a delay elapsed -- which is what a shortened RetryDelay cannot tell
    /// you apart.
    /// </remarks>
    [Test]
    public async Task AnAddressArrivingAfterTheIdentityWakesTheLoop()
    {
        ManualTimeProvider clock = new();
        await using Harness harness = new(gate: null, clock, retryDelay: TimeSpan.FromMinutes(5));
        Identity identity = TestPeers.Identity(14);

        // What the listener does: name the store before looking for anything to probe.
        harness.Manager.Configure(identity, []);
        await harness.Manager.StartAsync(CancellationToken.None);

        // The loop reaches its no-address wait and, with a five-minute ceiling on a clock that is
        // not moving, stays there unless something wakes it.
        await Task.Delay(200);
        Assert.That(harness.Acme.Attempts, Is.Zero, "issuance ran with nothing to dial");

        harness.Manager.Configure(identity, [Announced]);

        await harness.Acme.Attempted.Task.WaitAsync(Timeout);
        Assert.That(harness.Acme.Addresses, Is.EqualTo(new[] { Announced }));
    }

    /// <summary>And the identity itself is waited for by signal, not by polling.</summary>
    [Test]
    public async Task AnIdentityArrivingAfterStartupWakesTheLoop()
    {
        ManualTimeProvider clock = new();
        await using Harness harness = new(gate: null, clock, retryDelay: TimeSpan.FromMinutes(5));

        await harness.Manager.StartAsync(CancellationToken.None);
        await Task.Delay(200);
        Assert.That(harness.Acme.Attempts, Is.Zero);

        harness.Manager.Configure(TestPeers.Identity(15), [Announced]);

        await harness.Acme.Attempted.Task.WaitAsync(Timeout);
    }

    /// <summary>
    /// A 90-day certificate against the default 30-day RenewBefore is due in 60, and Task.Delay
    /// refuses a wait beyond about 49.7 days. The throw was caught as an issuance failure, the catch
    /// retried after RetryDelay, and each success reset the backoff -- so the loop spent a fresh
    /// Let's Encrypt order every retry while a perfectly good certificate was published.
    /// </summary>
    /// <remarks>
    /// Deliberately on the real clock. Task.Delay applies that limit to the system provider, but a
    /// custom TimeProvider goes through CreateTimer without the check, so a ManualTimeProvider
    /// accepts sixty days and hides the defect entirely. Do not simplify this to a manual clock.
    /// </remarks>
    [TestCase(true, TestName = "from the store")]
    [TestCase(false, TestName = "freshly issued")]
    public async Task ALongLivedCertificateIsNotReissuedBeforeItIsDue(bool cached)
    {
        await using Harness harness = new(gate: null, retryDelay: TimeSpan.FromMilliseconds(20));
        Identity identity = TestPeers.Identity(16);

        if (cached)
        {
            using X509Certificate2 stored = Harness.SelfSigned(DateTimeOffset.UtcNow.AddDays(90));
            harness.Save(identity, stored);
        }

        harness.Manager.Configure(identity, [Announced]);
        await harness.Manager.StartAsync(CancellationToken.None);

        Assert.That(
            await harness.Manager.WaitForCertificateAsync(new CancellationTokenSource(Timeout).Token),
            Is.Not.Null);

        // Twenty-five times the retry interval: with the wait throwing, that is twenty-five orders.
        await Task.Delay(500);

        Assert.That(harness.Acme.Attempts, Is.EqualTo(cached ? 0 : 1),
            "a certificate was issued while the published one was far from renewal");
    }

    /// <summary>
    /// The renewal wait is made of intervals a timer accepts, so no single wait may exceed the limit
    /// and passing one interval must not be read as the deadline.
    /// </summary>
    [Test]
    public async Task TheRenewalWaitIsMadeOfIntervalsATimerAccepts()
    {
        ManualTimeProvider clock = new();
        await using Harness harness = new(gate: null, clock, retryDelay: TimeSpan.FromMilliseconds(20));
        Identity identity = TestPeers.Identity(17);

        using X509Certificate2 stored = Harness.SelfSigned(clock.GetUtcNow().AddDays(90));
        harness.Save(identity, stored);

        harness.Manager.Configure(identity, [Announced]);
        await harness.Manager.StartAsync(CancellationToken.None);
        await harness.Manager.WaitForCertificateAsync(new CancellationTokenSource(Timeout).Token);
        await SpinUntilAsync(() => clock.ActiveTimers > 0);

        // Two properties together, because either alone is satisfied by the broken version: an
        // oversized delay throws before a timer is ever created, so its absence from DueTimes proves
        // nothing on its own, and what is left behind is only the retry interval.
        TimeSpan limit = TimeSpan.FromMilliseconds(4294967294);
        Assert.That(clock.DueTimes, Has.All.LessThanOrEqualTo(limit),
            "a wait was set beyond what a timer accepts");
        Assert.That(clock.DueTimes, Has.Some.GreaterThan(TimeSpan.FromDays(1)),
            "the loop is retrying rather than waiting out the renewal");

        // Past the first interval, still well short of the 60-day deadline.
        clock.Advance(TimeSpan.FromDays(25));
        await Task.Delay(300);
        Assert.That(harness.Acme.Attempts, Is.Zero, "an interval boundary was mistaken for the deadline");

        clock.Advance(TimeSpan.FromDays(40));
        await harness.Acme.Attempted.Task.WaitAsync(Timeout);
        Assert.That(harness.Acme.Attempts, Is.EqualTo(1));
    }

    private static async Task SpinUntilAsync(Func<bool> condition)
    {
        for (int attempt = 0; attempt < 200 && !condition(); attempt++)
        {
            await Task.Delay(25);
        }
    }


    /// <summary>Stopping during one of those intervals ends the loop rather than hanging it.</summary>
    [Test]
    public async Task StoppingDuringTheRenewalWaitEndsTheLoop()
    {
        ManualTimeProvider clock = new();
        await using Harness harness = new(gate: null, clock, retryDelay: TimeSpan.FromMilliseconds(20));
        Identity identity = TestPeers.Identity(18);

        using X509Certificate2 stored = Harness.SelfSigned(clock.GetUtcNow().AddDays(90));
        harness.Save(identity, stored);

        harness.Manager.Configure(identity, [Announced]);
        await harness.Manager.StartAsync(CancellationToken.None);
        await harness.Manager.WaitForCertificateAsync(new CancellationTokenSource(Timeout).Token);

        await harness.Manager.StopAsync(CancellationToken.None).WaitAsync(Timeout);
        Assert.That(harness.Acme.Attempts, Is.Zero);
    }

    private sealed class WaitingGate(Multiaddress endpoint, bool acceptOnCancellation = false) : IAutoTlsReachabilityGate
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<Multiaddress>? Addresses { get; private set; }

        public async ValueTask<bool> IsReachableAsync(IReadOnlyList<Multiaddress> announcedAddresses, CancellationToken ct)
        {
            Addresses = announcedAddresses;
            if (!announcedAddresses.Contains(endpoint)) return true;
            Started.TrySetResult();
            try
            {
                await Task.Delay(System.Threading.Timeout.Infinite, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Cancelled.TrySetResult();
                if (!acceptOnCancellation) throw;
            }
            return true;
        }
    }

    private sealed class GateStub(bool reachable) : IAutoTlsReachabilityGate
    {
        public TaskCompletionSource Consulted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<Multiaddress>? Addresses { get; private set; }

        public ValueTask<bool> IsReachableAsync(IReadOnlyList<Multiaddress> announcedAddresses, CancellationToken ct)
        {
            Addresses = announcedAddresses;
            Consulted.TrySetResult();
            return ValueTask.FromResult(reachable);
        }
    }

    private sealed class AcmeStub(
        IOptions<AutoTlsOptions> options, FileCertificateStore store, P2pForgeClient forge,
        TimeProvider clock, TimeSpan lifetime)
        : AcmeFlow(options, store, forge)
    {
        private int _attempts;

        public int Attempts => Volatile.Read(ref _attempts);
        public TaskCompletionSource Attempted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<Multiaddress>? Addresses { get; private set; }

        public override Task<X509Certificate2> IssueAsync(
            Identity identity, IReadOnlyList<Multiaddress> announcedAddresses, CancellationToken ct)
        {
            Interlocked.Increment(ref _attempts);
            Addresses = announcedAddresses;
            Attempted.TrySetResult();
            return Task.FromResult(SelfSigned());
        }

        private X509Certificate2 SelfSigned() => Harness.SelfSigned(clock.GetUtcNow() + lifetime);
    }

    /// <summary>A manager over a throwaway store directory, so no run reads another's certificate.</summary>
    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _storePath;
        private readonly FileCertificateStore _store;

        public Harness(
            IAutoTlsReachabilityGate? gate,
            TimeProvider? clock = null,
            TimeSpan? retryDelay = null,
            TimeSpan? issuedLifetime = null)
        {
            Clock = clock ?? TimeProvider.System;
            _storePath = Path.Combine(Path.GetTempPath(), "autotls-tests", Guid.NewGuid().ToString("N"));
            IOptions<AutoTlsOptions> options = Options.Create(new AutoTlsOptions
            {
                CertificateStorePath = _storePath,
                RetryDelay = retryDelay ?? TimeSpan.FromMilliseconds(20),
            });

            _store = new FileCertificateStore(options);
            Acme = new AcmeStub(options, _store, new P2pForgeClient(new HttpClient(), options),
                Clock, issuedLifetime ?? TimeSpan.FromDays(90));
            Manager = new AutoTlsCertificateManager(options, _store, Acme, gate, timeProvider: clock);
        }

        public TimeProvider Clock { get; }

        public AcmeStub Acme { get; }
        public AutoTlsCertificateManager Manager { get; }

        public void Save(Identity identity, X509Certificate2 certificate) =>
            _store.Save(PeerIdEncoding.ToBase36CidString(identity.PeerId), certificate);

        public static X509Certificate2 SelfSigned(DateTimeOffset notAfter)
        {
            using ECDsa key = ECDsa.Create();
            CertificateRequest request = new("CN=*.test.libp2p.direct", key, HashAlgorithmName.SHA256);
            return request.CreateSelfSigned(notAfter.AddDays(-90), notAfter);
        }

        public async ValueTask DisposeAsync()
        {
            await Manager.StopAsync(CancellationToken.None);
            Manager.Dispose();
            try { Directory.Delete(_storePath, recursive: true); } catch (DirectoryNotFoundException) { }
        }
    }
}
