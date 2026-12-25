// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.AutoNat;

namespace Nethermind.Libp2p.Protocols;

public static class AutoNatExtensions
{
    /// <summary>
    /// Adds the AutoNAT v2 server, which dials back from a private peer, and the <see cref="AutoNatClient"/> peer service
    /// with its dial-back handler. Register <see cref="AutoNatV2ServerSettings"/>, <see cref="AutoNatV2ClientSettings"/> or
    /// an <see cref="IdentifyRefusalGrace"/> (five seconds by default) to change their defaults.
    /// </summary>
    public static ILibp2pPeerFactoryBuilder WithAutoNat(this ILibp2pPeerFactoryBuilder builder)
    {
        if (builder is not IPeerServiceBuilder services || builder is not IProtocolFactoryBuilder protocols)
        {
            throw new NotSupportedException("WithAutoNat() needs a builder that supports peer services.");
        }

        services.AddPeerService<AutoNatClient>((peer, sp) => new AutoNatClient(peer, sp.GetService<AutoNatV2ClientSettings>(), sp.GetService<ILoggerFactory>(), sp.GetService<TimeProvider>()));
        // Lets a server dial back with the identity it took the request on; the client service owns it.
        services.AddPeerService<IRestrictedConnectionAdmission>((peer, _) => ((IPeerServices)peer).GetPeerService<AutoNatClient>()!, ownsInstance: false);
        // go-libp2p dials back from a host without Identify, and may send the nonce after refusing it.
        services.AddPeerService((_, sp) => sp.GetService<IdentifyRefusalGrace>() ?? new IdentifyRefusalGrace(TimeSpan.FromSeconds(5)));
        // Same inbound stream allowance as the built-in protocols.
        protocols.AddProtocolFactory(sp =>
        {
            ILoggerFactory? loggerFactory = sp.GetService<ILoggerFactory>();
            TimeProvider? timeProvider = sp.GetService<TimeProvider>();
            AutoNatDialer dialer = new(sp.GetRequiredService<IProtocolStackSettings>(), loggerFactory, timeProvider);
            return new ProtocolRef(new AutoNatV2ServerProtocol(dialer, sp.GetService<AutoNatV2ServerSettings>(), loggerFactory, timeProvider), inboundLimit: new InboundStreamLimit(512, 64));
        });
        protocols.AddProtocolFactory(sp => new ProtocolRef(new AutoNatV2DialBackProtocol(sp.GetService<TimeProvider>()), inboundLimit: new InboundStreamLimit(512, 64)));
        return builder;
    }
}
