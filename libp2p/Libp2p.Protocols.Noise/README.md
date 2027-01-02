# Noise protocol

- [libp2p spec](https://github.com/libp2p/specs/blob/master/noise)
- [The Noise Protocol Framework](https://www.noiseprotocol.org/noise.html)
- Handshake and encryption [library](https://github.com/Metalnem/noise) used under the hood

## Hybrid post-quantum handshake

`NoiseHfsProtocol` runs `Noise_XXhfs_25519+MLKEM768_ChaChaPoly_SHA256`: the same XX handshake with an ephemeral
ML-KEM-768 exchange mixed in. Traffic recorded today stays secret unless both X25519 and ML-KEM-768 are broken.
Peers are still authenticated by their libp2p identity keys, so authentication is only as strong as those keys.

It is experimental and off by default. It follows the working draft
[libp2p/specs#727](https://github.com/libp2p/specs/pull/727) and uses the protocol ID `/noise-mlkem768-hfs/0.2.0`, as
nim-libp2p and the open js-libp2p and py-libp2p pull requests do. The draft and the open rust-libp2p pull request still
write `0.1.0`, so peers built from those fall back until the ID is settled.

```csharp
services.AddLibp2p(builder => builder.WithNoiseHfs());
```

The hybrid handshake is then offered first, and `/noise` and TLS after it. A peer that has only those costs the dialer one
more round trip. The choice is made in plaintext before any handshake, so an attacker on the path can remove the hybrid
from it and neither peer will notice. To refuse such connections instead, offer nothing else:

```csharp
services.AddLibp2p(builder => builder.WithNoiseHfs(allowFallback: false));
```

This also rejects QUIC and WebRTC at build time, because they have their own handshakes.

The first two messages grow by 1184 and 1104 bytes. The primitives come from the `libsodium` package that Noise.NET
already uses here.
