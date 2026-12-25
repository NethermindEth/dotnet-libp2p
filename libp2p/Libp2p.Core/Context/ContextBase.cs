// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Multiformats.Address;
using System.Diagnostics;

namespace Nethermind.Libp2p.Core.Context;

public class ContextBase(LocalPeer localPeer, LocalPeer.Session session, ProtocolRef protocol, bool isListener, UpgradeOptions? upgradeOptions, ActivitySource? activitySource, Activity? activity) : IChannelFactory
{
    protected bool isListener = isListener;
    public ILocalPeer Peer => localPeer;
    public object ConnectionAdmissionScope => localPeer;
    public PeerResourceLimits ResourceLimits => localPeer.ResourceLimits;
    public TimeProvider Clock => localPeer.Clock;
    public State State => session.State;
    public ConnectionDirection Direction => session.Direction;

    public ActivitySource? ActivitySource { get; } = activitySource;

    public Activity? Activity { get; } = activity;


    public IEnumerable<IProtocol> SubProtocols => isListener && session.RestrictedProtocols is { } allowed
        ? localPeer.GetProtocolsFor(protocol, isListener).Where(p => p is not ISessionListenerProtocol || allowed.Contains(p.Id))
        : localPeer.GetProtocolsFor(protocol, isListener);

    public string Id { get; } = session.Id;

    protected LocalPeer localPeer = localPeer;
    protected LocalPeer.Session session = session;
    protected ProtocolRef protocol = protocol;
    protected UpgradeOptions? upgradeOptions = upgradeOptions;
    protected virtual bool IsApplicationStream => false;

    public IChannel Upgrade(UpgradeOptions? upgradeOptions = null)
        => localPeer.Upgrade(session, protocol, null, upgradeOptions ?? this.upgradeOptions, isListener, Activity, IsApplicationStream);

    public IChannel Upgrade(IProtocol specificProtocol, UpgradeOptions? upgradeOptions = null)
        => localPeer.Upgrade(session, protocol, specificProtocol, upgradeOptions ?? this.upgradeOptions, isListener, Activity, IsApplicationStream);

    public Task Upgrade(IChannel parentChannel, UpgradeOptions? upgradeOptions = null)
        => localPeer.Upgrade(session, parentChannel, protocol, null, upgradeOptions ?? this.upgradeOptions, isListener, Activity, IsApplicationStream);

    public Task Upgrade(IChannel parentChannel, IProtocol specificProtocol, UpgradeOptions? upgradeOptions = null)
        => localPeer.Upgrade(session, parentChannel, protocol, specificProtocol, upgradeOptions ?? this.upgradeOptions, isListener, Activity, IsApplicationStream);

    public INewConnectionContext CreateConnection()
        => localPeer.CreateConnection(protocol, null, isListener, Activity);

    public INewSessionContext UpgradeToSession()
        => localPeer.UpgradeToSession(session, protocol, isListener, Activity);

    public void ListenerReady(Multiaddress addr)
        => localPeer.ListenerReady(this, addr);

    public void ListenerBound(Multiaddress addr)
        => localPeer.ListenerBound(this, addr);
}
