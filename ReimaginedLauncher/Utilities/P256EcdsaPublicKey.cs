using System;
using System.Formats.Asn1;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;

namespace ReimaginedLauncher.Utilities;

internal sealed class P256EcdsaPublicKey : ECDsa
{
    private const string EcPublicKeyOid = "1.2.840.10045.2.1";
    private const string Prime256V1Oid = "1.2.840.10045.3.1.7";
    private static readonly BigInteger P = Hex("FFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF");
    private static readonly BigInteger N = Hex("FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551");
    private static readonly BigInteger A = P - 3;
    private static readonly BigInteger B = Hex("5AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B");
    private static readonly BigInteger Gx = Hex("6B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C296");
    private static readonly BigInteger Gy = Hex("4FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5");

    private readonly BigInteger _qx;
    private readonly BigInteger _qy;

    private P256EcdsaPublicKey(BigInteger qx, BigInteger qy)
    {
        KeySizeValue = 256;
        LegalKeySizesValue = [new KeySizes(256, 256, 0)];
        _qx = qx;
        _qy = qy;
    }

    internal static bool TryCreate(string pem, out ECDsa key)
    {
        try
        {
            key = FromPem(pem);
            return true;
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or AsnContentException)
        {
            key = null!;
            return false;
        }
    }

    internal static P256EcdsaPublicKey FromPem(string pem)
    {
        var der = DecodePublicKeyPem(pem);
        var reader = new AsnReader(der, AsnEncodingRules.DER);
        var spki = reader.ReadSequence();
        reader.ThrowIfNotEmpty();
        var algorithm = spki.ReadSequence();
        if (algorithm.ReadObjectIdentifier() != EcPublicKeyOid)
            throw new CryptographicException("The ladder signing key is not an EC public key.");
        if (algorithm.ReadObjectIdentifier() != Prime256V1Oid)
            throw new CryptographicException("The ladder signing key is not a P-256 public key.");
        algorithm.ThrowIfNotEmpty();
        var point = spki.ReadBitString(out var unusedBitCount);
        spki.ThrowIfNotEmpty();
        if (unusedBitCount != 0 || point.Length != 65 || point[0] != 0x04)
            throw new CryptographicException("The ladder signing key is not an uncompressed P-256 public key.");

        var qx = ToInt(point.AsSpan(1, 32));
        var qy = ToInt(point.AsSpan(33, 32));
        if (qx >= P || qy >= P || !OnCurve(qx, qy))
            throw new CryptographicException("The ladder signing key is not a P-256 curve point.");
        return new P256EcdsaPublicKey(qx, qy);
    }

    public override byte[] SignHash(byte[] hash)
        => throw new CryptographicException("This P-256 key is public-only.");

    public override bool VerifyHash(byte[] hash, byte[] signature)
    {
        ArgumentNullException.ThrowIfNull(hash);
        ArgumentNullException.ThrowIfNull(signature);
        return Verify(hash, signature, _qx, _qy);
    }

    public override bool VerifyHash(ReadOnlySpan<byte> hash, ReadOnlySpan<byte> signature)
        => Verify(hash, signature, _qx, _qy);

    private static bool Verify(ReadOnlySpan<byte> hash, ReadOnlySpan<byte> signature, BigInteger qx, BigInteger qy)
    {
        if (signature.Length != 64 || hash.IsEmpty)
            return false;

        var r = ToInt(signature[..32]);
        var s = ToInt(signature[32..]);
        if (r <= 0 || s <= 0 || r >= N || s >= N)
            return false;

        var digest = hash.Length <= 32 ? hash : hash[..32];
        var e = ToInt(digest);
        var w = Inverse(s, N);
        var u1 = Mod(e * w, N);
        var u2 = Mod(r * w, N);
        var lhs = Multiply(Gx, Gy, u1);
        var rhs = Multiply(qx, qy, u2);
        var sum = Add(lhs, rhs);
        if (sum is null)
            return false;

        return Mod(sum.Value.X, N) == r;
    }

    private static Affine? Multiply(BigInteger x, BigInteger y, BigInteger scalar)
    {
        scalar = Mod(scalar, N);
        Affine? result = null;
        var addend = new Affine(x, y);
        while (scalar > 0)
        {
            if (!scalar.IsEven)
                result = Add(result, addend);
            addend = Double(addend);
            scalar >>= 1;
        }

        return result;
    }

    private static Affine? Add(Affine? left, Affine? right)
    {
        if (left is null)
            return right;
        if (right is null)
            return left;

        var a = left.Value;
        var b = right.Value;
        if (a.X == b.X)
            return Mod(a.Y + b.Y, P) == 0 ? null : Double(a);

        var lambda = Mod((b.Y - a.Y) * Inverse(b.X - a.X, P), P);
        var x = Mod(lambda * lambda - a.X - b.X, P);
        var y = Mod(lambda * (a.X - x) - a.Y, P);
        return new Affine(x, y);
    }

    private static Affine Double(Affine point)
    {
        var lambda = Mod((3 * point.X * point.X + A) * Inverse(2 * point.Y, P), P);
        var x = Mod(lambda * lambda - 2 * point.X, P);
        var y = Mod(lambda * (point.X - x) - point.Y, P);
        return new Affine(x, y);
    }

    private static bool OnCurve(BigInteger x, BigInteger y)
        => Mod(y * y, P) == Mod(x * x * x + A * x + B, P);

    private static byte[] DecodePublicKeyPem(string pem)
    {
        const string header = "-----BEGIN PUBLIC KEY-----";
        const string footer = "-----END PUBLIC KEY-----";
        var start = pem.IndexOf(header, StringComparison.Ordinal);
        var end = pem.IndexOf(footer, StringComparison.Ordinal);
        if (start < 0 || end < 0 || end <= start)
            throw new CryptographicException("The ladder signing key is not a PUBLIC KEY PEM.");

        start += header.Length;
        var body = pem[start..end].Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal);
        return Convert.FromBase64String(body);
    }

    private static BigInteger Inverse(BigInteger value, BigInteger modulus)
        => BigInteger.ModPow(Mod(value, modulus), modulus - 2, modulus);

    private static BigInteger Mod(BigInteger value, BigInteger modulus)
    {
        value %= modulus;
        return value < 0 ? value + modulus : value;
    }

    private static BigInteger ToInt(ReadOnlySpan<byte> bytes)
    {
        Span<byte> unsigned = stackalloc byte[bytes.Length + 1];
        unsigned[0] = 0;
        bytes.CopyTo(unsigned[1..]);
        return new BigInteger(unsigned, isUnsigned: true, isBigEndian: true);
    }

    private static BigInteger Hex(string value)
        => BigInteger.Parse("00" + value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    private readonly record struct Affine(BigInteger X, BigInteger Y);
}
