// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Nethermind.Libp2p.Core.Exceptions;
using Nethermind.Libp2p.Protocols.Relay.Dto;

namespace Nethermind.Libp2p.Protocols.Relay;

/// <summary>A relay answered a circuit request with a status other than OK.</summary>
public class CircuitRelayException(Status status, string message) : Libp2pException(message)
{
    public Status Status { get; } = status;
}
