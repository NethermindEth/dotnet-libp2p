// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Multiformats.Address;

namespace Nethermind.Libp2p.Protocols.AutoTls;

/// <summary>
/// Decides whether this node looks publicly reachable enough to ask for a certificate.
/// </summary>
/// <remarks>
/// The p2p-forge broker dials the announced addresses before it publishes the DNS-01 record, so an
/// unreachable node spends a Let's Encrypt rate-limit allowance on an issuance that cannot succeed.
/// Registering an implementation holds issuance back until reachability is known; registering none
/// is permissive, which is what a node behind a known-good public address wants. An AutoNAT v2
/// client is the intended implementation once one exists (issue #234).
/// </remarks>
public interface IAutoTlsReachabilityGate
{
    /// <summary>
    /// Whether <paramref name="announcedAddresses"/> are expected to be reachable from outside.
    /// </summary>
    /// <remarks>
    /// Called before each issuance or renewal attempt, never before serving a certificate already
    /// held. A valid cached certificate is published first, so a node that restarts inside its
    /// renewal window keeps serving it however this answers, and only the renewal waits.
    /// Returning <c>false</c> defers the attempt by <see cref="AutoTlsOptions.RetryDelay"/>.
    /// </remarks>
    ValueTask<bool> IsReachableAsync(IReadOnlyList<Multiaddress> announcedAddresses, CancellationToken ct);
}
