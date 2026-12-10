using System.Security.Cryptography;
using System.Text.Json;

namespace NLightning.Infrastructure.Bitcoin.Tests.P2mr;

using Bitcoin.Crypto.P521;
using Bitcoin.Crypto.Shrincs;
using Bitcoin.P2mr;
using Domain.Crypto.Models;
using Domain.Onchain.P2mr;

/// <summary>
/// The node's vectors of the key types with a secp256k1 part (<c>p2mr_hybrid_secp256k1_vectors.json</c>, written by
/// <c>contrib/p2mr/gen_hybrid_secp256k1_vectors.py</c>): keys, leaf scripts, Merkle tree, signature message and each
/// part of the signature are reproduced byte for byte (zero auxiliary randomness, stateful SHRINCS at the given
/// counter).
/// </summary>
public class P2mrHybridVectorTests
{
    private const string File = "p2mr_hybrid_secp256k1_vectors.json";
    private const int VectorCount = 8;
    private static readonly byte[] s_zeroAux = new byte[32];

    public static TheoryData<int> Cases => P2mrVectorKit.Indexes(VectorCount);

    /// <summary>The vectors whose spend is valid: the combiner can only reproduce those.</summary>
    public static TheoryData<int> ValidCases => Filtered(v => v.GetProperty("error").ValueKind == JsonValueKind.Null);

    /// <summary>
    /// Every vector but the one whose parts sign another key_version's message on purpose (its "sighash" field is
    /// the right one, which its signatures do not sign).
    /// </summary>
    public static TheoryData<int> SighashCases =>
        Filtered(v => !v.GetProperty("comment").GetString()!.Contains("signed with key_version 0"));

    /// <summary>The vectors of the PQC leaf: the ones with a SHRINCS part.</summary>
    public static TheoryData<int> PqcCases => Filtered(v => v.TryGetProperty("shrincs_sig", out _));

    private static TheoryData<int> Filtered(Func<JsonElement, bool> keep)
    {
        var data = new TheoryData<int>();
        var vectors = P2mrVectorKit.Load(File).GetProperty("vectors");
        for (var i = 0; i < vectors.GetArrayLength(); i++)
            if (keep(vectors[i]))
                data.Add(i);

        return data;
    }

    private static JsonElement Keys => P2mrVectorKit.Load(File).GetProperty("keys");

    [Fact]
    public void Given_TheVectorFile_When_Counted_Then_EveryCaseIsATheoryRow()
    {
        Assert.Equal(VectorCount, P2mrVectorKit.Load(File).GetProperty("vectors").GetArrayLength());
    }

    [Fact]
    public void Given_TheVectorKeys_When_Derived_Then_SecretAndPublicKeysMatch()
    {
        // Arrange
        var keys = Keys;
        var signer = P2mrVectorKit.NewSigner();

        // Act
        var p521Secret = P521Schnorr.SecretKeyFromSeed("p2mr hybrid secp256k1 vectors: p521"u8);
        var (shrincsSecret, shrincsPublic) = Shrincs.KeyGen(
            SHA384.HashData(P2mrVectorKit.Hex(keys, "shrincs_seed_preimage")),
            ParseStructure(P2mrVectorKit.Hex(keys, "shrincs_structure")));
        var pqc = signer.GetPublicKey(PqcKey());
        var ecc = signer.GetPublicKey(EccKey());

        // Assert
        Assert.Equal(P2mrVectorKit.Hex(keys, "p521_seckey"), p521Secret);
        Assert.Equal(P2mrVectorKit.Hex(keys, "p521_pubkey"), P521Schnorr.GetPublicKey(p521Secret));
        Assert.Equal(P2mrVectorKit.Hex(keys, "shrincs_seckey"), shrincsSecret);
        Assert.Equal(P2mrVectorKit.Hex(keys, "shrincs_pubkey"), shrincsPublic);
        Assert.Equal(P2mrVectorKit.Hex(keys, "pqc_pubkey_0x07"), pqc);
        Assert.Equal(P2mrVectorKit.Hex(keys, "ecc_pubkey_98"), ecc);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Given_AVector_When_TheTreeIsBuilt_Then_ScriptsHashesAndControlBlockMatch(int index)
    {
        // Arrange
        var vector = P2mrVectorKit.Load(File).GetProperty("vectors")[index];
        var keys = Keys;
        var pqcLeaf = P2mrTreeNode.Leaf(P2mrConstants.LeafVersionPqc,
                                        P2mrScripts.SingleKeyScript(P2mrVectorKit.Hex(keys, "pqc_pubkey_0x07")));
        var eccLeaf = P2mrTreeNode.Leaf(P2mrConstants.LeafVersionEcc,
                                        P2mrScripts.SingleKeyScript(P2mrVectorKit.Hex(keys, "ecc_pubkey_98")));

        // Act
        var tree = P2mrScriptTree.FromLeaves([pqcLeaf, eccLeaf]);
        var leaf = vector.GetProperty("leaf_version").GetInt32() == P2mrConstants.LeafVersionPqc ? pqcLeaf : eccLeaf;

        // Assert
        Assert.Equal(P2mrVectorKit.Hex(vector, "leaf_script"), leaf.Script);
        Assert.Equal(P2mrVectorKit.Hex(vector, "leaf_hash"), leaf.Hash);
        Assert.Equal(P2mrVectorKit.Hex(vector, "control_block"), tree.GetControlBlock(leaf));
        Assert.Equal(P2mrVectorKit.Hex(vector, "merkle_root"), tree.MerkleRoot);
        Assert.Equal(P2mrVectorKit.Hex(vector, "script_pubkey"), tree.ScriptPubKey);
        Assert.Equal(tree.MerkleRoot,
                     P2mrMerkle.RootFromControlBlock(leaf.Script!, P2mrVectorKit.Hex(vector, "control_block")));
    }

    [Theory]
    [MemberData(nameof(SighashCases))]
    public void Given_AVector_When_TheSignatureMessageIsComputed_Then_ItMatches(int index)
    {
        // Arrange
        var vector = P2mrVectorKit.Load(File).GetProperty("vectors")[index];
        var transaction = P2mrVectorKit.ParseTransaction(P2mrVectorKit.Hex(vector, "unsigned_tx"));
        var spent = vector.GetProperty("prevouts").EnumerateArray()
                          .Select(p => P2mrVectorKit.ParseTxOut(P2mrVectorKit.Hex(p))).ToArray();

        // Act
        var sighash = P2mrSignatureHash.Compute(transaction, vector.GetProperty("input_index").GetInt32(), spent,
                                                vector.GetProperty("hash_type").GetByte(),
                                                P2mrVectorKit.Hex(vector, "leaf_hash"),
                                                vector.GetProperty("key_version").GetByte());

        // Assert
        Assert.Equal(P2mrVectorKit.Hex(vector, "sighash"), sighash);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Given_AVector_When_EachPartIsSigned_Then_TheSignaturesAreByteExact(int index)
    {
        // Arrange
        var vector = P2mrVectorKit.Load(File).GetProperty("vectors")[index];
        var keys = Keys;
        var p521Secret = P2mrVectorKit.Hex(keys, "p521_seckey");

        // Act
        var p521 = P521Schnorr.Sign(p521Secret, P2mrVectorKit.Hex(vector, "p521_msg"), s_zeroAux);

        // Assert
        Assert.Equal(P2mrVectorKit.Hex(vector, "p521_sig"), p521);
        Assert.True(P521Schnorr.Verify(P2mrVectorKit.Hex(keys, "p521_pubkey"), P2mrVectorKit.Hex(vector, "p521_msg"),
                                       p521));
    }

    [Theory]
    [MemberData(nameof(PqcCases))]
    public void Given_APqcVector_When_TheShrincsPartIsSigned_Then_TheSignatureIsByteExact(int index)
    {
        // Arrange
        var vector = P2mrVectorKit.Load(File).GetProperty("vectors")[index];
        var keys = Keys;

        // Act
        var shrincs = Shrincs.Sign(P2mrVectorKit.Hex(vector, "shrincs_msg"), default,
                                   P2mrVectorKit.Hex(keys, "shrincs_seckey"),
                                   vector.GetProperty("shrincs_state_ctr").GetUInt64());

        // Assert
        Assert.Equal(P2mrVectorKit.Hex(vector, "shrincs_sig"), shrincs);
        Assert.True(Shrincs.Verify(P2mrVectorKit.Hex(vector, "shrincs_msg"), shrincs, default,
                                   P2mrVectorKit.Hex(keys, "shrincs_pubkey")));
    }

    [Theory]
    [MemberData(nameof(ValidCases))]
    public void Given_AValidVector_When_TheCombinerSigns_Then_TheWholeSignatureIsByteExact(int index)
    {
        // Arrange
        var vector = P2mrVectorKit.Load(File).GetProperty("vectors")[index];
        var signer = P2mrVectorKit.NewSigner();
        var sighash = P2mrVectorKit.Hex(vector, "sighash");
        var hashType = vector.GetProperty("hash_type").GetByte();

        // Act
        byte[] signature;
        if (vector.GetProperty("leaf_version").GetInt32() == P2mrConstants.LeafVersionEcc)
        {
            signature = signer.SignEcc(EccKey(), sighash, hashType, s_zeroAux);
        }
        else
        {
            var (ecc, shrincsMessage) = signer.SignPqcEccParts(PqcKey(), sighash, s_zeroAux);
            var shrincs = Shrincs.Sign(shrincsMessage, default, PqcKey().GetShrincsSecretKey(),
                                       vector.GetProperty("shrincs_state_ctr").GetUInt64());
            signature = [.. ecc, .. shrincs, hashType];
        }

        // Assert
        Assert.Equal(P2mrVectorKit.Hex(vector, "signature"), signature);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Given_AVector_When_TheSpendIsVerified_Then_TheErrorMatches(int index)
    {
        // Arrange
        var vector = P2mrVectorKit.Load(File).GetProperty("vectors")[index];
        var transaction = P2mrVectorKit.ParseTransaction(P2mrVectorKit.Hex(vector, "tx"));
        var spent = vector.GetProperty("prevouts").EnumerateArray()
                          .Select(p => P2mrVectorKit.ParseTxOut(P2mrVectorKit.Hex(p))).ToArray();

        // Act
        var result = P2mrVectorKit.NewVerifier().Verify(transaction, vector.GetProperty("input_index").GetInt32(),
                                                        spent);

        // Assert
        Assert.Equal(P2mrVectorKit.Error(vector.GetProperty("error")), result);
    }

    private static P2mrPqcSigningKey PqcKey() =>
        new(P2mrConstants.KeyTypeHybridSecp256K1, P2mrVectorKit.Hex(Keys, "shrincs_seckey"),
            P2mrVectorKit.Hex(Keys, "p521_seckey"), P2mrVectorKit.Hex(Keys, "secp256k1_seckey"));

    private static P2mrEccSigningKey EccKey() =>
        new(P2mrVectorKit.Hex(Keys, "p521_seckey"), P2mrVectorKit.Hex(Keys, "secp256k1_seckey"));

    private static ShrincsStructure ParseStructure(byte[] bytes)
    {
        Assert.True(ShrincsStructure.TryParse(bytes, out var structure));
        return structure;
    }
}