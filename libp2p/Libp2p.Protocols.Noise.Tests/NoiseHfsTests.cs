// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Security.Cryptography;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Exceptions;
using Nethermind.Libp2p.Core.TestsBase;
using Nethermind.Libp2p.Protocols.Noise.Hfs;
using Noise;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Libp2p.Protocols.Noise.Tests;

public class NoiseHfsTests
{
    private const int FirstMessageSize = 1216;
    private const int SecondMessageSize = 1200;

    /// <remarks>
    /// The five vectors that the js and py implementations also run:
    /// https://github.com/paschal533/pq-noise-artifacts/blob/main/vectors/pqc-test-vectors.json.
    /// Every secret is one repeated byte counted from the base, and the payloads are empty. The handshake
    /// hash covers all bytes of the first two messages, so matching it pins them too.
    /// </remarks>
    [TestCase(0x10,
        "ecee945a65a96f34fdaf116d3c70727852b0a25eb350bf72bb088f21cb374ba50c973fdc4ea63d2065ac9ff9fb347f0700dcf7ec3bb3a3c01f84290c6d8931aa",
        "b5a3c9854777aa5dad0a633c769bcc6662713f20f14e0371e4bfd253e1869eef",
        "0a825d67cbf14170dcccf6f5c54d50f46a9a23541122654f5bec41ef0a5657e5",
        "f8546817671a440fd8df45b26fd6b45ebbf39e4207455ca12bc6d56ac0b35ebc")]
    [TestCase(0x20,
        "ddacbb789c886b769fb3db311cfe929ed25301dc766b5a8ca04583fc8cd0d5bc54cc56deb3d300e63e3534b46f54540ce41cea986171a331ab145e78ae88a207",
        "50e755712c5868f17eff3cb04fce684b6401fc59fa491f16c18af1f8d69fdf5d",
        "aa143be94bcfb2ebb59fd99e0f1c71cae2d4754ca3fe0e7b898e0a7ddda5ea6c",
        "fb1f9bc96bdba7cd9c437a573944abafbfcda24bc474a9495d23645db7db393d")]
    [TestCase(0x30,
        "18a1136e9091913127f71ffcdba858fdb0cb1efaf2645b01a39f809f50ec2ef2319dea8c7f6b27976cd11d2f6cc460d1216fbc2920a22888996d32fba80bc9a0",
        "1c7ed2de225611fde19364a9185cba5b3a57253af0ae6200f289527b6c4484db",
        "42922fb7bab1dde089f464e9bc525f99f272447f0e9a7948bcd8ba929d5cc4da",
        "3cacd98adce72d5fe65927e8df29d394c76c566b7619f696a038d0ad833b64cd")]
    [TestCase(0x40,
        "d3c0eab4a7092c4535043ab9bdd72348d4ec104bc46f5aee873148851bb3c56784efa96639e0cf4689fcee771dd5f4fa2ab49f0450e68661bf2512295cec66f6",
        "770351da42cebf58ba52b9a49d7c991dd870c42130fe2e41ef499f8547237c26",
        "4dc6ea657c1179d9cd83adfa2ad004e5b808682d531b72ee6b1548c4c584eb19",
        "2097e5211c3d8e0edaa9be75542691cb5681276ba2ef0995a9e85b7e23fff4bc")]
    [TestCase(0x50,
        "0167a61322a57abf26861150071f9b88bf44ad17520285b8be35c495d9ee6f56bbd0b2c0f6f9a83b532a0b6a18849ba5a2394fa5419c75062f2e8542bc436865",
        "1a4caf599d82b7de6605d8f20745e05067fa4f0d6ee755bc1382775b6e3890e4",
        "79552abe46606dbbd83160a07c7be1ef18416c0d232139d49e123ef421ebd2ac",
        "f87b71e7a2c37470959b6a4baa762c82458fa011446ea1ed50047ca8de58e883")]
    public void MatchesSharedVectors(int seed, string lastMessage, string handshakeHash, string initiatorKey, string responderKey)
    {
        using HfsHandshakeState initiator = Seeded(true, seed + 1, seed + 3, seed + 5);
        using HfsHandshakeState responder = Seeded(false, seed + 2, seed + 4, seed + 6);

        byte[] first = Exchange(initiator, responder, out _, out _, out _);
        byte[] second = Exchange(responder, initiator, out _, out _, out _);
        byte[] third = Exchange(initiator, responder, out byte[] hash, out Transport initiatorTransport, out Transport responderTransport);

        using (initiatorTransport)
        using (responderTransport)
        {
            Assert.That(first, Has.Length.EqualTo(FirstMessageSize));
            Assert.That(second, Has.Length.EqualTo(SecondMessageSize));
            Assert.That(Convert.ToHexStringLower(third), Is.EqualTo(lastMessage));
            Assert.That(Convert.ToHexStringLower(hash), Is.EqualTo(handshakeHash));
            Assert.That(Write(initiatorTransport), Is.EqualTo(EncryptFirstRecord(initiatorKey)));
            Assert.That(Write(responderTransport), Is.EqualTo(EncryptFirstRecord(responderKey)));
        }
    }

    [Test]
    public void TransportCarriesDataBothWaysInOrder()
    {
        (Transport initiator, Transport responder) = Connect();
        using (initiator)
        using (responder)
        {
            byte[] largest = RandomNumberGenerator.GetBytes(Protocol.MaxMessageLength - 16);
            foreach ((Transport from, Transport to) in new[] { (initiator, responder), (responder, initiator), (initiator, responder) })
            {
                byte[] record = new byte[Protocol.MaxMessageLength];
                byte[] read = new byte[largest.Length];
                Assert.That(from.WriteMessage(largest, record), Is.EqualTo(record.Length));
                Assert.That(to.ReadMessage(record, read), Is.EqualTo(read.Length));
                Assert.That(read, Is.EqualTo(largest));
                Assert.Throws<CryptographicException>(() => to.ReadMessage(record, read), "A replayed record must not decrypt.");
            }
        }
    }

    [TestCase(0)]
    [TestCase(FirstMessageSize - 1)]
    [TestCase(FirstMessageSize + 1)]
    [TestCase(Protocol.MaxMessageLength)]
    public void RejectsFirstMessageOfAnotherSize(int length)
    {
        using HfsHandshakeState initiator = New(true);
        using HfsHandshakeState responder = New(false);
        byte[] message = Write(initiator);
        Array.Resize(ref message, length);
        Assert.Throws<Libp2pException>(() => responder.ReadMessage(message, new byte[length]));
    }

    /// <remarks>FIPS 203 requires rejecting an encapsulation key with a coefficient that is not below the modulus.</remarks>
    [Test]
    public void RejectsInvalidKemPublicKey()
    {
        using HfsHandshakeState initiator = New(true);
        using HfsHandshakeState responder = New(false);
        byte[] message = Write(initiator);
        message[32] = 0xff;
        message[33] |= 0x0f;
        responder.ReadMessage(message, new byte[message.Length]);
        Assert.Throws<CryptographicException>(() => Write(responder));
        Assert.Throws<InvalidOperationException>(() => Write(responder), "A failed handshake must not go on.");
    }

    [TestCase(true)]
    [TestCase(false)]
    public void RejectsLowOrderEphemeralKey(bool sentByInitiator)
    {
        using HfsHandshakeState initiator = New(true);
        using HfsHandshakeState responder = New(false);
        byte[] message = Write(initiator);
        if (sentByInitiator)
        {
            message.AsSpan(0, 32).Clear();
            responder.ReadMessage(message, new byte[message.Length]);
            Assert.That(() => Write(responder), Throws.TypeOf<CryptographicException>().With.Message.Contains("low order"));
            return;
        }

        responder.ReadMessage(message, new byte[message.Length]);
        message = Write(responder);
        message.AsSpan(0, 32).Clear();
        Assert.That(() => initiator.ReadMessage(message, new byte[message.Length]), Throws.TypeOf<CryptographicException>().With.Message.Contains("low order"));
    }

    [TestCase(0, TestName = "RejectsTamperedSecondMessage(ephemeral key)")]
    [TestCase(32, TestName = "RejectsTamperedSecondMessage(KEM ciphertext)")]
    [TestCase(32 + 1088, TestName = "RejectsTamperedSecondMessage(KEM ciphertext tag)")]
    [TestCase(32 + 1104, TestName = "RejectsTamperedSecondMessage(static key)")]
    [TestCase(32 + 1104 + 48, TestName = "RejectsTamperedSecondMessage(payload)")]
    public void RejectsTamperedSecondMessage(int offset)
    {
        using HfsHandshakeState initiator = New(true);
        using HfsHandshakeState responder = New(false);
        Exchange(initiator, responder, out _, out _, out _);
        byte[] message = Write(responder);
        message[offset] ^= 1;
        Assert.Throws<CryptographicException>(() => initiator.ReadMessage(message, new byte[message.Length]));
        Assert.Throws<InvalidOperationException>(() => Write(initiator), "A failed handshake must not go on.");
    }

    [Test]
    public void RejectsTruncatedMessages([Values(0, 31, 32, 32 + 1103, 32 + 1104 + 47, SecondMessageSize - 1)] int secondLength,
        [Values(0, 47, 63)] int thirdLength)
    {
        using HfsHandshakeState initiator = New(true);
        using HfsHandshakeState responder = New(false);
        Exchange(initiator, responder, out _, out _, out _);
        byte[] second = Write(responder);
        using HfsHandshakeState truncatedInitiator = New(true);
        Write(truncatedInitiator);
        Assert.That(() => truncatedInitiator.ReadMessage(second.AsSpan(0, secondLength), new byte[second.Length]),
            Throws.TypeOf<Libp2pException>().Or.TypeOf<CryptographicException>());

        initiator.ReadMessage(second, new byte[second.Length]);
        byte[] third = Write(initiator);
        Assert.Throws<Libp2pException>(() => responder.ReadMessage(third.AsSpan(0, thirdLength), new byte[third.Length]));
    }

    /// <remarks>The handshake object lives as long as the connection, so its secrets must not.</remarks>
    [TestCase(true)]
    [TestCase(false)]
    public void CompletedHandshakeKeepsNoSecrets(bool initiatorSide)
    {
        using HfsHandshakeState initiator = New(true);
        using HfsHandshakeState responder = New(false);
        HfsHandshakeState subject = initiatorSide ? initiator : responder;
        Assert.That(LiveSecrets(subject), Is.Not.Empty);
        Exchange(initiator, responder, out _, out _, out _);
        Exchange(responder, initiator, out _, out _, out _);
        Exchange(initiator, responder, out _, out Transport initiatorTransport, out Transport responderTransport);
        using (initiatorTransport)
        using (responderTransport)
        {
            Assert.That(LiveSecrets(subject), Is.Empty);
            Assert.That(subject.RemoteStaticPublicKey.Length, Is.EqualTo(32));
        }
    }

    [Test]
    public void CipherRefusesToReuseNonceOrRunDisposed()
    {
        byte[] record = new byte[3 + 16];
        CipherState cipher = new(Repeat(1), ulong.MaxValue - 1);
        cipher.Encrypt([], [1, 2, 3], record);
        Assert.Throws<CryptographicException>(() => cipher.Encrypt([], [1, 2, 3], record));

        (Transport initiator, Transport responder) = Connect();
        initiator.Dispose();
        responder.Dispose();
        Assert.Throws<CryptographicException>(() => Write(initiator));
        Assert.Throws<CryptographicException>(() => responder.ReadMessage(record, new byte[3]));
    }

    [Test]
    public void EnforcesTurnsAndKeepsPayloadOutOfFirstMessage()
    {
        using HfsHandshakeState initiator = New(true);
        using HfsHandshakeState responder = New(false);
        Assert.Throws<InvalidOperationException>(() => Write(responder));
        Assert.Throws<InvalidOperationException>(() => initiator.ReadMessage(new byte[FirstMessageSize], new byte[FirstMessageSize]));
        Assert.Throws<ArgumentException>(() => initiator.WriteMessage([1], new byte[Protocol.MaxMessageLength]));
        Assert.That(responder.RemoteStaticPublicKey.IsEmpty, Is.True);
    }

    /// <remarks>Both peers run the protocols without negotiation, so only the handshakes can tell them apart.</remarks>
    [TestCase(true)]
    [TestCase(false)]
    public async Task HybridAndClassicalHandshakesDoNotMix(bool hybridDials)
    {
        TestChannel channel = new();
        IConnectionContext dialerContext = Context(1, 2);
        IConnectionContext listenerContext = Context(2, 1);
        IConnectionProtocol dialer = hybridDials ? new NoiseHfsProtocol() : new NoiseProtocol();
        IConnectionProtocol listener = hybridDials ? new NoiseProtocol() : new NoiseHfsProtocol();
        Task listen = listener.ListenAsync(channel, listenerContext);
        Task dial = dialer.DialAsync(channel.Reverse(), dialerContext);

        Assert.CatchAsync(async () => await (await Task.WhenAny(listen, dial)).WaitAsync(TimeSpan.FromSeconds(10)));
        await channel.CloseAsync();
        await Task.WhenAll(listen, dial).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _ = dialerContext.DidNotReceiveWithAnyArgs().Upgrade(default(UpgradeOptions));
        _ = listenerContext.DidNotReceiveWithAnyArgs().Upgrade(default(UpgradeOptions));
    }

    /// <summary>Names the private byte arrays, nested ones included, that are neither public values nor erased.</summary>
    private static string[] LiveSecrets(object state) => [.. state.GetType()
        .GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
        .SelectMany(field => field.GetValue(state) switch
        {
            byte[] bytes when field.Name is not ("_staticPublic" or "_remoteStatic" or "_remoteEphemeral" or "_remoteKemPublicKey" or "_hash")
                && bytes.AsSpan().ContainsAnyExcept((byte)0) => [field.Name],
            SymmetricState or CipherState => LiveSecrets(field.GetValue(state)!),
            _ => Array.Empty<string>(),
        })];

    private static IConnectionContext Context(int local, int remote)
    {
        IConnectionContext context = Substitute.For<IConnectionContext>();
        context.Peer.Identity.Returns(TestPeers.Identity(local));
        context.State.Returns(new State { RemoteAddress = $"/ip4/127.0.0.1/tcp/0/p2p/{TestPeers.PeerId(remote)}" });
        return context;
    }

    private static HfsHandshakeState New(bool initiator)
    {
        using KeyPair key = KeyPair.Generate();
        return new(initiator, key);
    }

    private static HfsHandshakeState Seeded(bool initiator, int staticKey, int ephemeral, int kem)
    {
        byte[] publicKey = new byte[32];
        Sodium.X25519PublicKey(Repeat(staticKey), publicKey);
        return new(initiator, Repeat(staticKey), publicKey, destination => destination.Fill((byte)ephemeral), destination => destination.Fill((byte)kem));
    }

    private static byte[] Repeat(int value) => [.. Enumerable.Repeat((byte)value, 32)];

    private static byte[] Write(HandshakeState handshake)
    {
        byte[] buffer = new byte[Protocol.MaxMessageLength];
        return buffer[..handshake.WriteMessage(default, buffer).BytesWritten];
    }

    private static byte[] Exchange(HandshakeState from, HandshakeState to, out byte[] hash, out Transport fromTransport, out Transport toTransport)
    {
        byte[] buffer = new byte[Protocol.MaxMessageLength];
        (int length, hash, fromTransport) = from.WriteMessage(default, buffer);
        (int payload, byte[] remoteHash, toTransport) = to.ReadMessage(buffer.AsSpan(0, length), new byte[Protocol.MaxMessageLength]);
        Assert.That(payload, Is.Zero);
        Assert.That(remoteHash, Is.EqualTo(hash));
        return buffer[..length];
    }

    private static (Transport Initiator, Transport Responder) Connect()
    {
        using HfsHandshakeState initiator = New(true);
        using HfsHandshakeState responder = New(false);
        Exchange(initiator, responder, out _, out _, out _);
        Exchange(responder, initiator, out _, out _, out _);
        Exchange(initiator, responder, out _, out Transport initiatorTransport, out Transport responderTransport);
        return (initiatorTransport, responderTransport);
    }

    private static byte[] Write(Transport transport)
    {
        byte[] record = new byte[3 + 16];
        transport.WriteMessage([1, 2, 3], record);
        return record;
    }

    /// <summary>The first transport record under a vector's key, from an implementation independent of libsodium.</summary>
    private static byte[] EncryptFirstRecord(string key)
    {
        Org.BouncyCastle.Crypto.Modes.ChaCha20Poly1305 cipher = new();
        cipher.Init(true, new Org.BouncyCastle.Crypto.Parameters.ParametersWithIV(
            new Org.BouncyCastle.Crypto.Parameters.KeyParameter(Convert.FromHexString(key)), new byte[12]));
        byte[] record = new byte[3 + 16];
        int written = cipher.ProcessBytes([1, 2, 3], 0, 3, record, 0);
        cipher.DoFinal(record, written);
        return record;
    }
}
