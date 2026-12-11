// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Dto;
using PublicKey = Nethermind.Libp2p.Core.Dto.PublicKey;

namespace Nethermind.Libp2p.Protocols.Quic.Tests;

public class MLDsaCertificateTests
{
    private static X509Certificate2 CertificateFor(Identity identity)
    {
        using ECDsa sessionKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return CertificateHelper.CertificateFromIdentity(sessionKey, identity);
    }

    [Test]
    public void CertificateOfAnMLDsaIdentity_IsValidForItsPeerId()
    {
        Identity identity = new(keyType: KeyType.Pkcs8);
        using X509Certificate2 certificate = CertificateFor(identity);

        // through the wire form, as a remote peer would see it
        using X509Certificate2 received = X509CertificateLoader.LoadCertificate(certificate.RawData);

        Assert.That(CertificateHelper.ValidateCertificate(received, identity.PeerId.ToString()), Is.True);
        PublicKey? key = CertificateHelper.ExtractPublicKey(received, out byte[]? signature);
        Assert.That(key?.Type, Is.EqualTo(KeyType.Pkix));
        Assert.That(signature, Has.Length.EqualTo(3309));
    }

    [Test]
    public void CertificateOfAnMLDsaIdentity_IsRejectedForAnotherPeerId()
    {
        Identity identity = new(keyType: KeyType.Pkcs8);
        Identity other = new(keyType: KeyType.Pkcs8);
        using X509Certificate2 certificate = CertificateFor(identity);

        Assert.That(CertificateHelper.ValidateCertificate(certificate, other.PeerId.ToString()), Is.False);
    }

    [Test]
    public void CertificateOfAnMLDsaIdentity_IsAbout5KbLargerThanEd25519()
    {
        using X509Certificate2 mldsa = CertificateFor(new Identity(keyType: KeyType.Pkcs8));
        using X509Certificate2 ed25519 = CertificateFor(new Identity());

        // 1,979 - 36 bytes of key, 3,309 - 64 bytes of signature, plus DER lengths.
        // The ECDSA signature on each certificate varies by a few bytes.
        Assert.That(mldsa.RawData.Length - ed25519.RawData.Length, Is.InRange(5180, 5215));
    }
}
