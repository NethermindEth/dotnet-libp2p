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
`Nethermind.Libp2p` package README.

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

// Bind the address the node is reachable on. The listener configures the provider
// itself, and the TCP listener gives the broker something to dial while the WSS
// listener has no certificate yet.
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

### Holding issuance back until the node is reachable

The broker probes before it publishes, and a failed probe still spends a rate-limit
allowance. Register an `IAutoTlsReachabilityGate` to defer issuance until
reachability is known:

```csharp
services.AddSingleton<IAutoTlsReachabilityGate, MyAutoNatGate>();
```

Registering none is permissive, which is what a node on a known-good public address
wants. A certificate already held keeps being served even if reachability is lost.

## Behavior

- On startup, a stored certificate (if any) is loaded from
  `CertificateStorePath` (default: `<AppContext.BaseDirectory>/autotls`).
- If no stored cert, or its remaining validity is less than `RenewBefore`
  (default 30 days), an issuance is started: ACME order, DNS-01 challenge,
  broker submission, validation, finalize, save.
- After issuance the manager sleeps until the next renewal window.
- Failures back off exponentially up to `MaxRetryDelay` (default 1 hour).

## Caveats

- **Public reachability is required.** The p2p-forge broker dials the
  multiaddrs you supply before publishing the DNS-01 TXT record. Issuance
  will fail on unreachable nodes. Register an `IAutoTlsReachabilityGate` to
  hold issuance back until something, such as an AutoNAT v2 client, can say
  whether the node is reachable.
- **The broker needs an address that already serves.** It dials before it
  issues, so the WSS listener being certified cannot be its own probe: it has
  no certificate yet. A public TCP or QUIC listener, or an explicit
  `AnnouncedAddresses`, supplies one. With neither, no certificate is
  requested and a warning says so.
- **Let's Encrypt rate limits apply** (~50 certs / week / registered domain).
  The on-disk store prevents re-issuance churn across restarts; do not delete
  it casually.
- **HTTP peer-id auth is implemented to spec but unverified against a live
  broker** in this PR. Test against staging
  (`AutoTlsOptions.StagingAcmeDirectoryUrl`) before pointing at production.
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

## References

- [Announcing AutoTLS — libp2p blog](https://blog.libp2p.io/autotls/)
- [p2p-forge](https://github.com/ipshipyard/p2p-forge)
- [HTTP peer-id-auth spec](https://github.com/libp2p/specs/blob/master/http/peer-id-auth.md)
- [Certes (ACME client)](https://github.com/fszlin/certes)
