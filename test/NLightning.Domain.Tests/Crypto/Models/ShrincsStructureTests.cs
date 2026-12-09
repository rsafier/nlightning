namespace NLightning.Domain.Tests.Crypto.Models;

using Domain.Crypto.Constants;
using Domain.Crypto.Models;

public class ShrincsStructureTests
{
    [Fact]
    public void Given_AnUnbalancedTree_When_CountersSelectLeaves_Then_SignaturesGrowBySixteenBytesPerCounter()
    {
        // Arrange
        var structure = ShrincsStructure.Unbalanced(8);

        // Act & Assert
        Assert.Equal(9UL, structure.Capacity);
        Assert.Equal((1UL, (byte)254), structure.LeafPosition(0));
        Assert.Equal((1UL, (byte)247), structure.LeafPosition(7));
        Assert.Equal((0UL, (byte)247), structure.LeafPosition(8));
        Assert.Null(structure.LeafPosition(9));
        Assert.Equal(ShrincsConstants.StatefulSignatureMinLen, structure.SignatureLen(0));
        Assert.Equal(548 + 16, structure.SignatureLen(1));
        Assert.Equal(548 + 7 * 16, structure.SignatureLen(7));
        Assert.Equal(548 + 7 * 16, structure.SignatureLen(8));
        Assert.Equal(ShrincsConstants.StatelessSignatureLen, structure.SignatureLen(9));
        Assert.Equal(ShrincsConstants.StatelessSignatureLen, structure.SignatureLen(null));
    }

    [Fact]
    public void Given_ABalancedTree_When_CountersSelectLeaves_Then_EverySignatureHasOneSize()
    {
        // Arrange
        var structure = ShrincsStructure.Balanced(10);

        // Act & Assert
        Assert.Equal(1024UL, structure.Capacity);
        Assert.Equal((1023UL, (byte)245), structure.LeafPosition(1023));
        Assert.Null(structure.LeafPosition(1024));
        Assert.Equal(1 + 16 + 2 + 514 + 10 * 16, structure.SignatureLen(0));
        Assert.Equal(structure.SignatureLen(0), structure.SignatureLen(1023));
    }

    [Fact]
    public void Given_TheDeepestLeaf_When_Sized_Then_ItIsTheLargestStatefulSignature()
    {
        Assert.Equal(ShrincsConstants.StatefulSignatureMaxLen, ShrincsStructure.Unbalanced(255).SignatureLen(254));
        Assert.Equal(ShrincsConstants.StatefulSignatureMaxLen, ShrincsStructure.Unbalanced(255).SignatureLen(255));
    }

    [Fact]
    public void Given_ADepthOfZero_When_Asked_Then_ThereIsNoStatefulSignature()
    {
        Assert.Equal(0UL, ShrincsStructure.Unbalanced(0).Capacity);
        Assert.Null(ShrincsStructure.Unbalanced(0).LeafPosition(0));
        Assert.Null(ShrincsStructure.Balanced(0).LeafPosition(0));
    }

    [Theory]
    [InlineData(new byte[] { 0, 8 }, true)]
    [InlineData(new byte[] { 1, 64 }, true)]
    [InlineData(new byte[] { 0, 255 }, true)]
    [InlineData(new byte[] { 1, 65 }, false)]
    [InlineData(new byte[] { 2, 8 }, false)]
    [InlineData(new byte[] { 0 }, false)]
    public void Given_StructureBytes_When_Parsed_Then_OnlyDefinedShapesAreAccepted(byte[] bytes, bool valid)
    {
        // Act
        var parsed = ShrincsStructure.TryParse(bytes, out var structure);

        // Assert
        Assert.Equal(valid, parsed);
        if (valid)
            Assert.Equal(bytes, structure.ToBytes());
    }

    [Fact]
    public void Given_ABalancedDepthOverSixtyFour_When_Built_Then_ItIsRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ShrincsStructure.Balanced(65));
        Assert.Null(ShrincsStructure.Balanced(64).Capacity);
    }
}