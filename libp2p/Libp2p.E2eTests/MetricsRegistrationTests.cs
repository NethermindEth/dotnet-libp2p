// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Nethermind.Libp2p.Core.Metrics;
using Nethermind.Libp2p.OpenTelemetry;
using NUnit.Framework;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using System.Diagnostics.Metrics;

namespace Libp2p.E2eTests;

public class MetricsRegistrationTests
{
    [Test]
    public void MetricsProvidersHaveIndependentResourcesAndLifetimes()
    {
        using Meter meter = new(Libp2pMetrics.MeterName);
        int observations = 0;
        // Use the callback to observe collection independently of the exporter result.
        meter.CreateObservableGauge<int>("libp2p.test.metrics.registration", () =>
        {
            Interlocked.Increment(ref observations);
            return Array.Empty<Measurement<int>>();
        });

        using ServiceProvider first = new ServiceCollection().AddMetrics("node-a").BuildServiceProvider();
        using ServiceProvider second = new ServiceCollection().AddMetrics("node-b").BuildServiceProvider();
        MeterProvider firstMetrics = first.GetRequiredService<MeterProvider>();
        MeterProvider secondMetrics = second.GetRequiredService<MeterProvider>();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstMetrics, Is.Not.SameAs(secondMetrics));
            Assert.That(firstMetrics.GetResource().Attributes, Does.Contain(new KeyValuePair<string, object>("service.name", "node-a")));
            Assert.That(secondMetrics.GetResource().Attributes, Does.Contain(new KeyValuePair<string, object>("service.name", "node-b")));
        }

        firstMetrics.ForceFlush();
        Assert.That(Volatile.Read(ref observations), Is.GreaterThan(0));

        first.Dispose();
        int observationsAfterDisposal = Volatile.Read(ref observations);

        firstMetrics.ForceFlush();
        Assert.That(Volatile.Read(ref observations), Is.EqualTo(observationsAfterDisposal));

        secondMetrics.ForceFlush();
        Assert.That(Volatile.Read(ref observations), Is.GreaterThan(observationsAfterDisposal));
    }
}
