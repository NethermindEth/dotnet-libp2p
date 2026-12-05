// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Nethermind.Libp2p.Core.TestsBase;

namespace Nethermind.Libp2p.Core.Tests;

public class ManualTimeProviderTests
{
    [Test]
    public void ZeroPeriodTimerFiresOnlyOnce()
    {
        ManualTimeProvider clock = new();
        int calls = 0;
        TimeSpan dueTime = TimeSpan.FromSeconds(1);

        using ITimer timer = clock.CreateTimer(_ => calls++, null, dueTime, TimeSpan.Zero);

        clock.Advance(dueTime);
        Assert.That(calls, Is.EqualTo(1));

        clock.Advance(dueTime);
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(clock.ActiveTimers, Is.Zero);
    }
}
