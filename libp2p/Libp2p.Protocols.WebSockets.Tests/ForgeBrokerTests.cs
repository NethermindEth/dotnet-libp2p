// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using DnsClient;
using DnsClient.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nethermind.Libp2p;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.AutoTls;
using Nethermind.Libp2p.Protocols.AutoTls.Internal;
using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;

namespace Libp2p.Protocols.WebSockets.Tests;

public class ForgeBrokerTests
{
    [Test, Explicit("Requires a local p2p-forge broker. See the AutoTLS README.")]
    public async Task BrokerAuthenticatesAndDialsTheListeningPeer()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await using ServiceProvider services = new ServiceCollection().AddLibp2p().BuildServiceProvider();
        await using ILocalPeer peer = services.GetRequiredService<IPeerFactory>().Create();
        await peer.StartListenAsync(["/ip4/127.0.0.1/tcp/0"], deadline.Token);

        using HttpClient http = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        P2pForgeClient broker = new(http, Options.Create(new AutoTlsOptions
        {
            ForgeRegistrationEndpoint = "http://localhost/v1/_acme-challenge",
        }));
        string challenge = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        await broker.SubmitChallengeAsync(peer.Identity, challenge, peer.ListenAddressesSnapshot, deadline.Token);

        // The broker publishes only after authenticating the request and dialing back the peer.
        LookupClient dns = new(new IPEndPoint(IPAddress.Loopback, 5354));
        string name = $"_acme-challenge.{AutoTlsDomain.GetPeerDomain(peer.Identity.PeerId)}.";
        IDnsQueryResponse answer = await dns.QueryAsync(name, QueryType.TXT, cancellationToken: deadline.Token);
        Assert.That(answer.Answers.TxtRecords().SelectMany(record => record.Text), Is.EqualTo(new[] { challenge }));
    }
}
