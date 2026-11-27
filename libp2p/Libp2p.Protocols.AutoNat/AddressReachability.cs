// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Multiformats.Address;
using Nethermind.Libp2p.Core;

namespace Nethermind.Libp2p.Protocols.AutoNat;

public enum Reachability
{
    Unknown,
    Public,
    Private,
}

/// <summary>One server's answer about one address: <see cref="Reachability.Public"/> or <see cref="Reachability.Private"/>.</summary>
public sealed record AutoNatProbeResult(Multiaddress Address, PeerId Server, Reachability Reachability);

/// <summary>An address's reachability, decided from the latest result of each of its recent servers.</summary>
public sealed record AddressReachability(Multiaddress Address, Reachability Reachability, IReadOnlyList<AutoNatProbeResult> Results)
{
    // go-libp2p's thresholds: the latest five results, decided once one side leads by two.
    private const int Window = 5;
    private const int Confidence = 2;

    internal AddressReachability Add(AutoNatProbeResult result)
    {
        // One vote per server, so a single server can't decide alone.
        AutoNatProbeResult[] results = [.. Results.Where(r => r.Server != result.Server).TakeLast(Window - 1), result];
        int lead = 2 * results.Count(r => r.Reachability == Reachability.Public) - results.Length;
        return this with
        {
            Results = results,
            Reachability = lead >= Confidence ? Reachability.Public : lead <= -Confidence ? Reachability.Private : Reachability.Unknown,
        };
    }
}
