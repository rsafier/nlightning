using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using NBitcoin;

namespace NLightning.P2mrProbe;

using Domain.Crypto.Interfaces;
using Domain.Onchain.P2mr;
using Domain.Protocol.Constants;
using Infrastructure.Bitcoin;
using Infrastructure.Bitcoin.Crypto.Shrincs;
using Infrastructure.Bitcoin.P2mr;
using Infrastructure.Bitcoin.P2mr.Wallet;

/// <summary>
/// The <c>wallet-*</c> commands: the hierarchical wallet (plan section 12) in its own directory, outside any
/// repository.
/// </summary>
internal static partial class Program
{
    private const uint TestnetCoinType = 1;

    private static string DefaultWalletDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nltg", "shrincsnet-wallet");

    private static async Task<int> WalletAsync(string command, string probeDirectory, Options options,
                                               CancellationToken ct)
    {
        var directory = Path.GetFullPath(options.Get("--wallet-dir") ?? DefaultWalletDirectory);
        using var client = new ShrincsNetClient(options.Get("--esplora"), options.Get("--faucet"));
        var chain = new EsploraChainSource(client);
        switch (command)
        {
            case "wallet-init":
                ShrincsNetConstants.Register(options.Has("--allow-experimental"));
                using (var created = P2mrWallet.Create(directory, ShrincsNetConstants.AddressHrp, TestnetCoinType))
                    Console.WriteLine($"Wallet created in {directory}.");

                PrintBackupNote();
                return 0;
            case "wallet-restore":
                return await WalletRestoreAsync(directory, options, chain, ct);
            case "wallet-retire":
                P2mrWallet.Retire(directory, options.Get("--reason") ?? "Retired by the operator.");
                Console.WriteLine($"{directory} is retired: it will not open again.");
                return 0;
        }

        if (options.Has("--dry-run") && command is not ("wallet-send" or "wallet-sweep" or "wallet-migrate-probe"))
            throw new ArgumentException($"{command} has no --dry-run");

        using var wallet = P2mrWallet.Open(directory);
        return command switch
        {
            "wallet-receive" => await WalletReceiveAsync(wallet, options, ct),
            "wallet-faucet" => await WalletFaucetAsync(wallet, options, client, chain, ct),
            "wallet-sync" => await WalletStatusAsync(wallet, chain, sync: true, ct),
            "wallet-status" => await WalletStatusAsync(wallet, chain, sync: !options.Has("--offline"), ct),
            "wallet-send" => await WalletSendAsync(wallet, options, client, chain, ct),
            "wallet-sweep" => await WalletSweepAsync(wallet, options, client, chain, ct),
            "wallet-migrate-probe" => await WalletMigrateProbeAsync(wallet, probeDirectory, options, client, chain, ct),
            "wallet-hold" => await WalletHoldAsync(options, ct),
            _ => Fail($"Unknown command '{command}'")
        };
    }

    private static void PrintBackupNote()
    {
        Console.WriteLine("Backup: the seed file only (owner-only, never printed). Never copy or restore the counter");
        Console.WriteLine("journal or wallet.json: a restore from the seed signs old addresses statelessly and starts new");
        Console.WriteLine("ones past them. After a restore the old directory must never sign again.");
    }

    private static async Task<int> WalletRestoreAsync(string directory, Options options, EsploraChainSource chain,
                                                      CancellationToken ct)
    {
        ShrincsNetConstants.Register(options.Has("--allow-experimental"));
        var seedFile = options.Get("--seed-file") ?? throw new ArgumentException("--seed-file <file> is required");
        var seed = Convert.FromHexString((await File.ReadAllTextAsync(seedFile, ct)).Trim());
        var gap = int.Parse(options.Get("--gap-limit") ?? "20", CultureInfo.InvariantCulture);
        Console.WriteLine($"Scanning both chains with a gap limit of {gap} (two SHRINCS keys are generated per index) ...");
        using var wallet = await P2mrWallet.RestoreAsync(directory, seed, ShrincsNetConstants.AddressHrp,
                                                         TestnetCoinType, chain, gap, cancellationToken: ct);
        Console.WriteLine($"Restored into {directory}: {wallet.State.Addresses.Count} address(es) with history, "
                        + $"{wallet.State.Coins.Count} unspent output(s), "
                        + $"{wallet.State.Coins.Sum(c => c.AmountSat)} sat.");
        Console.WriteLine($"Every index below receive {wallet.State.StatefulFrom[0]} / change {wallet.State.StatefulFrom[1]} "
                        + "signs statelessly only; 'wallet-sweep --kind stateless' moves their funds to fresh keys.");
        PrintBackupNote();
        return 0;
    }

    private static async Task<int> WalletReceiveAsync(P2mrWallet wallet, Options options, CancellationToken ct)
    {
        var entry = await wallet.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, !options.Has("--no-ecc-leaf"), ct);
        Console.WriteLine(entry.Address);
        Console.Error.WriteLine($"receive index {entry.Index}, {(entry.EccLeaf ? "with" : "without")} the ECC leaf, "
                              + $"{(entry.StatelessOnly ? "stateless-only" : "stateful")}");
        return 0;
    }

    private static async Task<int> WalletFaucetAsync(P2mrWallet wallet, Options options, ShrincsNetClient client,
                                                     EsploraChainSource chain, CancellationToken ct)
    {
        var entry = await wallet.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, !options.Has("--no-ecc-leaf"), ct);
        var sats = long.Parse(options.Get("--sats") ?? "1000000", CultureInfo.InvariantCulture);
        Console.WriteLine($"Solving the faucet's proof of work for {entry.Address} (receive index {entry.Index}) ...");
        Console.WriteLine($"Faucet paid {sats} sat in {await client.ClaimFaucetAsync(entry.Address, sats, ct)}");
        await wallet.SyncAsync(chain, ct);
        return 0;
    }

    private static async Task<int> WalletStatusAsync(P2mrWallet wallet, EsploraChainSource chain, bool sync,
                                                     CancellationToken ct)
    {
        if (sync)
            await wallet.SyncAsync(chain, ct);

        var state = wallet.State;
        Console.WriteLine($"Addresses: {state.Addresses.Count} (next receive index {state.Next[0]}, next change index "
                        + $"{state.Next[1]}; stateful from {state.StatefulFrom[0]} / {state.StatefulFrom[1]}"
                        + $"{(state.Restored ? ", restored" : string.Empty)})");
        foreach (var entry in state.Addresses)
        {
            var coins = state.Coins.Where(c => c.Address == entry.Address).ToList();
            if (coins.Count == 0 && entry.Exposure == P2mrExposure.None)
                continue;

            Console.WriteLine($"  {(entry.Chain == 0 ? "receive" : "change")} {entry.Index} {entry.Address} "
                            + $"{(entry.StatelessOnly ? "stateless-only" : "stateful")}"
                            + $"{(entry.EccLeaf ? string.Empty : " no-ecc-leaf")}"
                            + $"{(entry.Exposure == P2mrExposure.None ? string.Empty : $" {entry.Exposure}")}");
            foreach (var coin in coins)
                Console.WriteLine($"    {coin.TxId}:{coin.Vout} {coin.AmountSat} sat"
                                + $"{(coin.Confirmed ? string.Empty : " (unconfirmed)")}");
        }

        Console.WriteLine($"Balance: {state.Coins.Sum(c => c.AmountSat)} sat in {state.Coins.Count} output(s); "
                        + $"{state.Pending.Count} pending spend(s).");
        var exposed = wallet.GetExposedCoins();
        if (exposed.Count > 0)
            Console.WriteLine($"EXPOSED: {exposed.Count} output(s), {exposed.Sum(c => c.AmountSat)} sat, sit behind a "
                            + "revealed ECC leaf key: run 'wallet-sweep --kind exposed'.");
        return 0;
    }

    private static async Task<int> WalletSendAsync(P2mrWallet wallet, Options options, ShrincsNetClient client,
                                                   EsploraChainSource chain, CancellationToken ct)
    {
        await wallet.SyncAsync(chain, ct);
        var to = options.Get("--to") ?? throw new ArgumentException("--to <address> is required");
        var all = options.Has("--all");
        var path = (options.Get("--leaf") ?? "shrincs") switch
        {
            "shrincs" => options.Has("--stateless") ? P2mrSpendPath.ShrincsStateless : P2mrSpendPath.Shrincs,
            "hybrid" => options.Has("--stateless") ? P2mrSpendPath.HybridStateless : P2mrSpendPath.Hybrid,
            "ecc" => P2mrSpendPath.Ecc,
            _ => throw new ArgumentException("--leaf is shrincs, hybrid or ecc")
        };
        var request = new P2mrSendRequest
        {
            ScriptPubKey = ParseAddress(to),
            AmountSat = all
                            ? 0
                            : long.Parse(options.Get("--sats") ?? throw new ArgumentException("--sats <n> or --all is required"),
                                         CultureInfo.InvariantCulture),
            SendAll = all,
            FeeRateSatPerVb = await FeeRateAsync(options, client, ct),
            Path = path,
            SpendUnconfirmed = options.Has("--spend-unconfirmed"),
            OnlyCoins = options.Get("--coins")?.Split(',', StringSplitOptions.RemoveEmptyEntries),
            TripwireTripped = path == P2mrSpendPath.Ecc && await client.IsTripwireTrippedAsync(ct),
            DryRun = options.Has("--dry-run")
        };
        return Report(await wallet.SendAsync(request, chain, ct), request.DryRun);
    }

    private static async Task<int> WalletSweepAsync(P2mrWallet wallet, Options options, ShrincsNetClient client,
                                                    EsploraChainSource chain, CancellationToken ct)
    {
        await wallet.SyncAsync(chain, ct);
        var kind = (options.Get("--kind") ?? "exposed") switch
        {
            "exposed" => P2mrSweepKind.Exposed,
            "stateless" => P2mrSweepKind.StatelessOnly,
            "all" => P2mrSweepKind.All,
            _ => throw new ArgumentException("--kind is exposed, stateless or all")
        };
        var result = await wallet.SweepAsync(kind, await FeeRateAsync(options, client, ct), chain,
                                             options.Has("--spend-unconfirmed"), !options.Has("--no-ecc-leaf"),
                                             options.Has("--dry-run"), ct);
        if (result is null)
        {
            Console.WriteLine("Nothing to sweep.");
            return 0;
        }

        return Report(result, options.Has("--dry-run"));
    }

    /// <summary>
    /// The one-time move of the single-address probe wallet's coins into this wallet's next receive address,
    /// through the probe's SHRINCS-only leaf. The probe's keys and counter journal are used where they are: nothing
    /// of the probe directory is copied.
    /// </summary>
    private static async Task<int> WalletMigrateProbeAsync(P2mrWallet wallet, string probeDirectory, Options options,
                                                           ShrincsNetClient client, EsploraChainSource chain,
                                                           CancellationToken ct)
    {
        if (File.Exists(Path.Combine(probeDirectory, RetiredFileName)))
            throw new InvalidOperationException($"{probeDirectory} is retired: its coins were moved already");

        // A second run only finishes the first: the probe is retired once its sweep is confirmed, never before.
        var sweepFile = Path.Combine(probeDirectory, MigrationFileName);
        if (File.Exists(sweepFile))
        {
            var sent = Transaction.Load(Convert.FromHexString((await File.ReadAllTextAsync(sweepFile, ct)).Trim()),
                                        Network.RegTest);
            var txId = sent.GetHash().ToString();
            if (!await client.IsConfirmedAsync(txId, ct))
            {
                await client.BroadcastAsync(sent.ToBytes(), ct);
                Console.WriteLine($"The sweep {txId} is not confirmed yet (sent again); run this again after a block.");
                return 1;
            }

            await File.WriteAllTextAsync(Path.Combine(probeDirectory, RetiredFileName),
                                         $"Swept in {txId}, confirmed. This key set must not receive again.\n", ct);
            Console.WriteLine($"The sweep {txId} is confirmed: {probeDirectory} is marked retired.");
            await wallet.SyncAsync(chain, ct);
            return 0;
        }

        await using var services = new ServiceCollection()
                                  .AddSingleton<IShrincsCounterStore>(
                                       new FileShrincsCounterStore(Path.Combine(probeDirectory, ProbeWallet.CounterFileName)))
                                  .AddP2mrServices().BuildServiceProvider();
        var signer = services.GetRequiredService<IP2mrSigner>();
        var probe = ProbeWallet.Load(probeDirectory, signer);
        var keys = new P2mrAddressKeys(probe.Shrincs, probe.Hybrid, probe.Ecc);
        var inputs = new List<P2mrWalletInput>();
        foreach (var (coin, confirmed) in await client.ListUnspentAsync(probe.Address, ct))
        {
            if (!confirmed && !options.Has("--spend-unconfirmed"))
                continue;

            inputs.Add(new P2mrWalletInput(await CheckedAsync(coin, probe, client, ct), probe.Tree, keys,
                                           options.Has("--stateless") ? P2mrSpendPath.ShrincsStateless : P2mrSpendPath.Shrincs));
        }

        if (inputs.Count == 0)
            throw new InvalidOperationException($"{probe.Address} has no spendable output");

        var builder = new P2mrWalletSpendBuilder(signer, services.GetRequiredService<IShrincsService>());
        var feeRate = await FeeRateAsync(options, client, ct);
        if (options.Has("--dry-run"))
        {
            var placeholder = new[] { new P2mrPayment(probe.Tree.ScriptPubKey, 0) };
            var estimate = await builder.EstimateAsync(inputs, placeholder, placeholder[0].ScriptPubKey, feeRate,
                                                       sendAll: true, ct);
            Console.WriteLine($"Dry run: {inputs.Count} output(s), {estimate.VirtualSize} vbytes, fee {estimate.FeeSat} sat. "
                            + "Nothing was signed and no address was taken.");
            return 0;
        }

        var destination = await wallet.GetNewAddressAsync(P2mrKeyDerivation.ReceiveChain, cancellationToken: ct);
        var payments = new[] { new P2mrPayment(ParseAddress(destination.Address), 0) };
        var spend = await builder.BuildAsync(inputs, payments, payments[0].ScriptPubKey,
                                             feeRate, sendAll: true, cancellationToken: ct);

        // The signed bytes are kept next to the probe before they are sent: a failed broadcast is repeated with them.
        await File.WriteAllTextAsync(sweepFile, Convert.ToHexStringLower(spend.Transaction), ct);
        await client.BroadcastAsync(spend.Transaction, ct);
        Console.WriteLine($"Moved {inputs.Count} output(s), {inputs.Sum(i => i.Coin.AmountSat) - spend.FeeSat} sat after a fee "
                        + $"of {spend.FeeSat} sat, to {destination.Address} (receive index {destination.Index}).");
        Console.WriteLine($"Broadcast: {spend.TxId}");
        Console.WriteLine("Run this command again after a block: the probe directory is marked retired once the sweep is confirmed.");
        await wallet.SyncAsync(chain, ct);
        return 0;
    }

    /// <summary>Holds the wallet open for a while: the check that a second process is refused.</summary>
    private static async Task<int> WalletHoldAsync(Options options, CancellationToken ct)
    {
        var seconds = int.Parse(options.Get("--seconds") ?? "10", CultureInfo.InvariantCulture);
        Console.WriteLine($"Holding the wallet for {seconds} s.");
        await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
        return 0;
    }

    private static async Task<decimal> FeeRateAsync(Options options, ShrincsNetClient client, CancellationToken ct) =>
        options.Get("--fee-rate") is { } rate
            ? decimal.Parse(rate, CultureInfo.InvariantCulture)
            : await client.GetFeeRateAsync(ct);

    private static int Report(P2mrSendResult result, bool dryRun)
    {
        var spend = result.Spend;
        Console.WriteLine($"{spend.SignatureSizes.Count} input(s) through {string.Join(", ", result.Paths.Distinct())}: "
                        + $"{spend.VirtualSize} vbytes, fee {spend.FeeSat} sat, change {spend.ChangeSat} sat, "
                        + $"signature(s) of {string.Join(", ", spend.SignatureSizes)} bytes");
        if (dryRun)
        {
            Console.WriteLine("Dry run: nothing was signed, no counter was claimed, no address was taken.");
            return 0;
        }

        if (result.ChangeAddress is not null)
            Console.WriteLine($"To a new change address: {result.ChangeAddress}");
        Console.WriteLine(result.Broadcast
                              ? $"Broadcast: {spend.TxId}"
                              : $"Signed {spend.TxId} but the broadcast failed ({result.BroadcastError}); "
                              + "'wallet-sync' sends the same bytes again.");
        if (result.ExposedSiblings.Count > 0)
            Console.WriteLine($"EXPOSED: this spend revealed an ECC leaf key that can spend {result.ExposedSiblings.Count} "
                            + $"other output(s), {result.ExposedSiblings.Sum(c => c.AmountSat)} sat: run "
                            + "'wallet-sweep --kind exposed' now.");
        return result.Broadcast ? 0 : 1;
    }

    private const string RetiredFileName = "RETIRED";
    private const string MigrationFileName = "migration-tx.hex";

    /// <summary>The Esplora index as the wallet's chain source. Nothing it lists is used unchecked.</summary>
    private sealed class EsploraChainSource(ShrincsNetClient client) : IP2mrChainSource
    {
        private readonly Dictionary<string, Transaction> _transactions = new(StringComparer.Ordinal);

        public async Task<P2mrAddressHistory> GetHistoryAsync(string address, byte[] scriptPubKey,
                                                              CancellationToken cancellationToken)
        {
            var (hasHistory, witnesses) = await client.GetAddressHistoryAsync(
                                              address, Convert.ToHexStringLower(scriptPubKey), cancellationToken);
            var exposure = P2mrExposure.None;
            foreach (var witness in witnesses.Where(w => w.Count >= 2))
            {
                // The control block's first byte is the leaf version; a hybrid PQC leaf's key is longer than a
                // SHRINCS-only one (49 bytes, 51 with the push and OP_CHECKSIG).
                var control = Convert.FromHexString(witness[^1]);
                var script = Convert.FromHexString(witness[^2]);
                if (control.Length == 0)
                    continue;

                var revealed = (control[0] & 0xfe) == P2mrConstants.LeafVersionEcc
                                   ? P2mrExposure.EccLeafRevealed
                                   : script.Length > P2mrConstants.PqcKeyShrincsLen + 3
                                       ? P2mrExposure.HybridKeysRevealed
                                       : P2mrExposure.None;
                if (revealed > exposure)
                    exposure = revealed;
            }

            return new P2mrAddressHistory(hasHistory, exposure);
        }

        public async Task<IReadOnlyList<P2mrChainCoin>> GetUnspentAsync(string address, byte[] scriptPubKey,
                                                                        CancellationToken cancellationToken)
        {
            var coins = new List<P2mrChainCoin>();
            foreach (var (coin, confirmed) in await client.ListUnspentAsync(address, cancellationToken))
            {
                if (!_transactions.TryGetValue(coin.TxId, out var transaction))
                    _transactions[coin.TxId] = transaction = await LoadTransactionAsync(coin.TxId, client, cancellationToken);

                // A listed output that is not in its transaction as listed is dropped, not trusted.
                if (coin.Vout < transaction.Outputs.Count
                 && transaction.Outputs[(int)coin.Vout].Value.Satoshi == coin.AmountSat
                 && transaction.Outputs[(int)coin.Vout].ScriptPubKey.ToBytes().AsSpan().SequenceEqual(scriptPubKey))
                    coins.Add(new P2mrChainCoin(coin.TxId, coin.Vout, coin.AmountSat, confirmed));
            }

            return coins;
        }

        public async Task BroadcastAsync(byte[] transaction, CancellationToken cancellationToken) =>
            await client.BroadcastAsync(transaction, cancellationToken);
    }
}