// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.Nist;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;

namespace Nethermind.Libp2p.Core;

/// <summary>
/// ML-DSA (FIPS 204) keys in the encodings of RFC 9881: a DER SubjectPublicKeyInfo
/// for the public key and a DER OneAsymmetricKey holding the 32 byte seed for the
/// private key. Encoding, key generation and signing are BouncyCastle's.
/// </summary>
/// <remarks>
/// A peer ID is the hash of the encoded public key, so one key must have exactly
/// one encoding. Parsing re-encodes what was read and rejects the input unless
/// the bytes are identical. A private key is also refused in the other two forms
/// of RFC 9881 (expanded key, or seed and expanded key), which re-encode to
/// themselves. Experimental: the libp2p specification for these key types is not
/// final.
/// </remarks>
internal static class MLDsaKeys
{
    private static readonly MLDsaParameters DefaultParameters = MLDsaParameters.ml_dsa_65;

    private static readonly DerObjectIdentifier[] Algorithms =
        [NistObjectIdentifiers.id_ml_dsa_44, NistObjectIdentifiers.id_ml_dsa_65, NistObjectIdentifiers.id_ml_dsa_87];

    private static readonly (MLDsaParameters Parameters, int SignatureLength)[] ParameterSets =
    [
        (MLDsaParameters.ml_dsa_44, 2420),
        (MLDsaParameters.ml_dsa_65, 3309),
        (MLDsaParameters.ml_dsa_87, 4627),
    ];

    /// <summary>Generate an ML-DSA-65 private key as a OneAsymmetricKey.</summary>
    public static byte[] GeneratePrivateKey()
    {
        byte[] seed = new byte[32];
        try
        {
            new SecureRandom().NextBytes(seed);
            return Encode(MLDsaPrivateKeyParameters.FromSeed(DefaultParameters, seed));
        }
        finally
        {
            Array.Clear(seed);
        }
    }

    /// <summary>The SubjectPublicKeyInfo of the key in a OneAsymmetricKey.</summary>
    public static byte[] GetPublicKey(ReadOnlySpan<byte> pkcs8) => Encode(ParsePrivateKey(pkcs8).GetPublicKey());

    /// <summary>Sign the message itself (pure ML-DSA, randomized) with an empty context string.</summary>
    public static byte[] Sign(ReadOnlySpan<byte> pkcs8, byte[] message)
    {
        MLDsaPrivateKeyParameters privateKey = ParsePrivateKey(pkcs8);
        MLDsaSigner signer = new(privateKey.Parameters, deterministic: false);
        signer.Init(true, privateKey);
        signer.BlockUpdate(message, 0, message.Length);
        return signer.GenerateSignature();
    }

    public static bool Verify(ReadOnlySpan<byte> spki, byte[] message, byte[] signature)
    {
        MLDsaPublicKeyParameters publicKey = ParsePublicKey(spki);
        // a signature of any other length cannot be valid
        if (signature.Length != SignatureLength(publicKey.Parameters))
        {
            return false;
        }

        MLDsaSigner verifier = new(publicKey.Parameters, deterministic: false);
        verifier.Init(false, publicKey);
        verifier.BlockUpdate(message, 0, message.Length);
        return verifier.VerifySignature(signature);
    }

    /// <summary>Parse a SubjectPublicKeyInfo, accepting only the canonical encoding of an ML-DSA key.</summary>
    /// <exception cref="ArgumentException">The bytes are anything else.</exception>
    public static MLDsaPublicKeyParameters ParsePublicKey(ReadOnlySpan<byte> spki)
    {
        byte[] bytes = spki.ToArray();
        SubjectPublicKeyInfo info;
        try
        {
            info = SubjectPublicKeyInfo.GetInstance(bytes);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            throw new ArgumentException("Not a DER SubjectPublicKeyInfo.", e);
        }

        // Checked before the key is built: the factory builds every key type it knows,
        // and for DSA that is an exponentiation as long as the sender likes.
        if (!Algorithms.Contains(info.Algorithm.Algorithm))
        {
            throw new ArgumentException("The PKIX key type only accepts ML-DSA public keys.");
        }

        MLDsaPublicKeyParameters publicKey;
        try
        {
            publicKey = (MLDsaPublicKeyParameters)PublicKeyFactory.CreateKey(info);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            throw new ArgumentException("Not a valid ML-DSA public key.", e);
        }
        if (!Encode(publicKey).AsSpan().SequenceEqual(bytes))
        {
            throw new ArgumentException("Not the canonical encoding of an ML-DSA public key.");
        }
        return publicKey;
    }

    /// <summary>Parse a OneAsymmetricKey, accepting only the seed-only encoding of an ML-DSA key.</summary>
    /// <exception cref="ArgumentException">The bytes are anything else.</exception>
    public static MLDsaPrivateKeyParameters ParsePrivateKey(ReadOnlySpan<byte> pkcs8)
    {
        byte[] bytes = pkcs8.ToArray();
        byte[]? canonical = null;
        try
        {
            AsymmetricKeyParameter key;
            try
            {
                key = PrivateKeyFactory.CreateKey(bytes);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                throw new ArgumentException("Not a DER OneAsymmetricKey.", e);
            }

            if (key is not MLDsaPrivateKeyParameters privateKey)
            {
                throw new ArgumentException("The PKCS8 key type only accepts ML-DSA private keys.");
            }
            RequirePureMLDsa(privateKey.Parameters);
            // RFC 9881 has three forms of one private key (seed, expanded key, both). The
            // parsed key keeps the form it came in and encodes back to it, so the byte
            // comparison below cannot tell them apart. A key that came without a seed
            // has none to convert to, so the form is checked, not converted.
            if (privateKey.PreferredFormat != MLDsaPrivateKeyParameters.Format.SeedOnly)
            {
                throw new ArgumentException("Not the seed-only encoding of an ML-DSA private key.");
            }
            canonical = Encode(privateKey);
            if (!canonical.AsSpan().SequenceEqual(bytes))
            {
                throw new ArgumentException("Not the seed-only encoding of an ML-DSA private key.");
            }
            return privateKey;
        }
        finally
        {
            Array.Clear(bytes);
            if (canonical is not null) Array.Clear(canonical);
        }
    }

    private static byte[] Encode(MLDsaPublicKeyParameters publicKey) =>
        SubjectPublicKeyInfoFactory.CreateSubjectPublicKeyInfo(publicKey).GetDerEncoded();

    private static byte[] Encode(MLDsaPrivateKeyParameters privateKey) =>
        PrivateKeyInfoFactory.CreatePrivateKeyInfo(privateKey).GetDerEncoded();

    /// <summary>
    /// BouncyCastle reads the HashML-DSA object identifiers into the same key classes.
    /// Those are other algorithms, and this profile is pure ML-DSA only.
    /// </summary>
    private static void RequirePureMLDsa(MLDsaParameters parameters) => SignatureLength(parameters);

    private static int SignatureLength(MLDsaParameters parameters)
    {
        foreach ((MLDsaParameters candidate, int length) in ParameterSets)
        {
            if (ReferenceEquals(candidate, parameters) || candidate.Name == parameters.Name)
            {
                return length;
            }
        }
        throw new ArgumentException($"Unsupported ML-DSA parameter set {parameters.Name}: only pure ML-DSA-44, 65 and 87 are accepted.");
    }
}
