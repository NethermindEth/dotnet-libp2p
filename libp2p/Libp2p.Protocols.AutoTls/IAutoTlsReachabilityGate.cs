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
/// Register an implementation to replace the listener's default inbound session check, for
/// example when a port mapping makes the public endpoint different from the local socket.
/// A caller configuring the provider with just an identity must verify the addresses itself
/// when no gate is registered.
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
    /// Honor <paramref name="ct"/> while waiting. The manager cancels a pending check on shutdown
    /// or reconfiguration and waits for it to finish before checking the new addresses.
    /// Returning <c>false</c> schedules a retry after <see cref="AutoTlsOptions.RetryDelay"/>.
    /// </remarks>
    ValueTask<bool> IsReachableAsync(IReadOnlyList<Multiaddress> announcedAddresses, CancellationToken ct);
}
