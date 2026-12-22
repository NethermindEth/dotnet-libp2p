// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Multiformats.Address;
using System.Collections.ObjectModel;

namespace Nethermind.Libp2p.Core;

public interface ILocalPeer : IAsyncDisposable
{
    Identity Identity { get; }

    /// <summary>Gets a read-only snapshot of registered inbound and outbound sessions.</summary>
    /// <remarks>
    /// Each read captures membership independently of subsequent connects and disconnects.
    /// Registered sessions have a remote peer identity and address. This includes sessions that are
    /// still initializing. Use <see cref="ISession.IsInitialized"/> to check readiness, <see cref="OnConnected"/>
    /// to observe successful initialization, and <see cref="ISession.Closed"/> to observe the start of closure.
    /// A closing session can still appear until removal completes.
    /// </remarks>
    IReadOnlyList<ISession> Sessions { get; }

    Task<ISession> DialAsync(Multiaddress addr, CancellationToken token = default);
    Task<ISession> DialAsync(Multiaddress[] samePeerAddrs, CancellationToken token = default);

    /// <summary>
    /// Find existing session or dial a peer if found in peer store
    /// </summary>
    Task<ISession> DialAsync(PeerId peerId, CancellationToken token = default);

    Task StartListenAsync(Multiaddress[]? addrs = default, CancellationToken token = default);

    /// <summary>
    /// Get a protocol instance by type.
    /// </summary>
    /// <typeparam name="T">The protocol type to retrieve.</typeparam>
    /// <returns>The protocol instance, or null if not found.</returns>
    T? GetProtocol<T>() where T : class, IProtocol;

    /// <summary>Gets an installed protocol matching the type and wire identifier.</summary>
    /// <remarks>The default implementation checks the result of <see cref="GetProtocol{T}()"/>.</remarks>
    T? GetProtocol<T>(string protocolId) where T : class, IProtocol
        => GetProtocol<T>() is { } protocol && protocol.Id == protocolId ? protocol : null;

    /// <summary>Gets the addresses the peer's listeners have published.</summary>
    /// <remarks>
    /// Listeners add, revise and remove entries from their own threads. Subscribe to it for changes;
    /// read <see cref="ListenAddressesSnapshot"/> to see its contents.
    /// </remarks>
    ObservableCollection<Multiaddress> ListenAddresses { get; }

    /// <summary>Gets a point-in-time copy of <see cref="ListenAddresses"/>.</summary>
    /// <remarks>
    /// <para>
    /// Read this, not <see cref="ListenAddresses"/>, from anywhere that is not the thread adding to
    /// it. Listeners bind concurrently and can revise their address while the peer is serving, so a
    /// reader races their publication: copying an <see cref="ObservableCollection{T}"/> sizes the
    /// destination from <c>Count</c> and then copies, an entry added in between leaves the copy too
    /// small to receive it, and enumerating it while it changes throws. An implementation that
    /// publishes addresses from more than one thread overrides this to copy under whatever lock
    /// guards that; the default suits one that does not.
    /// </para>
    /// <para>
    /// A mock that intercepts default interface members, such as an NSubstitute substitute, does not
    /// run the default body. A substitute that stubs only <see cref="ListenAddresses"/> returns an
    /// empty snapshot, so stub this too.
    /// </para>
    /// </remarks>
    IReadOnlyList<Multiaddress> ListenAddressesSnapshot => Array.AsReadOnly(ListenAddresses.ToArray());

    event Connected? OnConnected;
}

public delegate void Connected(ISession newSession);
