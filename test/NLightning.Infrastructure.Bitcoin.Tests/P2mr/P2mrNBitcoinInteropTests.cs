using NBitcoin;

namespace NLightning.Infrastructure.Bitcoin.Tests.P2mr;

using Domain.Onchain.P2mr;

/// <summary>
/// What NBitcoin 10 does with witness version 2: our own bech32m codec (<see cref="P2mrAddress"/>) must agree with
/// NBitcoin's encoder, and NBitcoin must accept a P2MR output and address as an unknown witness program, so its
/// transaction types can carry them.
/// </summary>
public class P2mrNBitcoinInteropTests
{
    private static readonly byte[] s_root =
        Convert.FromHexString("10453cd0e19092b6c91ca666ce55c45c39a73662df455b202cafff718cafc284");

    [Theory]
    [InlineData("tb")]
    [InlineData("bc")]
    [InlineData("bcrt")]
    public void Given_AMerkleRoot_When_Encoded_Then_NBitcoinsBech32mEncoderAgrees(string hrp)
    {
        // Arrange
        var encoder = NBitcoin.DataEncoders.Encoders.Bech32(hrp);

        // Act
        var address = P2mrAddress.Encode(hrp, s_root);

        // Assert
        Assert.Equal(encoder.Encode(P2mrConstants.WitnessVersion, s_root), address);
        Assert.StartsWith(hrp + "1z", address);
        Assert.True(P2mrAddress.TryDecode(address, out var decodedHrp, out var decodedRoot));
        Assert.Equal(hrp, decodedHrp);
        Assert.Equal(s_root, decodedRoot);
    }

    [Fact]
    public void Given_AP2mrAddress_When_NBitcoinParsesIt_Then_ItRefusesWitnessVersion2()
    {
        // Arrange: NBitcoin 10.0.14 knows witness versions 0 and 1 only, so the wallet never asks it for a P2MR
        // address and uses P2mrAddress and the raw script instead.
        var address = P2mrAddress.Encode("tb", s_root);
        var script = new Script(P2mrScripts.ScriptPubKey(s_root));

        // Act
        var parse = Record.Exception(() => BitcoinAddress.Create(address, NBitcoin.Bitcoin.Instance.Signet));
        var fromScript = script.GetDestinationAddress(NBitcoin.Bitcoin.Instance.Signet);

        // Assert
        Assert.IsType<FormatException>(parse);
        Assert.Null(fromScript);
    }

    [Fact]
    public void Given_AP2mrOutput_When_NBitcoinCarriesIt_Then_TheTransactionRoundTrips()
    {
        // Arrange
        var transaction = Transaction.Create(NBitcoin.Bitcoin.Instance.Signet);
        transaction.Version = 2;
        transaction.Inputs.Add(new OutPoint(uint256.One, 3));
        transaction.Inputs[0].WitScript = new WitScript(new[] { new byte[6000], new byte[] { 0x51 }, new byte[33] }, true);
        transaction.Outputs.Add(Money.Satoshis(1234), new Script(P2mrScripts.ScriptPubKey(s_root)));

        // Act
        var parsed = Transaction.Load(transaction.ToBytes(), NBitcoin.Bitcoin.Instance.Signet);

        // Assert
        Assert.Equal(P2mrScripts.ScriptPubKey(s_root), parsed.Outputs[0].ScriptPubKey.ToBytes());
        Assert.Equal(6000, parsed.Inputs[0].WitScript.Pushes.First().Length);
        Assert.Equal(transaction.GetHash(), parsed.GetHash());
    }
}