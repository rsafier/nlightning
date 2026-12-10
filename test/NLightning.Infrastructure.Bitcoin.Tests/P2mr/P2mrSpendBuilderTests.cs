using NBitcoin;

namespace NLightning.Infrastructure.Bitcoin.Tests.P2mr;

using Bitcoin.Crypto.P521;
using Bitcoin.Crypto.Shrincs;
using Bitcoin.P2mr;
using Domain.Crypto.Constants;
using Domain.Crypto.Models;
using Domain.Exceptions;
using Domain.Onchain.P2mr;

/// <summary>
/// The wallet-level spend builder: a tree of a SHRINCS leaf, a three-scheme hybrid leaf and an ECC hybrid leaf,
/// spent through each one, with the result checked by the consensus-vector-tested verifier.
/// </summary>
public class P2mrSpendBuilderTests
{
    private const string FundingTxId = "63e4e7855afc4cffe0ae463e8087fbd6a7f1555dc20658d8384ef27ecd0b2de2";

    private readonly InMemoryShrincsCounterStore _store = new();
    private readonly ShrincsService _shrincs;
    private readonly P521SchnorrService _p521 = new();
    private readonly P2mrSigner _signer;
    private readonly P2mrSpendBuilder _builder;
    private readonly P2mrPqcSigningKey _shrincsKey;
    private readonly P2mrPqcSigningKey _hybridKey;
    private readonly P2mrEccSigningKey _eccKey;
    private readonly P2mrScriptTree _tree;

    public P2mrSpendBuilderTests()
    {
        // One store, bound to the service: the builder and the signer cannot sign with another.
        _shrincs = new ShrincsService(_store);
        _signer = new P2mrSigner(_shrincs, _p521);
        _builder = new P2mrSpendBuilder(_signer, _shrincs);
        var secpSecret = Enumerable.Repeat((byte)0x11, 32).ToArray();
        _shrincsKey = new P2mrPqcSigningKey(P2mrConstants.KeyTypeShrincs, NewShrincsKey(1));
        _hybridKey = new P2mrPqcSigningKey(P2mrConstants.KeyTypeHybridSecp256K1, NewShrincsKey(2),
                                           P521Schnorr.SecretKeyFromSeed("spend builder p521"u8), secpSecret);
        _eccKey = new P2mrEccSigningKey(P521Schnorr.SecretKeyFromSeed("spend builder ecc p521"u8),
                                        Enumerable.Repeat((byte)0x22, 32).ToArray());
        _tree = P2mrScriptTree.FromLeaves([
            P2mrTreeNode.PqcLeaf(_signer.GetPublicKey(_shrincsKey)),
            P2mrTreeNode.PqcLeaf(_signer.GetPublicKey(_hybridKey)),
            P2mrTreeNode.EccLeaf(_signer.GetPublicKey(_eccKey))
        ]);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false, 549, 564 + 1)]
    [InlineData(true, 745, 745 + 16)]
    public async Task Given_TwoCoins_When_SpentThroughAPqcLeaf_Then_EachInputUsesItsOwnCounterAndTheSpendVerifies(
        bool hybrid, int firstSignature, int secondSignature)
    {
        // Arrange
        var key = hybrid ? _hybridKey : _shrincsKey;
        P2mrCoin[] coins = [new(FundingTxId, 0, 60_000), new(FundingTxId, 1, 50_000)];
        P2mrPayment[] payments = [new(P2mrScripts.ScriptPubKey(new byte[32]), 40_000)];

        // Act
        var spend = await _builder.BuildPqcAsync(_tree, key, coins, payments, 2m, cancellationToken: Ct);

        // Assert
        var transaction = Transaction.Load(spend.Transaction, Network.RegTest);
        Assert.Equal([firstSignature, secondSignature], spend.SignatureSizes);
        Assert.Equal(2UL, await _shrincs.PeekNextCounterAsync(key.GetShrincsSecretKey(), Ct));
        Assert.Equal(spend.TxId, transaction.GetHash().ToString());
        Assert.Equal(2, transaction.Outputs.Count);
        Assert.Equal(40_000, transaction.Outputs[0].Value.Satoshi);
        Assert.Equal(_tree.ScriptPubKey, transaction.Outputs[1].ScriptPubKey.ToBytes());
        Assert.Equal(110_000 - 40_000 - spend.FeeSat, spend.ChangeSat);
        Assert.Equal(spend.ChangeSat, transaction.Outputs[1].Value.Satoshi);
        Assert.Equal(spend.VirtualSize * 2, spend.FeeSat);
        var spent = coins.Select(c => new TxOut(Money.Satoshis(c.AmountSat), new Script(_tree.ScriptPubKey))).ToArray();
        for (var i = 0; i < 2; i++)
            Assert.Equal(P2mrSpendError.None, new P2mrSpendVerifier(_signer).Verify(transaction, i, spent));
    }

    [Fact]
    public void Given_ACoin_When_SpentThroughTheEccLeaf_Then_TheSpendVerifiesUntilTheTripwire()
    {
        // Arrange
        P2mrCoin[] coins = [new(FundingTxId, 0, 30_000)];
        P2mrPayment[] payments = [new(P2mrScripts.ScriptPubKey(new byte[32]), 10_000)];

        // Act
        var spend = _builder.BuildEcc(_tree, _eccKey, coins, payments, 1m);
        var tripped = Record.Exception(() => _builder.BuildEcc(_tree, _eccKey, coins, payments, 1m,
                                                               tripwireTripped: true));

        // Assert
        var transaction = Transaction.Load(spend.Transaction, Network.RegTest);
        TxOut[] spent = [new(Money.Satoshis(30_000), new Script(_tree.ScriptPubKey))];
        Assert.Equal([197], spend.SignatureSizes);
        Assert.Equal(P2mrSpendError.None, new P2mrSpendVerifier(_signer).Verify(transaction, 0, spent));
        Assert.Equal(P2mrSpendError.EccDisabled,
                     new P2mrSpendVerifier(_signer).Verify(transaction, 0, spent, eccDisabled: true));
        Assert.IsType<InvalidOperationException>(tripped);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Given_ASignatureMessageAlreadySigned_When_SignedAgain_Then_TheSameBytesAndNoNewCounter(bool hybrid)
    {
        // Arrange: what a rebroadcast or a retransmission needs. The hybrid key's elliptic-curve parts are derived
        // from the keys and the message, so SHRINCS is asked to sign the same bytes again.
        var key = hybrid ? _hybridKey : _shrincsKey;
        var sighash = Enumerable.Repeat((byte)0x42, 32).ToArray();

        // Act
        var first = await _signer.SignPqcAsync(key, sighash, 0x01, cancellationToken: Ct);
        var again = await _signer.SignPqcAsync(key, sighash, 0x01, cancellationToken: Ct);
        var other = await _signer.SignPqcAsync(key, Enumerable.Repeat((byte)0x43, 32).ToArray(), 0x01, cancellationToken: Ct);

        // Assert
        Assert.Equal(first, again);
        Assert.NotEqual(first, other);
        Assert.Equal(2UL, await _shrincs.PeekNextCounterAsync(key.GetShrincsSecretKey(), Ct));
        Assert.Equal(P2mrSpendError.None,
                     _signer.VerifySignature(P2mrConstants.LeafVersionPqc, _signer.GetPublicKey(key), again, (_, _) => sighash));
    }

    [Fact]
    public async Task Given_ChangeBelowDust_When_Built_Then_ItGoesToTheFee()
    {
        // Arrange
        P2mrCoin[] coins = [new(FundingTxId, 0, 11_000)];
        P2mrPayment[] payments = [new(P2mrScripts.ScriptPubKey(new byte[32]), 10_000)];

        // Act
        var spend = await _builder.BuildPqcAsync(_tree, _shrincsKey, coins, payments, 1m, cancellationToken: Ct);

        // Assert
        Assert.Equal(0, spend.ChangeSat);
        Assert.Equal(1_000, spend.FeeSat);
        Assert.Single(Transaction.Load(spend.Transaction, Network.RegTest).Outputs);
    }

    [Fact]
    public async Task Given_TooLittle_When_Built_Then_ItIsRefusedBeforeAnyCounterIsClaimed()
    {
        // Arrange
        P2mrCoin[] coins = [new(FundingTxId, 0, 10_100)];
        P2mrPayment[] payments = [new(P2mrScripts.ScriptPubKey(new byte[32]), 10_000)];

        // Act
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _builder.BuildPqcAsync(_tree, _shrincsKey, coins, payments, 1m, cancellationToken: Ct));

        // Assert
        Assert.Contains("Not enough funds", exception.Message);
        Assert.Equal(0UL, await _shrincs.PeekNextCounterAsync(_shrincsKey.GetShrincsSecretKey(), Ct));
    }

    [Fact]
    public async Task Given_AnEstimate_When_Asked_Then_NothingIsSignedAndNoCounterIsClaimed()
    {
        // Arrange
        P2mrCoin[] coins = [new(FundingTxId, 0, 60_000), new(FundingTxId, 1, 50_000)];
        P2mrPayment[] payments = [new(P2mrScripts.ScriptPubKey(new byte[32]), 40_000)];

        // Act
        var estimate = await _builder.EstimatePqcAsync(_tree, _shrincsKey, coins, payments, 2m, cancellationToken: Ct);
        var spend = await _builder.BuildPqcAsync(_tree, _shrincsKey, coins, payments, 2m, cancellationToken: Ct);

        // Assert: the dry run predicts the real spend exactly and costs no one-time key.
        Assert.Equal(spend.TxId, estimate.TxId);
        Assert.Equal(spend.VirtualSize, estimate.VirtualSize);
        Assert.Equal(spend.FeeSat, estimate.FeeSat);
        Assert.Equal(spend.SignatureSizes, estimate.SignatureSizes);
        Assert.All(Transaction.Load(estimate.Transaction, Network.RegTest).Inputs,
                   input => Assert.All(input.WitScript.Pushes.First(), b => Assert.Equal(0, b)));
        Assert.Equal(2UL, await _shrincs.PeekNextCounterAsync(_shrincsKey.GetShrincsSecretKey(), Ct));
    }

    [Fact]
    public async Task Given_MoreInputsThanCountersLeft_When_Built_Then_ItIsRefusedBeforeAnyCounterIsClaimed()
    {
        // Arrange: the key (depth 4) has five one-time signatures; three are used.
        for (var i = 0; i < 3; i++)
            await _shrincs.SignStatefulAsync(_shrincsKey.GetShrincsSecretKey(), new byte[] { (byte)i }, default,
                                             cancellationToken: Ct);
        P2mrCoin[] coins = [new(FundingTxId, 0, 60_000), new(FundingTxId, 1, 50_000), new(FundingTxId, 2, 50_000)];
        P2mrPayment[] payments = [new(P2mrScripts.ScriptPubKey(new byte[32]), 40_000)];

        // Act
        var refused = await Record.ExceptionAsync(
            () => _builder.BuildPqcAsync(_tree, _shrincsKey, coins, payments, 1m, cancellationToken: Ct));

        // Assert: before the fix the first two inputs were signed, and their counters burned, before the third failed.
        Assert.IsType<ShrincsStateException>(refused);
        Assert.Equal(3UL, await _shrincs.PeekNextCounterAsync(_shrincsKey.GetShrincsSecretKey(), Ct));
    }

    [Fact]
    public async Task Given_AnExhaustedKey_When_Built_Then_ThePolicyDecidesAndTheStatelessSpendVerifies()
    {
        // Arrange: every one-time signature of the key is spent.
        for (var i = 0; i < 5; i++)
            await _shrincs.SignStatefulAsync(_shrincsKey.GetShrincsSecretKey(), new byte[] { (byte)i }, default,
                                             cancellationToken: Ct);
        P2mrCoin[] coins = [new(FundingTxId, 0, 60_000)];
        P2mrPayment[] payments = [new(P2mrScripts.ScriptPubKey(new byte[32]), 40_000)];

        // Act
        var refused = await Record.ExceptionAsync(
            () => _builder.BuildPqcAsync(_tree, _shrincsKey, coins, payments, 1m, cancellationToken: Ct));
        var spend = await _builder.BuildPqcAsync(_tree, _shrincsKey, coins, payments, 1m,
                                                 ShrincsExhaustionPolicy.Stateless, Ct);

        // Assert
        Assert.IsType<ShrincsStateException>(refused);
        Assert.Equal([ShrincsConstants.StatelessSignatureLen + 1], spend.SignatureSizes);
        Assert.Equal(spend.VirtualSize, spend.FeeSat);
    }

    [Fact]
    public async Task Given_AKeyThatIsNotALeaf_When_Built_Then_ItIsRefused()
    {
        // Arrange
        var stranger = new P2mrPqcSigningKey(P2mrConstants.KeyTypeShrincs, NewShrincsKey(9));
        P2mrCoin[] coins = [new(FundingTxId, 0, 60_000)];

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(
            () => _builder.BuildPqcAsync(_tree, stranger, coins, [], 1m, cancellationToken: Ct));
    }

    [Fact]
    public async Task Given_AKeyWhoseCounterStateIsGone_When_Built_Then_ItIsRefusedWhateverThePolicy()
    {
        // Arrange: a leaf of the tree whose SHRINCS key was never recorded in the bound store.
        var service = new ShrincsService(new InMemoryShrincsCounterStore());
        var signer = new P2mrSigner(service, _p521);
        var builder = new P2mrSpendBuilder(signer, service);
        P2mrCoin[] coins = [new(FundingTxId, 0, 60_000)];
        P2mrPayment[] payments = [new(P2mrScripts.ScriptPubKey(new byte[32]), 40_000)];

        // Act
        var refused = await Record.ExceptionAsync(
            () => builder.BuildPqcAsync(_tree, _shrincsKey, coins, payments, 1m, ShrincsExhaustionPolicy.Stateless, Ct));
        var stateless = builder.BuildPqcStateless(_tree, _hybridKey, coins, payments, 1m);

        // Assert: missing state never falls back by itself; the explicit stateless spend needs no state at all.
        Assert.IsType<ShrincsStateException>(refused);
        Assert.Equal([64 + 132 + ShrincsConstants.StatelessSignatureLen + 1], stateless.SignatureSizes);
        Assert.Equal(stateless.VirtualSize, stateless.FeeSat);
    }

    private byte[] NewShrincsKey(byte seed)
    {
        var secretKey = _shrincs.GenerateKey(Enumerable.Repeat(seed, ShrincsConstants.SeedLen).ToArray(),
                                             ShrincsStructure.Unbalanced(4)).SecretKey;
        _store.Register(_shrincs.GetPublicKey(secretKey));
        return secretKey;
    }
}