# WebRTC Direct transport

`Nethermind.Libp2p.Protocols.WebRtc` implements the libp2p
[WebRTC Direct](https://github.com/libp2p/specs/blob/master/webrtc/webrtc-direct.md)
transport. It is work in progress.

Peers connect without a signalling server. A listener serves every inbound peer from one
UDP port and advertises its DTLS certificate in the address:

```text
/ip4/<address>/udp/<port>/webrtc-direct/certhash/<hash>/p2p/<peer id>
```

The dialer checks the certificate that answers against `certhash`. A Noise handshake on
a dedicated data channel then authenticates both libp2p identities, and every other data
channel carries one stream. The certificate is generated when the protocol is created, so
the `certhash` of a listener changes each time the process starts.

The package is not a dependency of `Nethermind.Libp2p`. Add `WebRtcDirectProtocol` to
`DatagramTransports` of a builder derived from `Libp2pPeerFactoryBuilder`:

```csharp
public class WebRtcDirectPeerFactoryBuilder(IServiceProvider provider)
    : Libp2pPeerFactoryBuilder(provider)
{
    protected override ProtocolRef[] DatagramTransports() =>
        [.. base.DatagramTransports(), Get<WebRtcDirectProtocol>()];
}
```

Register it with `services.AddLibp2p<WebRtcDirectPeerFactoryBuilder>()`, then listen on
`/ip4/<address>/udp/<port>/webrtc-direct`. The
[`Nethermind.Libp2p` package README](../Libp2p/README.md) describes the builder hooks.
