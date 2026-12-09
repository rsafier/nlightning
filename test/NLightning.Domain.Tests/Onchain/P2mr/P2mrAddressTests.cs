namespace NLightning.Domain.Tests.Onchain.P2mr;

using Domain.Onchain.P2mr;
using Domain.Protocol.Constants;

public class P2mrAddressTests
{
    private static readonly byte[] s_root =
        Convert.FromHexString("10453cd0e19092b6c91ca666ce55c45c39a73662df455b202cafff718cafc284");

    [Theory]
    [InlineData("tb", "tb1z")]
    [InlineData("bc", "bc1z")]
    [InlineData("bcrt", "bcrt1z")]
    public void Given_AMerkleRoot_When_Encoded_Then_TheAddressRoundTrips(string hrp, string prefix)
    {
        // Act
        var address = P2mrAddress.Encode(hrp, s_root);
        var decoded = P2mrAddress.TryDecode(address, out var decodedHrp, out var root);
        var upper = P2mrAddress.TryDecode(address.ToUpperInvariant(), out _, out var upperRoot);

        // Assert
        Assert.StartsWith(prefix, address);
        Assert.Equal(hrp.Length + 1 + 53 + 6, address.Length);
        Assert.True(decoded);
        Assert.Equal(hrp, decodedHrp);
        Assert.Equal(s_root, root);
        Assert.True(upper);
        Assert.Equal(s_root, upperRoot);
    }

    [Fact]
    public void Given_TheTripwireKey_When_ItsOutputIsBuilt_Then_ItIsThePublishedTripwireAddress()
    {
        // Arrange: two leaves, both <K> OP_CHECKSIG of the ECC leaf version.
        var script = P2mrScripts.SingleKeyScript(Convert.FromHexString(P2mrConstants.TripwireKeyHex));
        var tree = P2mrScriptTree.FromLeaves([
            P2mrTreeNode.Leaf(P2mrConstants.LeafVersionEcc, script),
            P2mrTreeNode.Leaf(P2mrConstants.LeafVersionEcc, script)
        ]);

        // Act
        var address = tree.GetAddress(ShrincsNetConstants.AddressHrp);

        // Assert
        Assert.Equal(ShrincsNetConstants.TripwireAddress, address);
        Assert.True(P2mrAddress.TryDecode(ShrincsNetConstants.TripwireAddress, out _, out var root));
        Assert.Equal(tree.MerkleRoot, root);
    }

    [Fact]
    public void Given_ADamagedAddress_When_Decoded_Then_ItIsRefused()
    {
        // Arrange
        var address = P2mrAddress.Encode("tb", s_root);
        var mixedCase = char.ToUpperInvariant(address[0]) + address[1..];
        var changed = address[..10] + (address[10] == 'q' ? 'p' : 'q') + address[11..];

        // Act & Assert
        Assert.False(P2mrAddress.TryDecode(null, out _, out _));
        Assert.False(P2mrAddress.TryDecode(string.Empty, out _, out _));
        Assert.False(P2mrAddress.TryDecode(mixedCase, out _, out _));
        Assert.False(P2mrAddress.TryDecode(changed, out _, out _));
        Assert.False(P2mrAddress.TryDecode(address[..^1], out _, out _));
        Assert.False(P2mrAddress.TryDecode(address + "q", out _, out _));
    }

    [Theory]
    // BIP 350 vectors: witness v1 (a taproot output), witness v0 (bech32) and witness v2 with a 16-byte program.
    [InlineData("bc1p0xlxvlhemja6c4dqv22uapctqupfhlxm9h8z3k2e72q4k9hcz7vqzk5jj0")]
    [InlineData("tb1qw508d6qejxtdg4y5r3zarvary0c5xw7kxpjzsx")]
    [InlineData("bc1zw508d6qejxtdg4y5r3zarvaryvaxxpcs")]
    public void Given_AnotherWitnessProgram_When_Decoded_Then_ItIsNotAP2mrAddress(string address)
    {
        Assert.False(P2mrAddress.TryDecode(address, out _, out _));
    }

    [Fact]
    public void Given_BadArguments_When_Encoded_Then_TheyAreRefused()
    {
        Assert.Throws<ArgumentException>(() => P2mrAddress.Encode("tb", new byte[31]));
        Assert.Throws<ArgumentException>(() => P2mrAddress.Encode("TB", s_root));
        Assert.Throws<ArgumentException>(() => P2mrAddress.Encode(string.Empty, s_root));
    }
}