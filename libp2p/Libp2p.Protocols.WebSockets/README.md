# WebSockets transport

WebSocket and Secure WebSocket transport support for dotnet-libp2p.

Add `WebSocketProtocol` to `StreamTransports` of a builder derived from
`Libp2pPeerFactoryBuilder` to enable `/ws` and `/wss` multiaddrs. The
`Nethermind.Libp2p` package README shows an example. Secure WebSocket listeners require an `ITlsCertificateProvider`,
which can be supplied by `Libp2p.Protocols.AutoTls`.

A `/wss` listener announces the address it bound to as soon as Kestrel has it, so
startup is never held on certificate issuance. It then configures that provider and,
once a certificate exists, replaces what it announced with the AutoTLS hostname —
`/dns4/<encoded-ip>.<base36-peer-id>.libp2p.direct/tcp/<port>/wss` — so a dialer has
a name the certificate covers. The port and the endpoint are unchanged. An address
the forge will not serve, such as loopback or private space, keeps the literal it
announced.

Because the broker dials this peer before it issues, a public TCP or QUIC listener
should be running too; the WSS listener cannot answer that dial before it has the
certificate the dial is for.
