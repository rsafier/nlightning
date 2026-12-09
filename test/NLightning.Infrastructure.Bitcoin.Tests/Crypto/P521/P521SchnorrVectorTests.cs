using System.Security.Cryptography;
using System.Text;

namespace NLightning.Infrastructure.Bitcoin.Tests.Crypto.P521;

using Bitcoin.Crypto.P521;
using Domain.Crypto.Constants;
using Domain.Onchain.P2mr;
using P2mr;

/// <summary>
/// P-521 Schnorr against the node's vectors (<c>p521_schnorr_vectors.json</c>, 64 verifications written by its
/// independent Python implementation) and the rules of <c>doc/p2mr-pqc.md</c>.
/// </summary>
public class P521SchnorrVectorTests
{
    private const string File = "p521_schnorr_vectors.json";
    private const int VectorCount = 64;

    public static TheoryData<int> Cases => P2mrVectorKit.Indexes(VectorCount);

    [Fact]
    public void Given_TheVectorFile_When_Counted_Then_EveryCaseIsATheoryRow()
    {
        Assert.Equal(VectorCount, P2mrVectorKit.Load(File).GetArrayLength());
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Given_ANodeVector_When_Verified_Then_TheResultMatches(int index)
    {
        // Arrange
        var vector = P2mrVectorKit.Load(File)[index];

        // Act
        var valid = P521Schnorr.Verify(P2mrVectorKit.Hex(vector, "pubkey"), P2mrVectorKit.Hex(vector, "msg"),
                                       P2mrVectorKit.Hex(vector, "sig"));

        // Assert
        Assert.True(vector.GetProperty("valid").GetBoolean() == valid, vector.GetProperty("comment").GetString());
    }

    [Fact]
    public void Given_SecretKeyOne_When_ThePublicKeyIsDerived_Then_ItIsTheGeneratorsX()
    {
        // Arrange
        var secretKey = new byte[P521Constants.SecretKeyLen];
        secretKey[^1] = 1;

        // Act
        var publicKey = P521Schnorr.GetPublicKey(secretKey);

        // Assert
        Assert.Equal(Convert.FromHexString(
                         "00c6858e06b70404e9cd9e3ecb662395b4429c648139053fb521f828af606b4d3dbaa14b5e77efe75928fe1dc127a2"
                       + "ffa8de3348b3c1856a429bf97e7e31c2e5bd66"), publicKey);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Given_ASeededKey_When_Signed_Then_OnlyTheExactSignatureVerifies(int seed)
    {
        // Arrange
        var secretKey = P521Schnorr.SecretKeyFromSeed([(byte)seed]);
        var publicKey = P521Schnorr.GetPublicKey(secretKey);
        var message = SHA256.HashData([(byte)seed]);

        // Act
        var signature = P521Schnorr.Sign(secretKey, message, new byte[32]);

        // Assert
        Assert.Equal(P521Constants.SignatureLen, signature.Length);
        Assert.True(P521Schnorr.Verify(publicKey, message, signature));
        Assert.False(P521Schnorr.Verify(publicKey, [.. message, 0], signature));
        foreach (var position in new[] { 0, 65, 66, 131 })
        {
            var bad = signature.ToArray();
            bad[position] ^= 1;
            Assert.False(P521Schnorr.Verify(publicKey, message, bad));
        }

        Assert.NotEqual(signature, P521Schnorr.Sign(secretKey, message, Enumerable.Repeat((byte)1, 32).ToArray()));
    }

    [Fact]
    public void Given_MalformedInput_When_Verified_Then_ItIsFalseNotAnException()
    {
        // Arrange
        var secretKey = P521Schnorr.SecretKeyFromSeed("malformed"u8);
        var publicKey = P521Schnorr.GetPublicKey(secretKey);
        var signature = P521Schnorr.Sign(secretKey, "m"u8, new byte[32]);
        var allOnes = Enumerable.Repeat((byte)0xff, P521Constants.PubKeyLen).ToArray();

        // Act & Assert
        Assert.False(P521Schnorr.Verify(publicKey[..65], "m"u8, signature));
        Assert.False(P521Schnorr.Verify(publicKey, "m"u8, signature[..131]));
        Assert.False(P521Schnorr.Verify(allOnes, "m"u8, signature));
        Assert.False(P521Schnorr.Verify(publicKey, "m"u8, [.. allOnes, .. signature[66..]]));
        Assert.False(P521Schnorr.Verify(publicKey, "m"u8, [.. signature[..66], .. allOnes]));
        Assert.False(P521Schnorr.Verify([], [], []));
    }

    [Fact]
    public void Given_AnOutOfRangeSecretKey_When_Used_Then_ItIsRefused()
    {
        // Arrange
        var zero = new byte[P521Constants.SecretKeyLen];
        var tooLarge = Enumerable.Repeat((byte)0xff, P521Constants.SecretKeyLen).ToArray();

        // Act & Assert
        Assert.Throws<ArgumentException>(() => P521Schnorr.GetPublicKey(zero));
        Assert.Throws<ArgumentException>(() => P521Schnorr.GetPublicKey(tooLarge));
        Assert.Throws<ArgumentException>(() => P521Schnorr.Sign(new byte[65], "m"u8, new byte[32]));
    }

    [Fact]
    public void Given_TheTripwireRule_When_TheKeyIsDerived_Then_ItIsTheSpecifiedKeyOnTheCurve()
    {
        // Arrange: the first SHA512("P2MR/Tripwire/P-521" || i) that is the X coordinate of a point (i = 0).
        var candidate = new byte[P521Constants.PubKeyLen];
        SHA512.HashData([.. Encoding.ASCII.GetBytes("P2MR/Tripwire/P-521"), 0], candidate.AsSpan(2));

        // Act
        var onCurve = P521Schnorr.IsOnCurve(candidate);

        // Assert
        Assert.True(onCurve);
        Assert.Equal(P2mrConstants.TripwireKeyHex, Convert.ToHexStringLower(candidate));
    }
}