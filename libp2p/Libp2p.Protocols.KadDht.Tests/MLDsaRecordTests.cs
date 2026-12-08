// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Google.Protobuf;
using Libp2p.Protocols.KadDht.Storage;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Dto;
using NUnit.Framework;

namespace Nethermind.Libp2p.Protocols.KadDht.Tests;

public class MLDsaRecordTests
{
    private const int MaxIpnsRecordSize = 10 * 1024;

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

    [Test]
    public void IpnsRecordSignedWithMLDsa_IsValid_AndUnderTheSizeLimit()
    {
        Identity identity = new(keyType: KeyType.Pkcs8);
        byte[] record = IpnsRecord(identity);

        bool valid = IpnsRecordValidator.Instance.Validate(IpnsRecordHelper.BuildIpnsKey(identity.PeerId), record);

        Assert.That(valid, Is.True);
        Assert.That(record.Length, Is.GreaterThan(5288).And.LessThan(MaxIpnsRecordSize));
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
