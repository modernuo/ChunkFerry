using System.Text;
using ChunkFerry.Common.Signing;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Signing;

public sealed class SigningFuzzTests
{
    private static readonly byte[] Content = Encoding.UTF8.GetBytes("{\"schemaVersion\":2,\"version\":\"1.0.0\"}");

    [Fact]
    public void Fuzz_EnvelopeParseAndVerify_OnlyThrowsSignatureExceptions()
    {
        using var key = SigningKey.Generate();
        using var other = SigningKey.Generate();
        var envelope = SignatureEnvelope.Serialize(
        [
            EnvelopeSigner.Sign(Content, other),
            EnvelopeSigner.Sign(Content, key),
            new SignatureEntry("future-alg", new string('0', 64), "AAAA"),
        ]);
        TrustedKey[] trusted = [key.PublicKey];
        var rng = new Random(4101);
        var outcomes = new HashSet<string>();

        for (var i = 0; i < 3000; i++)
        {
            var mutated = rng.Next(2) == 0 ? Mutator.Json(envelope, rng) : Mutator.Bytes(envelope, rng);
            var content = rng.Next(8) == 0 ? Mutator.Bytes(Content, rng) : Content;

            var parse = Mutator.Catch(() => SignatureEnvelope.Parse(mutated));
            Mutator.AssertOnly(parse, i, typeof(ManifestSignatureException));
            if (parse is ManifestSignatureException p) Assert.Equal(SignatureFailure.Malformed, p.Reason);

            var before = GC.GetAllocatedBytesForCurrentThread();
            var verify = Mutator.Catch(() => SignatureEnvelopeVerifier.Verify(content, mutated, trusted));
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Mutator.AssertOnly(verify, i, typeof(ManifestSignatureException));
            Assert.True(allocated < (1 << 20) + 64L * mutated.Length, $"iteration {i}: {allocated} bytes allocated");

            if (verify is ManifestSignatureException v)
            {
                Assert.NotEqual(SignatureFailure.Missing, v.Reason);
                outcomes.Add(v.Reason.ToString());
            }
            else
            {
                // Only the untouched content verifies.
                Assert.Equal(Content, content);
                outcomes.Add("verified");
            }
        }

        Assert.Superset(new HashSet<string> { "verified", "Malformed", "NoTrustedSignature", "Invalid" }, outcomes);
    }

    [Fact]
    public void Envelope_OversizedOrHugeArrays_RejectedBeforeDeserializing()
    {
        var many = Encoding.UTF8.GetBytes("[" + string.Join(',', Enumerable.Repeat("{}", 10_000)) + "]");
        var deep = Encoding.UTF8.GetBytes(new string('[', 5000) + new string(']', 5000));
        var oversized = new byte[SignatureEnvelope.MaxBytes + 1];
        foreach (var input in new[] { many, deep, oversized })
        {
            var ex = Assert.Throws<ManifestSignatureException>(() => SignatureEnvelope.Parse(input));
            Assert.Equal(SignatureFailure.Malformed, ex.Reason);
        }
    }

    [Fact]
    public void Fuzz_PublicKeyPem_OnlyThrowsArgumentException()
    {
        using var key = SigningKey.Generate();
        var pem = Encoding.ASCII.GetBytes(key.ExportPublicKeyPem());
        var rng = new Random(4102);
        var accepted = 0;

        for (var i = 0; i < 2000; i++)
        {
            var text = Encoding.Latin1.GetString(Mutator.Bytes(pem, rng, hotBytes: 40));
            var ex = Mutator.Catch(() => TrustedKey.FromPem(text));
            Mutator.AssertOnly(ex, i, typeof(ArgumentException));
            if (ex is null) accepted++;
        }

        Assert.InRange(accepted, 1, 1999);
    }

    [Fact]
    public void Fuzz_PrivateKeyPem_OnlyThrowsArgumentException()
    {
        using var key = SigningKey.Generate();
        var pkcs8 = Encoding.ASCII.GetBytes(key.ExportPrivateKeyPem());
        using var ecdsa = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var sec1 = Encoding.ASCII.GetBytes(ecdsa.ExportECPrivateKeyPem());
        var rng = new Random(4103);
        var accepted = 0;

        for (var i = 0; i < 1500; i++)
        {
            var source = rng.Next(2) == 0 ? pkcs8 : sec1;
            var text = Encoding.Latin1.GetString(Mutator.Bytes(source, rng, hotBytes: 120));
            SigningKey? loaded = null;
            var ex = Mutator.Catch(() => loaded = SigningKey.FromPem(text));
            Mutator.AssertOnly(ex, i, typeof(ArgumentException));
            if (loaded is not null)
            {
                accepted++;
                loaded.Dispose();
            }
        }

        Assert.InRange(accepted, 1, 1499);
    }

    [Fact]
    public void PublicKey_PointNotOnCurve_ThrowsArgumentException()
    {
        using var key = SigningKey.Generate();
        var spki = key.PublicKey.Spki.ToArray();
        spki.AsSpan(27).Fill(0x01);

        var ex = Assert.Throws<ArgumentException>(() => TrustedKey.FromSpki(spki));
        Assert.Equal(typeof(ArgumentException), ex.GetType());
        var pem = "-----BEGIN PUBLIC KEY-----\n" + Convert.ToBase64String(spki) + "\n-----END PUBLIC KEY-----\n";
        Assert.Equal(typeof(ArgumentException), Assert.Throws<ArgumentException>(() => TrustedKey.FromPem(pem)).GetType());
    }

    [Fact]
    public void PublicKeyPem_HugeBlockOrManyBlocks_Rejected()
    {
        using var key = SigningKey.Generate();
        var one = key.ExportPublicKeyPem();
        Assert.Throws<ArgumentException>(() => TrustedKey.FromPem(string.Concat(Enumerable.Repeat(one, 200))));
        Assert.Throws<ArgumentException>(() => TrustedKey.FromPem(one + "\n" + one));
        Assert.Throws<ArgumentException>(() => SigningKey.FromPem(new string('A', TrustedKey.MaxPemLength + 1)));
    }
}
