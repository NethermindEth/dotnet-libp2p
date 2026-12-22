# Working with sessions

A session represents a connection to a remote peer after transport negotiation. You can establish one by dialing a peer address, a set of addresses, or a peer ID known to the `IPeerStore`.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Multiformats.Address;
using Nethermind.Libp2p;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols;

ServiceProvider provider = new ServiceCollection()
    .AddLibp2p(builder => builder.AddAppLayerProtocol<ChatProtocol>())
    .BuildServiceProvider();

IPeerFactory peerFactory = provider.GetRequiredService<IPeerFactory>();
await using ILocalPeer peer = peerFactory.Create();

await peer.StartListenAsync();

Multiaddress remoteAddress = Multiaddress.Decode("/ip4/127.0.0.1/tcp/4001/p2p/12D3KooW...");
ISession session = await peer.DialAsync(remoteAddress);
```

`ILocalPeer.DialAsync` establishes the lower stack first: transport connection, protocol negotiation, encryption or authentication, and stream multiplexing. Once the session exists, application protocols can be opened over it.

## Dialing application protocols

Use `DialAsync<TProtocol>()` for protocols that do not need a request object:

```csharp
await session.DialAsync<PingProtocol>();
```

Use the typed overload when the protocol accepts a request and returns a response:

```csharp
int answer = await session.DialAsync<DeepThoughtProtocol, string, int>(
    "what is answer to the Ultimate Question?");
```

The remote side must expose a protocol with the same `ISessionProtocol.Id`. It does not have to use the same helper class locally; for example, one side can use a protocol implemented with `SymmetricProtocol` while the other uses a direct `ISessionProtocol` implementation, as long as the negotiated protocol id and wire format match.

## Cancellation

Every `ISession.DialAsync` overload accepts a cancellation token. A request canceled
while queued is skipped before the multiplexer opens a stream. If cancellation races
with stream creation, the upgrade checks again before invoking the protocol. Once
the protocol is running, cancellation completes the caller's task and aborts that
stream. Other streams and the session remain usable.

Protocol instances can serve multiple streams concurrently. In `DialAsync`,
`ListenAsync`, and `SymmetricSessionProtocol.ConnectAsync`, observe
`context.UpgradeOptions.CancellationToken` for the current invocation. For outbound
calls this token links caller cancellation and session closure; for inbound calls
it signals session closure. Pass it to asynchronous work so the protocol can release
its resources promptly. A remote stream reset also ends channel I/O, but does not
cancel the inbound invocation's token independently of the session.

Nested `ISessionContext.DialAsync` calls accept tokens for both typed and untyped
protocols. Cancellation is explicit: calls without a token do not inherit the
parent invocation's cancellation. For example, a protocol can forward it with:

```csharp
CancellationToken token = context.UpgradeOptions?.CancellationToken ?? context.Token;
await context.DialAsync<PingProtocol>(token);
```

Older custom `ISessionContext` implementations inherit defaults for the new untyped
overloads: a pre-canceled token prevents dialing, and later cancellation stops the
wait. Override these overloads to forward cancellation into the underlying dial.

Disconnect cancels and drains queued requests and signals running invocations in
both directions. Per-request cancellation registrations are released when the dial
completes. Invocation tokens are valid until the protocol method returns; use
`context.Token` or `session.Closed` for work owned by the session instead.

## Dialing known peers

If discovery has populated the peer store, you can dial by peer id instead of carrying addresses through your code:

```csharp
using Nethermind.Libp2p.Core.Discovery;

IPeerStore peerStore = provider.GetRequiredService<IPeerStore>();
peerStore.Discover([remoteAddress]);

PeerId remotePeerId = remoteAddress.GetPeerId()!;
ISession knownPeerSession = await peer.DialAsync(remotePeerId);
```

The address must include a `/p2p/<peer-id>` component so the peer store can associate it with the peer id.

Simultaneous dials reuse a live session for the authenticated peer. When both peers have already registered outbound sessions that are still initializing, a peer-id tie-break prefers the connection dialed by the smaller peer: the larger peer can initialize an inbound replacement for its pending outbound session. The original stays alive until the replacement initializes successfully. Established sessions and existing inbound sessions are retained, including an inbound session whose initialization is still pending. A later outbound attempt reuses that inbound session rather than replacing it. A failed replacement leaves the original available.

## Inspecting sessions

Read `peer.Sessions` to capture a read-only snapshot of registered inbound and outbound sessions. A registered session can still be initializing. Its remote peer ID and address are already available.

```csharp
IReadOnlyList<ISession> sessions = peer.Sessions;
foreach (ISession session in sessions)
{
    if (session.IsInitialized && !session.Closed.IsCancellationRequested)
    {
        Console.WriteLine($"Connected to {session.RemotePeerId} at {session.RemoteAddress}");
    }
}
```

The snapshot keeps its membership while connections change. Read `peer.Sessions` again for updated membership. A closing session can still appear until removal completes. After `DisconnectAsync` completes, fresh snapshots exclude the session.

`OnConnected` signals that a session completed initialization. If a session exposes a cancelable `Closed` token, its cancellation signals that closure has started.

## Maintaining selected application connections

Enable `WithSessionRecovery()` on the peer factory builder. Recovery starts when an application enumerates `WatchAsync` for a remote peer. For example, add the service when configuring the stack.

```csharp
ServiceProvider provider = new ServiceCollection()
    .AddLibp2p(builder => builder.WithSessionRecovery())
    .BuildServiceProvider();
```

After creating the peer and populating the peer store, start a watch. This example opens a new ping stream whenever the watch reports a ready session. `stoppingToken` belongs to the application.

```csharp
ISessionRecovery recovery = peer.GetSessionRecovery();

await foreach (SessionRecoveryUpdate update in recovery.WatchAsync(remotePeerId, stoppingToken))
{
    if (update.Session is { } ready && !ready.Closed.IsCancellationRequested)
    {
        try
        {
            await ready.DialAsync<PingProtocol>(stoppingToken);
        }
        catch (Exception) when (!stoppingToken.IsCancellationRequested)
        {
            // This ping failed. If its session closed too, the watch reports what follows.
        }
    }
    else if (update.IsTerminal)
    {
        Console.WriteLine($"Recovery ended in {update.State} ({update.CloseReason}).");
    }
}
```

Watches on the same local peer share recovery for a given remote peer ID. Ready updates provide an initialized session and may reuse a session established by another caller or by an inbound connection. Updates are snapshots, so a slow observer may miss intermediate states. Canceling the watch or exiting the enumeration releases that observer. The last observer leaving cancels any pending backoff or dial wait. Already established sessions remain available to other callers.

A new watch dials immediately. By default it allows four attempts per outage, reading the current peer store on each dial. Retries double from a one-second delay, capped at sixteen seconds. After connection loss, the first recovery dial also waits for the backoff. A ready session resets the attempt count. Exhaustion ends the watch and reports the last failure.

Pass `SessionRecoveryOptions` to the builder to supply an attempt limit, a retry-delay function, or an address selector. The selector gets the requested peer ID and a cancellation token whenever recovery needs fresh candidates. Return an empty array to try again after backoff. Throwing an exception or returning an address for another peer ends the watch with `Faulted`.

Native sessions publish `CloseReason` before canceling `Closed`. Only `ConnectionLost` triggers recovery. A stream can fail before its session reports closure, so a protocol that gives up on a failed connection closes the session with `DisconnectAsync(SessionCloseReason.ConnectionLost)`. The DHT's liveness probe and pubsub's writer do this. Disconnection through `ISession.DisconnectAsync()`, an exception from an `OnConnected` handler, idle eviction, and local peer shutdown end the watch. An explicit disconnect also ends recovery when the watch has not reported that session yet. The first closure cause stays recorded. Custom sessions must return an initialized session with the requested peer identity and a stable, cancelable `Closed` token. The watch reports `Faulted` if that contract is missing. When providing a close reason, set it before canceling `Closed`. The default `Unknown` reason ends the watch when closure is observed.

Recovery maintains sessions with the lower protocol stack. The application chooses which streams to reopen and which state to restore. A request whose response was lost may already have been processed, so any request retry needs an explicit application policy. Pubsub follows its own connection policy.

## Incoming sessions

Subscribe to `OnConnected` to react when an inbound or outbound session completes initialization.

```csharp
peer.OnConnected += async remoteSession =>
{
    Console.WriteLine($"Connected to {remoteSession.RemoteAddress}");
    await remoteSession.DialAsync<PingProtocol>();
};
```

The handler runs after the lower protocol stack has created the session. Application protocol negotiation still happens when you call `session.DialAsync<...>()`.

Protocol handlers can read `IConnectionContext.Direction` (also on `ISessionContext`) to identify who dialed the underlying transport connection, independently of who opened the current stream; legacy custom contexts default to `ConnectionDirection.Unknown`.

## Shutting down

Await `peer.DisposeAsync()` to stop its listeners and close its registered connections and sessions. Once disposal starts, transport connections finishing their handshake cannot register new sessions. New dial and listen calls fail with `ObjectDisposedException`. Disposal waits for listeners to unbind and removes their advertised addresses. Cancelled TCP handlers can finish draining afterward, so a handler may itself await peer disposal. Their transport and stream allowances remain charged until that work ends. Cancelling the token passed to `StartListenAsync` can also stop those listeners independently.

The guarantee that a handler can await peer disposal applies to TCP. Other transports can wait for their entire listen task; WebSocket shutdown, for example, awaits `app.StopAsync`. Initiate disposal outside those transports' inbound handlers.

Concurrent disposal calls await the same cleanup, including a session already disconnecting. A failing session-close callback is reported after the other sessions have also been closed.

## Resource limits and deadlines

A new outbound dial gets one **15-second** `ConnectionTimeout` after multiaddress
and DNS resolution finish. Callers sharing the same dial share its budget across
parallel and fallback addresses, transport setup, and session initialization,
including automatic Identify in the standard peer. Address resolution runs under its
own deadline. Individual negotiation and initialization deadlines can end an address
attempt sooner. Listener readiness, idle eviction, and keep-alive have separate timing.

If the connection budget expires, `DialAsync` throws `TimeoutException` and cancels
its address attempts. Caller cancellation ends that caller's wait with
`OperationCanceledException`; attempts stop when the last waiter cancels. A successful
dial cancels the remaining attempts and stops the timer. The established session
continues under its own lifetime, and reusing it requires no new connection budget.

The default stack bounds inbound TCP connections to **256 per local peer**, including
connections still shutting down. At most **32** may come from one IPv4 source address or native IPv6 /64 prefix,
across all of that peer's TCP listeners. Source ports do not create new allowances;
IPv4-mapped IPv6 addresses count as IPv4. Excess sockets close immediately before
protocol dispatch or receive-buffer rental. Separate local peers have separate TCP
allowances. Deployments with many peers behind one NAT or IPv6 prefix may need a larger per-source limit.
Native IPv6 addresses in the same /64 share an allowance; scoped link-local addresses
retain their interface scope. Established sessions keep admission until teardown finishes.
When admission is full, a refused accept can disconnect an established session that
has had no application operations for **60 seconds**. Open application streams,
including negotiation and cleanup, and queued outbound calls protect a session from
eviction. Multiplexer maintenance traffic does not restart this idle interval. A source
limit evicts only a session from that source group. The refused socket is closed
immediately; a retry can enter after the evicted connection releases its allowance.
Active sessions and noncooperative custom protocols can still occupy all capacity.

An inbound connection has **15 seconds** from connection-context creation to session
registration, including security negotiation and the wait for the first Yamux stream.
Both inbound and outbound sessions then have **15 seconds** to finish initialization,
including Identify negotiation and its response. Expiry disconnects the session,
cancels I/O, and releases its peer-store retention. Established sessions survive these
deadlines. Each multistream negotiation also has a **15 second** deadline which stops
before the selected protocol runs, so long-lived application streams remain supported.
Negotiation frames are limited to 1,024 payload bytes, including the trailing newline.

Configure immutable limits through DI before resolving the factory:

```csharp
ServiceProvider provider = new ServiceCollection()
    .AddLibp2p()
    .AddSingleton(new PeerResourceLimits(
        maxInboundTcpConnections: 512,
        maxInboundTcpConnectionsPerIp: 64,
        maxConcurrentInitializations: 128,
        inboundUpgradeTimeout: TimeSpan.FromSeconds(20),
        initializationTimeout: TimeSpan.FromSeconds(20),
        negotiationTimeout: TimeSpan.FromSeconds(15),
        inboundTcpIdleTimeout: TimeSpan.FromSeconds(60),
        connectionTimeout: TimeSpan.FromSeconds(25)))
    .BuildServiceProvider();
```

Direct `LocalPeer`, `PeerFactory`, `Libp2pPeer`, and `Libp2pPeerFactory` construction
also accepts `resourceLimits` and `timeProvider`. Positive finite deadlines are
required. Register a `TimeProvider` in DI to control time in tests.

At most **128 inbound session initialization operations** may run per local peer;
excess inbound sessions are refused without queueing. Outbound session initialization
does not consume this allowance, so stalled inbound initialization cannot exhaust it
for locally requested connections. Both directions retain the initialization deadline.
This inbound allowance remains charged until the initializer
returns, even after a timeout. Custom `ConnectedTo` overrides should pass
`session.Closed` into every asynchronous operation. An application operation which
ignores cancellation can keep an inbound initialization allowance, but its expired session
cannot keep a peer-store slot pinned.
Custom protocol upgrades must also observe their connection token. TCP keeps admission
charged and joins protocol completion before returning from listener shutdown. An
upgrade that ignores cancellation can therefore retain a TCP allowance and prevent
the listener from finishing shutdown until that upgrade returns.

Identify, Identify Push, relay, and enabled pubsub protocols each allow **512 inbound
streams total and 64 per remote peer**. Ping allows **512 in total and two per remote
peer**, the number its own specification states. All pubsub versions share one
allowance. Totals span local peers sharing a builder's protocol registrations, and so
does the per-peer count, except where a limit sets `PerLocalPeer` as Ping's does: that
one is counted for each local peer separately. Replace
`Libp2pPeerFactoryBuilder.ProtocolLimits`, or register a `BuiltInProtocolLimits` instance
in DI, to change individual allowances. Setting a family's allowance to `null`
explicitly disables its cap. Application-added protocols remain uncapped unless
`AddProtocol(..., inboundLimit: ...)` supplies an allowance.

The TCP admission limits apply before context creation. Optional transports share
core initialization and negotiation protections after context creation; their native
handshakes and transport-native admission are outside these TCP limits.
