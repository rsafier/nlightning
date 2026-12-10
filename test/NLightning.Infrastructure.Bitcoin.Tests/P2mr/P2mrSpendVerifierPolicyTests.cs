using NBitcoin;

namespace NLightning.Infrastructure.Bitcoin.Tests.P2mr;

using Domain.Onchain.P2mr;

/// <summary>
/// The relay-policy mode of <c>P2mrSpendVerifier</c> beyond the node's vectors: MINIMALDATA for pushes and numbers,
/// and the timelock opcodes the channel scripts use.
/// </summary>
public class P2mrSpendVerifierPolicyTests
{
    private const byte Pqc = P2mrConstants.LeafVersionPqc;

    /// <summary>A spend of a two-leaf tree through a script without signatures, with the given stack.</summary>
    private static (P2mrSpendError Consensus, P2mrSpendError Standard) Run(byte[] script, byte[][] stack,
                                                                         uint lockTime = 0, uint sequence = 0xfffffffd)
    {
        var leaf = P2mrTreeNode.UnsafeLeafOfAnyVersion(Pqc, script);
        var tree = P2mrScriptTree.UnsafeWithUncheckedLeaves(
            P2mrTreeNode.Branch(leaf, P2mrTreeNode.UnsafeLeafOfAnyVersion(Pqc, [0x51])));
        var tx = Transaction.Create(Network.RegTest);
        tx.Version = 2;
        tx.LockTime = new LockTime(lockTime);
        tx.Inputs.Add(new TxIn(new OutPoint(uint256.One, 0)) { Sequence = sequence });
        tx.Inputs[0].WitScript = new WitScript([.. stack, script, tree.GetControlBlock(leaf)], true);
        tx.Outputs.Add(Money.Satoshis(1), new Script(tree.ScriptPubKey));
        TxOut[] spent = [new(Money.Satoshis(1000), new Script(tree.ScriptPubKey))];
        var verifier = P2mrVectorKit.NewVerifier();
        return (verifier.Verify(tx, 0, spent, standard: false), verifier.Verify(tx, 0, spent, standard: true));
    }

    [Theory]
    [InlineData(new byte[] { 0x01, 0x05, 0x55, 0x87 })] // push of 0x05 where OP_5 does it; OP_5 OP_EQUAL
    [InlineData(new byte[] { 0x4c, 0x02, 0xaa, 0xbb, 0x02, 0xaa, 0xbb, 0x87 })] // PUSHDATA1 for two bytes
    [InlineData(new byte[] { 0x01, 0x81, 0x4f, 0x87 })] // push of 0x81 where OP_1NEGATE does it
    public void Given_ANonMinimalPush_When_Verified_Then_OnlyTheRelayPolicyRefusesIt(byte[] script)
    {
        // Act
        var (consensus, standard) = Run(script, []);

        // Assert
        Assert.Equal(P2mrSpendError.None, consensus);
        Assert.Equal(P2mrSpendError.MinimalData, standard);
    }

    [Fact]
    public void Given_ANonMinimalNumber_When_Verified_Then_OnlyTheRelayPolicyRefusesIt()
    {
        // Arrange: OP_NOT over a zero written as one zero byte, taken from the witness stack.
        byte[] script = [0x91];

        // Act
        var (consensus, standard) = Run(script, [[0x00]]);
        var (minimalConsensus, minimalStandard) = Run(script, [[]]);

        // Assert
        Assert.Equal(P2mrSpendError.None, consensus);
        Assert.Equal(P2mrSpendError.MinimalData, standard);
        Assert.Equal(P2mrSpendError.None, minimalConsensus);
        Assert.Equal(P2mrSpendError.None, minimalStandard);
    }

    [Theory]
    [InlineData(100u, 0xfffffffdu, P2mrSpendError.None)]
    [InlineData(99u, 0xfffffffdu, P2mrSpendError.UnsatisfiedLockTime)]
    [InlineData(100u, 0xffffffffu, P2mrSpendError.UnsatisfiedLockTime)] // a final input ignores nLockTime
    [InlineData(500_000_100u, 0xfffffffdu, P2mrSpendError.UnsatisfiedLockTime)] // a time where a height is asked
    public void Given_ACheckLockTimeVerify_When_Verified_Then_TheTransactionsLockTimeDecides(uint lockTime, uint sequence,
        P2mrSpendError expected)
    {
        // Arrange: <100> OP_CHECKLOCKTIMEVERIFY OP_DROP OP_1
        byte[] script = [0x01, 100, 0xb1, 0x75, 0x51];

        // Act
        var (consensus, standard) = Run(script, [], lockTime, sequence);

        // Assert
        Assert.Equal(expected, consensus);
        Assert.Equal(expected, standard);
    }

    [Theory]
    [InlineData(6u, P2mrSpendError.None)]
    [InlineData(7u, P2mrSpendError.None)]
    [InlineData(5u, P2mrSpendError.UnsatisfiedLockTime)]
    [InlineData(0x80000006u, P2mrSpendError.UnsatisfiedLockTime)] // relative lock disabled on the input
    [InlineData(0x00400006u, P2mrSpendError.UnsatisfiedLockTime)] // 512-second units where blocks are asked
    public void Given_ACheckSequenceVerify_When_Verified_Then_TheInputsSequenceDecides(uint sequence, P2mrSpendError expected)
    {
        // Arrange: OP_6 OP_CHECKSEQUENCEVERIFY OP_DROP OP_1
        byte[] script = [0x56, 0xb2, 0x75, 0x51];

        // Act
        var (consensus, _) = Run(script, [], 0, sequence);

        // Assert
        Assert.Equal(expected, consensus);
    }

    [Fact]
    public void Given_OpSize_When_ThePreimageHasAnotherLength_Then_TheSpendFails()
    {
        // Arrange: OP_SIZE <32> OP_EQUALVERIFY OP_SHA256 <hash> OP_EQUAL
        var preimage = Enumerable.Repeat((byte)7, 32).ToArray();
        byte[] script = [0x82, 0x01, 0x20, 0x88, 0xa8, 0x20, .. System.Security.Cryptography.SHA256.HashData(preimage), 0x87];

        // Act
        var (right, _) = Run(script, [preimage]);
        var (wrongSize, _) = Run(script, [preimage[..31]]);

        // Assert
        Assert.Equal(P2mrSpendError.None, right);
        Assert.Equal(P2mrSpendError.EqualVerify, wrongSize);
    }

    [Fact]
    public void Given_OpIf_When_Verified_Then_ItIsUnsupportedNeverAPass()
    {
        // Arrange: OP_1 OP_IF OP_1 OP_ENDIF
        var (consensus, standard) = Run([0x51, 0x63, 0x51, 0x68], []);

        // Assert
        Assert.Equal(P2mrSpendError.UnsupportedOpcode, consensus);
        Assert.Equal(P2mrSpendError.UnsupportedOpcode, standard);
    }
}