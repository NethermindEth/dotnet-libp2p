// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Multiformats.Address;
using Multiformats.Address.Protocols;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Exceptions;
using Nethermind.Libp2p.Core.Utils;
using Nethermind.Libp2p.Protocols.AutoTls;
using System.Runtime.CompilerServices;
using MultiaddrWebSocket = Multiformats.Address.Protocols.WebSocket;
using SocketWebSocket = System.Net.WebSockets.WebSocket;

[assembly: InternalsVisibleTo("Nethermind.Libp2p.Protocols.WebSockets.Tests")]

namespace Nethermind.Libp2p.Protocols;

public sealed class WebSocketProtocol(
    ILoggerFactory? loggerFactory = null,
    ITlsCertificateProvider? certificateProvider = null,
    IOptions<AutoTlsOptions>? autoTlsOptions = null) : ITransportProtocol
{
    private const int BufferSize = 16 * 1024;
    private readonly ILogger<WebSocketProtocol>? _logger = loggerFactory?.CreateLogger<WebSocketProtocol>();

    public string Id => "websocket";

    public static Multiaddress[] GetDefaultAddresses(PeerId peerId) =>
        [.. IpHelper.GetListenerAddresses().Select(a => ToWebSocketMultiAddress(a, peerId))];

    public static bool IsAddressMatch(Multiaddress addr) =>
        addr.Has<TCP>() && (addr.Has<MultiaddrWebSocket>() || addr.Has<WebSocketSecure>());

    public async Task ListenAsync(ITransportContext context, Multiaddress listenAddr, CancellationToken token)
    {
        bool secure = listenAddr.Has<WebSocketSecure>();
        IPEndPoint endpoint = ToListenEndpoint(listenAddr);

        if (secure && certificateProvider is null)
        {
            throw new Libp2pSetupException("Secure WebSocket listeners require a registered ITlsCertificateProvider.");
        }

        // Held so a handshake still has the last certificate this listener obtained, should a
        // provider report none for a moment while renewing.
        X509Certificate2? issuedCertificate = null;

        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(WebSocketProtocol).Assembly.FullName,
            Args = [],
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(endpoint.Address, endpoint.Port, listen =>
            {
                if (secure)
                {
                    listen.UseHttps(https =>
                    {
                        https.ServerCertificateSelector = (_, _) => certificateProvider?.Current ?? issuedCertificate;
                    });
                }
            });
        });

        await using WebApplication app = builder.Build();
        app.UseWebSockets();
        app.Map("/{**path}", async httpContext =>
        {
            if (!httpContext.WebSockets.IsWebSocketRequest)
            {
                httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            using SocketWebSocket webSocket = await httpContext.WebSockets.AcceptWebSocketAsync();
            _logger?.LogDebug("Accepted WebSocket connection from {RemoteAddress}:{RemotePort}", httpContext.Connection.RemoteIpAddress, httpContext.Connection.RemotePort);
            using INewConnectionContext connection = context.CreateConnection();
            connection.State.RemoteAddress = ToRemoteMultiAddress(httpContext, secure);
            IChannel upChannel = connection.Upgrade();

            try
            {
                await ExchangeAsync(webSocket, upChannel, _logger, connection.Token);
            }
            finally
            {
                await upChannel.CloseAsync();
            }
        });

        await app.StartAsync(token);
        listenAddr = ReplaceEphemeralPort(listenAddr, app);

        // Startup waits only five seconds for a listener and cancels it after that, so the bind is
        // reported now either way. A secure listener with no certificate yet is bound but refuses
        // every handshake, so it reports the bind alone and publishes its address once it can serve;
        // anything else is usable as soon as it is bound.
        if (secure && certificateProvider?.Current is null)
        {
            context.ListenerBound(listenAddr);
        }
        else
        {
            context.ListenerReady(listenAddr);
        }

        _logger?.LogDebug("Ready to handle WebSocket connections at {Address}", listenAddr);

        try
        {
            if (secure)
            {
                await AnnounceSecureAddressAsync(context, listenAddr, cert => issuedCertificate = cert, token);
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
        }
    }

    public async Task DialAsync(ITransportContext context, Multiaddress remoteAddr, CancellationToken token)
    {
        using ClientWebSocket webSocket = new();
        webSocket.Options.Proxy = null;
        Uri uri = ToUri(remoteAddr);

        _logger?.LogDebug("Dialling WebSocket {Uri}", uri);
        await webSocket.ConnectAsync(uri, token);
        _logger?.LogDebug("Connected WebSocket {Uri}", uri);

        using INewConnectionContext connection = context.CreateConnection();
        connection.State.RemoteAddress = remoteAddr;
        IChannel upChannel = connection.Upgrade();

        try
        {
            await ExchangeAsync(webSocket, upChannel, _logger, connection.Token);
        }
        finally
        {
            await upChannel.CloseAsync();
        }
    }

    /// <summary>
    /// Drives the certificate lifecycle from this listener being bound, then publishes the address
    /// it serves once a certificate exists.
    /// </summary>
    /// <remarks>
    /// The provider is configured here rather than by the caller because only the listener knows the
    /// endpoint it ended up on, an ephemeral port included. It cannot be configured any earlier: the
    /// provider waits for an address before it asks for a certificate, so waiting for the
    /// certificate before binding would leave each side waiting for the other.
    /// <para>
    /// This runs after the bound address is announced, because issuance takes an ACME round trip and
    /// a DNS propagation delay -- far longer than the five seconds startup allows a listener before
    /// cancelling it.
    /// </para>
    /// </remarks>
    private async Task AnnounceSecureAddressAsync(
        ITransportContext context,
        Multiaddress listenAddr,
        Action<X509Certificate2> onIssued,
        CancellationToken token)
    {
        Identity identity = context.Peer.Identity;
        AutoTlsOptions options = autoTlsOptions?.Value ?? new AutoTlsOptions();

        // A node behind a port mapping binds privately and serves publicly, so the endpoint worth
        // naming is the configured one, external port included. Nobody can reach the bound address.
        Multiaddress endpoint = AnnouncedWssEndpoint(options.AnnouncedAddresses) is { } configured
            ? WithPeerId(configured, identity.PeerId)
            : listenAddr;

        Multiaddress? named = AutoTlsDomain.TryGetForgeAddress(endpoint, identity.PeerId, options.ForgeDomain);
        if (named is null)
        {
            // Not an address the forge names -- a hostname the operator configured, or loopback -- so
            // there is no issuance to ask for and no probe to find. The endpoint is published as it
            // stands, once a certificate exists, since until then it refuses every dial.
            _logger?.LogDebug(
                "WebSocket endpoint {Endpoint} is not an address the forge names; publishing it as it stands",
                endpoint);
        }

        // Named first, and before anything that waits: the identity is what lets the provider find a
        // certificate it already holds, and that one should be served now rather than after a probe
        // search only issuance and renewal need. An empty list leaves another listener's probes be.
        certificateProvider!.Configure(identity, []);

        // So probe discovery, which polls, runs alongside the wait for a certificate instead of in
        // front of it. A cached certificate is published as soon as it loads; a node with none waits
        // for issuance, which this is what enables.
        Task probing = named is null ? Task.CompletedTask : SupplyProbeAddressesAsync(context, options, identity, endpoint, token);

        try
        {
            onIssued(certificateProvider.Current ?? await certificateProvider.WaitForCertificateAsync(token));

            Multiaddress serves = named ?? endpoint;
            _logger?.LogDebug("Publishing WebSocket listener {Endpoint} as {Announced}", listenAddr, serves);
            context.ListenerReady(serves);
        }
        finally
        {
            await probing;
        }
    }

    /// <summary>Finds what the broker can dial and hands it to the provider, for issuance and renewal.</summary>
    /// <remarks>
    /// Separate from publishing because it polls: sibling listeners bind concurrently, so there is a
    /// wait for one to appear, and a certificate already held must not sit behind it.
    /// </remarks>
    private async Task SupplyProbeAddressesAsync(
        ITransportContext context,
        AutoTlsOptions options,
        Identity identity,
        Multiaddress endpoint,
        CancellationToken token)
    {
        IReadOnlyList<Multiaddress> probeAddresses =
            await WaitForProbeAddressesAsync(context.Peer, options.AnnouncedAddresses, token);

        if (probeAddresses.Count is 0)
        {
            _logger?.LogWarning(
                "Not requesting an AutoTLS certificate for {Endpoint}: the broker dials this peer "
                + "before it issues, and this peer offers no address it could dial that is already "
                + "serving. Listen on a public TCP or QUIC address as well, or name one in "
                + "AutoTlsOptions.AnnouncedAddresses.",
                endpoint);
        }

        // Reported either way, so the end of discovery is a thing the provider sees rather than
        // something a caller has to guess at from a clock. An empty list still leaves another
        // listener's probes in place.
        certificateProvider!.Configure(identity, probeAddresses);
    }

    /// <summary>The address carrying this peer's id, as every bound listen address carries it.</summary>
    /// <remarks>
    /// <see cref="LocalPeer.PrepareAddresses"/> adds the id to each address a peer listens on, so an
    /// address published without one cannot be dialled: it is refused outright for want of a
    /// destination, or filtered out of a list. A configured endpoint has no reason to carry it, so it
    /// is added here -- on a clone, because the configured list belongs to the caller's options and
    /// <c>Add</c> mutates its receiver.
    /// </remarks>
    internal static Multiaddress WithPeerId(Multiaddress address, PeerId peerId) =>
        address.Has<P2P>() ? address : address.Clone().Add<P2P>(peerId.ToString());

    /// <summary>The configured secure WebSocket endpoint this listener serves, if there is one.</summary>
    /// <remarks>
    /// <see cref="AutoTlsOptions.AnnouncedAddresses"/> describes where the node is reachable, which
    /// behind a port mapping is neither the address nor the port it bound to. The first secure
    /// WebSocket entry is taken: the options carry one list for the whole node, so a node running
    /// two secure WebSocket listeners cannot say which belongs to which.
    /// </remarks>
    internal static Multiaddress? AnnouncedWssEndpoint(IReadOnlyList<Multiaddress>? announced) =>
        announced?.FirstOrDefault(address => address.Has<WebSocketSecure>());

    /// <summary>The addresses the broker should dial to verify this peer before it issues.</summary>
    /// <remarks>
    /// Never this listener's own address. On a first issuance it holds no certificate, so a dial to
    /// it cannot finish a handshake and the probe fails on the one address the peer was sure of.
    /// What the broker needs is an endpoint already serving, which means a public TCP or QUIC
    /// listener; a WebSocket address is excluded either because it is the address being certified or
    /// because it is not one the broker is documented to dial.
    /// <para>
    /// Sibling listeners bind concurrently with this one, so a short wait covers this listener
    /// simply getting there first. Startup gives every listener five seconds before cancelling it,
    /// so an address still missing after twice that is not coming. Polled rather than observed: this
    /// runs once per secure listener at startup, and the collection is small.
    /// </para>
    /// </remarks>
    private async Task<Multiaddress[]> WaitForProbeAddressesAsync(
        ILocalPeer peer,
        IReadOnlyList<Multiaddress>? configured,
        CancellationToken token)
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            Multiaddress[] probes = SelectProbes(configured, peer.ListenAddressesSnapshot);
            if (probes.Length > 0)
            {
                return probes;
            }

            _logger?.LogTrace("Waiting for an address the AutoTLS broker can dial");
            await Task.Delay(TimeSpan.FromMilliseconds(500), token);
        }

        return [];
    }

    /// <summary>The addresses to offer the broker, preferring what the node was configured with.</summary>
    /// <remarks>
    /// Configured addresses come first, since the operator knows where the node is reachable, and
    /// only the rule keeping a secure WebSocket out of its own probe is applied to them. A
    /// configuration naming nothing the broker can dial -- a mapped node that lists only its
    /// <c>/wss</c> endpoint, which is the natural thing to write -- falls through to the node's own
    /// listeners rather than giving up, because a live TCP or QUIC listener serves the purpose just
    /// as well.
    /// </remarks>
    internal static Multiaddress[] SelectProbes(
        IReadOnlyList<Multiaddress>? configured,
        IReadOnlyList<Multiaddress> announced)
    {
        Multiaddress[] fromConfigured = configured is { Count: > 0 } ? ProbeCandidates(configured) : [];
        return fromConfigured.Length > 0 ? fromConfigured : ProbeAddresses(announced);
    }

    /// <summary>
    /// The addresses among <paramref name="addresses"/> that the broker could dial at all.
    /// </summary>
    /// <remarks>
    /// A WebSocket address is never one: a secure one is the endpoint being certified and holds no
    /// certificate until this issuance finishes, and a plain one is not a transport the broker is
    /// documented to dial. This is the rule that holds however the address was supplied, including
    /// straight from <see cref="AutoTlsOptions.AnnouncedAddresses"/>, which for a node behind a port
    /// mapping is exactly where its secure endpoint comes from.
    /// </remarks>
    internal static Multiaddress[] ProbeCandidates(IEnumerable<Multiaddress> addresses) =>
        [.. addresses.Where(address => !address.Has<MultiaddrWebSocket>() && !address.Has<WebSocketSecure>())];

    /// <summary>The peer's own addresses that the broker could dial.</summary>
    /// <remarks>
    /// Stricter than <see cref="ProbeCandidates"/>: these were not configured by anyone, so an
    /// address is only offered when its literal is a public candidate. A configured address is taken
    /// on trust instead, since it may be a hostname whose reachability this cannot see.
    /// </remarks>
    internal static Multiaddress[] ProbeAddresses(IEnumerable<Multiaddress> announced) =>
        [.. ProbeCandidates(announced).Where(address => address.IsPublicAddressCandidate())];

    private static async Task ExchangeAsync(SocketWebSocket webSocket, IChannel upChannel, ILogger? logger, CancellationToken token)
    {
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task readTask = ReadFromWebSocketAsync(webSocket, upChannel, logger, cts.Token);
        Task writeTask = WriteToWebSocketAsync(webSocket, upChannel, logger, cts.Token);

        await Task.WhenAny(readTask, writeTask);
        await cts.CancelAsync();

        try
        {
            await Task.WhenAll(readTask, writeTask);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (ChannelAbortedException)
        {
            logger?.LogDebug("WebSocket outgoing channel aborted");
        }
        finally
        {
            await CloseWebSocketAsync(webSocket, CancellationToken.None);
        }
    }

    private static async Task ReadFromWebSocketAsync(SocketWebSocket webSocket, IChannel upChannel, ILogger? logger, CancellationToken token)
    {
        byte[] buffer = new byte[BufferSize];

        while (!token.IsCancellationRequested && webSocket.State is WebSocketState.Open or WebSocketState.CloseSent)
        {
            WebSocketReceiveResult result = await webSocket.ReceiveAsync(buffer, token);
            if (result.MessageType is WebSocketMessageType.Close)
            {
                break;
            }

            if (result.Count is 0)
            {
                continue;
            }

            byte[] payload = buffer.AsSpan(0, result.Count).ToArray();
            logger?.LogTrace("WebSocket received {Length} bytes", payload.Length);
            IOResult writeResult = await upChannel.WriteAsync(payload, token);
            if (writeResult is not IOResult.Ok)
            {
                break;
            }
        }

        await upChannel.WriteEofAsync(token);
    }

    private static async Task WriteToWebSocketAsync(SocketWebSocket webSocket, IChannel upChannel, ILogger? logger, CancellationToken token)
    {
        await foreach (ReadResult read in upChannel.ReadAllAsync(token))
        {
            if (webSocket.State is not WebSocketState.Open)
            {
                break;
            }

            logger?.LogTrace("WebSocket sending {Length} bytes", read.Length);
            await webSocket.SendAsync(read.Data, WebSocketMessageType.Binary,
                endOfMessage: true, cancellationToken: token);
        }
    }

    private static async Task CloseWebSocketAsync(SocketWebSocket webSocket, CancellationToken token)
    {
        if (webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            await webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, string.Empty, token);
        }
    }

    private static Multiaddress ToWebSocketMultiAddress(IPAddress address, PeerId peerId) =>
        Multiaddress.Decode($"/{(address.AddressFamily is AddressFamily.InterNetwork ? "ip4" : "ip6")}/{address}/tcp/0/ws/p2p/{peerId}");

    internal static IPEndPoint ToListenEndpoint(Multiaddress address)
    {
        MultiaddressProtocol hostProtocol = address.Has<IP4>() ? address.Get<IP4>()
            : address.Has<IP6>() ? address.Get<IP6>()
            : throw new Libp2pSetupException("WebSocket listeners require an ip4 or ip6 multiaddress.");

        return new IPEndPoint(IPAddress.Parse(hostProtocol.ToString()), int.Parse(address.Get<TCP>().ToString()));
    }

    private static Multiaddress ToRemoteMultiAddress(HttpContext httpContext, bool secure)
    {
        IPAddress remoteAddress = httpContext.Connection.RemoteIpAddress ?? IPAddress.Loopback;
        int remotePort = httpContext.Connection.RemotePort;
        string ipProtocol = remoteAddress.AddressFamily is AddressFamily.InterNetwork ? "ip4" : "ip6";
        string wsProtocol = secure ? "wss" : "ws";
        return Multiaddress.Decode($"/{ipProtocol}/{remoteAddress}/tcp/{remotePort}/{wsProtocol}");
    }

    private static Multiaddress ReplaceEphemeralPort(Multiaddress listenAddr, WebApplication app)
    {
        if (int.Parse(listenAddr.Get<TCP>().ToString()) is not 0)
        {
            return listenAddr;
        }

        IServer server = app.Services.GetRequiredService<IServer>();
        string? boundAddress = server.Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault();
        if (boundAddress is null)
        {
            throw new Libp2pException("Kestrel did not report the bound WebSocket listener address.");
        }

        return listenAddr.ReplaceOrAdd<TCP>(new Uri(boundAddress).Port);
    }

    internal static Uri ToUri(Multiaddress address)
    {
        string scheme = address.Has<WebSocketSecure>() ? "wss" : "ws";
        string host = GetHost(address);
        int port = int.Parse(address.Get<TCP>().ToString());
        return new UriBuilder(scheme, host, port).Uri;
    }

    private static string GetHost(Multiaddress address)
    {
        if (address.Has<IP4>())
        {
            return address.Get<IP4>().ToString();
        }

        if (address.Has<IP6>())
        {
            return address.Get<IP6>().ToString();
        }

        if (address.Has<DNS>())
        {
            return address.Get<DNS>().ToString();
        }

        if (address.Has<DNS4>())
        {
            return address.Get<DNS4>().ToString();
        }

        if (address.Has<DNS6>())
        {
            return address.Get<DNS6>().ToString();
        }

        throw new Libp2pSetupException("WebSocket dial addresses require ip4, ip6, dns, dns4, or dns6.");
    }
}
