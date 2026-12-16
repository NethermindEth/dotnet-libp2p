#!/usr/bin/env bash
# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: MIT
# cspell:ignore warnaserror ipshipyard hostmaster Corefile ipparser

set -euo pipefail
cd "$(dirname "$0")"
dotnet build Libp2p.Protocols.WebSockets.Tests.csproj -c Release -warnaserror -p:SaveDiskSpace=true

# p2p-forge v0.10.1. Share only loopback with the test process. No published ports,
# public DNS, ACME account, or externally reachable listener are needed.
broker=$(docker run --rm -d --network none --entrypoint sh \
  ghcr.io/ipshipyard/p2p-forge@sha256:e892f1aa2324d3b2ba0df9775f149668463e87baa7145c78e91e6c3c4fcbdbeb -ec '
mkdir zones
cat > zones/libp2p.direct <<EOF
\$TTL 60
\$ORIGIN libp2p.direct.
@ IN SOA ns hostmaster 1 60 60 86400 60
@ IN NS ns
ns IN A 127.0.0.1
EOF
cat > Corefile <<EOF
libp2p.direct {
    errors
    ipparser libp2p.direct
    acme libp2p.direct {
        registration-domain localhost listen-address=127.0.0.1:80 external-tls=true
        database-type badger /tmp/challenges
    }
}
EOF
exec p2p-forge -conf Corefile -p 5354')
trap 'docker stop -t 1 "$broker" >/dev/null' EXIT

for i in {1..30}; do
  if docker logs "$broker" 2>&1 | grep -q 'Registration HTTP API'; then
    docker run --rm --network "container:$broker" -w /tmp \
      --mount type=bind,src=./bin/Release/net10.0,dst=/tests,readonly \
      mcr.microsoft.com/dotnet/aspnet:10.0 \
      dotnet /tests/Nethermind.Libp2p.Protocols.WebSockets.Tests.dll \
      --filter 'FullyQualifiedName~BrokerAuthenticatesAndDialsTheListeningPeer' --minimum-expected-tests 1
    exit 0
  fi
  sleep 1
done
docker logs "$broker"
exit 1
