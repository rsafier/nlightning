using System.Text.Json.Nodes;

namespace NLightning.Pqln.Tests.Interop;

/// <summary>
/// Our experimental peer against a real py-pqln node (<c>ZeusLN/py-pqln</c> at <c>d5737a3</c>) on a P2MR regtest,
/// mirroring its <c>tests/e2e_regtest.py</c> in both roles: opens, payments both ways, cooperative closes through
/// the SHRINCS and the P-521 leaf, force closes with sweeps, revoked commitments with penalties, and HTLCs resolved
/// on chain. Explicit: run through <c>scripts/run-pqln-interop.sh</c>.
/// </summary>
[Trait("Category", "Pqln")]
public class PqlnInteropTests : IClassFixture<PqlnRegtestFixture>
{
    private const int Delay = PqlnRegtestFixture.Delay;
    private const int PqcSignatureLen = 661;
    private const int EccSignatureLen = 133;

    private readonly PqlnRegtestFixture _net;

    public PqlnInteropTests(PqlnRegtestFixture net)
    {
        _net = net;
    }

    [Fact(Explicit = true)]
    public async Task Given_WeOpen_When_PaidBothWays_Then_WeCloseCooperativelyThroughTheShrincsLeaf()
    {
        // Arrange
        var channel = await OpenFromUsAsync(1_000_000);

        // Act
        await PayAsync(fromUs: true, 200_000_000);
        await PayAsync(fromUs: false, 50_000_000);
        var ours = await _net.OurChannelAsync(channel);
        var theirs = await _net.PyChannelAsync(channel);
        var close = await _net.OursAsync("close", channel, "pqc");
        var closingTxId = close!["closing_txid"]!.GetValue<string>();
        await _net.WaitForAsync(() => _net.ConfirmedAsync(closingTxId), "closing confirmed", mine: true);
        await WaitBothAsync(channel, "CLOSED");

        // Assert
        Assert.Equal(850_000_000, ours["local_msat"]!.GetValue<long>());
        Assert.Equal(150_000_000, theirs["local_msat"]!.GetValue<long>());
        Assert.Equal(4, ours["local_n"]!.GetValue<long>());
        Assert.Equal(4, theirs["local_n"]!.GetValue<long>());
        var tx = await _net.TxAsync(closingTxId);
        Assert.Equal([PqcSignatureLen, PqcSignatureLen], WitnessSizes(tx, 0).Take(2));
        Assert.Equal(150_000, Outputs(tx).Min());
        _net.Record($"(a) we open, pay both ways, we close (pqc leaf): funding {Funding(ours)}, closing {closingTxId} "
                  + $"({tx["vsize"]} vB), outputs {string.Join("/", Outputs(tx).Order())}");
    }

    [Fact(Explicit = true)]
    public async Task Given_WeOpen_When_PyClosesThroughTheEccLeaf_Then_BothP521SignaturesVerify()
    {
        // Arrange
        var channel = await OpenFromUsAsync(300_000);
        await PayAsync(fromUs: true, 100_000_000);

        // Act
        var close = await _net.PyAsync("close", channel, "ecc");
        var closingTxId = close!["closing_txid"]!.GetValue<string>();
        await _net.WaitForAsync(() => _net.ConfirmedAsync(closingTxId), "closing confirmed", mine: true);
        await WaitBothAsync(channel, "CLOSED");

        // Assert
        var tx = await _net.TxAsync(closingTxId);
        Assert.Equal([EccSignatureLen, EccSignatureLen], WitnessSizes(tx, 0).Take(2));
        Assert.Equal(0xc5, Convert.FromHexString(tx["vin"]![0]!["txinwitness"]!.AsArray()[^1]!.GetValue<string>())[0]);
        _net.Record($"(a) we open, py closes (ecc leaf, two P-521 signatures): closing {closingTxId} ({tx["vsize"]} vB)");
    }

    [Fact(Explicit = true)]
    public async Task Given_PyOpens_When_PaidBothWays_Then_PyClosesCooperatively()
    {
        // Arrange
        var channel = await OpenFromPyAsync(1_000_000);

        // Act
        await PayAsync(fromUs: false, 200_000_000);
        await PayAsync(fromUs: true, 50_000_000);
        var ours = await _net.OurChannelAsync(channel);
        var theirs = await _net.PyChannelAsync(channel);
        var close = await _net.PyAsync("close", channel, "pqc");
        var closingTxId = close!["closing_txid"]!.GetValue<string>();
        await _net.WaitForAsync(() => _net.ConfirmedAsync(closingTxId), "closing confirmed", mine: true);
        await WaitBothAsync(channel, "CLOSED");

        // Assert
        Assert.Equal(150_000_000, ours["local_msat"]!.GetValue<long>());
        Assert.Equal(850_000_000, theirs["local_msat"]!.GetValue<long>());
        Assert.Equal(4, ours["local_n"]!.GetValue<long>());
        var tx = await _net.TxAsync(closingTxId);
        Assert.Equal([PqcSignatureLen, PqcSignatureLen], WitnessSizes(tx, 0).Take(2));
        Assert.Equal(150_000, Outputs(tx).Min());
        _net.Record($"(b) py opens, pay both ways, py closes (pqc leaf): funding {Funding(ours)}, closing {closingTxId} "
                  + $"({tx["vsize"]} vB), outputs {string.Join("/", Outputs(tx).Order())}");
    }

    [Fact(Explicit = true)]
    public async Task Given_WeOpen_When_WeForceClose_Then_PySweepsAtOnceAndWeSweepAfterTheDelay()
    {
        // Arrange
        var channel = await OpenFromUsAsync(500_000);
        await PayAsync(fromUs: true, 120_000_000);

        // Act
        var force = await _net.OursAsync("forceclose", channel);
        var commitment = force!["txid"]!.GetValue<string>();
        await _net.MineAsync(1);
        var theirSweep = await PyJobAsync(channel, "remote_to_us");
        await _net.MineAsync(Delay);
        var ourSweep = await OurJobAsync(channel, "local_delayed");
        await _net.WaitForAsync(async () => await _net.ConfirmedAsync(theirSweep) && await _net.ConfirmedAsync(ourSweep),
                                "sweeps confirmed", mine: true);

        // Assert
        Assert.True(Outputs(await _net.TxAsync(theirSweep)).Single() > 119_000);
        Assert.True(Outputs(await _net.TxAsync(ourSweep)).Single() > 378_000);
        Assert.Equal((uint)Delay, (await _net.TxAsync(ourSweep))["vin"]![0]!["sequence"]!.GetValue<uint>());
        _net.Record($"(c) we force close: commitment {force["n"]} {commitment} ({force["vsize"]} vB), py to_remote sweep "
                  + $"{theirSweep}, our to_local sweep after {Delay} blocks {ourSweep}");
    }

    [Fact(Explicit = true)]
    public async Task Given_PyOpens_When_PyForceCloses_Then_WeSweepAtOnceAndPySweepsAfterTheDelay()
    {
        // Arrange
        var channel = await OpenFromPyAsync(500_000);
        await PayAsync(fromUs: false, 120_000_000);

        // Act
        var force = await _net.PyAsync("forceclose", channel);
        var commitment = force!["txid"]!.GetValue<string>();
        await _net.MineAsync(1);
        var ourSweep = await OurJobAsync(channel, "remote_to_us");
        await _net.MineAsync(Delay);
        var theirSweep = await PyJobAsync(channel, "local_delayed");
        await _net.WaitForAsync(async () => await _net.ConfirmedAsync(theirSweep) && await _net.ConfirmedAsync(ourSweep),
                                "sweeps confirmed", mine: true);

        // Assert
        Assert.True(Outputs(await _net.TxAsync(ourSweep)).Single() > 119_000);
        Assert.Equal("remote_commitment", (await _net.OurChannelAsync(channel))["close_kind"]!.GetValue<string>());
        _net.Record($"(c) py force closes: commitment {force["n"]} {commitment} ({force["vsize"]} vB), our to_remote sweep "
                  + $"{ourSweep}, py to_local sweep after {Delay} blocks {theirSweep}");
    }

    [Fact(Explicit = true)]
    public async Task Given_PyBroadcastsARevokedCommitment_When_WeSeeIt_Then_WeTakeEveryOutput()
    {
        // Arrange: py's commitment 2 pays py 300k; its commitment 4 pays it 200k, so 2 is revoked.
        var channel = await OpenFromUsAsync(800_000);
        await PayAsync(fromUs: true, 300_000_000);
        await PayAsync(fromUs: false, 100_000_000);
        Assert.Equal(4, (await _net.PyChannelAsync(channel))["local_n"]!.GetValue<long>());

        // Act
        var cheat = await _net.PyAsync("cheat", channel, 2);
        await _net.WaitForAsync(async () => (await _net.OurChannelAsync(channel))["penalty_txid"] is not null, "our penalty", 120);
        var ours = await _net.OurChannelAsync(channel);
        var penalty = ours["penalty_txid"]!.GetValue<string>();
        await _net.WaitForAsync(() => _net.ConfirmedAsync(penalty), "penalty confirmed", mine: true);

        // Assert
        var tx = await _net.TxAsync(penalty);
        Assert.Equal(2, tx["vin"]!.AsArray().Count);
        Assert.True(Outputs(tx).Single() > 790_000);
        Assert.Equal("revoked_remote_commitment", ours["close_kind"]!.GetValue<string>());
        _net.Record($"(d) py cheats: revoked commitment 2 {cheat!["txid"]}, our penalty {penalty} ({tx["vsize"]} vB, "
                  + $"2 inputs) takes {Outputs(tx).Single()} of 800000 sat");
    }

    [Fact(Explicit = true)]
    public async Task Given_WeBroadcastARevokedCommitment_When_PySeesIt_Then_PyTakesEveryOutput()
    {
        // Arrange: our commitment 2 pays us 300k; our commitment 4 pays us 200k, so 2 is revoked.
        var channel = await OpenFromPyAsync(800_000);
        await PayAsync(fromUs: false, 300_000_000);
        await PayAsync(fromUs: true, 100_000_000);
        Assert.Equal(4, (await _net.OurChannelAsync(channel))["local_n"]!.GetValue<long>());

        // Act
        var cheat = await _net.OursAsync("cheat", channel, 2);
        await _net.WaitForAsync(async () => (await _net.PyChannelAsync(channel))["penalty_txid"]?.GetValue<string>() is not null,
                                "py's penalty", 120);
        var theirs = await _net.PyChannelAsync(channel);
        var penalty = theirs["penalty_txid"]!.GetValue<string>();
        await _net.WaitForAsync(() => _net.ConfirmedAsync(penalty), "penalty confirmed", mine: true);

        // Assert
        var tx = await _net.TxAsync(penalty);
        Assert.Equal(2, tx["vin"]!.AsArray().Count);
        Assert.True(Outputs(tx).Single() > 790_000);
        Assert.Equal("revoked_remote_commitment", theirs["close_kind"]!.GetValue<string>());
        _net.Record($"(d) we cheat (regtest test command): our revoked commitment 2 {cheat!["txid"]}, py's penalty {penalty} "
                  + $"({tx["vsize"]} vB) takes {Outputs(tx).Single()} of 800000 sat");
    }

    [Fact(Explicit = true)]
    public async Task Given_WeHoldAnHtlc_When_WeForceClose_Then_OurHtlcSuccessTransactionAndItsSweepConfirm()
    {
        // Arrange
        var channel = await OpenFromPyAsync(600_000);
        var invoice = (await _net.OursAsync("invoice", 250_000_000, "hold"))!["invoice"]!.GetValue<string>();
        await _net.PyAsync("payasync", invoice);
        await _net.WaitForAsync(async () => (await _net.OurChannelAsync(channel))["htlcs"]!.AsArray().Count == 1, "held HTLC");

        // Act
        var force = await _net.OursAsync("forceclose", channel);
        await _net.MineAsync(1);
        var htlcSuccess = await OurJobAsync(channel, "htlc_tx");
        await _net.WaitForAsync(() => _net.ConfirmedAsync(htlcSuccess), "HTLC-success confirmed", mine: true);
        await _net.MineAsync(Delay);
        var sweep = await OurJobAsync(channel, "htlc_out");
        await _net.WaitForAsync(() => _net.ConfirmedAsync(sweep), "HTLC output sweep confirmed", mine: true);
        var theirSweep = await PyJobAsync(channel, "remote_to_us");

        // Assert
        var tx = await _net.TxAsync(htlcSuccess);
        Assert.Equal([PqcSignatureLen, PqcSignatureLen, 32], WitnessSizes(tx, 0).Take(3));
        Assert.True(Outputs(await _net.TxAsync(sweep)).Single() > 245_000);
        _net.Record($"(e) we hold an HTLC and force close: commitment {force!["n"]} {force["txid"]} ({force["vsize"]} vB), "
                  + $"our HTLC-success {htlcSuccess} ({tx["vsize"]} vB), its output swept after {Delay} blocks {sweep}; "
                  + $"py to_remote sweep {theirSweep}");
    }

    [Fact(Explicit = true)]
    public async Task Given_PyHoldsAnHtlc_When_PyForceCloses_Then_PysHtlcSuccessSignedByUsConfirms()
    {
        // Arrange: py-pqln's own scenario 4, with us as the payer who pre-signed its HTLC-success transaction.
        var channel = await OpenFromUsAsync(600_000);
        var invoice = (await _net.PyAsync("invoice", 250_000_000, "hold"))!["invoice"]!.GetValue<string>();
        await _net.OursAsync("payasync", invoice);
        Assert.Single((await _net.PyChannelAsync(channel))["htlcs"]!.AsArray());

        // Act
        var force = await _net.PyAsync("forceclose", channel);
        await _net.MineAsync(1);
        var htlcSuccess = await PyJobAsync(channel, "htlc_tx");
        await _net.WaitForAsync(() => _net.ConfirmedAsync(htlcSuccess), "HTLC-success confirmed", mine: true);
        await _net.MineAsync(Delay);
        var sweep = await PyJobAsync(channel, "htlc_out");
        await _net.WaitForAsync(() => _net.ConfirmedAsync(sweep), "HTLC output sweep confirmed", mine: true);
        var ourSweep = await OurJobAsync(channel, "remote_to_us");

        // Assert
        Assert.True(Outputs(await _net.TxAsync(sweep)).Single() > 245_000);
        Assert.True(Outputs(await _net.TxAsync(ourSweep)).Single() > 345_000);
        _net.Record($"(e) py holds an HTLC and force closes: commitment {force!["n"]} {force["txid"]}, py's HTLC-success "
                  + $"(our pre-signature) {htlcSuccess}, its output swept {sweep}; our to_remote sweep {ourSweep}");
    }

    [Fact(Explicit = true)]
    public async Task Given_WeHoldAnHtlc_When_PyForceCloses_Then_WeClaimItWithThePreimageOnPysCommitment()
    {
        // Arrange
        var channel = await OpenFromPyAsync(600_000);
        var invoice = (await _net.OursAsync("invoice", 250_000_000, "hold"))!["invoice"]!.GetValue<string>();
        await _net.PyAsync("payasync", invoice);
        await _net.WaitForAsync(async () => (await _net.OurChannelAsync(channel))["htlcs"]!.AsArray().Count == 1, "held HTLC");

        // Act
        var force = await _net.PyAsync("forceclose", channel);
        await _net.MineAsync(1);
        var claim = await OurJobAsync(channel, "remote_htlc_success");
        await _net.WaitForAsync(() => _net.ConfirmedAsync(claim), "claim confirmed", mine: true);

        // Assert
        var tx = await _net.TxAsync(claim);
        Assert.Equal([PqcSignatureLen, 32], WitnessSizes(tx, 0).Take(2));
        Assert.True(Outputs(tx).Single() > 248_000);
        _net.Record($"(e) py force closes with an HTLC we hold: commitment {force!["n"]} {force["txid"]}, our claim with "
                  + $"the preimage {claim} ({tx["vsize"]} vB)");
    }

    [Fact(Explicit = true)]
    public async Task Given_AnHtlcWeOffered_When_PyIsGoneAndWeForceClose_Then_OurHtlcTimeoutTransactionConfirmsAfterExpiry()
    {
        // Arrange
        var channel = await OpenFromUsAsync(600_000);
        var invoice = (await _net.PyAsync("invoice", 250_000_000, "hold"))!["invoice"]!.GetValue<string>();
        var paid = await _net.OursAsync("payasync", invoice);
        var expiry = paid!["cltv_expiry"]!.GetValue<int>();
        await _net.StopPyAsync();
        try
        {
            // Act
            var force = await _net.OursAsync("forceclose", channel);
            await _net.MineAsync(1);
            // The HTLC-timeout transaction is planned at once but cannot be broadcast before the expiry.
            JsonNode? Planned(JsonNode channelSummary) => channelSummary["jobs"]!.AsArray()
                .SingleOrDefault(j => j!["kind"]!.GetValue<string>() == "htlc_tx");
            await _net.WaitForAsync(async () => Planned(await _net.OurChannelAsync(channel)) is not null, "HTLC-timeout planned");
            var height = (await _net.OursAsync("getinfo"))!["height"]!.GetValue<int>();
            Assert.True(height < expiry);
            Assert.False(Planned(await _net.OurChannelAsync(channel))!["done"]!.GetValue<bool>());
            await _net.MineAsync(expiry - height);
            var htlcTimeout = await OurJobAsync(channel, "htlc_tx");
            await _net.WaitForAsync(() => _net.ConfirmedAsync(htlcTimeout), "HTLC-timeout confirmed", mine: true);
            await _net.MineAsync(Delay);
            var sweep = await OurJobAsync(channel, "htlc_out");
            var toLocal = await OurJobAsync(channel, "local_delayed");
            await _net.WaitForAsync(async () => await _net.ConfirmedAsync(sweep) && await _net.ConfirmedAsync(toLocal),
                                    "sweeps confirmed", mine: true);

            // Assert
            var tx = await _net.TxAsync(htlcTimeout);
            Assert.Equal(expiry, tx["locktime"]!.GetValue<int>());
            Assert.Equal([PqcSignatureLen, PqcSignatureLen], WitnessSizes(tx, 0).Take(2));
            Assert.True(Outputs(await _net.TxAsync(sweep)).Single() > 245_000);
            _net.Record($"(e) py is gone, we force close with an HTLC we offered: commitment {force!["n"]} {force["txid"]}, "
                      + $"our HTLC-timeout at height {expiry} {htlcTimeout} ({tx["vsize"]} vB), its output swept {sweep}, "
                      + $"to_local swept {toLocal}");
        }
        finally
        {
            await _net.RestartPyAsync();
        }
    }

    // ------------------------------------------------------------------ helpers

    private async Task<string> OpenFromUsAsync(long sat)
    {
        await _net.StartAsync();
        var open = await _net.OursAsync("open", _net.PyNodeId, sat);
        return await WaitNormalAsync(open!["channel_id"]!.GetValue<string>());
    }

    private async Task<string> OpenFromPyAsync(long sat)
    {
        await _net.StartAsync();
        var open = await _net.PyAsync("open", _net.Ours.NodeId, sat);
        return await WaitNormalAsync(open!["channel_id"]!.GetValue<string>());
    }

    private async Task<string> WaitNormalAsync(string channel)
    {
        await _net.MineAsync(1);
        await WaitBothAsync(channel, "NORMAL");
        return channel;
    }

    private Task WaitBothAsync(string channel, string state) => _net.WaitForAsync(
        async () => (await _net.OurChannelAsync(channel))["state"]!.GetValue<string>() == state
                 && (await _net.PyChannelAsync(channel))["state"]!.GetValue<string>() == state, $"both {state}");

    private async Task PayAsync(bool fromUs, long msat)
    {
        if (fromUs)
        {
            var invoice = (await _net.PyAsync("invoice", msat))!["invoice"]!.GetValue<string>();
            await _net.OursAsync("pay", invoice);
        }
        else
        {
            var invoice = (await _net.OursAsync("invoice", msat))!["invoice"]!.GetValue<string>();
            await _net.PyAsync("pay", invoice);
        }
    }

    private Task<string> OurJobAsync(string channel, string kind) => JobAsync(() => _net.OurChannelAsync(channel), kind);

    private Task<string> PyJobAsync(string channel, string kind) => JobAsync(() => _net.PyChannelAsync(channel), kind);

    /// <summary>Waits until a job of that kind is done and returns the transaction it broadcast.</summary>
    private async Task<string> JobAsync(Func<Task<JsonNode>> channel, string kind)
    {
        string? txId = null;
        await _net.WaitForAsync(async () =>
        {
            var job = (await channel())["jobs"]!.AsArray().FirstOrDefault(
                j => j!["kind"]!.GetValue<string>() == kind && j["done"]!.GetValue<bool>());
            txId = job?["txid"]?.GetValue<string>();
            return txId is not null;
        }, $"job {kind}");
        return txId!;
    }

    private static string Funding(JsonNode channel) => channel["funding"]!.GetValue<string>();

    private static List<long> Outputs(JsonNode tx) =>
        tx["vout"]!.AsArray().Select(o => (long)Math.Round(o!["value"]!.GetValue<decimal>() * 100_000_000m)).ToList();

    private static List<int> WitnessSizes(JsonNode tx, int input) =>
        tx["vin"]![input]!["txinwitness"]!.AsArray().Select(w => w!.GetValue<string>().Length / 2).ToList();
}