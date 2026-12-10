// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Google.Protobuf;
using Libp2p.Protocols.KadDht.Storage;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Dto;
using Nethermind.Libp2P.Protocols.KadDht.Dto;
using NUnit.Framework;

namespace Nethermind.Libp2p.Protocols.KadDht.Tests;

public class MLDsaRecordTests
{
    // https://specs.ipfs.tech/ipns/ipns-record/#record-size-limit
    private const int MaxIpnsRecordSize = 10 * 1024;

    // Seed-only PKCS#8 of the seed 00..1f: the three encodings differ in the last byte of the OID.
    private const string Pkcs8Prefix = "3034020100300b060960864801650304031";
    private const string Pkcs8Suffix = "04228020000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f";

    private static Identity MLDsaIdentity(int parameterSet) =>
        new(Convert.FromHexString(Pkcs8Prefix + parameterSet + Pkcs8Suffix), KeyType.Pkcs8);

    private static byte[] PublicKeyRecordKey(Identity identity) =>
        [.. PublicKeyRecordValidator.Prefix, .. identity.PeerId.Bytes];

    private static byte[] IpnsRecord(Identity identity) =>
        IpnsRecordHelper.CreateSignedRecord(identity, "/ipfs/QmTest123", 1, DateTimeOffset.UtcNow.AddHours(1));

    [Test]
    public void PublicKeyRecordOfAnMLDsaPeer_IsValid()
    {
        Identity identity = new(keyType: KeyType.Pkcs8);

        bool valid = PublicKeyRecordValidator.Instance.Validate(PublicKeyRecordKey(identity), identity.PublicKey.ToByteArray());

        Assert.That(valid, Is.True);
    }

    [Test]
    public void PublicKeyRecordUnderAnotherPeersKey_IsRejected()
    {
        Identity identity = new(keyType: KeyType.Pkcs8);
        Identity other = new(keyType: KeyType.Pkcs8);

        bool valid = PublicKeyRecordValidator.Instance.Validate(PublicKeyRecordKey(other), identity.PublicKey.ToByteArray());

        Assert.That(valid, Is.False);
    }

    // key protobuf + one signature, for ML-DSA-44, 65 and 87
    [TestCase(1, 1339 + 2420)]
    [TestCase(2, 1979 + 3309)]
    [TestCase(3, 2619 + 4627)]
    public void IpnsRecordSignedWithMLDsa_IsValid_AndUnderTheSizeLimit(int parameterSet, int keyAndSignature)
    {
        Identity identity = MLDsaIdentity(parameterSet);
        byte[] record = IpnsRecord(identity);

        bool valid = IpnsRecordValidator.Instance.Validate(IpnsRecordHelper.BuildIpnsKey(identity.PeerId), record);

        Assert.That(valid, Is.True);
        Assert.That(record.Length, Is.GreaterThan(keyAndSignature).And.LessThan(MaxIpnsRecordSize));
    }

    [Test]
    public void IpnsRecordSignedWithMLDsa_HasNoLegacySignature()
    {
        IpnsEntry entry = IpnsEntry.Parser.ParseFrom(IpnsRecord(MLDsaIdentity(2)));

        Assert.That(entry.HasSignatureV1, Is.False);
        Assert.That(entry.SignatureV2, Has.Length.EqualTo(3309));
    }

    [Test]
    public void IpnsRecordSignedWithEd25519_KeepsTheLegacySignature()
    {
        IpnsEntry entry = IpnsEntry.Parser.ParseFrom(IpnsRecord(new Identity()));

        Assert.That(entry.HasSignatureV1, Is.True);
    }

    [Test]
    public void IpnsRecordUnderAnotherPeersName_IsRejected()
    {
        Identity identity = new(keyType: KeyType.Pkcs8);
        Identity other = new(keyType: KeyType.Pkcs8);

        bool valid = IpnsRecordValidator.Instance.Validate(IpnsRecordHelper.BuildIpnsKey(other.PeerId), IpnsRecord(identity));

        Assert.That(valid, Is.False);
    }
}
