namespace NLightning.Domain.Tests.Onchain.P2mr;

using Domain.Onchain.P2mr;

public class P2mrScriptTreeTests
{
    private static P2mrTreeNode Leaf(byte version, byte seed) =>
        P2mrTreeNode.Leaf(version, P2mrScripts.SingleKeyScript(Enumerable.Repeat(seed, 49).ToArray()));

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
        Assert.Throws<ArgumentException>(() => P2mrTreeNode.Leaf(0xc3, [0x51]));
    }

    [Fact]
    public void Given_TheSameLeavesUnderAnotherLeafVersion_When_Hashed_Then_TheRootDiffers()
    {
        // Arrange
        var pqc = P2mrScriptTree.FromLeaves([Leaf(P2mrConstants.LeafVersionPqc, 1), Leaf(P2mrConstants.LeafVersionPqc, 2)]);
        var ecc = P2mrScriptTree.FromLeaves([Leaf(P2mrConstants.LeafVersionEcc, 1), Leaf(P2mrConstants.LeafVersionPqc, 2)]);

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