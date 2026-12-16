# AutoNAT v2

Implements [AutoNAT v2](https://github.com/libp2p/specs/blob/master/autonat/autonat-v2.md)
(`/libp2p/autonat/2/dial-request` and `/libp2p/autonat/2/dial-back`).
`WithAutoNat()` adds the server and the `AutoNatClient` peer service:

```csharp
services.AddLibp2p(builder => builder.WithAutoNat());

AutoNatClient autoNat = ((IPeerServices)peer).GetPeerService<AutoNatClient>()!;
autoNat.ReachabilityChanged += address => Console.WriteLine($"{address.Address}: {address.Reachability}");
AutoNatProbeResult? result = await autoNat.ProbeAsync(session);
```

The server picks the first direct literal IP address it can dial that passes
`IsPublicAddressCandidate`. Enable `AutoNatV2ServerSettings.AllowPrivateAddresses`
to allow direct IP addresses outside the public candidate ranges. When the
selected IP differs from the client's observed direct IP or that IP is unknown,
the server asks for 30-100 kB of dial data. It dials back through
`IAutoNatDialBack` and reports the result. With `WithAutoNat()`, each dial back
comes from a new private peer with its own identity, so it never reuses the
client's session. Requests are rate limited with `AutoNatV2ServerSettings`.

The client tracks the peer's direct listen addresses that pass
`IsPublicAddressCandidate`, or any direct IP with
`AutoNatV2ClientSettings.AllowPrivateAddresses`. A wildcard bind (`0.0.0.0` or
`::`) counts as each interface's address. `ProbeAsync` asks one server to
dial back one of them and refuses dial data requests over 100 kB. Each server is
asked first about the addresses it hasn't been asked about, then about those it
was asked about longest ago, so it takes turns over the ones it can dial. A dial
back counts only if it carries the probe's nonce and, when the connection
records its local address, comes over the reported address's transport. An
address becomes `Public`
or `Private` once the latest results of its last five servers lead one way by
two. When it stops being a listen address, it is dropped and
`ReachabilityChanged` reports it `Unknown`.

go-libp2p dials back from a host without Identify. So that its nonce still
arrives, `WithAutoNat()` registers an `IdentifyRefusalGrace` of five seconds: an
inbound session whose remote refuses Identify stays open that long, or until
the remote closes it, but never counts as connected. Register an
`IdentifyRefusalGrace` singleton to change it.
