# WebSockets transport

WebSocket and Secure WebSocket transport support for dotnet-libp2p.

Add `WebSocketProtocol` to `StreamTransports` of a builder derived from
`Libp2pPeerFactoryBuilder` to enable `/ws` and `/wss` multiaddrs. The
`Nethermind.Libp2p` package README shows an example. Secure WebSocket listeners require an `ITlsCertificateProvider`,
which can be supplied by `Libp2p.Protocols.AutoTls`.

A `/wss` listener on a public address configures that provider from the endpoint it
bound to, waits for the first certificate, and then announces itself under the
AutoTLS hostname — `/dns4/<encoded-ip>.<base36-peer-id>.libp2p.direct/tcp/<port>/wss`
— so a dialer has a name the certificate covers. The port and the endpoint are
unchanged. An address the forge will not serve, such as loopback or private space,
is announced as the literal it bound to.
