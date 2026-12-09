using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace NLightning.Infrastructure.Bitcoin.Tests.Crypto.Shrincs;

using Bitcoin.Crypto.Shrincs;
using Domain.Crypto.Constants;
using Domain.Crypto.Models;
using P2mr;

/// <summary>
/// SHRINCS against the node's verification vectors (<c>shrincs_vectors.json</c>, 41 cases written by the reference
/// implementation) and against the specification's own vectors, which <c>SHRINCS/shrincs-bip</c> at commit
/// <c>f6ec72bce483</c> publishes as SHA-256 fingerprints of two CSV files: both files are regenerated here from the
/// inputs of its <c>gen_test_vectors.py</c> and must hash to the committed fingerprints.
/// </summary>
public class ShrincsVectorTests
{
    private const string File = "shrincs_vectors.json";
    private const int VectorCount = 41;

    /// <summary><c>test_vectors/keygen.csv.fp</c>.</summary>
    private const string KeygenFingerprint = "bb95274a3fdcca72c7743fe0f4336827e62bab92f8a048320edacfc0548f672a";

    /// <summary><c>test_vectors/signatures_valid.csv.fp</c>.</summary>
    private const string SignaturesFingerprint = "d63891b6bbc7076b8e7b2b7e8c8e6a8ed346d45f1b2f77c2d37f49a9e21c364a";

    private const string Uxmss6SecretKey =
        "9808b8a20a3985fe718939c9346d8965d46620508f040f53774de8070795a061759a6b5e090187b5ec68cd47e03b7339"
      + "b001fdf281e15e0cdf8f43c54ebc8a96000608aaad9493ab2c607c3c3addfa746b6b";

    private const string Bxmss5SecretKey =
        "659f1db58b8e2d879fc3915ba778c93b62262cbc144bf4707d0705780ba2e2e8fd88bc133af444b91aa77bcd01bd27dd"
      + "a8750154f486a3e00a563d51d96729ad0105d5dab9e1d2e67006791e40f0a8e5f1a9";

    private const string Uxmss255SecretKey =
        "da5224d25101b32ec768fe5d206ec439c1fd6eedad5b4f07ead77a8a36b1158b18c9d2e2458f0582e6c6b00c8730d32e"
      + "4f1e1570c8dba6513f40863fb1182bd000ff3f9abe47a311611b9c19528571e21f23";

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
        var message = P2mrVectorKit.Hex(vector, "msg");
        var context = P2mrVectorKit.Hex(vector, "ctx");
        var signature = P2mrVectorKit.Hex(vector, "sig");
        var publicKey = P2mrVectorKit.Hex(vector, "pubkey");
        var expected = vector.GetProperty("valid").GetBoolean();

        // Act
        var valid = Shrincs.Verify(message, signature, context, publicKey);

        // Assert
        Assert.True(expected == valid, vector.GetProperty("comment").GetString());
        if (!expected)
            return;

        // As the node's own test does: no changed byte of a valid signature or key verifies.
        var step = signature.Length == ShrincsConstants.StatelessSignatureLen ? 97 : 7;
        for (var position = 0; position < signature.Length; position += step)
        {
            var bad = signature.ToArray();
            bad[position] ^= 1;
            Assert.False(Shrincs.Verify(message, bad, context, publicKey), $"signature byte {position}");
        }

        for (var position = 0; position < publicKey.Length; position++)
        {
            var bad = publicKey.ToArray();
            bad[position] ^= 0x80;
            Assert.False(Shrincs.Verify(message, signature, context, bad), $"public key byte {position}");
        }

        Assert.False(Shrincs.Verify(message, signature[..^1], context, publicKey));
        Assert.False(Shrincs.Verify(message, [.. signature, 0], context, publicKey));
    }

    [Fact]
    public void Given_TheSpecificationsKeygenInputs_When_TheCsvIsRegenerated_Then_ItsFingerprintMatches()
    {
        // Arrange: KEYGEN_TEST_VEC_INPUTS of gen_test_vectors.py.
        (string Seed, bool Balanced, byte Depth)[] inputs =
        [
            ("bxmss-5", true, 5), ("bxmss-8", true, 8), ("uxmss-5", false, 5), ("uxmss-6", false, 6),
            ("uxmss-8", false, 8), ("uxmss-255", false, 255)
        ];
        var csv = new StringBuilder("seed,structure,seckey,pubkey\r\n");

        // Act
        foreach (var (seedText, balanced, depth) in inputs)
        {
            var seedBytes = Encoding.ASCII.GetBytes(seedText);
            byte[] derived = [.. SHA256.HashData([.. seedBytes, (byte)'1']), .. SHA256.HashData([.. seedBytes, (byte)'2'])];
            var structure = new ShrincsStructure(balanced, depth);
            var (secretKey, publicKey) = Shrincs.KeyGen(derived.AsSpan(0, ShrincsConstants.SeedLen), structure);
            csv.Append(Hex(derived[..ShrincsConstants.SeedLen])).Append(',').Append(Hex(structure.ToBytes())).Append(',')
               .Append(Hex(secretKey)).Append(',').Append(Hex(publicKey)).Append("\r\n");
            Assert.Equal(publicKey, Shrincs.PublicKeyFromSecretKey(secretKey));
        }

        // Assert
        Assert.Equal(KeygenFingerprint, Hex(SHA256.HashData(Encoding.UTF8.GetBytes(csv.ToString()))));
    }

    [Fact]
    public void Given_TheSpecificationsSigningInputs_When_TheCsvIsRegenerated_Then_ItsFingerprintMatches()
    {
        // Arrange: SIGNATURES_VALID_TEST_VEC_INPUTS of gen_test_vectors.py (message "hello", empty context).
        (string SecretKey, ulong? Counter)[] inputs =
        [
            (Uxmss6SecretKey, 0), (Uxmss6SecretKey, 2), (Bxmss5SecretKey, 22), (Uxmss6SecretKey, null),
            (Uxmss255SecretKey, 64), (Uxmss255SecretKey, 254)
        ];
        var message = "hello"u8.ToArray();
        var csv = new StringBuilder("seckey,pubkey,message,ctx,opt_rand,state_ctr,signature\r\n");

        // Act
        foreach (var (secretKeyHex, counter) in inputs)
        {
            var secretKey = Convert.FromHexString(secretKeyHex);
            var publicKey = Shrincs.PublicKeyFromSecretKey(secretKey);
            var signature = Shrincs.Sign(message, default, secretKey, counter);
            Assert.True(Shrincs.Verify(message, signature, default, publicKey));
            Assert.Equal(Shrincs.ParseStructure(secretKey).SignatureLen(counter), signature.Length);
            csv.Append(secretKeyHex).Append(',').Append(Hex(publicKey)).Append(',').Append(Hex(message)).Append(",,,")
               .Append(counter?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
               .Append(Hex(signature)).Append("\r\n");
        }

        // Assert
        Assert.Equal(SignaturesFingerprint, Hex(SHA256.HashData(Encoding.UTF8.GetBytes(csv.ToString()))));
    }

    [Fact]
    public void Given_AStatelessSignature_When_OptionalRandomnessIsGiven_Then_ItChangesAndStillVerifies()
    {
        // Arrange
        var secretKey = Convert.FromHexString(Uxmss6SecretKey);
        var publicKey = Shrincs.PublicKeyFromSecretKey(secretKey);

        // Act
        var deterministic = Shrincs.Sign("m"u8, "ctx"u8, secretKey, null);
        var randomized = Shrincs.Sign("m"u8, "ctx"u8, secretKey, null, Enumerable.Repeat((byte)7, 16).ToArray());

        // Assert
        Assert.Equal(ShrincsConstants.StatelessSignatureLen, deterministic.Length);
        Assert.NotEqual(deterministic, randomized);
        Assert.True(Shrincs.Verify("m"u8, randomized, "ctx"u8, publicKey));
        Assert.False(Shrincs.Verify("m"u8, randomized, "other"u8, publicKey));
    }

    [Fact]
    public void Given_ACounterPastTheTree_When_Signed_Then_TheSignatureIsStateless()
    {
        // Arrange
        var secretKey = Convert.FromHexString(Uxmss6SecretKey);

        // Act
        var signature = Shrincs.Sign("m"u8, default, secretKey, 7);

        // Assert
        Assert.Equal(ShrincsConstants.StatelessSignatureLen, signature.Length);
        Assert.Equal(ShrincsConstants.FxmssHeight, signature[0]);
    }

    [Fact]
    public void Given_ATreeOverTheLimit_When_AKeyIsGenerated_Then_ItIsRefused()
    {
        // Arrange
        var seed = new byte[ShrincsConstants.SeedLen];

        // Act & Assert
        Assert.Throws<ArgumentException>(() => Shrincs.KeyGen(seed, ShrincsStructure.Balanced(17)));
        Assert.Throws<ArgumentException>(() => Shrincs.KeyGen(seed, ShrincsStructure.Balanced(64)));
        Assert.Throws<ArgumentException>(() => Shrincs.KeyGen(seed.AsSpan(1), ShrincsStructure.Unbalanced(4)));
    }

    private static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);
}