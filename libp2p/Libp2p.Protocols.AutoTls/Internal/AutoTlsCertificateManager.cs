// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Multiformats.Address;
using Nethermind.Libp2p.Core;
using System.Security.Cryptography.X509Certificates;

namespace Nethermind.Libp2p.Protocols.AutoTls.Internal;

/// <summary>
/// Owns the AutoTLS lifecycle: load-or-issue on start, then renew before expiry.
/// Acts as the <see cref="ITlsCertificateProvider"/> consumed by transports that
/// need a browser-trusted certificate (e.g. Secure WebSocket).
/// </summary>
public sealed class AutoTlsCertificateManager : IHostedService, ITlsCertificateProvider, IDisposable
{
    private readonly AutoTlsOptions _options;
    private readonly FileCertificateStore _store;
    private readonly AcmeFlow _acme;
    private readonly IAutoTlsReachabilityGate? _reachability;
    private readonly ILogger<AutoTlsCertificateManager>? _logger;

    private readonly TimeProvider _clock;
    private readonly TaskCompletionSource<X509Certificate2> _firstIssued =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _gate = new(1, 1);

    private readonly Lock _configureLock = new();
    private TaskCompletionSource _configured = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The longest single wait a timer accepts is about 49.7 days; this stays inside it.</summary>
    private static readonly TimeSpan MaxTimerInterval = TimeSpan.FromDays(24);

    private DateTime? _renewAfter;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private Identity? _identity;
    private IReadOnlyList<Multiaddress> _manualAddresses = [];
    private readonly List<Listener> _listeners = [];

    private sealed class Listener(AutoTlsCertificateManager owner, ILocalPeer peer, Multiaddress[] addresses) : IDisposable
    {
        public ILocalPeer Peer { get; } = peer;
        public Multiaddress[] Addresses { get; } = addresses;

        public void Dispose()
        {
            lock (owner._configureLock)
            {
                if (owner._listeners.Remove(this)) owner.SignalChange();
            }
        }
    }

    public AutoTlsCertificateManager(
        IOptions<AutoTlsOptions> options,
        FileCertificateStore store,
        AcmeFlow acme,
        IAutoTlsReachabilityGate? reachability = null,
        ILogger<AutoTlsCertificateManager>? logger = null,
        TimeProvider? timeProvider = null)
    {
        _options = options.Value;
        _store = store;
        _acme = acme;
        _reachability = reachability;
        _logger = logger;
        _clock = timeProvider ?? TimeProvider.System;
    }

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    public X509Certificate2? Current { get; private set; }
    public event Action<X509Certificate2>? CertificateChanged;

    public Task<X509Certificate2> WaitForCertificateAsync(CancellationToken ct)
    {
        if (Current is not null)
        {
            return Task.FromResult(Current);
        }
        return _firstIssued.Task.WaitAsync(ct);
    }

    /// <summary>
    /// Provide the local peer identity and the addresses the broker should probe.
    /// Call once the libp2p host is listening and publicly reachable.
    /// Subsequent calls update the addresses without re-issuing unless renewal is due.
    /// </summary>
    public void Configure(Identity identity, IReadOnlyList<Multiaddress> announcedAddresses)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(announcedAddresses);

        lock (_configureLock)
        {
            if (announcedAddresses.Count == 0 && _identity is not null) return;
            _identity = identity;
            _manualAddresses = announcedAddresses.ToArray();
            SignalChange();
        }
    }

    /// <inheritdoc />
    public IDisposable? RegisterListener(ILocalPeer peer, IReadOnlyList<Multiaddress> announcedAddresses)
    {
        if (announcedAddresses.Count == 0) return null;
        Listener listener = new(this, peer, announcedAddresses.ToArray());
        lock (_configureLock)
        {
            _identity ??= peer.Identity;
            _listeners.Add(listener);
            SignalChange();
        }
        return listener;
    }

    private void SignalChange()
    {
        _configured.TrySetResult();
        _configured = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _loop = Task.Run(() => RunLoopAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _cts?.Cancel();
        if (_loop is not null)
        {
            try { await _loop.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger?.LogDebug(ex, "AutoTLS loop ended with error."); }
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        TimeSpan retry = _options.RetryDelay;
        bool cacheRead = false;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Capture the data and its change notification together. A replacement probe set
                // must wake a pending reachability check even if the old endpoint never connects.
                Identity? identity;
                ILocalPeer? peer;
                IReadOnlyList<Multiaddress> addresses;
                Task changed;
                lock (_configureLock)
                {
                    // The newest active listener takes precedence. Manual probes are the fallback.
                    Listener? listener = _listeners.LastOrDefault();
                    peer = listener?.Peer;
                    identity = peer?.Identity ?? _identity;
                    addresses = listener?.Addresses ?? _manualAddresses;
                    changed = _configured.Task;
                }

                if (identity is null)
                {
                    await changed.WaitAsync(ct);
                    continue;
                }

                string peerId = PeerIdEncoding.ToBase36CidString(identity.PeerId);

                if (!cacheRead)
                {
                    // Read once. After this, a certificate in hand came from issuance, not the disk.
                    cacheRead = true;
                    X509Certificate2? cached = _store.TryLoad(peerId);
                    if (cached is not null && ExpiryOf(cached) > Now)
                    {
                        // Serve it before anything can hold renewal back. A restart inside the
                        // renewal window would otherwise leave every listener without a certificate
                        // while a valid one sat on disk, for as long as the gate stayed shut.
                        PublishCertificate(cached);
                        _logger?.LogInformation(
                            "Loaded cached AutoTLS certificate; renewal due {Due}", _renewAfter);
                    }
                }

                // Nothing is issued while what is published is still short of its renewal window.
                // Checked on every pass rather than trusted to one sleep: a wait that ends early, or
                // throws because the interval was too long for a timer, must not become an order.
                if (_renewAfter is { } due && Now < due)
                {
                    await WaitUntilAsync(due, ct);
                    continue;
                }

                if (addresses.Count == 0)
                {
                    await changed.WaitAsync(ct);
                    continue;
                }

                bool reachable = true;
                if (_reachability is { } gate)
                {
                    // Finish the old probe before starting another on the same custom gate.
                    using CancellationTokenSource check = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    Task<bool> pending = gate.IsReachableAsync(addresses, check.Token).AsTask();
                    if (!pending.IsCompleted && await Task.WhenAny(pending, changed) == changed)
                    {
                        await check.CancelAsync();
                    }

                    try { reachable = await pending; }
                    catch (OperationCanceledException) when (
                        changed.IsCompleted && check.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        continue;
                    }
                }
                else if (peer is not null)
                {
                    _logger?.LogInformation(
                        "Checking for a public inbound session on an AutoTLS probe endpoint. "
                        + "For mapped addresses register an IAutoTlsReachabilityGate.");
                    reachable = await new InboundReachabilityGate(peer, changed, _logger).IsReachableAsync(addresses, ct);
                }
                ct.ThrowIfCancellationRequested();
                if (changed.IsCompleted) continue;
                if (!reachable)
                {
                    // Issuing now would spend a rate-limit allowance on a broker probe that fails.
                    // Anything already published stays published; only the renewal waits.
                    _logger?.LogDebug(
                        "Deferring AutoTLS issuance for {Delay}: the node is not reported publicly reachable",
                        _options.RetryDelay);
                    await Task.Delay(_options.RetryDelay, _clock, ct);
                    continue;
                }

                X509Certificate2 issued = await _acme.IssueAsync(identity, addresses, ct);
                PublishCertificate(issued);
                retry = _options.RetryDelay; // reset backoff on success

                // A certificate that arrives already inside its renewal window would otherwise be
                // reissued at once, so the floor keeps that to once a minute.
                if (_renewAfter is not { } renewAt || renewAt <= Now)
                {
                    _renewAfter = Now + TimeSpan.FromMinutes(1);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "AutoTLS issuance failed; retrying in {Retry}", retry);
                try { await Task.Delay(retry, _clock, ct); }
                catch (OperationCanceledException) { return; }
                retry = TimeSpan.FromTicks(Math.Min(retry.Ticks * 2, _options.MaxRetryDelay.Ticks));
            }
        }
    }

    /// <summary>Waits until <paramref name="deadline"/>, in intervals a timer accepts.</summary>
    /// <remarks>
    /// A timer cannot be set beyond about 49.7 days. A 90-day certificate against the default
    /// 30-day <see cref="AutoTlsOptions.RenewBefore"/> asks for 60, so a single wait of that length
    /// threw, the catch retried after <see cref="AutoTlsOptions.RetryDelay"/>, and the loop spent a
    /// fresh order on every retry. Several bounded waits reach the same instant without that.
    /// </remarks>
    private async Task WaitUntilAsync(DateTime deadline, CancellationToken ct)
    {
        while (true)
        {
            TimeSpan remaining = deadline - Now;
            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            await Task.Delay(remaining > MaxTimerInterval ? MaxTimerInterval : remaining, _clock, ct);
        }
    }

    /// <summary>The certificate's expiry as UTC.</summary>
    /// <remarks>
    /// <see cref="X509Certificate2.NotAfter"/> is local time, so comparing it against
    /// <see cref="DateTime.UtcNow"/> is wrong by this machine's offset: east of UTC a certificate
    /// reads fresher than it is and an expired one looks valid, west of UTC it reads staler and
    /// renewal starts early, spending rate-limit allowance it did not need to.
    /// </remarks>
    internal static DateTime ExpiryOf(X509Certificate2 certificate) => certificate.NotAfter.ToUniversalTime();

    private void PublishCertificate(X509Certificate2 cert)
    {
        _gate.Wait();
        try
        {
            Current = cert;
            _renewAfter = ExpiryOf(cert) - _options.RenewBefore;
            if (!_firstIssued.Task.IsCompleted)
            {
                _firstIssued.TrySetResult(cert);
            }
        }
        finally
        {
            _gate.Release();
        }
        try { CertificateChanged?.Invoke(cert); }
        catch (Exception ex) { _logger?.LogWarning(ex, "CertificateChanged subscriber threw."); }
    }

    public void Dispose()
    {
        _cts?.Dispose();
        _gate.Dispose();
    }
}
