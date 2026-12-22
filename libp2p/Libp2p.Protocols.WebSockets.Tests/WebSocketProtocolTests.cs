// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Multiformats.Address;
using Multiformats.Address.Protocols;
using Nethermind.Libp2p;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols;
using Nethermind.Libp2p.Protocols.AutoTls;
using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Libp2p.Protocols.WebSockets.Tests;

public class WebSocketProtocolTests
{
    [Test]
    public void IsAddressMatchOnlyMatchesWebSocketAddresses()
    {
        Multiaddress tcp = Multiaddress.Decode("/ip4/127.0.0.1/tcp/4001");
        Multiaddress ws = Multiaddress.Decode("/ip4/127.0.0.1/tcp/4001/ws");
        Multiaddress wss = Multiaddress.Decode("/dns/example.com/tcp/443/wss");

        Assert.That(WebSocketProtocol.IsAddressMatch(ws), Is.True);
        Assert.That(WebSocketProtocol.IsAddressMatch(wss), Is.True);
        Assert.That(WebSocketProtocol.IsAddressMatch(tcp), Is.False);

        Assert.That(IpTcpProtocol.IsAddressMatch(tcp), Is.True);
        Assert.That(IpTcpProtocol.IsAddressMatch(ws), Is.False);
        Assert.That(IpTcpProtocol.IsAddressMatch(wss), Is.False);
    }

    [Test]
    public async Task PeersExchangeDataOverWebSocketTransport()
    {
        await using ServiceProvider services = new ServiceCollection()
            .AddLibp2p<WebSocketBuilder>(builder => builder.AddProtocol<IncrementNumberProtocol>())
            .BuildServiceProvider();

        IPeerFactory peerFactory = services.GetRequiredService<IPeerFactory>();
        await using ILocalPeer listener = peerFactory.Create();
        await using ILocalPeer dialer = peerFactory.Create();

        await listener.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0/ws")]);
        Assert.That(listener.ListenAddresses.Single().Get<TCP>().ToString(), Is.Not.EqualTo("0"));

        ISession session = await dialer.DialAsync(listener.ListenAddresses.ToArray());
        int response = await session.DialAsync<IncrementNumberProtocol, int, int>(41);

        Assert.That(response, Is.EqualTo(42));
    }

    /// <summary>
    /// Startup waits five seconds for a listener and cancels it on timeout, while an AutoTLS
    /// issuance takes an ACME round trip and a DNS propagation delay. So the bind has to complete
    /// startup on its own -- and without publishing an address, because a secure listener holding no
    /// certificate refuses every handshake and Identify would advertise it to peers regardless.
    /// </summary>
    [Test]
    public async Task ASecureListenerWithNoCertificateBindsWithoutPublishing()
    {
        NeverIssuingProvider provider = new();
        await using ServiceProvider services = new ServiceCollection()
            .AddSingleton<ITlsCertificateProvider>(provider)
            .AddLibp2p<WebSocketBuilder>()
            .BuildServiceProvider();

        IPeerFactory peerFactory = services.GetRequiredService<IPeerFactory>();
        await using ILocalPeer listener = peerFactory.Create();

        // Returns on the bind, not on the certificate: the old order timed out here at five seconds
        // and cancelled the listener.
        await listener.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0/wss")])
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.That(listener.ListenAddresses, Is.Empty,
            "an endpoint that cannot complete a handshake was advertised");
        await WaitUntil(() => provider.WaitCount > 0);
        Assert.That(provider.WaitCount, Is.EqualTo(1), "the listener is not waiting for a certificate");
    }

    /// <summary>
    /// With a certificate in hand the listener serves from the moment it binds, so it publishes
    /// straight away rather than making peers wait for something already true.
    /// </summary>
    [Test]
    public async Task ASecureListenerWithACertificatePublishesOnBinding()
    {
        await using ServiceProvider services = new ServiceCollection()
            .AddSingleton<ITlsCertificateProvider, ImmediateProvider>()
            .AddLibp2p<WebSocketBuilder>()
            .BuildServiceProvider();

        IPeerFactory peerFactory = services.GetRequiredService<IPeerFactory>();
        await using ILocalPeer listener = peerFactory.Create();

        await listener.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0/wss")])
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.That(listener.ListenAddresses, Has.Count.EqualTo(1));
        Multiaddress published = listener.ListenAddresses.Single();
        Assert.That(published.Has<WebSocketSecure>(), Is.True);
        Assert.That(published.Get<TCP>().ToString(), Is.Not.EqualTo("0"));
    }

    /// <summary>
    /// The whole secure path: a node bound privately but reachable on a public mapping announces the
    /// forge name of the mapping, external port included, once its certificate exists. Announcing
    /// the bound address would point peers at something unreachable, and the private literal is not
    /// a name the forge serves at all.
    /// </summary>
    [Test]
    public async Task AMappedSecureListenerIsAnnouncedUnderTheForgeNameOfItsPublicEndpoint()
    {
        Multiaddress served = Multiaddress.Decode("/ip4/1.1.1.1/tcp/443/wss");
        await using ServiceProvider services = new ServiceCollection()
            .AddSingleton<ITlsCertificateProvider, ImmediateProvider>()
            .Configure<AutoTlsOptions>(options =>
                options.AnnouncedAddresses = [served, Multiaddress.Decode("/ip4/1.1.1.1/tcp/4001")])
            .AddLibp2p<WebSocketBuilder>()
            .BuildServiceProvider();

        IPeerFactory peerFactory = services.GetRequiredService<IPeerFactory>();
        await using ILocalPeer listener = peerFactory.Create();

        await listener.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0/wss")])
            .WaitAsync(TimeSpan.FromSeconds(30));

        // Carrying the local peer id, as every listen address does: LocalPeer.PrepareAddresses adds
        // it to the bound address, and an address published without it cannot be dialled.
        string expected =
            $"/dns4/1-1-1-1.{AutoTlsDomain.GetPeerDomain(listener.Identity.PeerId)}/tcp/443/wss"
            + $"/p2p/{listener.Identity.PeerId}";

        // The revision replaces the bound address rather than joining it.
        await WaitUntil(() => listener.ListenAddresses.Any(a => a.ToString() == expected));
        Assert.That(listener.ListenAddresses.Select(a => a.ToString()), Is.EqualTo(new[] { expected }));

        Multiaddress published = listener.ListenAddresses.Single();
        Assert.That(published.GetPeerId(), Is.EqualTo(listener.Identity.PeerId), "the destination identity was lost");

        // The configured list belongs to the caller's options and must come back untouched.
        Assert.That(served.ToString(), Is.EqualTo("/ip4/1.1.1.1/tcp/443/wss"));

        // Usable through the ordinary peer API: a dialer must get as far as trying the endpoint,
        // not refuse the address outright for want of a peer id.
        await using ServiceProvider dialerServices = new ServiceCollection()
            .AddSingleton(new PeerResourceLimits(connectionTimeout: TimeSpan.FromSeconds(1)))
            .AddLibp2p<WebSocketBuilder>()
            .BuildServiceProvider();
        await using ILocalPeer dialer = dialerServices.GetRequiredService<IPeerFactory>().Create();

        Exception? refusal = Assert.CatchAsync(async () => await dialer.DialAsync(published));
        Assert.That(refusal!.Message, Does.Not.Contain("missing a peer id"));
    }

    [Test]
    public async Task ProbeSetFollowsSiblingListenersAfterBinding()
    {
        ImmediateProvider provider = new();
        await using ServiceProvider services = new ServiceCollection()
            .AddSingleton<ITlsCertificateProvider>(provider)
            .Configure<AutoTlsOptions>(options => options.AnnouncedAddresses = ["/ip4/1.1.1.1/tcp/443/wss"])
            .AddLibp2p<WebSocketBuilder>()
            .BuildServiceProvider();
        await using ILocalPeer listener = services.GetRequiredService<IPeerFactory>().Create();
        Multiaddress tcp = "/ip4/1.1.1.1/tcp/4001";
        Multiaddress quic = "/ip4/1.1.1.1/udp/4001/quic-v1";
        listener.ListenAddresses.Add(tcp);
        await listener.StartListenAsync(["/ip4/127.0.0.1/tcp/0/wss"]);
        await WaitUntil(() => listener.ListenAddressesSnapshot.Any(a => a.Has<DNS4>()));
        Assert.That(provider.Probes, Is.EqualTo(new[] { tcp }));

        listener.ListenAddresses.Add(quic);
        await WaitUntil(() => provider.Probes?.Count == 2);
        Assert.That(provider.Probes, Is.EqualTo(new[] { tcp, quic }));
        listener.ListenAddresses.Remove(tcp);
        await WaitUntil(() => provider.Probes?.Count == 1);
        Assert.That(provider.Probes, Is.EqualTo(new[] { quic }));
    }

    [Test]
    public async Task AForgeWildcardCertificateAuthenticatesThePublishedWebSocketHost()
    {
        Identity identity = new();
        using X509Certificate2 issued = ImmediateProvider.SelfSignedFor($"*.{AutoTlsDomain.GetPeerDomain(identity.PeerId)}");
        // Schannel needs a named key. The default PKCS#12 import deletes it on disposal.
        using X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12(issued.Export(X509ContentType.Pkcs12), null);
        await using ServiceProvider services = new ServiceCollection()
            .AddSingleton<ITlsCertificateProvider>(new ImmediateProvider(certificate))
            .Configure<AutoTlsOptions>(options => options.AnnouncedAddresses =
                [Multiaddress.Decode("/ip4/1.1.1.1/tcp/443/wss"), Multiaddress.Decode("/ip4/1.1.1.1/tcp/4001")])
            .AddLibp2p<WebSocketBuilder>()
            .BuildServiceProvider();
        await using ILocalPeer listener = services.GetRequiredService<IPeerFactory>().Create(identity);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        Multiaddress bound = Multiaddress.Decode("/ip4/127.0.0.1/tcp/0/wss");
        await listener.StartListenAsync([bound], deadline.Token);
        await WaitUntil(() => listener.ListenAddressesSnapshot.Any(a => a.Has<DNS4>()));
        Uri published = WebSocketProtocol.ToUri(listener.ListenAddressesSnapshot.Single());

        // Route only the TCP socket to Kestrel's ephemeral port. TLS still uses the published name.
        SslPolicyErrors? validation = null;
        using HttpMessageInvoker transport = new(new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = async (_, token) =>
            {
                Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(WebSocketProtocol.ToListenEndpoint(bound), token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
            SslOptions =
            {
                CertificateChainPolicy = new()
                {
                    TrustMode = X509ChainTrustMode.CustomRootTrust,
                    CustomTrustStore = { certificate },
                    RevocationMode = X509RevocationMode.NoCheck,
                },
                RemoteCertificateValidationCallback = (_, presented, _, errors) =>
                {
                    validation = errors;
                    return errors == SslPolicyErrors.None && certificate.Equals(presented);
                },
            },
        });

        using ClientWebSocket client = new();
        await client.ConnectAsync(published, transport, deadline.Token);
        Assert.That(client.State, Is.EqualTo(WebSocketState.Open));
        Assert.That(validation, Is.EqualTo(SslPolicyErrors.None));

        using ClientWebSocket wrongHost = new();
        Uri other = new UriBuilder(published) { Host = "wrong.invalid" }.Uri;
        Assert.ThrowsAsync<WebSocketException>(() => wrongHost.ConnectAsync(other, transport, deadline.Token));
        Assert.That(validation, Is.EqualTo(SslPolicyErrors.RemoteCertificateNameMismatch));
    }

    /// <summary>
    /// The broker dials the probe addresses before it publishes the challenge, so a secure WebSocket
    /// endpoint cannot be among them however it was supplied -- including straight from
    /// AnnouncedAddresses, which for a mapped node is exactly where it comes from.
    /// </summary>
    [Test]
    public async Task AConfiguredSecureEndpointIsNotOfferedAsItsOwnProbe()
    {
        Multiaddress served = Multiaddress.Decode("/ip4/1.1.1.1/tcp/443/wss");
        Multiaddress reachable = Multiaddress.Decode("/ip4/1.1.1.1/tcp/4001");
        ImmediateProvider provider = new();

        await using ServiceProvider services = new ServiceCollection()
            .AddSingleton<ITlsCertificateProvider>(provider)
            .Configure<AutoTlsOptions>(options => options.AnnouncedAddresses = [served, reachable])
            .AddLibp2p<WebSocketBuilder>()
            .BuildServiceProvider();

        IPeerFactory peerFactory = services.GetRequiredService<IPeerFactory>();
        await using ILocalPeer listener = peerFactory.Create();
        await listener.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0/wss")])
            .WaitAsync(TimeSpan.FromSeconds(30));

        await WaitUntil(() => provider.ConfigureCount >= 2, attempts: 300);
        Assert.That(provider.ProbePeer, Is.SameAs(listener));
        Assert.That(provider.Probes!.Select(a => a.ToString()), Is.EqualTo(new[] { reachable.ToString() }),
            "the endpoint being certified was offered as its own probe");
    }

    /// <summary>
    /// A mapped node that configures only its secure endpoint has named nothing the broker can
    /// dial, so no certificate is requested rather than one requested and refused.
    /// </summary>
    [Test]
    public async Task NothingTheBrokerCanDialOffersNoProbe()
    {
        ImmediateProvider provider = new();
        await using ServiceProvider services = new ServiceCollection()
            .AddSingleton<ITlsCertificateProvider>(provider)
            .Configure<AutoTlsOptions>(options =>
                options.AnnouncedAddresses = [Multiaddress.Decode("/ip4/1.1.1.1/tcp/443/wss")])
            .AddLibp2p<WebSocketBuilder>()
            .BuildServiceProvider();

        IPeerFactory peerFactory = services.GetRequiredService<IPeerFactory>();
        await using ILocalPeer listener = peerFactory.Create();
        await listener.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0/wss")])
            .WaitAsync(TimeSpan.FromSeconds(30));

        // The identity call precedes the initial probe snapshot.
        await WaitUntil(() => provider.ConfigureCount >= 2, attempts: 300);

        Assert.That(provider.ConfigureCount, Is.GreaterThanOrEqualTo(2), "probe selection never reported");
        Assert.That(provider.Probes, Is.Empty,
            "the endpoint being certified was offered to the broker as its own probe");

        // The identity still arrives, so a certificate already held can be served; with no probe
        // there is simply nothing to issue against. AutoTls covers that the manager does not ask:
        // see NoAddressAndNoCacheAsksForNothing and ACachedCertificateIsServedWithNoAddressToProbe.
        Assert.That(provider.ConfiguredIdentity, Is.EqualTo(listener.Identity));
    }

    private static async Task WaitUntil(Func<bool> condition, int attempts = 100)
    {
        for (int attempt = 0; attempt < attempts && !condition(); attempt++)
        {
            await Task.Delay(100);
        }
    }

    /// <summary>A provider that already holds a certificate, as a node with a cached one would.</summary>
    private sealed class ImmediateProvider(X509Certificate2? certificate = null) : ITlsCertificateProvider
    {
        public X509Certificate2 Current { get; } = certificate ?? SelfSignedFor();
        X509Certificate2? ITlsCertificateProvider.Current => Current;
        public event Action<X509Certificate2>? CertificateChanged;

        private int _configured;

        /// <summary>What the broker was asked to dial, or null if it was never asked.</summary>
        public IReadOnlyList<Multiaddress>? Probes { get; private set; }
        public ILocalPeer? ProbePeer { get; private set; }
        public Identity? ConfiguredIdentity { get; private set; }

        /// <summary>
        /// How many times the listener has reported. One is the identity it names the store with,
        /// before it looks for anything; two means probe selection has finished and reported its
        /// result, empty or not. Waiting on the count is what makes the end of selection observable
        /// -- a test watching <see cref="Probes"/> for non-null sees the first call and nothing more.
        /// </summary>
        public int ConfigureCount => Volatile.Read(ref _configured);

        public Task<X509Certificate2> WaitForCertificateAsync(CancellationToken ct)
        {
            CertificateChanged?.Invoke(Current);
            return Task.FromResult(Current);
        }

        public IDisposable? RegisterListener(ILocalPeer peer, IReadOnlyList<Multiaddress> announcedAddresses)
        {
            if (announcedAddresses.Count != 0) ProbePeer = peer;
            Configure(peer.Identity, announcedAddresses);
            return null;
        }

        public void Configure(Identity identity, IReadOnlyList<Multiaddress> announcedAddresses)
        {
            ConfiguredIdentity = identity;
            Probes = announcedAddresses;
            Interlocked.Increment(ref _configured);
        }

        internal static X509Certificate2 SelfSignedFor(string dnsName = "*.libp2p.direct")
        {
            using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            CertificateRequest request = new("CN=*.libp2p.direct", key, HashAlgorithmName.SHA256);
            SubjectAlternativeNameBuilder names = new();
            names.AddDnsName(dnsName);
            request.CertificateExtensions.Add(names.Build());
            return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(90));
        }
    }

    /// <summary>
    /// An endpoint the forge cannot name -- a hostname the operator configured, or loopback -- still
    /// needs its provider initialized, because the identity is what lets the provider find a
    /// certificate it already holds. Skipping that leaves the listener waiting for a certificate that
    /// cannot arrive, and since it publishes nothing until one does, it never advertises at all.
    /// </summary>
    [Test]
    public async Task AnEndpointTheForgeCannotNameStillInitializesItsProvider()
    {
        Multiaddress configured = Multiaddress.Decode("/dns4/example.com/tcp/443/wss");
        CacheOnConfigureProvider provider = new();

        await using ServiceProvider services = new ServiceCollection()
            .AddSingleton<ITlsCertificateProvider>(provider)
            .Configure<AutoTlsOptions>(options => options.AnnouncedAddresses = [configured])
            .AddLibp2p<WebSocketBuilder>()
            .BuildServiceProvider();

        IPeerFactory peerFactory = services.GetRequiredService<IPeerFactory>();
        await using ILocalPeer listener = peerFactory.Create();
        await listener.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0/wss")])
            .WaitAsync(TimeSpan.FromSeconds(30));

        await WaitUntil(() => listener.ListenAddresses.Count > 0);

        Assert.That(provider.ConfiguredIdentity, Is.Not.Null, "the provider was never given the identity");
        Assert.That(listener.ListenAddresses.Select(a => a.ToString()),
            Is.EqualTo(new[] { $"{configured}/p2p/{listener.Identity.PeerId}" }),
            "nothing was advertised for the endpoint");
    }

    /// <summary>
    /// A public endpoint with only WSS announced has nothing the broker can dial. The identity
    /// alone lets a provider serve an existing certificate while it waits for another listener.
    /// </summary>
    [Test]
    public async Task ACachedCertificateIsNotHeldBehindProbeDiscovery()
    {
        CacheOnConfigureProvider provider = new();
        await using ServiceProvider services = new ServiceCollection()
            .AddSingleton<ITlsCertificateProvider>(provider)
            .Configure<AutoTlsOptions>(options =>
                options.AnnouncedAddresses = [Multiaddress.Decode("/ip4/1.1.1.1/tcp/443/wss")])
            .AddLibp2p<WebSocketBuilder>()
            .BuildServiceProvider();

        IPeerFactory peerFactory = services.GetRequiredService<IPeerFactory>();
        await using ILocalPeer listener = peerFactory.Create();

        Stopwatch published = Stopwatch.StartNew();
        await listener.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0/wss")])
            .WaitAsync(TimeSpan.FromSeconds(30));
        await WaitUntil(() => listener.ListenAddresses.Count > 0, attempts: 200);
        published.Stop();

        Assert.That(listener.ListenAddresses, Is.Not.Empty, "nothing was ever published");

        Assert.That(published.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)),
            "the cached certificate was held behind probe discovery");

        // The first thing the provider was told was its identity, with no probe attached.
        Assert.That(provider.FirstProbes, Is.Empty);
    }

    /// <summary>A provider that finds its certificate only once it knows which peer it is for.</summary>
    private sealed class CacheOnConfigureProvider : ITlsCertificateProvider
    {
        private readonly TaskCompletionSource<X509Certificate2> _found =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private X509Certificate2? _current;

        public Identity? ConfiguredIdentity { get; private set; }
        public IReadOnlyList<Multiaddress>? Probes { get; private set; }
        /// <summary>The probes attached to the first Configure call, to show ordering.</summary>
        public IReadOnlyList<Multiaddress>? FirstProbes { get; private set; }
        public X509Certificate2? Current => _current;
        public event Action<X509Certificate2>? CertificateChanged;

        public Task<X509Certificate2> WaitForCertificateAsync(CancellationToken ct) => _found.Task.WaitAsync(ct);

        public void Configure(Identity identity, IReadOnlyList<Multiaddress> announcedAddresses)
        {
            ConfiguredIdentity = identity;
            FirstProbes ??= announcedAddresses;
            Probes = announcedAddresses;
            // What the real manager does once it can name its store: publish what it already had.
            _current = ImmediateProvider.SelfSignedFor();
            _found.TrySetResult(_current);
            CertificateChanged?.Invoke(_current);
        }
    }

    /// <summary>A certificate that never arrives, as an unreachable node's would not.</summary>
    private sealed class NeverIssuingProvider : ITlsCertificateProvider
    {
        private int _waits;

        public int WaitCount => Volatile.Read(ref _waits);
        public X509Certificate2? Current => null;
        public event Action<X509Certificate2>? CertificateChanged;

        public Task<X509Certificate2> WaitForCertificateAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _waits);
            CertificateChanged?.Invoke(null!);
            return new TaskCompletionSource<X509Certificate2>().Task.WaitAsync(ct);
        }

        public void Configure(Identity identity, IReadOnlyList<Multiaddress> announcedAddresses) { }
    }

    private sealed class IncrementNumberProtocol : ISessionProtocol<int, int>
    {
        public string Id => "/test/increment/1.0.0";

        public async Task<int> DialAsync(IChannel downChannel, ISessionContext context, int request)
        {
            await downChannel.WriteVarintAsync(request);
            return await downChannel.ReadVarintAsync();
        }

        public async Task ListenAsync(IChannel downChannel, ISessionContext context)
        {
            int request = await downChannel.ReadVarintAsync();
            await downChannel.WriteVarintAsync(request + 1);
        }
    }

    private sealed class WebSocketBuilder(IServiceProvider provider) : Libp2pPeerFactoryBuilder(provider)
    {
        protected override ProtocolRef[] StreamTransports() => [.. base.StreamTransports(), Get<WebSocketProtocol>()];
    }
}
