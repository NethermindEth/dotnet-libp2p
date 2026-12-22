# Pubsub protocol set

This package implements the libp2p pubsub protocol family. It includes floodsub and gossipsub protocol handlers and provides a shared `PubsubRouter` for topic operations.

See the [libp2p pubsub spec](https://github.com/libp2p/specs/tree/master/pubsub) for protocol details.

## Setup

`AddPubsub()` registers a singleton `PubsubRouter` in the application service collection. `WithPubsub()` selects the floodsub and gossipsub handlers on the stack. When using `AddLibp2p()`, call `AddPubsub()` on the same service collection so the application and its handlers share the router. Both steps are opt-in. Applications with their own handlers can register the router separately.

```csharp
using Microsoft.Extensions.DependencyInjection;
using System.Text;
using Nethermind.Libp2p;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.Pubsub;

await using ServiceProvider provider = new ServiceCollection()
    .AddPubsub()
    .AddLibp2p(builder => builder.WithPubsub())
    .BuildServiceProvider();

await using ILocalPeer peer = provider.GetRequiredService<IPeerFactory>().Create();
await peer.StartListenAsync();

PubsubRouter router = provider.GetRequiredService<PubsubRouter>();
await router.StartAsync(peer);
```

Call `StartAsync` once to attach the router to the local peer and start its heartbeat, cache maintenance and any automatic connection loops.

Register a `PubsubSettings` singleton in the same service collection to configure the default router. To supply your own router, register it as a singleton before `AddPubsub()` or use DI's `Replace` to replace the default registration. Repeat calls to `AddPubsub()` reuse the registration.

`AddLibp2p()` provides the peer store required by the router. Supply the peer store yourself when registering a router outside the standard stack. For a standalone builder constructed without a provider, call `builder.Services.AddPubsub()` and `builder.WithPubsub()` before `builder.Build()`, then resolve the router from `builder.ServiceProvider`. The standalone builder disposes the router it creates.

## Subscribing to a topic

`GetTopic` returns an `ITopic` and subscribes by default:

```csharp
ITopic chat = router.GetTopic("chat");

chat.OnMessage += (peerId, bytes) =>
{
    string text = Encoding.UTF8.GetString(bytes);
    Console.WriteLine($"{peerId}: {text}");
};
```

The `peerId` argument is the connected peer that delivered the RPC message to the local router. It is not necessarily the original pubsub message author when messages are forwarded through the mesh. If your application needs author identity, include it in the published payload and validate it at the application layer.

To create a topic handle without subscribing immediately, pass `subscribe: false` and call `Subscribe()` later:

```csharp
ITopic alerts = router.GetTopic("alerts", subscribe: false);
alerts.Subscribe();
```

Only a current local subscription admits received full messages. A remote announcement, score configuration, publishing fanout, or an unsubscribed topic handle does not establish delivery interest. Unwanted payloads are ignored before message-ID calculation, signature or application validation, caches, delivery scoring, events, and forwarding. Subscriptions and control messages in the same RPC still run. Subscribed topics retain their default delivery rewards and invalid-message penalties even without explicit score parameters.

## Publishing

Publish raw bytes or protobuf messages:

```csharp
chat.Publish(Encoding.UTF8.GetBytes("hello from dotnet-libp2p"));

// Any Google.Protobuf.IMessage can also be published.
// chat.Publish(myProtobufMessage);
```

Publishing does not create peers by itself. The router sends messages to connected pubsub peers and uses `PeerStore.OnNewPeer` to dial newly discovered peers that advertise pubsub support.

## Validating received messages

`VerifyMessage` runs after libp2p signature verification and before the message is delivered, forwarded, or placed in the message cache. Its callback takes the **connected peer that sent the RPC** and the message. Applications using the older message-only callback must add the peer argument. Return `Accepted` to deliver and forward, `Rejected` to record an invalid delivery, `Ignored` to suppress without a penalty, or `Throttled` to drop without caching the message ID. A callback that throws is logged as a warning and counts as `Ignored`, so its message ID is cached. Do not mutate the message in the callback.

For asynchronous checks, assign one `OnDeferredMessage` callback before configuring `VerifyMessage` to return `Deferred`, especially when the router is already running. The callback receives the same message instance outside the router lock. Complete it with `CompleteValidation(message, verdict)` before the timeout; a false return means the message is no longer pending, expired, or changed after authentication. A deferred message is not delivered or forwarded while pending. Once it is admitted to the pending store, the router sends IDONTWANT for it to its mesh peers before calling `OnDeferredMessage` (only for messages of at least `IdontwantMessageThreshold` bytes), so they stop sending copies during validation. It is sent once per admission, not again on acceptance; if the entry expires or validation ends without a verdict, a later copy is admitted and announced again.

```csharp
router.OnDeferredMessage = async (sourcePeer, message) =>
{
    bool valid = await ValidateAsync(sourcePeer, message);
    router.CompleteValidation(message, valid ? MessageValidity.Accepted : MessageValidity.Rejected);
};
router.VerifyMessage = (sourcePeer, message) => NeedsAsyncCheck(message)
    ? MessageValidity.Deferred
    : MessageValidity.Accepted;
```

Configure `MaxPendingValidationMessages`, `MaxPendingValidationBytes`, and `PendingValidationTimeout` in `PubsubSettings` to bound deferred work. `PendingValidationCount` reports the current unexpired count. If the store is full, the callback is absent, or the timeout is invalid, the router drops the deferred message without scoring its source because these are local capacity or configuration conditions, and sends no IDONTWANT for it, so peers can still send another copy. Expired entries are removed when the router next processes a message or queries the count; application validation work is not cancelled on expiry or disposal. An invalid signature is rejected before `VerifyMessage` and does not reserve its message ID, so replaying the same invalid message repeats signature verification.

### Per-topic validation and signature policy

A topic can set its own `Validator` and `SignaturePolicy`. Each one left null falls back to `VerifyMessage` and `PubsubSettings.DefaultSignaturePolicy`. Get the topic with `subscribe: false` and subscribe after setting them, so the router never handles the topic with the defaults.

The default message ID is built from the `from` and `seqno` fields, which unsigned messages leave out, so setting `StrictNoSign` throws unless the router was created with a custom `GetMessageId`:

```csharp
services.AddSingleton(new PubsubSettings
{
    // GetMessageId applies to every topic, so keep the default ID for the signed ones.
    GetMessageId = message => message.Topic == "blocks"
        ? new MessageId(SHA256.HashData(message.Data.Span))
        : PubsubSettings.ConcatFromAndSeqno(message),
});
```

```csharp
ITopic blocks = router.GetTopic("blocks", subscribe: false);
blocks.SignaturePolicy = PubsubSettings.SignaturePolicy.StrictNoSign;
blocks.Validator = (sourcePeer, message) => IsValidBlock(message.Data.Span)
    ? MessageValidity.Accepted
    : MessageValidity.Rejected;
blocks.Subscribe();
```

The topic validator replaces `VerifyMessage` for that topic, with the same verdicts, and `Deferred` completes through `OnDeferredMessage` and `CompleteValidation` as above. It also runs on local `Publish` with the local peer as source, and any verdict other than `Accepted` makes `Publish` throw; `VerifyMessage` still does not run on publish. A topic validator that throws on a received message counts as `Ignored`, like `VerifyMessage`, but on `Publish` the exception reaches the caller. `Publish` cannot wait for `CompleteValidation`, so a topic validator that defers must return a final verdict when `sourcePeer` is the local peer, or every publish it defers throws:

```csharp
PeerId self = peer.Identity.PeerId;
blocks.Validator = (sourcePeer, message) =>
{
    if (!NeedsAsyncCheck(message))
    {
        return MessageValidity.Accepted;
    }
    return sourcePeer == self ? ValidateLocalBlock(message) : MessageValidity.Deferred;
};
```

The signature policy decides whether published messages are signed and which received messages pass signature verification; forwarding reuses the received message unchanged. `StrictNoSign` requires a custom `GetMessageId`, whether set globally or on a topic. Both settings stay on the topic across unsubscribe and resubscribe; set them back to null to use the router defaults.

## Connecting pubsub peers

Use one of the discovery mechanisms to populate `IPeerStore`, or add known peer addresses manually:

```csharp
using Multiformats.Address;
using Nethermind.Libp2p.Core.Discovery;

IPeerStore peerStore = provider.GetRequiredService<IPeerStore>();
peerStore.Discover([
    Multiaddress.Decode("/ip4/127.0.0.1/tcp/4001/p2p/12D3KooW...")
]);
```

When a new peer is discovered, `PubsubRouter` dials it and negotiates the best supported pubsub protocol from the remote peer's identified protocols. Gossipsub v1.3 is preferred, then gossipsub v1.2, gossipsub v1.1, gossipsub v1.0, and floodsub.

### Pubsub reconnect policy

With automatic connections enabled, failed discovery dials, closed pubsub streams and failed reply streams can start recovery. By default, `ReconnectionAttempts` allows ten retries per peer recovery and `ReconnectionPeriod` waits 15,000 milliseconds before each retry. An attached outbound stream ends the recovery. Updates to discovered addresses refresh the next attempt without starting a second recovery. The router uses the latest peer-store addresses first, can reuse a live session or a previous outbound target, and never treats an inbound source port as a listening address. Invalid pubsub frames that suppress reconnection remain ineligible.

Register an `IPubsubReconnectPolicy` before resolving the router to select a delay or end a recovery based on the peer, the original trigger and the one-based attempt number. For example, `services.AddSingleton<IPubsubReconnectPolicy, MyReconnectPolicy>()` applies the policy to the router created by `AddPubsub()`. A directly constructed router accepts the same policy via its `reconnectPolicy` argument. Return `null` to stop recovery or a delay from zero through `int.MaxValue` milliseconds. The router calls the policy outside its routing lock and still enforces `ReconnectionAttempts`, one establishing retry per peer, and five establishing retries across the router. It retains up to 10,000 pending or establishing recoveries. Policy replacement applies to pubsub retries. Configured direct peers continue to use `DirectConnectPeriod`.

### Application-managed connections

If the application owns connection scheduling, peer limits or compatibility checks, register settings before resolving the router:

```csharp
services.AddSingleton(new PubsubSettings { AutoConnect = false });
```

With `AutoConnect` disabled, the router does not dial discovered peers (including previously stored addresses and PX), connect configured direct peers, or retry closed pubsub streams. Heartbeats and gossip on existing sessions continue. Identify, Identify Push and discovery still verify and store metadata; storing an address does not grant permission to connect. The default is `true`, preserving automatic connection management.

The application dials the transport, completes its checks, then opens a supported pubsub protocol on the admitted session. For example, if the peer advertises Gossipsub v1.3:

```csharp
Task gossipStream = admittedSession.DialAsync<GossipsubProtocolV13>(token);
```

The task lasts for the stream's lifetime: keep and observe it with the application's session tasks. The router opens a reply stream on the same session when the remote opens pubsub; this does not dial another transport connection. Disabling automatic connections is not an inbound protocol admission gate. Applications that require checks before serving inbound pubsub must enforce those checks in their protocol handlers. The application also owns reconnecting direct peers when automatic connections are disabled, including the explicit peering agreement's connectivity requirement.

This setting controls Pubsub only. Other enabled protocols that dial transports, such as Kad-DHT, need their own integration with the application's connection manager. No beacon-specific admission policy is part of Identify, the peer store or the session API.

## Unsubscribing

```csharp
chat.Unsubscribe();
router.UnsubscribeAll();
```

Unsubscribing announces the topic leave to connected pubsub peers and prunes the local mesh for that topic.
It also removes pending validations for the topic and releases their capacity; their later `CompleteValidation` calls return `false`, even after resubscribing. Already accepted callbacks queued for dispatch may finish concurrently with unsubscribe. Application validation work is not cancelled.

Outstanding IWANT promises survive local unsubscribe. Replies on the unwanted topic are ignored and do not fulfill those promises, so expiry can still incur a behavioral penalty for the peer that announced the message.

## Mesh admission and prune backoff

GRAFT admission requires a nonnegative peer score. Rejected negative-score and premature
GRAFTs receive PRUNE without peer exchange (PX); both refresh the local backoff.
Heartbeat pruning also records backoff, including pruning for excess mesh degree.
Gossipsub v1.0 receives topic-only PRUNE; v1.1–v1.3 also receive the backoff duration.

Every `OpportunisticGraftTicks` heartbeats (default **60**, or one minute at the default
heartbeat interval), meshes with more than one peer and median score below
`OpportunisticGraftThreshold` graft up to `OpportunisticGraftPeers` additional peers
(default **2**; zero disables this check). Candidates are randomly selected gossipsub topic
subscribers with nonnegative scores strictly above the median. Existing mesh peers, direct
peers and peers in prune backoff are excluded. A peer pruned from a topic is also excluded
from that topic for the rest of the heartbeat. Even-sized meshes use the average of the two
middle scores. In comparison, [go-libp2p](https://github.com/libp2p/go-libp2p-pubsub/blob/3f89e4331c981a6b60206b762a10d015c04875a8/gossipsub.go#L1631-L1632)
and [js-libp2p](https://github.com/ChainSafe/js-libp2p-gossipsub/blob/afc85eeaaa401fe74de694b43ef79ac96936e672/src/index.ts#L3018-L3019)
use the upper middle score. This router deliberately uses the average, which can trigger
grafting more often and admit more candidates above the lower median. Opportunistic grafting
can temporarily exceed `HighestDegree`. The next heartbeat trims an oversubscribed mesh
to `Degree`, capped at `HighestDegree`, and counts the outbound quota within that target.

Received nonzero PRUNE backoff is capped at **24 hours**, before converting its wire
`uint64` seconds or calculating a deadline. This is a local defensive policy, not a
protocol maximum. An omitted or zero duration uses configured `PruneBackoff`.
Configured local `PruneBackoff` and `UnsubscribeBackoff` (milliseconds) remain authoritative,
including durations longer than 24 hours. Negative local durations are treated as zero;
zero unsubscribe backoff permits immediate re-entry. Wire durations round up to whole seconds.

Backoff uses the router's injected UTC `TimeProvider`. Refresh preserves a later existing
deadline within a retention horizon of the maximum of 24 hours and the two configured local
durations. Deadlines saturate at the maximum representable date. Receipt of PRUNE removes
the peer from the mesh before processing backoff or PX, so extreme durations cannot leave
membership intact or abort later controls in that RPC.

These rules follow [gossipsub v1.1 scoring and backoff](https://github.com/libp2p/specs/blob/c750236de43cd8b246a824b377dfdb26bae686db/pubsub/gossipsub/gossipsub-v1.1.md);
the 24-hour cap is this implementation's policy.

## Remote subscription limits

Remote membership is retained independently of local subscriptions so a later local subscription can discover peers. Configure these positive settings before constructing the router:

| Setting | Default | Scope |
| --- | --- | --- |
| `MaxRemoteSubscriptionsPerPeer` | 1,024 | Distinct retained topic memberships for one remote peer |
| `MaxRemoteSubscriptionTopicBytesPerPeer` | 1 MiB | Topic-name byte charges for one remote peer |
| `MaxRemoteSubscriptions` | 65,536 | Memberships across all remote peers |
| `MaxRemoteSubscriptionTopicBytes` | 64 MiB | Topic-name byte charges across all remote peers |

Each membership charges `2L * topic.Length` bytes for UTF-16 characters, including when multiple peers share a topic. Count limits also bound collection overhead; byte limits do not measure total managed-heap usage. Application-created local topics and historical scoring keep their existing lifetimes.

Announcements are processed in wire order. Per-peer limits always apply. At a global count or byte limit, a membership for a currently subscribed local topic can reclaim capacity by evicting the oldest unwanted memberships. Existing memberships on subscribed topics are protected. Local subscribe and unsubscribe update that priority without discarding remote announcements. The router checks that the entire new membership can fit before evicting anything; all count and byte limits remain hard bounds.

Other additions exceeding a budget are ignored without a penalty or disconnect; later entries, including unsubscribe, still run. Duplicate announcements consume no additional capacity and can update partial-message options. Rejected or evicted memberships require a new announcement to become known again, so discovery of topics without a local subscription is best effort at saturation. GRAFT's implicit membership uses the same priority and limits, and responds with PRUNE if it cannot fit. Saturation by subscribed memberships can still reject further wanted memberships; applications must size the limits for their active topics and peers.

Remote unsubscribe and disconnect release membership and partial-message metadata. Empty remote topic keys are removed from `IRoutingStateContainer.FloodsubPeers` and `GossipsubPeers`; local subscription alone no longer creates these keys. An active local subscription keeps its empty mesh so heartbeat can refill it. Local unsubscribe retains remote announcements, and publishing without subscribing continues to use fanout.

## Outbound work and incoming dispatch

Configure these positive limits before constructing the router:

| Setting | Default | Scope |
| --- | --- | --- |
| `MaxOutboundRpcEntriesPerPeer` | 32 | Queued plus in-flight frames per peer |
| `MaxOutboundRpcBytesPerPeer` | 4 MiB | Encoded bytes, including framing, per peer |
| `MaxOutboundRpcEntries` | 4,096 | Frames across the router, including draining connections |
| `MaxOutboundRpcBytes` | 64 MiB | Encoded bytes across the router, including draining connections |
| `OutboundRpcTimeout` | 30,000 ms | Maximum outbound frame residence, from admission through write completion |
| `MaxIncomingMessageIdRpcEntries` | 128 | Incoming RPCs awaiting calculation or completing dispatch |
| `MaxIncomingMessageIdRpcBytes` | 16 MiB | Full protobuf size of those incoming RPCs; at least `MaxRpcBytes` |
| `MaxIncomingMessageIdRpcEntriesPerPeer` | 8 | One connected peer's share of the incoming entries, across all of its streams |
| `MaxIncomingMessageIdRpcBytesPerPeer` | 2 MiB | One connected peer's share of the incoming bytes for additional concurrent RPCs |

Every outbound RPC uses the same budgets, including before a reply stream is attached. Admission
never waits for space. Each peer has one asynchronous writer and owns immutable serialized frames;
mutating an RPC after admission cannot change queued data. Reservations remain charged until the
underlying write finishes, including a partly consumed write during shutdown. Byte limits measure
encoded payloads, rather than total managed memory; entry limits also bound queue overhead.
Required control queued behind a busy writer, or before a reply stream attaches, is coalesced: a
subscribe, unsubscribe, GRAFT or PRUNE for a topic the pending frame does not yet mention merges into
that frame, so subscribing to many topics in a burst costs one entry rather than one per topic. A
repeated GRAFT is redundant and a repeated PRUNE is superseded; control for a topic already pending
starts a new frame so receivers see the same per-topic order. Merging charges only the byte delta,
keeps the frame's original admission time, and never reads the caller's RPC again.

At capacity, payloads, partial messages, IHAVE, IDONTWANT and IWANT requests drop newest without a
score penalty. Losing a subscribe, unsubscribe, GRAFT, PRUNE or first-frame extension advertisement
instead closes that peer generation and disconnects its owning session. A failed write also closes
the generation, because continuing a possibly incomplete framed stream is unsafe. This session
closure can affect other protocols sharing the connection. Local subscriptions survive teardown;
a fresh connection advertises the current snapshot. Insufficient capacity for that snapshot closes
the new connection again. Automatic connections retain the existing retry policy; with
`AutoConnect = false`, the application owns recovery.

Required control has reserved headroom **within** both router-wide limits: the smaller of one
peer's limit and half the router-wide limit, rounded up, is unavailable to optional traffic.
With the defaults, optional traffic can occupy at most 4,064 entries and 60 MiB; required control
can use the full 4,096 entries and 64 MiB. This keeps stalled peers' optional traffic from
consuming the space for healthy peers' subscription, mesh and initial extension announcements.
An RPC that combines required control with payloads, partial messages, IHAVE, IWANT or IDONTWANT
is queued as two frames: a control-only frame checked against the full limits, followed by the
optional frame checked against the optional limits. Optional content therefore never occupies the
reserved headroom, including when a remote peer provokes a combined response such as a PRUNE with
IWANT replies. Dropping the optional frame leaves the control frame queued and the generation open.
Control-only frames remain bounded by the per-peer limits and `OutboundRpcTimeout`. A one-entry
router-wide limit leaves no optional entry capacity. If required traffic also exhausts the total
budget, or an individual required frame cannot fit, its recipient still closes rather than retaining
inconsistent subscription or mesh state. No capacity waiters, retry backlog or separate control
queue are created.

`OutboundRpcTimeout` is a positive construction-time deadline measured with monotonic time.
Every frame must complete within this interval after admission, including queue residence and
waiting for a reply stream to attach. Expiry closes the generation holding the stalled work,
aborts its stream and disconnects its owning session without a score penalty. One owned timer
per generation tracks its oldest outstanding frame and is disposed during teardown. Queued
frames release capacity on teardown; an active write remains charged until the underlying
operation actually terminates, even after cancellation or abort has been requested.

IWANT promises reserve bounded tracking capacity only after admission. Queue residence and stalled
writes do not consume the follow-up deadline. A successful channel write starts that deadline;
fulfillment, failed writes and teardown cancel pending promises. A write completion from an old
connection cannot arm a replacement connection's promise. Incoming request and response-attempt
limits remain conservative abuse limits even when outbound work is dropped.

Receive loops await message-ID admission before reading another frame. The incoming budgets bound
both semaphore waiters and RPCs retained through dispatch. An admitted RPC stays charged until its
synchronous application callbacks return, so inbound publish concurrency is bounded by the entry
budget divided by handler latency; slow handlers cost incoming capacity rather than forwarding
latency. Each connected peer may hold at most its per-peer share, charged across every inbound
stream it has opened, so one peer cannot take the router-wide budget by opening many streams. The
share narrows that exposure rather than closing it: the router-wide check runs first and reserves
nothing for peers holding nothing, so with the defaults sixteen peers each holding eight entries,
or fewer peers holding large RPCs up to the byte budget, exhaust the router-wide budget and every
other peer's publishes are skipped with `reason` `capacity` until entries release. A peer holding
nothing always gets one RPC admitted, up to `MaxRpcBytes`, so a share smaller than a maximum-size
RPC never blocks delivery; the share bounds that peer's additional concurrent RPCs.
The router-wide byte budget must be at least `MaxRpcBytes`, which construction enforces. At
either limit, publishes are skipped before hashing, validation, caching, delivery credit or
penalties; subscriptions and controls still run, and the skipped message IDs are not cached, so
gossip can request them again. A skip also cancels the sender's pending IWANT promises, as a
throttled validation does, so local overload never becomes a broken-promise penalty for a peer
that did deliver. Control-only, unwanted-topic and graylisted traffic keep their early
gates. Calculations share the existing concurrency limit with synchronous application publishing.
Cancellation stops pending admission; already running host calculations and application callbacks
cannot be forcibly cancelled.

Forwarding and IDONTWANT admission happen before synchronous full-message and partial-message
callbacks, including accepted deferred validations. Application events retain their signatures,
ordering and exception isolation and run outside the router lock. An admitted frame is queued work,
not an acknowledgement of delivery.

The `dotnet-libp2p` meter reports `libp2p.pubsub.outbound.dropped` and
`libp2p.pubsub.overload.disconnects`, with bounded `reason` labels (`capacity`, `serialization` or `timeout`),
and `libp2p.pubsub.incoming.skipped` with `reason` `capacity` (router-wide) or `peer-capacity`.
None carry peer or topic labels.

## IP colocation scoring

Gossipsub counts each connected peer once using the remote address of its first pubsub
stream on the established session, rather than addresses advertised by Identify or the peer
store. IPv4-mapped IPv6 addresses count as IPv4. Native IPv6 addresses count in both
an exact-address bucket and a /64 subnet bucket, as in go-libp2p.
Above `IPColocationFactorThreshold` (default 10), the squared surplus is multiplied by
`IPColocationFactorWeight` (default -35) for each bucket and the penalties are added.
Peers sharing one exact IPv6 address can therefore receive both penalties; peers at
different addresses within the same /64 share only the subnet penalty.

Unresolved DNS, relay paths, scoped IPv6, loopback and unspecified addresses are excluded;
DNS is never resolved for scoring. Private addresses count. Call
`PubsubSettings.AddIPColocationWhitelist` with CIDR strings before connecting peers to
exempt trusted gateways or private networks:

```csharp
PubsubSettings settings = new();
settings.AddIPColocationWhitelist("10.0.0.0/8");
settings.AddIPColocationWhitelist("2001:db8::/32");
```

The helper parses and validates each network once during configuration; invalid CIDR
strings throw `FormatException`. Exempt addresses neither count toward a bucket nor
receive its penalty. IPv4-mapped addresses use IPv4 whitelist entries.

Additional streams keep the existing peer's buckets. Disconnecting removes the peer from
its buckets, including when its other score penalties are retained. A reconnect uses the
new session address, so changing an address cannot preserve stale bucket assignments.

## Stopping the router

The router stops when the token passed to `StartAsync` is cancelled or when the router is disposed. Disposal cancels its heartbeat and reconnect loops and the dials it started, closes the pubsub streams it serves and stops reacting to new `PeerStore` peers. It does not dispose the `PeerStore` or the local peer.

```csharp
await router.DisposeAsync(); // waits for the owned background work to finish
```

A router resolved from the service provider is disposed together with the provider, so dispose it yourself only when you created it with `new`. `Dispose()` stops the same work without waiting for it. A disposed router cannot be started again.
