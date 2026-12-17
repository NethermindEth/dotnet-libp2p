# Circuit Relay v2

Implements the [Circuit Relay v2](https://github.com/libp2p/specs/blob/master/relay/circuit-v2.md) protocol:

- **Hop** (`/libp2p/circuit/relay/0.2.0/hop`): reservation of relay slots and connection initiation through the relay.
- **Stop** (`/libp2p/circuit/relay/0.2.0/stop`): connection termination between the relay and the target peer.
- **`/p2p-circuit` transport** (`P2pCircuitProtocol`): dials and accepts relayed connections. Both ends upgrade a relayed connection with security and a multiplexer, like a TCP connection.

Enable relay in the stack with `WithRelay()` on the peer factory builder. The reservation store is registered automatically when using `AddLibp2p()`.

Dial `<relay address>/p2p/<relay>/p2p-circuit/p2p/<target>` to connect to a target through a relay. The relay must hold a reservation for the target. While the circuit is open, the relay copies bytes between the initiator's hop stream and its stop stream to the target.

To accept relayed connections, listen on `/p2p-circuit`. The default listen addresses include it. The listener publishes no address of its own. Reserve a slot at a relay with a hop `RESERVE` to become reachable through it.

As the spec recommends, a relay answers `PERMISSION_DENIED` to hop requests that arrive over a relayed connection.

A relayed connection holds one hop stream and one stop stream for its whole lifetime, so the relay protocols' inbound stream limits also cap concurrent circuits per peer.

Not implemented yet: automatic reservation and refresh, relay-side limits on circuit duration and data, and reservation vouchers.
