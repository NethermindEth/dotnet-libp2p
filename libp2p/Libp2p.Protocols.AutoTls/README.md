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

// Listening on a public /wss address is all that is needed. The listener configures
// the provider itself and waits for the first certificate before announcing.
await localPeer.StartListenAsync([Multiaddress.Decode("/ip4/0.0.0.0/tcp/443/wss")]);
```

`ListenAddresses` then reports the forge name rather than the literal:
`/dns4/<encoded-ip>.<base36-peer-id>.libp2p.direct/tcp/443/wss`. The port and the
endpoint are unchanged, since the hostname resolves to that same address.

Set `AnnouncedAddresses` when the address the broker must probe is not the one
the listener bound to, as behind a NAT port mapping.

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

- **Public reachability is required.** The p2p-forge broker probes the
  multiaddrs you supply before publishing the DNS-01 TXT record. Issuance
  will fail on unreachable nodes. Register an `IAutoTlsReachabilityGate` to
  hold issuance back until something, such as an AutoNAT v2 client, can say
  whether the node is reachable.
- **Let's Encrypt rate limits apply** (~50 certs / week / registered domain).
  The on-disk store prevents re-issuance churn across restarts; do not delete
  it casually.
- **HTTP peer-id auth is implemented to spec but unverified against a live
  broker** in this PR. Test against staging
  (`AutoTlsOptions.StagingAcmeDirectoryUrl`) before pointing at production.
- **WSS requires a public WebSocket listen address.** A listener on a
  loopback, private or link-local address is announced as the literal it bound
  to, because the forge serves no record for it.
- **A secure listener waits for its first certificate before it is announced**,
  so `StartListenAsync` on a `/wss` address does not complete until issuance
  succeeds or the token is cancelled.

## References

- [Announcing AutoTLS — libp2p blog](https://blog.libp2p.io/autotls/)
- [p2p-forge](https://github.com/ipshipyard/p2p-forge)
- [HTTP peer-id-auth spec](https://github.com/libp2p/specs/blob/master/http/peer-id-auth.md)
- [Certes (ACME client)](https://github.com/fszlin/certes)
