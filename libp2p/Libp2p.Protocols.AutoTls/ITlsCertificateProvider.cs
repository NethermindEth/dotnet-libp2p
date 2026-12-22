// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Multiformats.Address;
using Nethermind.Libp2p.Core;
using System.Security.Cryptography.X509Certificates;

namespace Nethermind.Libp2p.Protocols.AutoTls;

public interface ITlsCertificateProvider
{
    X509Certificate2? Current { get; }
    event Action<X509Certificate2>? CertificateChanged;
    Task<X509Certificate2> WaitForCertificateAsync(CancellationToken ct);

    /// <summary>Offer a listener's probes until its addresses change or the listener stops.</summary>
    IDisposable? RegisterListener(ILocalPeer peer, IReadOnlyList<Multiaddress> announcedAddresses)
    {
        Configure(peer.Identity, announcedAddresses);
        return null;
    }

    /// <summary>
    /// Provide the local peer identity and the publicly-reachable multiaddrs
    /// that the p2p-forge broker should probe before issuing a certificate.
    /// </summary>
    /// <remarks>
    /// The identity is what lets an implementation name whatever it has already stored, so a caller
    /// that has no address to offer still calls this to make a held certificate available. An empty
    /// <paramref name="announcedAddresses"/> therefore sets the identity and leaves any addresses a
    /// previous caller supplied in place, so one listener cannot erase another's probes.
    /// </remarks>
    void Configure(Identity identity, IReadOnlyList<Multiaddress> announcedAddresses);
}
