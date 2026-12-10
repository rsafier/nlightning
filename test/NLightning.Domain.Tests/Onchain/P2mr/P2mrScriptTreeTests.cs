namespace NLightning.Domain.Tests.Onchain.P2mr;

using Domain.Onchain.P2mr;

public class P2mrScriptTreeTests
{
    /// <summary>A single-key leaf with a well-formed key: a 49-byte SHRINCS key or a 66-byte P-521 key.</summary>
    private static P2mrTreeNode Leaf(byte version, byte seed) => version == P2mrConstants.LeafVersionPqc
        ? P2mrTreeNode.PqcLeaf([P2mrConstants.KeyTypeShrincs, .. Enumerable.Repeat(seed, 48)])
        : P2mrTreeNode.EccLeaf(Enumerable.Repeat(seed, 66).ToArray());

    private static byte[] PqcKey(byte seed = 5) => [P2mrConstants.KeyTypeShrincs, .. Enumerable.Repeat(seed, 48)];

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(9)]
    public void Given_ATree_When_ControlBlocksAreBuilt_Then_EveryLeafProvesTheRoot(int leafCount)
    {
        // Arrange
        var leaves = Enumerable.Range(0, leafCount)
                               .Select(i => Leaf(i % 2 == 0 ? P2mrConstants.LeafVersionPqc : P2mrConstants.LeafVersionEcc,
                                                 (byte)(i + 1)))
                               .ToList();

        // Act
        var tree = P2mrScriptTree.FromLeaves(leaves);

        // Assert
        Assert.Equal(leafCount, tree.Leaves.Count);
        foreach (var leaf in leaves)
        {
            var control = tree.GetControlBlock(leaf);
            Assert.True(P2mrMerkle.IsControlBlockSize(control.Length));
            Assert.True(control.Length > 1);
            Assert.Equal(leaf.LeafVersion | 1, control[0]);
            Assert.Equal(tree.MerkleRoot, P2mrMerkle.RootFromControlBlock(leaf.Script!, control));
        }

        Assert.Equal([0x52, 0x20, .. tree.MerkleRoot], tree.ScriptPubKey);
        Assert.True(P2mrScripts.TryGetMerkleRoot(tree.ScriptPubKey, out var root));
        Assert.Equal(tree.MerkleRoot, root);
    }

    [Fact]
    public void Given_ASingleLeaf_When_ATreeIsBuilt_Then_ItIsRefusedAsAnyoneCanSpend()
    {
        // Arrange
        var leaf = Leaf(P2mrConstants.LeafVersionPqc, 1);

        // Act & Assert
        Assert.Throws<ArgumentException>(() => new P2mrScriptTree(leaf));
        Assert.Throws<ArgumentException>(() => P2mrScriptTree.FromLeaves([leaf]));
    }

    [Fact]
    public void Given_ALeafOfAnotherTree_When_ItsControlBlockIsAsked_Then_ItIsRefused()
    {
        // Arrange
        var tree = P2mrScriptTree.FromLeaves([Leaf(P2mrConstants.LeafVersionPqc, 1), Leaf(P2mrConstants.LeafVersionEcc, 2)]);

        // Act & Assert
        Assert.Throws<ArgumentException>(() => tree.GetControlBlock(Leaf(P2mrConstants.LeafVersionPqc, 1)));
        Assert.Throws<ArgumentException>(() => P2mrTreeNode.UnsafeLeafOfAnyVersion(0xc3, [0x51]));
    }

    [Theory]
    [InlineData(0xc0)] // BIP 342 tapscript: undefined here, so anyone can spend
    [InlineData(0xc6)]
    [InlineData(0x00)]
    public void Given_AnUndefinedLeafVersion_When_ALeafOrATreeIsBuilt_Then_ItIsRefused(byte version)
    {
        // Arrange
        var script = P2mrScripts.SingleKeyScript(PqcKey());
        var unsafeLeaf = P2mrTreeNode.UnsafeLeafOfAnyVersion(version, script);
        var good = Leaf(P2mrConstants.LeafVersionPqc, 1);

        // Act & Assert: the checked factory refuses, and so does a tree that is handed the unchecked leaf.
        Assert.Throws<ArgumentException>(() => P2mrTreeNode.Leaf(version, script));
        Assert.Throws<ArgumentException>(() => new P2mrScriptTree(P2mrTreeNode.Branch(good, unsafeLeaf)));
        Assert.Throws<ArgumentException>(() => P2mrScriptTree.FromLeaves([good, unsafeLeaf]));
        Assert.Equal(2, P2mrScriptTree.UnsafeWithUncheckedLeaves(P2mrTreeNode.Branch(good, unsafeLeaf)).Leaves.Count);
    }

    [Fact]
    public void Given_AScriptWithOpSuccess_When_ALeafIsBuilt_Then_ItIsRefused()
    {
        // Arrange: OP_SUCCESS80 after a valid signature check makes the whole script anyone-can-spend.
        byte[] script = [.. P2mrScripts.SingleKeyScript(PqcKey()), 0x50];

        // Act & Assert
        Assert.Throws<ArgumentException>(() => P2mrTreeNode.Leaf(P2mrConstants.LeafVersionPqc, script));
        Assert.Contains("OP_SUCCESS", P2mrLeafPolicy.Check(P2mrConstants.LeafVersionPqc, script));
        Assert.Contains("OP_SUCCESS", P2mrLeafPolicy.Check(P2mrConstants.LeafVersionEcc, [0x51, 0xbb]));
    }

    [Theory]
    [InlineData(0x02, 49)] // P-521 alone is not a PQC key type
    [InlineData(0x04, 49)]
    [InlineData(0x00, 66)] // a bare P-521 key in the PQC leaf version
    [InlineData(0x01, 48)] // a known type with the wrong size: unspendable
    [InlineData(0x03, 49)]
    [InlineData(0x07, 115)]
    public void Given_APqcKeyOfAnUnknownTypeOrSize_When_ALeafIsBuilt_Then_ItIsRefused(byte type, int length)
    {
        // Arrange
        byte[] key = [type, .. new byte[length - 1]];

        // Act & Assert
        Assert.Throws<ArgumentException>(() => P2mrTreeNode.PqcLeaf(key));
        Assert.Throws<ArgumentException>(
            () => P2mrTreeNode.Leaf(P2mrConstants.LeafVersionPqc, P2mrScripts.SingleKeyScript(key)));
    }

    [Theory]
    [InlineData(32)] // an x-only secp256k1 key: unknown in the ECC leaf version, any signature passes
    [InlineData(49)]
    [InlineData(65)]
    [InlineData(97)]
    public void Given_AnEccKeyOfAnUnknownSize_When_ALeafIsBuilt_Then_ItIsRefused(int length)
    {
        Assert.Throws<ArgumentException>(() => P2mrTreeNode.EccLeaf(new byte[length]));
        Assert.Throws<ArgumentException>(
            () => P2mrTreeNode.Leaf(P2mrConstants.LeafVersionEcc, P2mrScripts.SingleKeyScript(new byte[length])));
    }

    [Fact]
    public void Given_ScriptsOfTheChannelTemplates_When_Checked_Then_TheyPass()
    {
        // Arrange: 2-of-2, a hash lock with a key, and a timelock with a key.
        var key = PqcKey();
        byte[] twoOfTwo = [0x31, .. key, 0xad, 0x31, .. PqcKey(6), 0xac];
        byte[] hashLock = [0xa8, 0x20, .. new byte[32], 0x88, 0x31, .. key, 0xac];
        byte[] timeLock = [0x56, 0xb2, 0x75, 0x31, .. key, 0xac];

        // Act & Assert
        Assert.Null(P2mrLeafPolicy.Check(P2mrConstants.LeafVersionPqc, twoOfTwo));
        Assert.Null(P2mrLeafPolicy.Check(P2mrConstants.LeafVersionPqc, hashLock));
        Assert.Null(P2mrLeafPolicy.Check(P2mrConstants.LeafVersionPqc, timeLock));
        Assert.NotNull(P2mrLeafPolicy.Check(P2mrConstants.LeafVersionPqc, [0xac]));
        Assert.NotNull(P2mrLeafPolicy.Check(P2mrConstants.LeafVersionPqc, [0x4c]));
        Assert.NotNull(P2mrLeafPolicy.Check(P2mrConstants.LeafVersionPqc, []));
    }

    [Fact]
    public void Given_TheSameLeavesUnderAnotherLeafVersion_When_Hashed_Then_TheRootDiffers()
    {
        // Arrange
        var script = P2mrScripts.SingleKeyScript(new byte[66]);
        var other = Leaf(P2mrConstants.LeafVersionPqc, 2);
        var pqc = P2mrScriptTree.UnsafeWithUncheckedLeaves(
            P2mrTreeNode.Branch(P2mrTreeNode.UnsafeLeafOfAnyVersion(P2mrConstants.LeafVersionPqc, script), other));
        var ecc = P2mrScriptTree.FromLeaves([P2mrTreeNode.Leaf(P2mrConstants.LeafVersionEcc, script), other]);

        // Act & Assert
        Assert.NotEqual(pqc.MerkleRoot, ecc.MerkleRoot);
    }

    [Theory]
    [InlineData(49, new byte[] { 49 })]
    [InlineData(75, new byte[] { 75 })]
    [InlineData(115, new byte[] { 0x4c, 115 })]
    [InlineData(147, new byte[] { 0x4c, 147 })]
    [InlineData(300, new byte[] { 0x4d, 0x2c, 0x01 })]
    public void Given_AKey_When_TheSingleKeyScriptIsBuilt_Then_ThePushIsMinimal(int keyLength, byte[] prefix)
    {
        // Act
        var script = P2mrScripts.SingleKeyScript(new byte[keyLength]);

        // Assert
        Assert.Equal(prefix, script[..prefix.Length]);
        Assert.Equal(prefix.Length + keyLength + 1, script.Length);
        Assert.Equal(0xac, script[^1]);
    }

    [Fact]
    public void Given_KeyParts_When_TypedKeysAreBuilt_Then_TheLayoutsAreTheSpecifiedOnes()
    {
        // Arrange
        var shrincs = Enumerable.Repeat((byte)1, 48).ToArray();
        var p521 = Enumerable.Repeat((byte)2, 66).ToArray();
        var secp = Enumerable.Repeat((byte)3, 32).ToArray();

        // Act & Assert
        Assert.Equal([0x01, .. shrincs], P2mrScripts.PqcShrincsKey(shrincs));
        Assert.Equal([0x03, .. shrincs, .. p521], P2mrScripts.PqcHybridKey(shrincs, p521));
        Assert.Equal([0x07, .. shrincs, .. p521, .. secp], P2mrScripts.PqcHybridSecp256K1Key(shrincs, p521, secp));
        Assert.Equal([.. p521, .. secp], P2mrScripts.EccHybridSecp256K1Key(p521, secp));
        Assert.Throws<ArgumentException>(() => P2mrScripts.PqcHybridKey(shrincs, secp));
    }
}