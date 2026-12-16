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
    /// A custom gate should return <c>false</c> while reachability is unknown. The manager
    /// retries after <see cref="AutoTlsOptions.RetryDelay"/>.
    /// Honor <paramref name="ct"/> so a pending check can end when the probe configuration changes
    /// or the manager stops.
    /// </remarks>
    ValueTask<bool> IsReachableAsync(IReadOnlyList<Multiaddress> announcedAddresses, CancellationToken ct);
}
