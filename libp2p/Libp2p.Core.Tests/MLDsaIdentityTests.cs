// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Google.Protobuf;
using Nethermind.Libp2p.Core.Dto;
using Nethermind.Libp2p.Core.Exceptions;
using NUnit.Framework;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Asn1.X9;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;

namespace Nethermind.Libp2p.Core.Tests;

[TestFixture]
[Parallelizable(scope: ParallelScope.All)]
public class MLDsaIdentityTests
{
    private const string Ed25519Spki =
        "302a300506032b6570032100" + "0000000000000000000000000000000000000000000000000000000000000000";

    private static Identity ReferenceIdentity(string pkcs8 = MLDsaVectors.Pkcs8Seed65) =>
        new(Convert.FromHexString(pkcs8), KeyType.Pkcs8);

    private static ByteString Encode(KeyType type, byte[] data) =>
        new PublicKey { Type = type, Data = ByteString.CopyFrom(data) }.ToByteString();

    [TestCase(MLDsaVectors.Pkcs8Seed44, 1334, MLDsaVectors.PeerId44)]
    [TestCase(MLDsaVectors.Pkcs8Seed65, 1974, MLDsaVectors.PeerId65)]
    [TestCase(MLDsaVectors.Pkcs8Seed87, 2614, MLDsaVectors.PeerId87)]
    public void Test_KeyFromSeed_MatchesGo(string pkcs8, int spkiLength, string peerId)
    {
        Identity identity = ReferenceIdentity(pkcs8);

        Assert.Multiple(() =>
        {
            Assert.That(identity.PrivateKey!.Type, Is.EqualTo(KeyType.Pkcs8));
            Assert.That(identity.PublicKey.Type, Is.EqualTo(KeyType.Pkix));
            Assert.That(identity.PublicKey.Data, Has.Length.EqualTo(spkiLength));
            Assert.That(Convert.ToHexStringLower(identity.PeerId.Bytes), Is.EqualTo(peerId));
        });
    }

    [Test]
    public void Test_PublicKeyProtobuf_UsesPkixKeyType()
    {
        byte[] encoded = ReferenceIdentity().PublicKey.ToByteArray();

        Assert.That(encoded, Has.Length.EqualTo(1979));
        Assert.That(encoded[..3], Is.EqualTo(new byte[] { 0x08, 0x40, 0x12 }));
    }

    [Test]
    public void Test_GeneratedIdentity_IsMLDsa65()
    {
        Identity a = new(keyType: KeyType.Pkcs8);
        Identity b = new(keyType: KeyType.Pkcs8);

        Assert.Multiple(() =>
        {
            Assert.That(a.PrivateKey!.Type, Is.EqualTo(KeyType.Pkcs8));
            Assert.That(a.PrivateKey.Data, Has.Length.EqualTo(54));
            Assert.That(a.PublicKey.Type, Is.EqualTo(KeyType.Pkix));
            Assert.That(a.PublicKey.Data, Has.Length.EqualTo(1974));
            Assert.That(a.PublicKey, Is.Not.EqualTo(b.PublicKey));
            Assert.That(new Identity(a.PrivateKey).PublicKey, Is.EqualTo(a.PublicKey));
        });
    }

    [TestCase(MLDsaVectors.Pkcs8Seed44, 2420)]
    [TestCase(MLDsaVectors.Pkcs8Seed65, 3309)]
    [TestCase(MLDsaVectors.Pkcs8Seed87, 4627)]
    public void Test_SignAndVerify(string pkcs8, int signatureLength)
    {
        Identity identity = ReferenceIdentity(pkcs8);
        byte[] message = "noise-libp2p-static-key:"u8.ToArray();

        byte[] signature = identity.Sign(message);
        Identity verifier = new(identity.PublicKey);

        Assert.Multiple(() =>
        {
            Assert.That(signature, Has.Length.EqualTo(signatureLength));
            Assert.That(verifier.VerifySignature(message, signature), Is.True);
            Assert.That(verifier.VerifySignature("another message"u8.ToArray(), signature), Is.False);
        });
    }

    [Test]
    public void Test_Verify_RejectsDamagedOrWrongLengthSignature()
    {
        Identity identity = ReferenceIdentity();
        byte[] message = "message"u8.ToArray();
        byte[] signature = identity.Sign(message);
        byte[] damaged = [.. signature];
        damaged[10] ^= 0x01;

        Assert.Multiple(() =>
        {
            Assert.That(identity.VerifySignature(message, damaged), Is.False);
            Assert.That(identity.VerifySignature(message, signature[..^1]), Is.False);
            Assert.That(identity.VerifySignature(message, [.. signature, 0]), Is.False);
            Assert.That(identity.VerifySignature(message, []), Is.False);
        });
    }

    [Test]
    public void Test_Verify_AcceptsGoSignature()
    {
        Identity identity = new(ReferenceIdentity().PublicKey);

        Assert.That(
            identity.VerifySignatureOrThrow(MLDsaVectors.SignedMessage, Convert.FromHexString(MLDsaVectors.GoSignature65)),
            Is.True);
    }

    [TestCase(MLDsaVectors.Pkcs8Seed44)]
    [TestCase(MLDsaVectors.Pkcs8Seed65)]
    [TestCase(MLDsaVectors.Pkcs8Seed87)]
    public void Test_Decode_RoundTripsPublicKey(string pkcs8)
    {
        PublicKey publicKey = ReferenceIdentity(pkcs8).PublicKey;

        Assert.That(PublicKeyDecoder.Decode(publicKey.ToByteString()), Is.EqualTo(publicKey));
    }

    [Test]
    public void Test_Decode_RejectsNonCanonicalPublicKey()
    {
        byte[] spki = ReferenceIdentity().PublicKey.Data.ToByteArray();
        // 30 0d 06 09 <oid> 05 00 in place of 30 0b 06 09 <oid>, with the outer
        // length raised by two so the structure stays well formed
        int outer = spki.Length - 4 + 2;
        byte[] withNullParameters =
            [0x30, 0x82, (byte)(outer >> 8), (byte)outer, 0x30, 0x0d, .. spki[6..17], 0x05, 0x00, .. spki[17..]];

        Assert.Multiple(() =>
        {
            Assert.Throws<Libp2pException>(() => PublicKeyDecoder.Decode(Encode(KeyType.Pkix, [.. spki, 0])));
            Assert.Throws<Libp2pException>(() => PublicKeyDecoder.Decode(Encode(KeyType.Pkix, spki[..^1])));
            Assert.Throws<Libp2pException>(() => PublicKeyDecoder.Decode(Encode(KeyType.Pkix, withNullParameters)));
        });
    }

    [Test]
    public void Test_Decode_RejectsOtherAlgorithmsInPkix()
    {
        Assert.Throws<Libp2pException>(
            () => PublicKeyDecoder.Decode(Encode(KeyType.Pkix, Convert.FromHexString(Ed25519Spki))));
    }

    // BouncyCastle computes y^q mod p while it builds a DSA key and does not limit q, so
    // building this one takes seconds. The message shows that the key was never built:
    // y is not in the group, and building it fails on that instead.
    [Test]
    public void Test_Decode_RejectsOversizedDsaKeyBeforeBuildingIt()
    {
        BigInteger p = BigInteger.One.ShiftLeft(16383).SetBit(0);
        BigInteger q = BigInteger.One.ShiftLeft(65536).Subtract(BigInteger.One);
        AlgorithmIdentifier dsa = new(X9ObjectIdentifiers.IdDsa, new DsaParameter(p, q, BigInteger.Two));
        byte[] spki = new SubjectPublicKeyInfo(dsa, new DerInteger(BigInteger.Three)).GetDerEncoded();

        Libp2pException? exception = Assert.Throws<Libp2pException>(
            () => PublicKeyDecoder.Decode(Encode(KeyType.Pkix, spki)));

        Assert.That(exception!.InnerException, Has.Message.EqualTo("The PKIX key type only accepts ML-DSA public keys."));
    }

    [Test]
    public void Test_Decode_RejectsPkcs8AsPublicKeyType()
    {
        byte[] spki = ReferenceIdentity().PublicKey.Data.ToByteArray();

        Assert.Multiple(() =>
        {
            Assert.Throws<Libp2pException>(() => PublicKeyDecoder.Decode(Encode(KeyType.Pkcs8, spki)));
            Assert.Throws<Libp2pException>(() => PublicKeyDecoder.Decode(
                Encode(KeyType.Pkcs8, Convert.FromHexString(MLDsaVectors.Pkcs8Seed65))));
        });
    }

    [Test]
    public void Test_PrivateKey_RejectsNonCanonicalEncodingOrPkixType()
    {
        byte[] pkcs8 = Convert.FromHexString(MLDsaVectors.Pkcs8Seed65);
        byte[] spki = ReferenceIdentity().PublicKey.Data.ToByteArray();

        Assert.Multiple(() =>
        {
            Assert.That(() => new Identity([.. pkcs8, 0], KeyType.Pkcs8), Throws.Exception);
            Assert.That(() => new Identity(pkcs8[..^1], KeyType.Pkcs8), Throws.Exception);
            Assert.That(() => new Identity(pkcs8, KeyType.Pkix), Throws.Exception);
            Assert.That(() => new Identity(spki, KeyType.Pkcs8), Throws.Exception);
        });
    }

    private static IEnumerable<MLDsaParameters> HashMLDsaParameterSets() =>
    [
        MLDsaParameters.ml_dsa_44_with_sha512,
        MLDsaParameters.ml_dsa_65_with_sha512,
        MLDsaParameters.ml_dsa_87_with_sha512,
    ];

    // HashML-DSA has its own OIDs and BouncyCastle reads them into the same key classes,
    // so a canonical HashML-DSA container is well formed but is not a key of this profile.
    [TestCaseSource(nameof(HashMLDsaParameterSets))]
    public void Test_Decode_RejectsHashMLDsaPublicKey(MLDsaParameters parameters)
    {
        MLDsaPrivateKeyParameters key = MLDsaPrivateKeyParameters.FromSeed(parameters, new byte[32]);
        byte[] spki = SubjectPublicKeyInfoFactory.CreateSubjectPublicKeyInfo(key.GetPublicKey()).GetDerEncoded();

        Assert.Throws<Libp2pException>(() => PublicKeyDecoder.Decode(Encode(KeyType.Pkix, spki)));
    }

    [TestCaseSource(nameof(HashMLDsaParameterSets))]
    public void Test_PrivateKey_RejectsHashMLDsa(MLDsaParameters parameters)
    {
        MLDsaPrivateKeyParameters key = MLDsaPrivateKeyParameters.FromSeed(parameters, new byte[32]);
        byte[] pkcs8 = PrivateKeyInfoFactory.CreatePrivateKeyInfo(key).GetDerEncoded();

        Assert.That(() => new Identity(pkcs8, KeyType.Pkcs8), Throws.ArgumentException);
    }

    private static readonly byte[] FormSeed = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];

    private static IEnumerable<TestCaseData> PrivateKeyForms()
    {
        MLDsaParameters[] parameterSets = [MLDsaParameters.ml_dsa_44, MLDsaParameters.ml_dsa_65, MLDsaParameters.ml_dsa_87];
        MLDsaPrivateKeyParameters.Format[] formats =
        [
            MLDsaPrivateKeyParameters.Format.SeedOnly,
            MLDsaPrivateKeyParameters.Format.EncodingOnly,
            MLDsaPrivateKeyParameters.Format.SeedAndEncoding,
        ];
        foreach (MLDsaParameters parameters in parameterSets)
        {
            foreach (MLDsaPrivateKeyParameters.Format format in formats)
            {
                yield return new TestCaseData(parameters, format).SetArgDisplayNames(parameters.Name, format.ToString());
            }
        }
    }

    // RFC 9881 gives one private key three well-formed containers: the seed, the expanded
    // key, or both. BouncyCastle reads all three and writes each back in the form it came
    // in, so only the form itself tells them apart.
    [TestCaseSource(nameof(PrivateKeyForms))]
    public void Test_PrivateKey_AcceptsOnlyTheSeedOnlyForm(MLDsaParameters parameters, MLDsaPrivateKeyParameters.Format format)
    {
        MLDsaPrivateKeyParameters key = MLDsaPrivateKeyParameters.FromSeed(parameters, FormSeed);
        byte[] spki = SubjectPublicKeyInfoFactory.CreateSubjectPublicKeyInfo(key.GetPublicKey()).GetDerEncoded();
        byte[] pkcs8 = PrivateKeyInfoFactory.CreatePrivateKeyInfo(key.WithPreferredFormat(format)).GetDerEncoded();

        // the input is a container the library itself accepts, in the form under test
        MLDsaPrivateKeyParameters parsed = (MLDsaPrivateKeyParameters)PrivateKeyFactory.CreateKey(pkcs8);
        Assert.That(parsed.PreferredFormat, Is.EqualTo(format));

        if (format == MLDsaPrivateKeyParameters.Format.SeedOnly)
        {
            Identity identity = new(pkcs8, KeyType.Pkcs8);

            Assert.That(identity.PublicKey.Data.ToByteArray(), Is.EqualTo(spki));
        }
        else
        {
            Assert.That(() => new Identity(pkcs8, KeyType.Pkcs8),
                Throws.ArgumentException.With.Message.Contains("seed-only"));
        }
    }
}
