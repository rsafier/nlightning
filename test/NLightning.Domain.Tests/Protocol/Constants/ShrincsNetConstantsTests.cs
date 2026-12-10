namespace NLightning.Domain.Tests.Protocol.Constants;

using Domain.Protocol.Constants;
using Domain.Protocol.ValueObjects;

public class ShrincsNetConstantsTests
{
    [Fact]
    public void Given_TheChallenge_When_TheMessageStartIsComputed_Then_ItIsThePublishedMagic()
    {
        // Arrange
        var challenge = Convert.FromHexString(ShrincsNetConstants.SignetChallengeHex);

        // Act
        var magic = ShrincsNetConstants.ComputeNetworkMagic(challenge);

        // Assert
        Assert.Equal(ShrincsNetConstants.NetworkMagicHex, Convert.ToHexStringLower(magic));
    }

    [Fact]
    public void Given_TheDefaultSignetChallenge_When_TheMessageStartIsComputed_Then_ItIsSignets()
    {
        // Arrange: the default signet's challenge and its well-known message start 0a03cf40.
        var challenge = Convert.FromHexString(
            "512103ad5e0edad18cb1f0fc0d28a3d4f1f3e445640337489abb10404f2d1e086be430210359ef5021964fe22d6f8e05b2463c9540"
          + "ce96883fe3b278760f048f5189f2e6c452ae");

        // Act
        var magic = ShrincsNetConstants.ComputeNetworkMagic(challenge);

        // Assert
        Assert.Equal("0a03cf40", Convert.ToHexStringLower(magic));
    }

    [Fact]
    public void Given_ExperimentalFeaturesOff_When_TheNetworkIsRegistered_Then_ItIsRefused()
    {
        // Act
        var exception = Assert.Throws<InvalidOperationException>(() => ShrincsNetConstants.Register(false));

        // Assert
        Assert.Contains("AllowExperimentalFeatures", exception.Message);
        Assert.False(BitcoinNetwork.IsBuiltIn(ShrincsNetConstants.Name));
    }

    [Theory]
    [InlineData("shrincsnet")]
    [InlineData("ShrincsNet")]
    public void Given_TheReservedName_When_UsedAsAPlainCustomSignet_Then_ItIsRefused(string name)
    {
        // Arrange: the bypass the review found, Node:CustomSignet:Name with the experimental network's name.
        var options = new Domain.Node.Options.CustomSignetOptions { Name = name };

        // Act
        var register = Record.Exception(options.Register);
        var errors = options.GetValidationErrors(BitcoinNetwork.Signet);

        // Assert
        Assert.IsType<InvalidOperationException>(register);
        Assert.Contains(errors, e => e.Contains("AllowExperimentalFeatures"));
        Assert.False(BitcoinNetwork.IsCustomSignet(name));
    }
}