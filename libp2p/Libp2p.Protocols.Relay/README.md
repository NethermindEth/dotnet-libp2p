# Circuit Relay v2

Implements the [Circuit Relay v2](https://github.com/libp2p/specs/blob/master/relay/circuit-v2.md) protocol:

- **Hop** (`/libp2p/circuit/relay/0.2.0/hop`): reservation of relay slots and connection initiation through the relay.
- **Stop** (`/libp2p/circuit/relay/0.2.0/stop`): connection termination between the relay and the target peer.
- **`/p2p-circuit` transport** (`P2pCircuitProtocol`): dials and accepts relayed connections. Both ends upgrade a relayed connection with security and a multiplexer, like a TCP connection.

Enable relay in the stack with `WithRelay()` on the peer factory builder. The reservation store is registered automatically when using `AddLibp2p()`.

Dial `<relay address>/p2p/<relay>/p2p-circuit/p2p/<target>` to connect to a target through a relay. `/p2p/<relay>/p2p-circuit/p2p/<target>` reaches the relay through the peer store. The relay must hold a reservation for the target. While the circuit is open, the relay copies bytes between the initiator's hop stream and its stop stream to the target.

To accept relayed connections, listen on `/p2p-circuit`. The default listen addresses include it. The listener publishes no address of its own. Reserve a slot at a relay with a hop `RESERVE` to become reachable through it.

To be reachable through a given relay, listen on `<relay address>/p2p/<relay>/p2p-circuit`, or `/p2p/<relay>/p2p-circuit` for a relay in the peer store. The listener reserves a slot at the relay, publishes `<relay address>/p2p/<relay>/p2p-circuit/p2p/<peer>` in the listen addresses, and accepts relayed connections through that relay. A relay address that names an endpoint is published as given. For a `/dnsaddr` or `/p2p/<relay>` address the listener publishes the most widely reachable of the endpoint it dialed the relay at and the relay's addresses in the peer store: a public IP or host name, then a private IP or private-use name such as `.local`, then loopback, link-local and `localhost`. With none, it holds the reservation without publishing a circuit. The listener refreshes the reservation two minutes before it expires. If the relay refuses a refresh, doesn't answer it before the reservation expires (at most a minute), or the connection to the relay closes, the listener withdraws the address and stops. Listen again to reserve again. Listeners on several addresses of the same relay take turns: one holds the reservation, and the next takes over when it stops, over any connection to the relay that is still open.

As the spec recommends, a relay answers `PERMISSION_DENIED` to hop requests that arrive over a relayed connection.

A relayed connection holds one hop stream and one stop stream for its whole lifetime, so the relay protocols' inbound stream limits also cap concurrent circuits per peer.

Not implemented yet: finding relays automatically, keeping the relay connection from idle eviction, relay-side limits on circuit duration and data, and reservation vouchers.
