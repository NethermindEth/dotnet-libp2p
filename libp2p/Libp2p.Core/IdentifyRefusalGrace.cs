// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

namespace Nethermind.Libp2p.Core;

/// <summary>
/// A peer service: how long a peer that identifies every new session keeps an inbound one whose remote refuses
/// Identify, so the streams that remote opened can finish, as an AutoNAT v2 dial back does. The session still fails:
/// it closes when the remote closes it or the period ends, and is never reported connected.
/// </summary>
public sealed record IdentifyRefusalGrace(TimeSpan Period);
