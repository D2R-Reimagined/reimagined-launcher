using ReimaginedLauncher.Utilities;
using System.Security.Cryptography;
using Xunit;

namespace ReimaginedLauncher.Tests;

public sealed class P256EcdsaPublicKeyTests
{
    [Fact]
    public void CreateVerifiesAP256SignatureWithoutPlatformImport()
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var data = "ladder-manifest"u8.ToArray();
        var signature = signingKey.SignData(data, HashAlgorithmName.SHA256);

        using var publicKey = P256EcdsaPublicKey.FromPem(signingKey.ExportSubjectPublicKeyInfoPem());

        Assert.True(publicKey.VerifyData(data, signature, HashAlgorithmName.SHA256));
        Assert.False(publicKey.VerifyData("tampered"u8.ToArray(), signature, HashAlgorithmName.SHA256));
    }

    // RFC 6979 A.2.5, P-256 / SHA-256, message "sample".
    [Fact]
    public void VerifiesTheRfc6979KnownAnswer()
    {
        var point = Convert.FromHexString(
            "04"
            + "60FED4BA255A9D31C961EB74C6356D68C049B8923B61FA6CE669622E60F29FB6"
            + "7903FE1008B8BC99A41AE9E95628BC64F2F1B20C2D7E9F5177A3C294D4462299");
        var signature = Convert.FromHexString(
            "EFD48B2AACB6A8FD1140DD9CD45E81D69D2C877B56AAF991C34D0EA84EAF3716"
            + "F7CB1C942D657C41D436C7A1B6E29F65F3E900DBB9AFF4064DC4AB2F843ACDA8");

        using var publicKey = P256EcdsaPublicKey.FromPem(ToPem(point));

        Assert.True(publicKey.VerifyData("sample"u8.ToArray(), signature, HashAlgorithmName.SHA256));
        Assert.False(publicKey.VerifyData("test"u8.ToArray(), signature, HashAlgorithmName.SHA256));
    }

    [Fact]
    public void AgreesWithThePlatformVerifier()
    {
        var random = new Random(20261205);
        for (var iteration = 0; iteration < 40; iteration++)
        {
            using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var publicKey = P256EcdsaPublicKey.FromPem(signingKey.ExportSubjectPublicKeyInfoPem());
            var data = new byte[random.Next(0, 512)];
            random.NextBytes(data);
            var signature = signingKey.SignData(data, HashAlgorithmName.SHA256);
            Assert.True(publicKey.VerifyData(data, signature, HashAlgorithmName.SHA256));

            signature[random.Next(signature.Length)] ^= (byte)(1 << random.Next(8));
            Assert.Equal(
                signingKey.VerifyData(data, signature, HashAlgorithmName.SHA256),
                publicKey.VerifyData(data, signature, HashAlgorithmName.SHA256));
        }
    }

    [Fact]
    public void RejectsOutOfRangeSignatureValues()
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var publicKey = P256EcdsaPublicKey.FromPem(signingKey.ExportSubjectPublicKeyInfoPem());
        var data = "ladder-manifest"u8.ToArray();
        var signature = signingKey.SignData(data, HashAlgorithmName.SHA256);
        var order = Convert.FromHexString("FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551");

        var zeroR = (byte[])signature.Clone();
        Array.Clear(zeroR, 0, 32);
        var zeroS = (byte[])signature.Clone();
        Array.Clear(zeroS, 32, 32);
        var orderR = (byte[])signature.Clone();
        order.CopyTo(orderR, 0);
        var orderS = (byte[])signature.Clone();
        order.CopyTo(orderS, 32);

        Assert.False(publicKey.VerifyData(data, zeroR, HashAlgorithmName.SHA256));
        Assert.False(publicKey.VerifyData(data, zeroS, HashAlgorithmName.SHA256));
        Assert.False(publicKey.VerifyData(data, orderR, HashAlgorithmName.SHA256));
        Assert.False(publicKey.VerifyData(data, orderS, HashAlgorithmName.SHA256));
        Assert.False(publicKey.VerifyData(data, signature[..63], HashAlgorithmName.SHA256));
        Assert.False(publicKey.VerifyData(data, new byte[64], HashAlgorithmName.SHA256));
    }

    [Fact]
    public void RejectsKeysThatAreNotP256Points()
    {
        var offCurve = new byte[65];
        offCurve[0] = 0x04;
        offCurve[32] = 1;
        offCurve[64] = 1;
        Assert.Throws<CryptographicException>(() => P256EcdsaPublicKey.FromPem(ToPem(offCurve)));

        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        Assert.False(P256EcdsaPublicKey.TryCreate(p384.ExportSubjectPublicKeyInfoPem(), out _));

        using var rsa = RSA.Create(2048);
        Assert.False(P256EcdsaPublicKey.TryCreate(rsa.ExportSubjectPublicKeyInfoPem(), out _));
        Assert.False(P256EcdsaPublicKey.TryCreate("not a pem", out _));
    }

    private static string ToPem(byte[] uncompressedPoint)
    {
        var prefix = Convert.FromHexString("3059301306072A8648CE3D020106082A8648CE3D030107034200");
        return PemEncoding.WriteString("PUBLIC KEY", [.. prefix, .. uncompressedPoint]);
    }

    [Fact]
    public void CreateAcceptsTheShippedTestLadderPem()
    {
        var pem = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "test-ladder.pem"));

        using var publicKey = P256EcdsaPublicKey.FromPem(pem);

        Assert.Equal(256, publicKey.KeySize);
    }
}
