# WebSockets transport

WebSocket and Secure WebSocket transport support for dotnet-libp2p.

Add `WebSocketProtocol` to `StreamTransports` of a builder derived from
`Libp2pPeerFactoryBuilder` to enable `/ws` and `/wss` multiaddrs. The
`Nethermind.Libp2p` package README shows an example. Secure WebSocket listeners require an `ITlsCertificateProvider`,
which can be supplied by `Libp2p.Protocols.AutoTls`.

A `/wss` listener completes startup as soon as Kestrel has bound, so startup is never
held on certificate issuance. It publishes an address only once it holds a
certificate, because until then every handshake to it fails. With AutoTLS that
address is the hostname — `/dns4/<encoded-ip>.<base36-peer-id>.libp2p.direct/tcp/<port>/wss`
— so a dialer has a name the certificate covers; the port and the endpoint are
unchanged. An address the forge will not serve, such as loopback or private space, is
published as the literal instead. A listener whose provider already holds a
certificate publishes on binding.

Because the broker dials this peer before it issues, a public TCP or QUIC listener
should be running too; the WSS listener cannot answer that dial before it has the
certificate the dial is for.

The AutoTLS hostname is only produced for a literal address the forge can name, so a
wildcard bind such as `/ip4/0.0.0.0/tcp/443/wss` publishes the wildcard instead and
gets no certificate. Bind the reachable address.
