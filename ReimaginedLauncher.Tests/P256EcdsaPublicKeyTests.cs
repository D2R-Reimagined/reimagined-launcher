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

    [Fact]
    public void CreateAcceptsTheShippedTestLadderPem()
    {
        var pem = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "test-ladder.pem"));

        using var publicKey = P256EcdsaPublicKey.FromPem(pem);

        Assert.Equal(256, publicKey.KeySize);
    }
}
