using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace NLightning.Infrastructure.Bitcoin.Crypto.P521;

using Domain.Crypto.Constants;

/// <summary>
/// Schnorr signatures over NIST P-521 (secp521r1): BIP 340 carried over with SHA-512 tagged hashes, per
/// <c>doc/p2mr-pqc.md</c> of the SHRINCSNET Bitcoin Core fork (commit <c>d8b784533619</c>) and its reference signer
/// <c>test/functional/test_framework/crypto/p521.py</c>, which this module matches byte for byte (NL-1431).
/// </summary>
/// <remarks>
/// <para>
/// The curve arithmetic is this module's own, over <see cref="BigInteger"/> in Jacobian coordinates: .NET's
/// <c>ECDsa</c>/<c>ECDiffieHellman</c> expose no point arithmetic, and the repository references BouncyCastle only in
/// its <c>.Native</c> builds, so there is no new dependency.
/// </para>
/// <para>
/// Side channels: multiplications by a secret scalar run a Montgomery ladder of a fixed 522 steps (one addition and
/// one doubling each, whatever the bit), but <see cref="BigInteger"/> itself is not constant-time and cannot be
/// wiped. This is prototype code for a test network.
/// </para>
/// </remarks>
internal static class P521Schnorr
{
    private const int ElementLen = P521Constants.ElementLen;
    private const int FieldBits = 521;

    private static readonly BigInteger s_p = (BigInteger.One << FieldBits) - 1;

    private static readonly BigInteger s_b = Hex(
        "0051953eb9618e1c9a1f929a21a0b68540eea2da725b99b315f3b8b489918ef109e156193951ec7e937b1652c0bd3bb1bf07"
      + "3573df883d2c34f1ef451fd46b503f00");

    private static readonly BigInteger s_gx = Hex(
        "00c6858e06b70404e9cd9e3ecb662395b4429c648139053fb521f828af606b4d3dbaa14b5e77efe75928fe1dc127a2ffa8de"
      + "3348b3c1856a429bf97e7e31c2e5bd66");

    private static readonly BigInteger s_gy = Hex(
        "011839296a789a3bc0045c8a5fb42c7d1bd998f54449579b446817afbd17273e662c97ee72995ef42640c550b9013fad0761"
      + "353c7086a272c24088be94769fd16650");

    private static readonly BigInteger s_n = Hex(
        "01fffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffa51868783bf2f966b7fcc0148f709a5d0"
      + "3bb5c9b8899c47aebb6fb71e91386409");

    private static readonly BigInteger s_sqrtExponent = (s_p + 1) >> 2;
    private static readonly Point s_g = new(s_gx, s_gy, BigInteger.One);

    private static readonly byte[] s_auxTag = TagHash("P521Schnorr/aux");
    private static readonly byte[] s_nonceTag = TagHash("P521Schnorr/nonce");
    private static readonly byte[] s_challengeTag = TagHash("P521Schnorr/challenge");
    private static readonly byte[] s_keygenTag = TagHash("P521Schnorr/keygen");

    /// <summary>A point in Jacobian coordinates; <c>Z = 0</c> is the point at infinity.</summary>
    private readonly record struct Point(BigInteger X, BigInteger Y, BigInteger Z)
    {
        public static readonly Point Infinity = new(BigInteger.One, BigInteger.One, BigInteger.Zero);
        public bool IsInfinity => Z.IsZero;
    }

    /// <summary>The x-only public key of a secret key.</summary>
    public static byte[] GetPublicKey(ReadOnlySpan<byte> secretKey)
    {
        var d = ParseSecretKey(secretKey);
        var (x, _) = ToAffine(MulSecret(d, s_g));
        return ToBytes(x);
    }

    /// <summary>
    /// The reference key derivation of the test vectors: <c>d = int(SHA512(0x00 || seed) || SHA512(0x01 || seed))
    /// mod (n - 1) + 1</c>.
    /// </summary>
    public static byte[] SecretKeyFromSeed(ReadOnlySpan<byte> seed)
    {
        var wide = new byte[2 * SHA512.HashSizeInBytes];
        var input = new byte[1 + seed.Length];
        seed.CopyTo(input.AsSpan(1));
        SHA512.HashData(input, wide);
        input[0] = 1;
        SHA512.HashData(input, wide.AsSpan(SHA512.HashSizeInBytes));
        var d = ToInteger(wide) % (s_n - 1) + 1;
        CryptographicOperations.ZeroMemory(wide);
        CryptographicOperations.ZeroMemory(input);
        return ToBytes(d);
    }

    /// <summary>
    /// The key derivation of the reference wallet's P-521 crate (<c>SecretKey::from_seed</c>):
    /// <c>d = int(hash_"P521Schnorr/keygen"(0x00 || seed) || hash_"P521Schnorr/keygen"(0x01 || seed)) mod n</c>,
    /// with the SHA-512 tagged hash. A zero result (never seen for a hash) is refused.
    /// </summary>
    public static byte[] SecretKeyFromSeedTagged(ReadOnlySpan<byte> seed)
    {
        byte[] zero = [0];
        byte[] one = [1];
        var hi = TaggedHash(s_keygenTag, zero, seed);
        var lo = TaggedHash(s_keygenTag, one, seed);
        var wide = new byte[hi.Length + lo.Length];
        hi.CopyTo(wide, 0);
        lo.CopyTo(wide, hi.Length);
        var d = ToInteger(wide) % s_n;
        CryptographicOperations.ZeroMemory(wide);
        CryptographicOperations.ZeroMemory(hi);
        CryptographicOperations.ZeroMemory(lo);
        if (d.IsZero)
            throw new CryptographicException("The seed derives the zero scalar");

        return ToBytes(d);
    }

    /// <summary>Signs <paramref name="message"/> with <paramref name="auxRand"/> (32 bytes).</summary>
    public static byte[] Sign(ReadOnlySpan<byte> secretKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> auxRand)
    {
        if (auxRand.Length != P521Constants.AuxRandLen)
            throw new ArgumentException("The auxiliary randomness is 32 bytes", nameof(auxRand));

        var d = ParseSecretKey(secretKey);
        var (px, py) = ToAffine(MulSecret(d, s_g));
        if (!py.IsEven)
            d = s_n - d;
        var publicKey = ToBytes(px);

        // The nonce comes from 1,024 bits of hash output, so its bias modulo the 521-bit order is negligible.
        var dBytes = ToBytes(d);
        var t = TaggedHash(s_auxTag, dBytes, auxRand);
        CryptographicOperations.ZeroMemory(dBytes);
        var wide = new byte[2 * SHA512.HashSizeInBytes];
        TaggedHash(s_nonceTag, [0], t, publicKey, message).CopyTo(wide, 0);
        TaggedHash(s_nonceTag, [1], t, publicKey, message).CopyTo(wide, SHA512.HashSizeInBytes);
        CryptographicOperations.ZeroMemory(t);
        var k = ToInteger(wide) % s_n;
        CryptographicOperations.ZeroMemory(wide);
        if (k.IsZero)
            throw new CryptographicException("The P-521 Schnorr nonce is zero");

        var (rx, ry) = ToAffine(MulSecret(k, s_g));
        if (!ry.IsEven)
            k = s_n - k;

        var signature = new byte[P521Constants.SignatureLen];
        WriteBytes(rx, signature.AsSpan(0, ElementLen));
        var e = ToInteger(TaggedHash(s_challengeTag, signature.AsSpan(0, ElementLen), publicKey, message));
        WriteBytes((k + e * d) % s_n, signature.AsSpan(ElementLen));

        // As BIP 340 recommends: a faulty computation must not leave the signer.
        if (!Verify(publicKey, message, signature))
            throw new CryptographicException("The P-521 Schnorr signature did not verify");

        return signature;
    }

    /// <summary>Verifies a signature; false for any malformed input.</summary>
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != P521Constants.PubKeyLen || signature.Length != P521Constants.SignatureLen)
            return false;
        if (!TryLiftX(ToInteger(publicKey), out var point))
            return false;

        var r = ToInteger(signature[..ElementLen]);
        var s = ToInteger(signature[ElementLen..]);
        if (r >= s_p || s >= s_n)
            return false;

        // The order is larger than 2^512: the challenge needs no reduction.
        var e = ToInteger(TaggedHash(s_challengeTag, signature[..ElementLen], publicKey, message));
        var negated = point with { Y = s_p - point.Y };
        var result = MulAddVar(s, s_g, e, negated);
        if (result.IsInfinity)
            return false;

        var (x, y) = ToAffine(result);
        return y.IsEven && x == r;
    }

    /// <summary>Whether <paramref name="x"/> is the X coordinate of a point on the curve.</summary>
    public static bool IsOnCurve(ReadOnlySpan<byte> x) =>
        x.Length == ElementLen && TryLiftX(ToInteger(x), out _);

    private static BigInteger ParseSecretKey(ReadOnlySpan<byte> secretKey)
    {
        if (secretKey.Length != P521Constants.SecretKeyLen)
            throw new ArgumentException("A P-521 secret key is 66 bytes", nameof(secretKey));

        var d = ToInteger(secretKey);
        if (d.IsZero || d >= s_n)
            throw new ArgumentException("A P-521 secret key is in [1, n-1]", nameof(secretKey));

        return d;
    }

    /// <summary>The point with X coordinate <paramref name="x"/> and an even Y coordinate.</summary>
    private static bool TryLiftX(BigInteger x, out Point point)
    {
        point = Point.Infinity;
        if (x >= s_p)
            return false;

        var c = Mod(x * x % s_p * x - 3 * x + s_b);
        var y = BigInteger.ModPow(c, s_sqrtExponent, s_p);
        if (y * y % s_p != c)
            return false;

        point = new Point(x, y.IsEven ? y : s_p - y, BigInteger.One);
        return true;
    }

    /// <summary>
    /// <c>k * point</c> for a secret <c>k</c> in [1, n-1]: a Montgomery ladder over <c>k + n</c> or <c>k + 2n</c>,
    /// whichever has 522 bits, so that the number of steps does not depend on <c>k</c>.
    /// </summary>
    private static Point MulSecret(BigInteger k, Point point)
    {
        const int ladderBits = FieldBits + 1;
        var scalar = k + s_n;
        if (scalar.GetBitLength() != ladderBits)
            scalar += s_n;

        // The top bit is set: start after it.
        var r0 = point;
        var r1 = Double(point);
        for (var i = ladderBits - 2; i >= 0; i--)
        {
            var sum = Add(r0, r1);
            if (((scalar >> i) & 1).IsZero)
            {
                r0 = Double(r0);
                r1 = sum;
            }
            else
            {
                r1 = Double(r1);
                r0 = sum;
            }
        }

        return r0;
    }

    /// <summary><c>a * p + b * q</c> for public scalars (Shamir's trick, variable time).</summary>
    private static Point MulAddVar(BigInteger a, Point p, BigInteger b, Point q)
    {
        var both = Add(p, q);
        var result = Point.Infinity;
        var bits = (int)Math.Max(a.GetBitLength(), b.GetBitLength());
        for (var i = bits - 1; i >= 0; i--)
        {
            result = Double(result);
            var aBit = !((a >> i) & 1).IsZero;
            var bBit = !((b >> i) & 1).IsZero;
            if (aBit && bBit)
                result = Add(result, both);
            else if (aBit)
                result = Add(result, p);
            else if (bBit)
                result = Add(result, q);
        }

        return result;
    }

    /// <summary>Doubling on a curve with <c>a = -3</c> (dbl-2001-b).</summary>
    private static Point Double(Point p)
    {
        if (p.IsInfinity || p.Y.IsZero)
            return Point.Infinity;

        var delta = Mod(p.Z * p.Z);
        var gamma = Mod(p.Y * p.Y);
        var beta = Mod(p.X * gamma);
        var alpha = Mod(3 * (p.X - delta) * (p.X + delta));
        var x3 = Mod(alpha * alpha - 8 * beta);
        var z3 = Mod((p.Y + p.Z) * (p.Y + p.Z) - gamma - delta);
        var y3 = Mod(alpha * (4 * beta - x3) - 8 * Mod(gamma * gamma));
        return new Point(x3, y3, z3);
    }

    /// <summary>General addition (add-2007-bl), with the special cases.</summary>
    private static Point Add(Point p, Point q)
    {
        if (p.IsInfinity)
            return q;
        if (q.IsInfinity)
            return p;

        var z1Z1 = Mod(p.Z * p.Z);
        var z2Z2 = Mod(q.Z * q.Z);
        var u1 = Mod(p.X * z2Z2);
        var u2 = Mod(q.X * z1Z1);
        var s1 = Mod(p.Y * q.Z % s_p * z2Z2);
        var s2 = Mod(q.Y * p.Z % s_p * z1Z1);
        if (u1 == u2)
            return s1 == s2 ? Double(p) : Point.Infinity;

        var h = Mod(u2 - u1);
        var i = Mod(4 * h * h);
        var j = Mod(h * i);
        var r = Mod(2 * (s2 - s1));
        var v = Mod(u1 * i);
        var x3 = Mod(r * r - j - 2 * v);
        var y3 = Mod(r * (v - x3) - 2 * s1 * j);
        var z3 = Mod(((p.Z + q.Z) * (p.Z + q.Z) - z1Z1 - z2Z2) % s_p * h);
        return new Point(x3, y3, z3);
    }

    private static (BigInteger X, BigInteger Y) ToAffine(Point p)
    {
        if (p.IsInfinity)
            throw new CryptographicException("The point at infinity has no coordinates");

        var zInverse = BigInteger.ModPow(p.Z, s_p - 2, s_p);
        var zInverse2 = zInverse * zInverse % s_p;
        return (p.X * zInverse2 % s_p, p.Y * zInverse2 % s_p * zInverse % s_p);
    }

    private static BigInteger Mod(BigInteger value)
    {
        var reduced = value % s_p;
        return reduced.Sign < 0 ? reduced + s_p : reduced;
    }

    private static BigInteger ToInteger(ReadOnlySpan<byte> bigEndian) =>
        new(bigEndian, isUnsigned: true, isBigEndian: true);

    private static byte[] ToBytes(BigInteger value)
    {
        var bytes = new byte[ElementLen];
        WriteBytes(value, bytes);
        return bytes;
    }

    private static void WriteBytes(BigInteger value, Span<byte> destination)
    {
        destination.Clear();
        var length = value.GetByteCount(isUnsigned: true);
        if (length > destination.Length
         || !value.TryWriteBytes(destination[^length..], out _, isUnsigned: true, isBigEndian: true))
            throw new CryptographicException("A P-521 number does not fit 66 bytes");
    }

    private static BigInteger Hex(string hex) =>
        BigInteger.Parse("0" + hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);

    private static byte[] TagHash(string tag) => SHA512.HashData(Encoding.ASCII.GetBytes(tag));

    /// <summary><c>SHA512(SHA512(tag) || SHA512(tag) || parts...)</c>.</summary>
    private static byte[] TaggedHash(byte[] tagHash, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b,
                                     ReadOnlySpan<byte> c = default, ReadOnlySpan<byte> d = default)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        hash.AppendData(tagHash);
        hash.AppendData(tagHash);
        hash.AppendData(a);
        hash.AppendData(b);
        hash.AppendData(c);
        hash.AppendData(d);
        return hash.GetHashAndReset();
    }
}