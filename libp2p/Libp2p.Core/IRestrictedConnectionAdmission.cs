// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

namespace Nethermind.Libp2p.Core;

/// <summary>
/// A peer service that can let in an inbound connection from a peer this peer already has a session with, instead of
/// refusing it as a duplicate. The connection serves only <see cref="Protocols"/>, is never this peer's session with the
/// remote, isn't identified, and closes when the remote closes it or the initialization timeout ends. An AutoNAT v2
/// server may dial back with the identity it took the request on.
/// </summary>
public interface IRestrictedConnectionAdmission
{
    /// <summary>The inbound protocols an admitted connection serves.</summary>
    IReadOnlyCollection<string> Protocols { get; }

    /// <summary>
    /// Lets in one more connection from <paramref name="remotePeerId"/>, whose streams will carry <paramref name="connection"/>
    /// as their <see cref="ISessionContext"/> state. Called under the peer's session lock, so it must not call back into the peer.
    /// </summary>
    /// <returns>A lease the peer disposes when the connection closes, or null to refuse the connection.</returns>
    IDisposable? TryAdmit(PeerId remotePeerId, State connection);
}
