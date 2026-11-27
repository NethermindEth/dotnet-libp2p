// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

namespace Nethermind.Libp2p.Protocols;

/// <summary>AutoNAT v2 client options.</summary>
public class AutoNatV2ClientSettings
{
    /// <summary>Also probe direct IP listen addresses outside the public candidate ranges, for local networks and tests.</summary>
    public bool AllowPrivateAddresses { get; set; }
}
