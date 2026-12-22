# AutoTLS

Automatic browser-trusted TLS certificates for libp2p nodes, via the
[p2p-forge](https://github.com/ipshipyard/p2p-forge) registration broker and
Let's Encrypt.

## What this is (and isn't)

The libp2p TLS protocol (`/tls/1.0.0`, see `Libp2p.Protocols.Tls`) already
encrypts every connection with self-signed, identity-derived certificates.
**That is not what AutoTLS replaces.**

AutoTLS exists so a non-browser libp2p node can obtain a publicly-trusted
wildcard certificate for `*.<base36 PeerID CID>.libp2p.direct`. With such a
certificate, browsers can open Secure WebSocket (WSS) connections directly to
your node, which the in-browser TLS stack would otherwise reject.

This module produces and renews the certificate. `Libp2p.Protocols.WebSockets`
consumes `ITlsCertificateProvider` for `/wss` listeners: a secure listener
configures the provider from its own bound endpoint and announces itself under
the forge hostname, so a browser or any other dialer validates the certificate
against a name it covers.

## Usage

`WebSocketPeerFactoryBuilder` is the derived builder shown in the
`Nethermind.Libp2p` package README. Start the .NET host so the registered
AutoTLS hosted service can load and renew certificates.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Nethermind.Libp2p.Protocols.AutoTls;

services
    .AddLibp2p<WebSocketPeerFactoryBuilder>()
    .AddAutoTls(opts =>
    {
        opts.ContactEmail = "you@example.com";
        opts.AcmeDirectoryUrl = AutoTlsOptions.StagingAcmeDirectoryUrl; // for testing
    });

// Have a public peer dial the TCP listener so AutoTLS can confirm inbound
// connectivity before requesting the first certificate.
await localPeer.StartListenAsync([
    Multiaddress.Decode($"/ip4/{publicIp}/tcp/4001"),
    Multiaddress.Decode($"/ip4/{publicIp}/tcp/443/wss"),
]);
```

`ListenAddresses` reports `/dns4/<encoded-ip>.<base36-peer-id>.libp2p.direct/tcp/443/wss`
once a certificate exists. The port and the endpoint are unchanged, since the
hostname resolves to that same address.

The address has to be a literal the forge can name. **A wildcard bind such as
`/ip4/0.0.0.0/tcp/443/wss` gets no hostname and no certificate**, because `0.0.0.0`
is not a public address to name; it is published as the wildcard, which Identify
then expands to one plain-TCP address per interface, losing the `/wss`. Bind the
reachable address, or name it in `AnnouncedAddresses`.

Startup is never held on issuance: the listener completes startup on its bind,
which matters because one that does not report ready within five seconds is
cancelled. Until a certificate exists it publishes no address at all, since a
secure listener without one refuses every handshake and an advertised address
would only collect failed dials.

Set `AnnouncedAddresses` for a node behind a port mapping. Its secure WebSocket
entry is the endpoint that gets named and announced, external port included, and
its entries are what the broker is asked to dial.

### When issuance starts

The broker dials the peer before publishing the DNS challenge. To avoid spending
an order on an unreachable node, the WSS listener waits for a direct, initialized
inbound session from a public IP on one of the proposed TCP or QUIC v1 endpoints.
The local IP, port and transport must match. Connections from the same IP do
not count. An existing session counts if it is still open. This provides
evidence of inbound connectivity. The broker still makes its own dial-back.
Each renewal checks again. A valid cached certificate is served while the check
is pending.

On a quiet node the wait can last indefinitely. Have a public peer dial the TCP
or QUIC listener first. If the node only receives WSS traffic, arrange a
periodic inbound TCP or QUIC connection or supply a gate so renewal can run
before the certificate expires.

For a port mapping, DNS probe or external reachability service, register an
`IAutoTlsReachabilityGate` that checks the advertised endpoints. This replaces
the inbound check. Setting `AnnouncedAddresses` alone cannot establish that an
external address maps to the local socket.

```csharp
services.AddSingleton<IAutoTlsReachabilityGate, MyAutoNatGate>();
```

AutoTLS uses the probes from the most recently registered listener that is still
active. When that listener unregisters, the next most recent registration takes
over. With no active registration, AutoTLS falls back to the addresses supplied
through `Configure(identity, addresses)`. Callers that supply those addresses must
verify reachability themselves unless they register a custom gate.

## Behavior

- On startup, a stored certificate (if any) is loaded from
  `CertificateStorePath` (default: `<AppContext.BaseDirectory>/autotls`).
- When a certificate is missing or within `RenewBefore` of expiry (default
  30 days), the manager waits for reachability before placing an ACME order.
  The broker publishes the DNS-01 challenge and the manager completes the
  order and saves the certificate.
- After issuance the manager sleeps until the next renewal window.
- Failures back off exponentially up to `MaxRetryDelay` (default 1 hour).

## Caveats

- **The broker needs an address that already serves.** It dials before it
  issues, so the WSS listener being certified cannot be its own probe: it has
  no certificate yet. A public TCP or QUIC listener, or an explicit
  `AnnouncedAddresses`, supplies one. With neither, no certificate is
  requested and a warning says so.
- **Let's Encrypt rate limits apply** (~50 certs / week / registered domain).
  The on-disk store prevents re-issuance churn across restarts; do not delete
  it casually.
- **Test against staging** (`AutoTlsOptions.StagingAcmeDirectoryUrl`) before
  pointing at production.
- **WSS requires a public WebSocket listen address.** A listener on a
  loopback, private or link-local address is announced as the literal it bound
  to, because the forge serves no record for it.
- **A cached certificate is served even when it is due for renewal**, so a
  restart inside the renewal window does not leave a listener without one
  while the renewal waits. The same holds when there is nothing for the broker
  to dial: the store is read from the peer identity alone, and only issuance
  needs an address.
- **A `/wss` address appears in `ListenAddresses` only once the listener can
  serve it.** Before that the listener is bound but unadvertised.

## Testing with p2p-forge

From the repository root, run the following with Bash, .NET 10 and Docker
configured for Linux containers.

```sh
bash libp2p/Libp2p.Protocols.WebSockets.Tests/test-forge.sh
```

The explicit test runs the upstream p2p-forge broker on isolated loopback,
submits a fresh challenge, and checks its DNS TXT record after peer ID
authentication and a TCP dial-back. It uses no public DNS or ACME account.
The regular WebSockets suite checks a local WSS handshake with the published
hostname and rejects a different hostname.

## References

- [Announcing AutoTLS — libp2p blog](https://blog.libp2p.io/autotls/)
- [p2p-forge](https://github.com/ipshipyard/p2p-forge)
- [HTTP peer-id-auth spec](https://github.com/libp2p/specs/blob/master/http/peer-id-auth.md)
- [Certes (ACME client)](https://github.com/fszlin/certes)
