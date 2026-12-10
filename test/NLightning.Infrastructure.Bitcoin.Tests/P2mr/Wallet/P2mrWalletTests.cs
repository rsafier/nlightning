namespace NLightning.Infrastructure.Bitcoin.Tests.P2mr.Wallet;

using Bitcoin.P2mr.Wallet;
using Domain.Crypto.Constants;
using Domain.Exceptions;
using Domain.Onchain.P2mr;

/// <summary>
/// The hierarchical P2MR wallet over an in-memory chain: addresses are never reused, a restore from the seed finds
/// the funds and signs old keys statelessly only, an ECC-leaf spend flags and sweeps its siblings, and one process
/// holds a wallet directory at a time.
/// </summary>
public sealed class P2mrWalletTests : IDisposable
{
    private const string Hrp = "tb";
    private const uint CoinType = 1;

    private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("p2mr-wallet-tests-");
    private readonly FakeP2mrChain _chain = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public void Dispose() => _scratch.Delete(recursive: true);

    private string Dir(string name) => Path.Combine(_scratch.FullName, name);

    private static byte[] ScriptOf(string address)
    {
        Assert.True(P2mrAddress.TryDecode(address, out _, out var root));
        return P2mrScripts.ScriptPubKey(root);
    }

    private static byte[] ReadSeed(string directory) =>
        Convert.FromHexString(File.ReadAllText(Path.Combine(directory, P2mrWallet.SeedFileName)).Trim());

    [Fact]
    public async Task Given_AWallet_When_AddressesAreTakenAcrossRestarts_Then_NoneRepeatsAndTheIndexIsSavedFirst()
    {
        // Arrange
        var addresses = new List<string>();
        using (var wallet = P2mrWallet.Create(Dir("w"), Hrp, CoinType))
        {
            addresses.Add((await wallet.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, cancellationToken: _ct)).Address);
            addresses.Add((await wallet.GetNewAddressAsync(P2mrKeyDerivation.ChangeChain, cancellationToken: _ct)).Address);
        }

        // Act
        using (var reopened = P2mrWallet.Open(Dir("w")))
        {
            var receive = await reopened.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, cancellationToken: _ct);
            var withoutEcc = await reopened.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, eccLeaf: false, _ct);
            addresses.Add(receive.Address);
            addresses.Add(withoutEcc.Address);

            // Assert
            Assert.Equal(1u, receive.Index);
            Assert.Equal(2u, withoutEcc.Index);
            Assert.False(receive.StatelessOnly);
            Assert.Equal([3u, 1u], reopened.State.Next);
        }

        Assert.Equal(addresses.Count, addresses.Distinct().Count());
        Assert.All(addresses, a => Assert.StartsWith("tb1z", a));
    }

    [Fact]
    public async Task Given_TwoSends_When_EachHasChange_Then_EachChangeGoesToANewChangeAddress()
    {
        // Arrange
        using var wallet = P2mrWallet.Create(Dir("w"), Hrp, CoinType);
        var receive = await wallet.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, cancellationToken: _ct);
        var external = await wallet.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, cancellationToken: _ct);
        _chain.Fund(receive.Address, 500_000);
        await wallet.SyncAsync(_chain, _ct);
        var request = new P2mrSendRequest { ScriptPubKey = ScriptOf(external.Address), AmountSat = 50_000 };

        // Act
        var first = await wallet.SendAsync(request, _chain, _ct);
        await wallet.SyncAsync(_chain, _ct);
        var second = await wallet.SendAsync(request, _chain, _ct);

        // Assert
        Assert.True(first.Broadcast);
        Assert.True(second.Broadcast);
        Assert.NotNull(first.ChangeAddress);
        Assert.NotNull(second.ChangeAddress);
        Assert.NotEqual(first.ChangeAddress, second.ChangeAddress);
        Assert.DoesNotContain(first.ChangeAddress, new[] { receive.Address, external.Address });
        var changeEntries = wallet.State.Addresses.Where(a => a.Chain == P2mrKeyDerivation.ChangeChain).ToList();
        Assert.Equal([first.ChangeAddress, second.ChangeAddress], changeEntries.Select(a => a.Address));
        Assert.Equal([P2mrSpendPath.Shrincs], first.Paths);
        Assert.Equal(ShrincsConstants.StatefulSignatureMinLen + 1, first.Spend.SignatureSizes[0]);
    }

    [Fact]
    public async Task Given_TwoAddressesWithCoins_When_ASmallAmountIsSent_Then_AllOutputsOfOneAddressAreSpentTogether()
    {
        // Arrange
        using var wallet = P2mrWallet.Create(Dir("w"), Hrp, CoinType);
        var a = await wallet.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, cancellationToken: _ct);
        var b = await wallet.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, cancellationToken: _ct);
        _chain.Fund(a.Address, 200_000);
        _chain.Fund(a.Address, 300_000);
        _chain.Fund(b.Address, 400_000);
        await wallet.SyncAsync(_chain, _ct);

        // Act
        var result = await wallet.SendAsync(
                         new P2mrSendRequest { ScriptPubKey = ScriptOf(b.Address), AmountSat = 20_000 }, _chain, _ct);

        // Assert
        Assert.Equal(2, result.Spend.SignatureSizes.Count);
        Assert.DoesNotContain(wallet.State.Coins, c => c.Address == a.Address);
        Assert.Contains(wallet.State.Coins, c => c.Address == b.Address && c.AmountSat == 400_000);
    }

    [Fact]
    public async Task Given_ASeed_When_RestoredIntoANewDirectory_Then_FundsAreFoundAndOldKeysSignStatelesslyOnly()
    {
        // Arrange: receive at index 1 (index 0 stays unused), spend with change, receive again.
        string paid;
        string changeAddress;
        using (var original = P2mrWallet.Create(Dir("old"), Hrp, CoinType))
        {
            await original.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, cancellationToken: _ct);
            var receive = await original.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, eccLeaf: false, _ct);
            var other = await original.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, cancellationToken: _ct);
            paid = other.Address;
            _chain.Fund(receive.Address, 600_000);
            await original.SyncAsync(_chain, _ct);
            var sent = await original.SendAsync(
                           new P2mrSendRequest { ScriptPubKey = ScriptOf(other.Address), AmountSat = 100_000 }, _chain, _ct);
            changeAddress = sent.ChangeAddress!;
        }

        // Act
        using var restored = await P2mrWallet.RestoreAsync(Dir("new"), ReadSeed(Dir("old")), Hrp, CoinType, _chain,
                                                           gapLimit: 3, cancellationToken: _ct);

        // Assert: both outputs found, on the receive and the change chain.
        Assert.Contains(restored.State.Coins, c => c.Address == paid && c.AmountSat == 100_000);
        Assert.Contains(restored.State.Coins, c => c.Address == changeAddress);
        Assert.Equal(2, restored.State.Coins.Count);
        Assert.All(restored.State.Addresses, a => Assert.True(a.StatelessOnly));

        // The horizon is one gap past the last used index, and only addresses from there on are stateful.
        Assert.Equal([6u, 4u], restored.State.StatefulFrom);
        var fresh = await restored.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, cancellationToken: _ct);
        Assert.Equal(6u, fresh.Index);
        Assert.False(fresh.StatelessOnly);

        // A spend of the restored outputs is stateless: 5,777-byte signatures, and it rotates into a stateful address.
        var sweep = await restored.SweepAsync(P2mrSweepKind.StatelessOnly, 1m, _chain, cancellationToken: _ct);
        Assert.NotNull(sweep);
        Assert.All(sweep.Paths, p => Assert.Equal(P2mrSpendPath.ShrincsStateless, p));
        Assert.All(sweep.Spend.SignatureSizes, s => Assert.Equal(ShrincsConstants.StatelessSignatureLen + 1, s));
        await restored.SyncAsync(_chain, _ct);
        var coin = Assert.Single(restored.State.Coins);
        Assert.False(restored.State.Addresses.Single(a => a.Address == coin.Address).StatelessOnly);
    }

    [Fact]
    public async Task Given_ADirectoryWithAWallet_When_CreatedOrRestoredThere_Then_NothingIsReplaced()
    {
        // Arrange
        byte[] seed;
        using (P2mrWallet.Create(Dir("w"), Hrp, CoinType))
            seed = ReadSeed(Dir("w"));

        // Act & Assert
        Assert.Throws<InvalidOperationException>(() => P2mrWallet.Create(Dir("w"), Hrp, CoinType));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => P2mrWallet.RestoreAsync(Dir("w"), seed, Hrp, CoinType, _chain, cancellationToken: _ct));
        Assert.Equal(seed, ReadSeed(Dir("w")));
    }

    [Fact]
    public async Task Given_AnAddressWithTwoOutputs_When_OneIsSpentThroughTheEccLeaf_Then_TheOtherIsFlaggedAndSwept()
    {
        // Arrange
        using var wallet = P2mrWallet.Create(Dir("w"), Hrp, CoinType);
        var address = await wallet.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, cancellationToken: _ct);
        var other = await wallet.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, cancellationToken: _ct);
        var first = _chain.Fund(address.Address, 300_000);
        _chain.Fund(address.Address, 200_000);
        _chain.Fund(other.Address, 150_000);
        await wallet.SyncAsync(_chain, _ct);

        // Act
        var spend = await wallet.SendAsync(new P2mrSendRequest
        {
            ScriptPubKey = ScriptOf(other.Address),
            SendAll = true,
            Path = P2mrSpendPath.Ecc,
            OnlyCoins = [first]
        }, _chain, _ct);

        // Assert: the sibling is exposed, the other address is not.
        var sibling = Assert.Single(spend.ExposedSiblings);
        Assert.Equal(200_000, sibling.AmountSat);
        Assert.Equal(P2mrExposure.EccLeafRevealed, wallet.State.Addresses.Single(a => a.Address == address.Address).Exposure);
        Assert.Equal(P2mrExposure.None, wallet.State.Addresses.Single(a => a.Address == other.Address).Exposure);

        // The sweep moves it through the SHRINCS leaf to a new address, and nothing stays exposed.
        var sweep = await wallet.SweepAsync(P2mrSweepKind.Exposed, 1m, _chain, cancellationToken: _ct);
        Assert.NotNull(sweep);
        Assert.Equal([P2mrSpendPath.Shrincs], sweep.Paths);
        Assert.NotEqual(address.Address, sweep.ChangeAddress);
        await wallet.SyncAsync(_chain, _ct);
        Assert.Empty(wallet.GetExposedCoins());
        Assert.Null(await wallet.SweepAsync(P2mrSweepKind.Exposed, 1m, _chain, cancellationToken: _ct));
    }

    [Fact]
    public async Task Given_AnEccLeafSpendBeforeARestore_When_Restored_Then_TheSiblingIsStillFlagged()
    {
        // Arrange
        using (var wallet = P2mrWallet.Create(Dir("old"), Hrp, CoinType))
        {
            var address = await wallet.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, cancellationToken: _ct);
            var other = await wallet.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, cancellationToken: _ct);
            var first = _chain.Fund(address.Address, 300_000);
            _chain.Fund(address.Address, 200_000);
            await wallet.SyncAsync(_chain, _ct);
            await wallet.SendAsync(new P2mrSendRequest
            {
                ScriptPubKey = ScriptOf(other.Address),
                SendAll = true,
                Path = P2mrSpendPath.Ecc,
                OnlyCoins = [first]
            }, _chain, _ct);
        }

        // Act
        using var restored = await P2mrWallet.RestoreAsync(Dir("new"), ReadSeed(Dir("old")), Hrp, CoinType, _chain,
                                                           gapLimit: 2, cancellationToken: _ct);

        // Assert
        var exposed = Assert.Single(restored.GetExposedCoins());
        Assert.Equal(200_000, exposed.AmountSat);
        var sweep = await restored.SweepAsync(P2mrSweepKind.Exposed, 1m, _chain, cancellationToken: _ct);
        Assert.NotNull(sweep);
        Assert.Equal([P2mrSpendPath.ShrincsStateless], sweep.Paths);
    }

    [Fact]
    public async Task Given_AnAddressWithoutTheEccLeaf_When_SpentThroughTheEccLeaf_Then_ItIsRefusedAndNothingIsExposed()
    {
        // Arrange
        using var wallet = P2mrWallet.Create(Dir("w"), Hrp, CoinType);
        var address = await wallet.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, eccLeaf: false, _ct);
        _chain.Fund(address.Address, 300_000);
        await wallet.SyncAsync(_chain, _ct);

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(() => wallet.SendAsync(new P2mrSendRequest
        {
            ScriptPubKey = ScriptOf(address.Address),
            SendAll = true,
            Path = P2mrSpendPath.Ecc
        }, _chain, _ct));
        Assert.Equal(P2mrExposure.None, wallet.State.Addresses.Single().Exposure);
        Assert.Empty(_chain.Broadcasts);
    }

    [Fact]
    public async Task Given_MoreOutputsThanOneTimeKeys_When_AllAreSpent_Then_TheRestIsSignedStatelessly()
    {
        // Arrange: the derived keys sign 9 times statefully.
        using var wallet = P2mrWallet.Create(Dir("w"), Hrp, CoinType);
        var address = await wallet.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, cancellationToken: _ct);
        var other = await wallet.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, cancellationToken: _ct);
        for (var i = 0; i < 10; i++)
            _chain.Fund(address.Address, 100_000);
        await wallet.SyncAsync(_chain, _ct);

        // Act
        var result = await wallet.SendAsync(
                         new P2mrSendRequest { ScriptPubKey = ScriptOf(other.Address), SendAll = true }, _chain, _ct);

        // Assert
        Assert.Equal(9, result.Paths.Count(p => p == P2mrSpendPath.Shrincs));
        Assert.Equal(1, result.Paths.Count(p => p == P2mrSpendPath.ShrincsStateless));
        Assert.Equal(ShrincsConstants.StatelessSignatureLen + 1, result.Spend.SignatureSizes[^1]);
        Assert.True(result.Broadcast);
    }

    [Fact]
    public async Task Given_ALostCounterJournal_When_AStatefulAddressIsSpent_Then_ItIsRefusedAndNewAddressesAreStatelessOnly()
    {
        // Arrange
        string funded;
        using (var wallet = P2mrWallet.Create(Dir("w"), Hrp, CoinType))
        {
            funded = (await wallet.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, cancellationToken: _ct)).Address;
            _chain.Fund(funded, 300_000);
            await wallet.SyncAsync(_chain, _ct);
        }

        File.Delete(Path.Combine(Dir("w"), P2mrWallet.CounterFileName));
        using var reopened = P2mrWallet.Open(Dir("w"));

        // Act & Assert: never counter 0 again.
        await Assert.ThrowsAsync<ShrincsStateException>(() => reopened.SendAsync(
            new P2mrSendRequest { ScriptPubKey = ScriptOf(funded), SendAll = true }, _chain, _ct));
        Assert.Empty(_chain.Broadcasts);
        var next = await reopened.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, cancellationToken: _ct);
        Assert.True(next.StatelessOnly);

        // The explicit stateless path still spends it.
        var result = await reopened.SendAsync(new P2mrSendRequest
        {
            ScriptPubKey = ScriptOf(next.Address),
            SendAll = true,
            Path = P2mrSpendPath.ShrincsStateless
        }, _chain, _ct);
        Assert.True(result.Broadcast);
    }

    [Fact]
    public async Task Given_ARefusedBroadcast_When_Synced_Then_TheSameBytesAreSentAgainAndTheInputsStayHeld()
    {
        // Arrange
        using var wallet = P2mrWallet.Create(Dir("w"), Hrp, CoinType);
        var address = await wallet.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, cancellationToken: _ct);
        var other = await wallet.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, cancellationToken: _ct);
        _chain.Fund(address.Address, 300_000);
        await wallet.SyncAsync(_chain, _ct);
        _chain.BroadcastFailure = new HttpRequestException("down");

        // Act
        var result = await wallet.SendAsync(
                         new P2mrSendRequest { ScriptPubKey = ScriptOf(other.Address), SendAll = true }, _chain, _ct);
        await wallet.SyncAsync(_chain, _ct);
        var heldWhileDown = wallet.State.Coins.Count(c => c.Address == address.Address);
        _chain.BroadcastFailure = null;
        await wallet.SyncAsync(_chain, _ct);
        await wallet.SyncAsync(_chain, _ct);

        // Assert
        Assert.False(result.Broadcast);
        Assert.Equal(0, heldWhileDown);
        var sent = Assert.Single(_chain.Broadcasts);
        Assert.Equal(result.Spend.TxId, sent.GetHash().ToString());
        Assert.Empty(wallet.State.Pending);
        Assert.Contains(wallet.State.Coins, c => c.Address == other.Address);
    }

    [Fact]
    public void Given_AnOpenWallet_When_OpenedAgain_Then_TheSecondIsRefusedUntilTheFirstCloses()
    {
        // Arrange
        var first = P2mrWallet.Create(Dir("w"), Hrp, CoinType);

        // Act & Assert
        var refused = Assert.Throws<InvalidOperationException>(() => P2mrWallet.Open(Dir("w")));
        Assert.Contains("in use", refused.Message);
        first.Dispose();
        using var second = P2mrWallet.Open(Dir("w"));
        Assert.Empty(second.State.Addresses);
    }

    [Fact]
    public async Task Given_ARetiredDirectory_When_Opened_Then_ItIsRefusedForGood()
    {
        // Arrange
        string address;
        using (var wallet = P2mrWallet.Create(Dir("w"), Hrp, CoinType))
            address = (await wallet.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, cancellationToken: _ct)).Address;

        // Act
        P2mrWallet.Retire(Dir("w"), "restored elsewhere");

        // Assert
        var refused = Assert.Throws<InvalidOperationException>(() => P2mrWallet.Open(Dir("w")));
        Assert.Contains("retired", refused.Message);
        Assert.StartsWith("tb1z", address);
    }

    [Fact]
    public async Task Given_ADryRunSweep_When_Run_Then_NothingIsSignedSentOrAllocated()
    {
        // Arrange
        using var wallet = P2mrWallet.Create(Dir("w"), Hrp, CoinType);
        var address = await wallet.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, cancellationToken: _ct);
        _chain.Fund(address.Address, 300_000);
        await wallet.SyncAsync(_chain, _ct);

        // Act
        var result = await wallet.SweepAsync(P2mrSweepKind.All, 1m, _chain, dryRun: true, cancellationToken: _ct);

        // Assert
        Assert.NotNull(result);
        Assert.False(result.Broadcast);
        Assert.Null(result.ChangeAddress);
        Assert.Empty(_chain.Broadcasts);
        Assert.Equal([1u, 0u], wallet.State.Next);
        Assert.Single(wallet.State.Coins);
        Assert.Empty(wallet.State.Pending);
    }

    [Fact]
    public void Given_ASeedFileReadableByOthers_When_Opened_Then_ItIsRefused()
    {
        if (OperatingSystem.IsWindows())
            return;

        // Arrange
        P2mrWallet.Create(Dir("w"), Hrp, CoinType).Dispose();
        var seedPath = Path.Combine(Dir("w"), P2mrWallet.SeedFileName);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(seedPath));
        File.SetUnixFileMode(seedPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);

        // Act & Assert
        Assert.Throws<InvalidOperationException>(() => P2mrWallet.Open(Dir("w")));
    }
}