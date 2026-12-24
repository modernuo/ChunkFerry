using System.Security.Cryptography;
using System.Text;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Signing;

namespace ChunkFerry.Tests.Signing;

public sealed class ManifestSignatureTests
{
    private static class TestKeys
    {
        public static ECDsa Create() => ECDsa.Create(ECCurve.NamedCurves.nistP256);

        public static TrustedKey Trusted(ECDsa key) => TrustedKey.FromSpki(key.ExportSubjectPublicKeyInfo());
    }

    private static readonly byte[] Content = Encoding.UTF8.GetBytes("{\"schemaVersion\":2,\"version\":\"1.0.0\"}");

    private static byte[] Envelope(params SignatureEntry[] entries) => SignatureEnvelope.Serialize(entries);

    private static ManifestSignatureException VerifyFails(byte[] content, byte[] envelope, params TrustedKey[] trusted) =>
        Assert.Throws<ManifestSignatureException>(() => SignatureEnvelopeVerifier.Verify(content, envelope, trusted));

    [Fact]
    public void Verify_Accepts_ValidSignature()
    {
        using var key = TestKeys.Create();
        var envelope = Envelope(EnvelopeSigner.Sign(Content, key));

        SignatureEnvelopeVerifier.Verify(Content, envelope, [TestKeys.Trusted(key)]);
    }

    [Fact]
    public void Verify_Rejects_TamperedContentByte()
    {
        using var key = TestKeys.Create();
        var envelope = Envelope(EnvelopeSigner.Sign(Content, key));
        var tampered = (byte[])Content.Clone();
        tampered[5] ^= 0x01;

        var ex = VerifyFails(tampered, envelope, TestKeys.Trusted(key));
        Assert.Equal(SignatureFailure.Invalid, ex.Reason);
        Assert.IsAssignableFrom<ManifestVerificationException>(ex);
    }

    [Fact]
    public void Verify_Rejects_WrongKey()
    {
        using var a = TestKeys.Create();
        using var b = TestKeys.Create();
        var envelope = Envelope(EnvelopeSigner.Sign(Content, a));

        Assert.Equal(SignatureFailure.NoTrustedSignature, VerifyFails(Content, envelope, TestKeys.Trusted(b)).Reason);
    }

    [Fact]
    public void Verify_Accepts_RotationEnvelope_WhenOnlyOneKeyTrusted()
    {
        using var a = TestKeys.Create();
        using var b = TestKeys.Create();
        var envelope = Envelope(EnvelopeSigner.Sign(Content, a), EnvelopeSigner.Sign(Content, b));

        SignatureEnvelopeVerifier.Verify(Content, envelope, [TestKeys.Trusted(a)]);
        SignatureEnvelopeVerifier.Verify(Content, envelope, [TestKeys.Trusted(b)]);
    }

    [Fact]
    public void Verify_Ignores_UnknownAlg()
    {
        using var key = TestKeys.Create();
        var trusted = TestKeys.Trusted(key);
        var unknown = new SignatureEntry("ed25519", trusted.KeyId, "AAAA");

        SignatureEnvelopeVerifier.Verify(Content, Envelope(unknown, EnvelopeSigner.Sign(Content, key)), [trusted]);
        Assert.Equal(SignatureFailure.NoTrustedSignature, VerifyFails(Content, Envelope(unknown), trusted).Reason);
    }

    [Fact]
    public void Verify_Rejects_TamperedSignatureByte()
    {
        using var key = TestKeys.Create();
        var entry = EnvelopeSigner.Sign(Content, key);
        var sig = Convert.FromBase64String(entry.Sig);
        for (var i = 0; i < sig.Length; i += 7)
        {
            var bad = (byte[])sig.Clone();
            bad[i] ^= 0x80;
            var envelope = Envelope(entry with { Sig = Convert.ToBase64String(bad) });

            // The key id still matches a trusted key, so a flipped signature byte is always Invalid.
            Assert.Equal(SignatureFailure.Invalid, VerifyFails(Content, envelope, TestKeys.Trusted(key)).Reason);
        }
    }

    // Known-answer vector, generated once with OpenSSL (prime256v1, `openssl dgst -sha256 -sign`, DER converted to
    // r||s) and hard-coded. Verify-only: a change to hashing, signature framing or key-id derivation that is applied to
    // both signer and verifier still breaks this test.
    private const string KatSpkiBase64 =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEjvCJuQ4fNZKhHlDfofKU28IoMHL+PB0OT40ErTukX4ovqXcSgTIYr6YwAc54h9mTsn/i/GU7m0/yrWGGZqcrUA==";
    private const string KatKeyId = "98c1d76d8e82c5a7";
    private const string KatContent = "{\"schemaVersion\":2,\"version\":\"1.0.0\"}";
    private const string KatSigBase64 =
        "ktdDm2myBtZRdnXcgMu8c9UCxCn4sAMMfSylMt/I5Li+jRI2J9PpmJx3Bfu30fp6VUmcubjKfANj19rMljgl/Q==";
    private const string KatEnvelope =
        "[{\"alg\":\"ecdsa-p256-sha256\",\"keyId\":\"" + KatKeyId + "\",\"sig\":\"" + KatSigBase64 + "\"}]";

    [Fact]
    public void Verify_KnownAnswerVector()
    {
        var trusted = TrustedKey.FromSpki(Convert.FromBase64String(KatSpkiBase64));
        var content = Encoding.UTF8.GetBytes(KatContent);
        var envelope = Encoding.UTF8.GetBytes(KatEnvelope);

        Assert.Equal(KatKeyId, trusted.KeyId);
        SignatureEnvelopeVerifier.Verify(content, envelope, [trusted]);

        var tampered = (byte[])content.Clone();
        tampered[^2] ^= 0x01;
        Assert.Equal(SignatureFailure.Invalid, VerifyFails(tampered, envelope, trusted).Reason);
    }

    public static TheoryData<string> MalformedEnvelopes() => new()
    {
        "",
        "null",
        "{}",
        "[]",
        "[1]",
        "[{\"alg\":\"x\"}]",
        "not json",
        new string(' ', 65 * 1024) + "[]",
        "[" + string.Join(",", Enumerable.Repeat("{\"alg\":\"a\",\"keyId\":\"k\",\"sig\":\"AAAA\"}", 9)) + "]",
        "\"x\"",
        "[{\"alg\":\"a\",\"keyId\":null,\"sig\":\"AAAA\"}]",
        "[{\"alg\":\"a\",\"keyId\":\"k\",\"sig\":\"AAAA\"}] trailing",
    };

    [Theory]
    [MemberData(nameof(MalformedEnvelopes))]
    public void Parse_Rejects_Malformed(string json)
    {
        var ex = Assert.Throws<ManifestSignatureException>(() => SignatureEnvelope.Parse(Encoding.UTF8.GetBytes(json)));
        Assert.Equal(SignatureFailure.Malformed, ex.Reason);
    }

    [Fact]
    public void Parse_RoundTripsSerialize_AndAcceptsEightEntries()
    {
        var entries = Enumerable.Range(0, 8).Select(i => new SignatureEntry("x" + i, "k" + i, "AAAA")).ToArray();

        Assert.Equal(entries, SignatureEnvelope.Parse(SignatureEnvelope.Serialize(entries)));
    }

    [Fact]
    public void Serialize_EnforcesParseLimits()
    {
        Assert.Throws<ArgumentException>(() => SignatureEnvelope.Serialize([]));
        Assert.Throws<ArgumentException>(() => SignatureEnvelope.Serialize(
            Enumerable.Range(0, 9).Select(i => new SignatureEntry("a", "k" + i, "AAAA")).ToArray()));
        Assert.Throws<ArgumentException>(() => SignatureEnvelope.Serialize([new SignatureEntry("a", "k", new string('A', 64 * 1024))]));
        Assert.Throws<ArgumentException>(() => SignatureEnvelope.Serialize([new SignatureEntry("a", null!, "AAAA")]));
    }

    [Theory]
    [InlineData("!!!")]
    [InlineData("short")]
    public void Verify_BadBase64OrWrongLengthSig_IsInvalid_NotCrash(string sigKind)
    {
        using var key = TestKeys.Create();
        var trusted = TestKeys.Trusted(key);
        var sig = sigKind == "!!!" ? "!!!" : Convert.ToBase64String(new byte[63]);
        var envelope = Envelope(new SignatureEntry(SignatureAlgorithms.EcdsaP256Sha256, trusted.KeyId, sig));

        Assert.Equal(SignatureFailure.Invalid, VerifyFails(Content, envelope, trusted).Reason);
    }

    [Fact]
    public void KeyId_IsFirst16HexOfSha256OfSpki()
    {
        using var key = TestKeys.Create();
        var spki = key.ExportSubjectPublicKeyInfo();
        var expected = Convert.ToHexString(SHA256.HashData(spki)).ToLowerInvariant()[..16];

        Assert.Equal(expected, KeyId.FromSpki(spki));
        Assert.Equal(expected, EnvelopeSigner.KeyIdOf(key));
        Assert.Equal(expected, TestKeys.Trusted(key).KeyId);
    }

    [Fact]
    public void TrustedKey_FromPem_RoundTripsKeyId()
    {
        using var key = TestKeys.Create();
        var trusted = TrustedKey.FromPem(key.ExportSubjectPublicKeyInfoPem());

        Assert.Equal(EnvelopeSigner.KeyIdOf(key), trusted.KeyId);
        Assert.Equal(key.ExportSubjectPublicKeyInfo(), trusted.Spki.ToArray());
        Assert.Equal(SignatureAlgorithms.EcdsaP256Sha256, trusted.Algorithm);
    }

    [Fact]
    public void TrustedKey_Rejects_P384AndGarbage()
    {
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        using var rsa = RSA.Create(2048);
        using var p256 = TestKeys.Create();

        Assert.Throws<ArgumentException>(() => TrustedKey.FromSpki(p384.ExportSubjectPublicKeyInfo()));
        Assert.Throws<ArgumentException>(() => TrustedKey.FromPem(p384.ExportSubjectPublicKeyInfoPem()));
        Assert.Throws<ArgumentException>(() => TrustedKey.FromSpki(rsa.ExportSubjectPublicKeyInfo()));
        Assert.Throws<ArgumentException>(() => TrustedKey.FromPem(rsa.ExportSubjectPublicKeyInfoPem()));
        Assert.Throws<ArgumentException>(() => TrustedKey.FromPem("not a pem"));
        Assert.Throws<ArgumentException>(() => TrustedKey.FromPem("-----BEGIN PUBLIC KEY-----\nAAAA\n-----END PUBLIC KEY-----"));
        Assert.Throws<ArgumentException>(() => TrustedKey.FromSpki([1, 2, 3]));
        Assert.Throws<ArgumentException>(() => TrustedKey.FromSpki([]));
        // A private key is not a trusted public key.
        Assert.Throws<ArgumentException>(() => TrustedKey.FromPem(p256.ExportPkcs8PrivateKeyPem()));
        // A valid SPKI with trailing bytes is not accepted.
        Assert.Throws<ArgumentException>(() => TrustedKey.FromSpki([.. p256.ExportSubjectPublicKeyInfo(), 0]));
    }

    [Fact]
    public void TrustedKey_FromPem_Rejects_MoreThanOnePublicKeyBlock()
    {
        using var a = TestKeys.Create();
        using var b = TestKeys.Create();
        var pemA = a.ExportSubjectPublicKeyInfoPem();

        var ex = Assert.Throws<ArgumentException>(() => TrustedKey.FromPem(pemA + "\n" + b.ExportSubjectPublicKeyInfoPem()));
        Assert.Contains("more than one", ex.Message);
        Assert.Throws<ArgumentException>(() => TrustedKey.FromPem(pemA + "\n" + pemA));
        // One public key next to a block of another type is still fine.
        const string other = "-----BEGIN CERTIFICATE-----\nAAAA\n-----END CERTIFICATE-----\n";
        Assert.Equal(TestKeys.Trusted(a).KeyId, TrustedKey.FromPem(other + pemA).KeyId);
    }

    [Fact]
    public void Sign_ProducesAlgEcdsaP256Sha256_AndKeyId()
    {
        using var key = TestKeys.Create();
        var entry = EnvelopeSigner.Sign(Content, key);

        Assert.Equal(SignatureAlgorithms.EcdsaP256Sha256, entry.Alg);
        Assert.Equal(EnvelopeSigner.KeyIdOf(key), entry.KeyId);
        Assert.Equal(64, Convert.FromBase64String(entry.Sig).Length);
    }

    [Fact]
    public void Sign_Rejects_NonP256Key()
    {
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);

        Assert.Throws<ArgumentException>(() => EnvelopeSigner.Sign(Content, p384));
    }

    [Fact]
    public void SigningKey_PemRoundTrip_SignsVerifiably()
    {
        using var generated = SigningKey.Generate();
        using var loaded = SigningKey.FromPem(generated.ExportPrivateKeyPem());
        var trusted = TrustedKey.FromPem(loaded.ExportPublicKeyPem());

        Assert.Equal(SignatureAlgorithms.EcdsaP256Sha256, loaded.Algorithm);
        Assert.Equal(generated.KeyId, loaded.KeyId);
        Assert.Equal(generated.KeyId, trusted.KeyId);
        Assert.Equal(generated.KeyId, generated.PublicKey.KeyId);

        var envelope = Envelope(EnvelopeSigner.Sign(Content, loaded));
        SignatureEnvelopeVerifier.Verify(Content, envelope, [trusted]);
    }

    [Fact]
    public void SigningKey_FromEcdsa_MatchesKeyIdOf()
    {
        using var ecdsa = TestKeys.Create();
        using var key = SigningKey.FromEcdsa(ecdsa);

        Assert.Equal(EnvelopeSigner.KeyIdOf(ecdsa), key.KeyId);
    }

    [Fact]
    public void SigningKey_Rejects_PublicOnlyP384AndGarbagePem()
    {
        using var p256 = TestKeys.Create();
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);

        Assert.Throws<ArgumentException>(() => SigningKey.FromPem(p256.ExportSubjectPublicKeyInfoPem()));
        Assert.Throws<ArgumentException>(() => SigningKey.FromPem(p384.ExportPkcs8PrivateKeyPem()));
        Assert.Throws<ArgumentException>(() => SigningKey.FromPem("garbage"));
        Assert.Throws<ArgumentException>(() => SigningKey.FromEcdsa(p384));
    }
}
