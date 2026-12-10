namespace NLightning.Infrastructure.Bitcoin.Tests.P2mr;

/// <summary>
/// Every spend of the node's functional test <c>feature_p2mr.py</c> (<c>p2mr_script_vectors.json</c>, 152 cases):
/// our spend verifier must give the node's result under the consensus rules and under the standardness flags.
/// </summary>
public class P2mrScriptVectorTests
{
    private const string File = "p2mr_script_vectors.json";
    private const int VectorCount = 152;

    public static TheoryData<int> Cases => P2mrVectorKit.Indexes(VectorCount);

    [Fact]
    public void Given_TheVectorFile_When_Counted_Then_EveryCaseIsATheoryRow()
    {
        Assert.Equal(VectorCount, P2mrVectorKit.Load(File).GetArrayLength());
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Given_ANodeSpendVector_When_Verified_Then_ConsensusAndStandardResultsMatch(int index)
    {
        // Arrange
        var vector = P2mrVectorKit.Load(File)[index];
        var comment = vector.GetProperty("comment").GetString();
        var transaction = P2mrVectorKit.ParseTransaction(P2mrVectorKit.Hex(vector, "tx"));
        var spent = new[] { P2mrVectorKit.ParseTxOut(P2mrVectorKit.Hex(vector, "prevout")) };
        var verifier = P2mrVectorKit.NewVerifier();

        // Act
        var consensus = verifier.Verify(transaction, 0, spent, standard: false);
        var standard = verifier.Verify(transaction, 0, spent, standard: true);

        // Assert
        Assert.True(P2mrVectorKit.Error(vector.GetProperty("error")) == consensus, $"{comment}: consensus {consensus}");
        Assert.True(P2mrVectorKit.Error(vector.GetProperty("standard_error")) == standard,
                    $"{comment}: standard {standard}");
    }

    /// <summary>The spends that are valid before the Tripwire.</summary>
    public static TheoryData<int> ValidCases
    {
        get
        {
            var data = new TheoryData<int>();
            var vectors = P2mrVectorKit.Load(File);
            for (var i = 0; i < vectors.GetArrayLength(); i++)
                if (vectors[i].GetProperty("error").ValueKind == System.Text.Json.JsonValueKind.Null)
                    data.Add(i);

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(ValidCases))]
    public void Given_ANodeSpendVector_When_TheTripwireIsTripped_Then_OnlyEccLeavesAreRefused(int index)
    {
        // Arrange
        var vector = P2mrVectorKit.Load(File)[index];
        var transaction = P2mrVectorKit.ParseTransaction(P2mrVectorKit.Hex(vector, "tx"));
        var spent = new[] { P2mrVectorKit.ParseTxOut(P2mrVectorKit.Hex(vector, "prevout")) };

        // Act
        var result = P2mrVectorKit.NewVerifier().Verify(transaction, 0, spent, standard: false, eccDisabled: true);

        // Assert
        Assert.Equal(vector.GetProperty("ecc").GetBoolean() ? Domain.Onchain.P2mr.P2mrSpendError.EccDisabled
                                                            : Domain.Onchain.P2mr.P2mrSpendError.None, result);
    }
}