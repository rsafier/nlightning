using System.Security.Cryptography;
using System.Text.Json;

namespace NLightning.Pqln.Tests;

using Infrastructure.Bitcoin.Crypto.P521;
using Infrastructure.Bitcoin.Crypto.Shrincs;

/// <summary>
/// The peer's keys, script trees and transactions against what py-pqln itself builds
/// (<c>Vectors/pqln_vectors.json</c>, written by <c>gen_pqln_vectors.py</c> with py-pqln at <c>d5737a3</c>): byte for
/// byte, from both sides of the channel.
/// </summary>
public class PqlnVectorTests : IDisposable
{
    private static readonly JsonElement s_vectors = Load();
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("nltg-pqln-vectors-");
    private readonly ShrincsService _shrincs = new(new InMemoryShrincsCounterStore());
    private readonly P521SchnorrService _p521 = new();

    public static TheoryData<int, bool> CommitmentCases
    {
        get
        {
            var data = new TheoryData<int, bool>();
            for (var i = 0; i < s_vectors.GetProperty("commitments").GetArrayLength(); i++)
            {
                data.Add(i, true);
                data.Add(i, false);
            }

            return data;
        }
    }

    public static TheoryData<int, bool> ClosingCases
    {
        get
        {
            var data = new TheoryData<int, bool>();
            for (var i = 0; i < s_vectors.GetProperty("closings").GetArrayLength(); i++)
            {
                data.Add(i, true);
                data.Add(i, false);
            }

            return data;
        }
    }

    public void Dispose()
    {
        _directory.Delete(true);
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData("opener")]
    [InlineData("accepter")]
    public async Task Given_ASeed_When_ChannelKeysAreDerived_Then_TheyArePyPqlnsKeysAndNodeId(string party)
    {
        // Arrange
        var seed = Convert.FromHexString(s_vectors.GetProperty("seeds").GetProperty(party).GetString()!);

        // Act
        var keys = (await KeysAsync(party)).Public();
        var nodeId = Convert.ToHexStringLower(SHA256.HashData([.. seed, .. "pqln/node_id"u8]));

        // Assert
        Assert.Equal(s_vectors.GetProperty("node_ids").GetProperty(party).GetString(), nodeId);
        foreach (var expected in s_vectors.GetProperty("keys").GetProperty(party).EnumerateObject())
            Assert.Equal(expected.Value.GetString(), keys[expected.Name]);
    }

    [Theory]
    [InlineData("opener")]
    [InlineData("accepter")]
    public async Task Given_TheFirstCounter_When_TheFundingKeysSign_Then_TheSignaturesArePyPqlns(string party)
    {
        // Arrange
        var keys = await KeysAsync(party);
        var sighash = Convert.FromHexString(s_vectors.GetProperty("commitments")[0].GetProperty("sighash").GetString()!);
        var theirShrincs = Convert.FromHexString(s_vectors.GetProperty("signatures").GetProperty(party).GetString()!);
        var theirP521 = Convert.FromHexString(s_vectors.GetProperty("p521_signatures").GetProperty(party).GetString()!);
        var publicKeys = keys.Public();

        // Act
        var signature = await keys.SignPqcAsync("funding", sighash, TestContext.Current.CancellationToken);
        var again = await keys.SignPqcAsync("funding", sighash, TestContext.Current.CancellationToken);
        var other = await keys.SignPqcAsync("funding", new byte[32], TestContext.Current.CancellationToken);

        // Assert: stateful signing is deterministic; the same message again (a retransmission) is the same signature
        // from the same one-time key, and another message takes the next one.
        Assert.Equal(theirShrincs, signature);
        Assert.Equal(signature, again);
        Assert.NotEqual(signature, other);
        Assert.Equal(PqlnChannelKeys.PqcSignatureLen, other.Length);
        Assert.True(keys.VerifyPqc(Convert.FromHexString(publicKeys["funding"]), sighash, theirShrincs));
        Assert.True(keys.VerifyEcc(Convert.FromHexString(publicKeys["funding_ecc"]), sighash, theirP521));
        Assert.False(keys.VerifyPqc(Convert.FromHexString(publicKeys["htlc"]), sighash, theirShrincs));
        Assert.False(keys.VerifyPqc(Convert.FromHexString(publicKeys["funding"]), sighash, [.. theirShrincs[..^1], 0x02]));
        Assert.Equal(2UL, (await keys.CountersAsync(TestContext.Current.CancellationToken))["funding"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Given_BothKeySets_When_TheFundingTreeIsBuilt_Then_ItIsPyPqlnsFromEitherSide(bool asOpener)
    {
        // Arrange
        var transactions = new PqlnTransactions(Data(asOpener));

        // Act
        var funding = transactions.Funding();

        // Assert
        Assert.Equal(s_vectors.GetProperty("funding_script_pubkey").GetString(), Hex(funding.ScriptPubKey));
        foreach (var leaf in s_vectors.GetProperty("funding_leaves").EnumerateObject())
        {
            Assert.Equal(leaf.Value.GetProperty("script").GetString(), Hex(funding.Leaf(leaf.Name).Script!));
            Assert.Equal(leaf.Value.GetProperty("version").GetInt32(), funding.Leaf(leaf.Name).LeafVersion);
            Assert.Equal(leaf.Value.GetProperty("branch").GetString(), Hex(funding.ControlBlock(leaf.Name)[1..]));
        }

        Assert.Equal(s_vectors.GetProperty("obscure").GetInt64(), transactions.Obscure());
    }

    [Theory]
    [MemberData(nameof(CommitmentCases))]
    public void Given_ASnapshot_When_TheCommitmentIsBuilt_Then_EveryByteIsPyPqlns(int index, bool asOpener)
    {
        // Arrange
        var vector = s_vectors.GetProperty("commitments")[index];
        var transactions = new PqlnTransactions(Data(asOpener));
        var holderParty = vector.GetProperty("holder").GetString()!;
        var holderIsLocal = holderParty == (asOpener ? "opener" : "accepter");
        var n = vector.GetProperty("n").GetInt64();
        var snapshot = Snapshot(vector.GetProperty("snap"));
        var revocationHash = Convert.FromHexString(vector.GetProperty("revocation_hash").GetString()!);

        // Act
        var (tx, outputs) = transactions.Commitment(holderIsLocal, n, snapshot, revocationHash);
        var htlcTxs = transactions.HtlcTxs(holderIsLocal, tx, outputs, revocationHash);

        // Assert
        Assert.Equal(vector.GetProperty("tx").GetString(), tx.ToHex());
        Assert.Equal(vector.GetProperty("txid").GetString(), tx.GetHash().ToString());
        Assert.Equal(vector.GetProperty("sighash").GetString(), Hex(transactions.CommitmentSighash(tx)));
        Assert.Equal(n, transactions.CommitmentNumberOf(tx));
        var expectedOutputs = vector.GetProperty("outputs").EnumerateArray().ToList();
        Assert.Equal(expectedOutputs.Count, outputs.Count);
        for (var i = 0; i < outputs.Count; i++)
        {
            Assert.Equal(expectedOutputs[i].GetProperty("kind").GetString(), outputs[i].Kind);
            Assert.Equal(expectedOutputs[i].GetProperty("amount").GetInt64(), outputs[i].Amount);
            foreach (var leaf in expectedOutputs[i].GetProperty("leaves").EnumerateObject())
            {
                Assert.Equal(leaf.Value.GetProperty("script").GetString(), Hex(outputs[i].Tree.Leaf(leaf.Name).Script!));
                Assert.Equal(leaf.Value.GetProperty("branch").GetString(), Hex(outputs[i].Tree.ControlBlock(leaf.Name)[1..]));
            }
        }

        var expectedHtlcTxs = vector.GetProperty("htlc_txs").EnumerateObject().ToList();
        Assert.Equal(expectedHtlcTxs.Select(h => long.Parse(h.Name)).Order(), htlcTxs.Keys);
        foreach (var expected in expectedHtlcTxs)
        {
            var htlcTx = htlcTxs[long.Parse(expected.Name)];
            Assert.Equal(expected.Value.GetProperty("tx").GetString(), htlcTx.Tx.ToHex());
            Assert.Equal(expected.Value.GetProperty("sighash").GetString(), Hex(PqlnTransactions.HtlcSighash(htlcTx)));
            Assert.Equal(expected.Value.GetProperty("offered").GetBoolean(), htlcTx.Offered);
            Assert.Equal(expected.Value.GetProperty("fee").GetInt64(),
                         transactions.HtlcTxFee(holderIsLocal, htlcTx.Htlc, revocationHash));
        }
    }

    [Theory]
    [InlineData("opener")]
    [InlineData("accepter")]
    public async Task Given_ACommitmentNumber_When_TheSecretIsDerived_Then_ItAndItsHashArePyPqlns(string party)
    {
        // Arrange
        var keys = await KeysAsync(party);

        // Act & Assert
        foreach (var vector in s_vectors.GetProperty("commitments").EnumerateArray()
                                        .Where(v => v.GetProperty("holder").GetString() == party))
        {
            var n = vector.GetProperty("n").GetInt64();
            Assert.Equal(vector.GetProperty("per_commitment_secret").GetString(), Hex(keys.PerCommitmentSecret(n)));
            Assert.Equal(vector.GetProperty("revocation_hash").GetString(), Hex(keys.RevocationHash(n)));
        }
    }

    [Theory]
    [MemberData(nameof(ClosingCases))]
    public void Given_ShutdownScripts_When_TheClosingTransactionIsBuilt_Then_FeeBytesAndSighashArePyPqlns(int index,
        bool asOpener)
    {
        // Arrange
        var vector = s_vectors.GetProperty("closings")[index];
        var data = Data(asOpener);
        data.Snap = Snapshot(s_vectors.GetProperty("commitments")[vector.GetProperty("snap").GetInt32()].GetProperty("snap"));
        data.Shutdown = s_vectors.GetProperty("shutdown").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!);
        var transactions = new PqlnTransactions(data);
        var leaf = vector.GetProperty("leaf").GetString()!;

        // Act
        var fee = transactions.ClosingFee(leaf);
        var tx = transactions.ClosingTx(fee);

        // Assert
        Assert.Equal(vector.GetProperty("fee").GetInt64(), fee);
        Assert.Equal(vector.GetProperty("tx").GetString(), tx.ToHex());
        Assert.Equal(vector.GetProperty("sighash").GetString(), Hex(transactions.ClosingSighash(tx, leaf)));
    }

    [Fact]
    public void Given_AnOpenerThatCannotPayTheFee_When_TheCommitmentIsBuilt_Then_ItIsRefused()
    {
        // Arrange
        var transactions = new PqlnTransactions(Data(true));
        var snapshot = new PqlnSnapshot { OpenerMsat = 500_000, AccepterMsat = 999_500_000 };

        // Act & Assert
        Assert.Throws<PqlnProtocolException>(() => transactions.Commitment(true, 1, snapshot, new byte[32]));
    }

    private Task<PqlnChannelKeys> KeysAsync(string party) =>
        PqlnChannelKeys.LoadAsync(Convert.FromHexString(s_vectors.GetProperty("seeds").GetProperty(party).GetString()!),
                                  Path.Combine(_directory.FullName, party),
                                  s_vectors.GetProperty("index").GetProperty(party).GetInt32(), _shrincs, _p521,
                                  TestContext.Current.CancellationToken);

    /// <summary>The channel of the vectors as its opener or its accepter sees it.</summary>
    private static PqlnChannelData Data(bool asOpener)
    {
        var parameters = s_vectors.GetProperty("params");
        var me = asOpener ? "opener" : "accepter";
        var them = asOpener ? "accepter" : "opener";
        Dictionary<string, string> KeysOf(string party) =>
            s_vectors.GetProperty("keys").GetProperty(party).EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!);

        return new PqlnChannelData
        {
            IsOpener = asOpener,
            LocalKeys = KeysOf(me),
            RemoteKeys = KeysOf(them),
            LocalDelay = parameters.GetProperty(me + "_delay").GetInt32(),
            RemoteDelay = parameters.GetProperty(them + "_delay").GetInt32(),
            FundingSat = parameters.GetProperty("funding_sat").GetInt64(),
            FeeRate = parameters.GetProperty("feerate").GetInt32(),
            DustLimit = parameters.GetProperty("dust_limit").GetInt64(),
            FundingTxId = parameters.GetProperty("funding_txid").GetString(),
            FundingVout = parameters.GetProperty("funding_vout").GetInt32()
        };
    }

    private static PqlnSnapshot Snapshot(JsonElement snap) => new()
    {
        OpenerMsat = snap.GetProperty("bal").GetProperty("opener").GetInt64(),
        AccepterMsat = snap.GetProperty("bal").GetProperty("accepter").GetInt64(),
        Htlcs = snap.GetProperty("htlcs").EnumerateArray().Select(h => new PqlnHtlc
        {
            Id = h.GetProperty("id").GetInt64(),
            Offerer = h.GetProperty("offerer").GetString()!,
            AmountMsat = h.GetProperty("amount_msat").GetInt64(),
            PaymentHash = h.GetProperty("payment_hash").GetString()!,
            CltvExpiry = h.GetProperty("cltv_expiry").GetInt32()
        }).ToList()
    };

    private static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);

    private static JsonElement Load()
    {
        using var document = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Vectors", "pqln_vectors.json")));
        return document.RootElement.Clone();
    }
}