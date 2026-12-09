// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Options;
using Multiformats.Address;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.TestsBase;
using Nethermind.Libp2p.Protocols.AutoTls.Internal;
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

    /// <summary>No gate registered is permissive: a node told nothing about itself still asks.</summary>
    [Test]
    public async Task NoGateIsPermissive()
    {
        await using Harness harness = new(gate: null);

        harness.Manager.Configure(TestPeers.Identity(3), [Announced]);
        await harness.Manager.StartAsync(CancellationToken.None);

        await harness.Manager.WaitForCertificateAsync(new CancellationTokenSource(Timeout).Token);

        Assert.That(harness.Acme.Attempts, Is.EqualTo(1));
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

    private sealed class AcmeStub(IOptions<AutoTlsOptions> options, FileCertificateStore store, P2pForgeClient forge)
        : AcmeFlow(options, store, forge)
    {
        private int _attempts;

        public int Attempts => Volatile.Read(ref _attempts);
        public IReadOnlyList<Multiaddress>? Addresses { get; private set; }

        public override Task<X509Certificate2> IssueAsync(
            Identity identity, IReadOnlyList<Multiaddress> announcedAddresses, CancellationToken ct)
        {
            Interlocked.Increment(ref _attempts);
            Addresses = announcedAddresses;
            return Task.FromResult(SelfSigned());
        }

        private static X509Certificate2 SelfSigned()
        {
            using ECDsa key = ECDsa.Create();
            CertificateRequest request = new("CN=*.test.libp2p.direct", key, HashAlgorithmName.SHA256);
            return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(90));
        }
    }

    /// <summary>A manager over a throwaway store directory, so no run reads another's certificate.</summary>
    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _storePath;

        public Harness(IAutoTlsReachabilityGate? gate)
        {
            _storePath = Path.Combine(Path.GetTempPath(), "autotls-tests", Guid.NewGuid().ToString("N"));
            IOptions<AutoTlsOptions> options = Options.Create(new AutoTlsOptions
            {
                CertificateStorePath = _storePath,
                RetryDelay = TimeSpan.FromMilliseconds(20),
            });

            FileCertificateStore store = new(options);
            Acme = new AcmeStub(options, store, new P2pForgeClient(new HttpClient(), options));
            Manager = new AutoTlsCertificateManager(options, store, Acme, gate);
        }

        public AcmeStub Acme { get; }
        public AutoTlsCertificateManager Manager { get; }

        public async ValueTask DisposeAsync()
        {
            await Manager.StopAsync(CancellationToken.None);
            Manager.Dispose();
            try { Directory.Delete(_storePath, recursive: true); } catch (DirectoryNotFoundException) { }
        }
    }
}
